import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '@/api/client'
import { fakeAssertion, fakeAttestation, installFakeWebAuthn } from '@/test/fakeWebAuthn'
import { passkeyFailureOf } from './passkeysApi'
import {
  base64UrlToBuffer,
  bufferToBase64Url,
  credentialToJson,
  isCancelled,
  isWebAuthnSupported,
  toCreationOptions,
  toRequestOptions,
} from './webauthn'

const text = (buffer: ArrayBuffer | BufferSource | undefined) =>
  Array.from(new Uint8Array(buffer as ArrayBuffer))

describe('webauthn', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('converts base64url both ways, without padding and with the URL alphabet', () => {
    const value = new Uint8Array([0xfb, 0xff, 0xfe, 0x00, 0x41]).buffer
    const encoded = bufferToBase64Url(value)
    expect(encoded).toBe('-__-AEE')
    expect(text(base64UrlToBuffer(encoded))).toEqual([0xfb, 0xff, 0xfe, 0x00, 0x41])
    expect(bufferToBase64Url(new Uint8Array([1, 2, 3, 4]).subarray(1, 3))).toBe('AgM')
  })

  it('turns the binary fields of the creation options into buffers', () => {
    const options = toCreationOptions({
      rp: { id: 'backup.example.com', name: 'backup.example.com' },
      user: { id: 'dXNlcg', name: 'alice', displayName: 'Alice' },
      challenge: 'AQID',
      pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
      excludeCredentials: [{ type: 'public-key', id: 'BAU' }],
      attestation: 'none',
    })
    expect(text(options.challenge)).toEqual([1, 2, 3])
    expect(new TextDecoder().decode(options.user.id as ArrayBuffer)).toBe('user')
    expect(text(options.excludeCredentials?.[0]?.id)).toEqual([4, 5])
    expect(options.rp.id).toBe('backup.example.com')
  })

  it('turns the binary fields of the request options into buffers', () => {
    const options = toRequestOptions({
      challenge: 'AQID',
      rpId: 'localhost',
      allowCredentials: [{ type: 'public-key', id: 'BAU' }],
    })
    expect(text(options.challenge)).toEqual([1, 2, 3])
    expect(text(options.allowCredentials?.[0]?.id)).toEqual([4, 5])
  })

  it('writes the JSON of an attestation and of an assertion', () => {
    expect(credentialToJson(fakeAttestation() as unknown as PublicKeyCredential)).toEqual({
      id: 'AQID',
      rawId: 'AQID',
      type: 'public-key',
      authenticatorAttachment: 'platform',
      clientExtensionResults: {},
      response: { clientDataJSON: 'BA', attestationObject: 'BQY', transports: ['internal'] },
    })
    expect(credentialToJson(fakeAssertion() as unknown as PublicKeyCredential)).toEqual({
      id: 'AQID',
      rawId: 'AQID',
      type: 'public-key',
      authenticatorAttachment: 'platform',
      clientExtensionResults: {},
      response: { clientDataJSON: 'BA', authenticatorData: 'Bw', signature: 'CAk', userHandle: 'Cg' },
    })
  })

  it('needs the browser API and a secure context', () => {
    expect(isWebAuthnSupported()).toBe(false)
    const fake = installFakeWebAuthn()
    try {
      expect(isWebAuthnSupported()).toBe(true)
    } finally {
      fake.restore()
    }
  })

  it('maps refusals to stable keys', () => {
    expect(isCancelled(new DOMException('x', 'NotAllowedError'))).toBe(true)
    expect(passkeyFailureOf(new DOMException('x', 'NotAllowedError'))).toBe('cancelled')
    expect(passkeyFailureOf(null)).toBeNull()
    expect(passkeyFailureOf(new ApiError(400, 'x', {}, undefined, 'invalid_code'))).toBe('invalidCode')
    expect(passkeyFailureOf(new ApiError(409, 'x', {}, undefined, 'passkeys_unavailable'))).toBe(
      'unavailable',
    )
    expect(passkeyFailureOf(new ApiError(409, 'x', {}, undefined, 'passkey_limit'))).toBe('limit')
    expect(passkeyFailureOf(new ApiError(400, 'x', {}, undefined, 'passkey_state_invalid'))).toBe('expired')
    expect(passkeyFailureOf(new ApiError(401, 'x'))).toBe('rejected')
    expect(passkeyFailureOf(new ApiError(423, 'x'))).toBe('locked')
    expect(passkeyFailureOf(new ApiError(500, 'x'))).toBe('generic')
  })
})
