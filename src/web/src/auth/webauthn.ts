/**
 * WebAuthn glue (10c-1): the server speaks the JSON forms of the WebAuthn options and answers (binary fields in
 * base64url), the browser API wants ArrayBuffers. Written here rather than with a library, and without
 * PublicKeyCredential.parseCreationOptionsFromJSON, which older browsers lack.
 */

/** Passkeys need the browser API and a secure context (HTTPS or localhost). The server also checks the host. */
export function isWebAuthnSupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    // Undefined where the browser (or jsdom) does not know secure contexts.
    (window.isSecureContext as boolean | undefined) === true &&
    typeof window.PublicKeyCredential === 'function' &&
    'credentials' in navigator
  )
}

export function base64UrlToBuffer(value: string): ArrayBuffer {
  const base64 = value.replaceAll('-', '+').replaceAll('_', '/')
  const padded = base64 + '='.repeat((4 - (base64.length % 4)) % 4)
  const binary = atob(padded)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i)
  }
  return bytes.buffer
}

export function bufferToBase64Url(buffer: ArrayBuffer | ArrayBufferView): string {
  const bytes =
    buffer instanceof ArrayBuffer
      ? new Uint8Array(buffer)
      : new Uint8Array(buffer.buffer, buffer.byteOffset, buffer.byteLength)
  let binary = ''
  for (const byte of bytes) {
    binary += String.fromCharCode(byte)
  }
  return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '')
}

interface CredentialDescriptorJson {
  type: PublicKeyCredentialType
  id: string
  transports?: AuthenticatorTransport[]
}

/** PublicKeyCredentialCreationOptionsJSON, as the server sends it. */
export interface CreationOptionsJson {
  rp: PublicKeyCredentialRpEntity
  user: { id: string; name: string; displayName: string }
  challenge: string
  pubKeyCredParams: PublicKeyCredentialParameters[]
  timeout?: number
  excludeCredentials?: CredentialDescriptorJson[]
  authenticatorSelection?: AuthenticatorSelectionCriteria
  attestation?: AttestationConveyancePreference
  extensions?: AuthenticationExtensionsClientInputs
}

/** PublicKeyCredentialRequestOptionsJSON, as the server sends it. */
export interface RequestOptionsJson {
  challenge: string
  timeout?: number
  rpId?: string
  allowCredentials?: CredentialDescriptorJson[]
  userVerification?: UserVerificationRequirement
  extensions?: AuthenticationExtensionsClientInputs
}

const descriptor = (credential: CredentialDescriptorJson): PublicKeyCredentialDescriptor => ({
  type: credential.type,
  id: base64UrlToBuffer(credential.id),
  ...(credential.transports === undefined ? {} : { transports: credential.transports }),
})

export function toCreationOptions(json: CreationOptionsJson): PublicKeyCredentialCreationOptions {
  return {
    ...json,
    challenge: base64UrlToBuffer(json.challenge),
    user: { ...json.user, id: base64UrlToBuffer(json.user.id) },
    excludeCredentials: (json.excludeCredentials ?? []).map(descriptor),
  }
}

export function toRequestOptions(json: RequestOptionsJson): PublicKeyCredentialRequestOptions {
  return {
    ...json,
    challenge: base64UrlToBuffer(json.challenge),
    allowCredentials: (json.allowCredentials ?? []).map(descriptor),
  }
}

/** The JSON of `PublicKeyCredential.toJSON()`, built by hand for browsers without it. */
export function credentialToJson(credential: PublicKeyCredential): Record<string, unknown> {
  const response = credential.response
  const common = {
    id: credential.id,
    rawId: bufferToBase64Url(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment ?? undefined,
    clientExtensionResults: credential.getClientExtensionResults(),
  }
  if ('attestationObject' in response) {
    const attestation = response as AuthenticatorAttestationResponse
    return {
      ...common,
      response: {
        clientDataJSON: bufferToBase64Url(attestation.clientDataJSON),
        attestationObject: bufferToBase64Url(attestation.attestationObject),
        transports: typeof attestation.getTransports === 'function' ? attestation.getTransports() : [],
      },
    }
  }
  const assertion = response as AuthenticatorAssertionResponse
  return {
    ...common,
    response: {
      clientDataJSON: bufferToBase64Url(assertion.clientDataJSON),
      authenticatorData: bufferToBase64Url(assertion.authenticatorData),
      signature: bufferToBase64Url(assertion.signature),
      userHandle: assertion.userHandle === null ? null : bufferToBase64Url(assertion.userHandle),
    },
  }
}

/** The user closed the browser dialog, or no passkey of this site was chosen in time. */
export function isCancelled(error: unknown): boolean {
  return error instanceof DOMException && (error.name === 'NotAllowedError' || error.name === 'AbortError')
}

export async function createPasskey(options: CreationOptionsJson): Promise<Record<string, unknown>> {
  const credential = await navigator.credentials.create({ publicKey: toCreationOptions(options) })
  if (!(credential instanceof PublicKeyCredential)) {
    throw new DOMException('No passkey was created.', 'NotAllowedError')
  }
  return credentialToJson(credential)
}

export async function getPasskey(options: RequestOptionsJson): Promise<Record<string, unknown>> {
  const credential = await navigator.credentials.get({ publicKey: toRequestOptions(options) })
  if (!(credential instanceof PublicKeyCredential)) {
    throw new DOMException('No passkey was chosen.', 'NotAllowedError')
  }
  return credentialToJson(credential)
}
