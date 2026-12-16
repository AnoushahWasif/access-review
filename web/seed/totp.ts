import { createHmac } from 'node:crypto';

/** RFC 4648 base32, as authenticator keys are written. Spaces and case don't matter. */
export function base32Decode(text: string): Buffer {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  const clean = text.replace(/[\s=]/g, '').toUpperCase();
  let bits = 0;
  let value = 0;
  const out: number[] = [];
  for (const char of clean) {
    const index = alphabet.indexOf(char);
    if (index < 0) {
      throw new Error('Not a base32 key.');
    }
    value = (value << 5) | index;
    bits += 5;
    if (bits >= 8) {
      out.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(out);
}

/** The 30-second step a code belongs to. */
export function totpStep(at: Date = new Date()): number {
  return Math.floor(at.getTime() / 1000 / 30);
}

const wait = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/**
 * The server takes each step's code once (#31), so after using step `usedStep` this waits for a later step to
 * start, as a person waits for the app's next code.
 */
export async function nextTotp(secret: string, usedStep: number, sleep: (ms: number) => Promise<void> = wait): Promise<{ code: string; step: number }> {
  for (;;) {
    const now = new Date();
    if (totpStep(now) > usedStep) {
      return { code: totp(secret, now), step: totpStep(now) };
    }
    await sleep((usedStep + 1) * 30_000 - now.getTime() + 50);
  }
}

/** RFC 6238 with the authenticator-app defaults: SHA-1, 30-second steps, 6 digits. */
export function totp(secret: string, at: Date = new Date()): string {
  const step = totpStep(at);
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const hmac = createHmac('sha1', base32Decode(secret)).update(counter).digest();
  const offset = (hmac[hmac.length - 1] as number) & 0x0f;
  const code = (hmac.readUInt32BE(offset) & 0x7fffffff) % 1_000_000;
  return String(code).padStart(6, '0');
}
