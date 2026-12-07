import { createHmac } from 'node:crypto'

const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'

function base32Decode(text: string): Buffer {
  let bits = ''
  for (const char of text.replace(/[\s=]/g, '').toUpperCase()) {
    const value = alphabet.indexOf(char)
    if (value < 0) {
      throw new Error('Not a base32 key')
    }
    bits += value.toString(2).padStart(5, '0')
  }
  const bytes: number[] = []
  for (let i = 0; i + 8 <= bits.length; i += 8) {
    bytes.push(Number.parseInt(bits.slice(i, i + 8), 2))
  }
  return Buffer.from(bytes)
}

/** RFC 6238 code (SHA-1, 6 digits, 30 s), like an authenticator app computes it from the shared key. */
export function totpCode(sharedKey: string, atMs = Date.now()): string {
  const counter = Buffer.alloc(8)
  counter.writeBigUInt64BE(BigInt(Math.floor(atMs / 1000 / 30)))
  const hmac = createHmac('sha1', base32Decode(sharedKey)).update(counter).digest()
  const offset = (hmac[hmac.length - 1] ?? 0) & 0x0f
  const binary =
    (((hmac[offset] ?? 0) & 0x7f) << 24) |
    ((hmac[offset + 1] ?? 0) << 16) |
    ((hmac[offset + 2] ?? 0) << 8) |
    (hmac[offset + 3] ?? 0)
  return String(binary % 1_000_000).padStart(6, '0')
}

/** A code that stays valid long enough to be typed: waits for the next step when the current one is about to end. */
export async function freshTotpCode(sharedKey: string): Promise<string> {
  const remainingMs = 30_000 - (Date.now() % 30_000)
  if (remainingMs < 4_000) {
    await new Promise((resolve) => setTimeout(resolve, remainingMs + 200))
  }
  return totpCode(sharedKey)
}
