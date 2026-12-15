import { vi } from 'vitest'

const bytes = (...values: number[]) => new Uint8Array(values).buffer

/** A PublicKeyCredential stand-in: jsdom has no WebAuthn. */
export class FakePublicKeyCredential {
  readonly type = 'public-key'
  readonly authenticatorAttachment = 'platform'

  readonly id: string
  readonly rawId: ArrayBuffer
  readonly response: Record<string, unknown>

  constructor(id: string, rawId: ArrayBuffer, response: Record<string, unknown>) {
    this.id = id
    this.rawId = rawId
    this.response = response
  }

  getClientExtensionResults() {
    return {}
  }
}

export const fakeAttestation = () =>
  new FakePublicKeyCredential('AQID', bytes(1, 2, 3), {
    clientDataJSON: bytes(4),
    attestationObject: bytes(5, 6),
    getTransports: () => ['internal'],
  })

export const fakeAssertion = () =>
  new FakePublicKeyCredential('AQID', bytes(1, 2, 3), {
    clientDataJSON: bytes(4),
    authenticatorData: bytes(7),
    signature: bytes(8, 9),
    userHandle: bytes(10),
  })

/**
 * Installs a fake WebAuthn browser API (secure context, PublicKeyCredential, navigator.credentials) and returns the
 * create/get mocks. Undone by `vi.unstubAllGlobals()` and `restore()`.
 */
export function installFakeWebAuthn() {
  const create = vi.fn(() => Promise.resolve(fakeAttestation() as unknown as Credential))
  const get = vi.fn(() => Promise.resolve(fakeAssertion() as unknown as Credential))
  vi.stubGlobal('PublicKeyCredential', FakePublicKeyCredential)
  const secure = Object.getOwnPropertyDescriptor(window, 'isSecureContext')
  Object.defineProperty(window, 'isSecureContext', { value: true, configurable: true })
  const credentials = Object.getOwnPropertyDescriptor(navigator, 'credentials')
  Object.defineProperty(navigator, 'credentials', { value: { create, get }, configurable: true })
  return {
    create,
    get,
    restore: () => {
      if (secure) Object.defineProperty(window, 'isSecureContext', secure)
      else Reflect.deleteProperty(window, 'isSecureContext')
      if (credentials) Object.defineProperty(navigator, 'credentials', credentials)
      else Reflect.deleteProperty(navigator, 'credentials')
    },
  }
}
