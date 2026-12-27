import { I18n } from '../../core/i18n';
import { QrImageFormat, QrRefusal } from '../../core/qr-codes';

export const MAX_QR_NAME = 40;

/** The error key for a code's name, or null when it is valid (D6-20: 1–40 characters, no control characters). */
export function qrNameError(name: string): string | null {
  const trimmed = name.trim();
  if (trimmed === '') {
    return 'qr.error.nameRequired';
  }
  return trimmed.length > MAX_QR_NAME || /\p{Cc}/u.test(trimmed) ? 'qr.error.name' : null;
}

export function refusalText(refusal: QrRefusal, i18n: I18n): string {
  if (refusal.kind !== 'rate-limited') {
    return i18n.t(`qr.refusal.${refusal.kind}`);
  }
  return refusal.seconds <= 60
    ? i18n.t('qr.refusal.rateLimitedOne')
    : i18n.t('qr.refusal.rateLimited', { minutes: String(Math.ceil(refusal.seconds / 60)) });
}

/** `qr-downtown-Front-window.png`: letters and digits of any script, so an Arabic name stays readable. */
export function qrFileName(
  locationSlug: string,
  name: string,
  format: QrImageFormat | 'pdf',
): string {
  const safe = name.replace(/[^\p{L}\p{M}\p{N}]+/gu, '-').replace(/^-+|-+$/g, '');
  return ['qr', locationSlug, safe].filter((part) => part !== '').join('-') + `.${format}`;
}

/** True for an address only this computer or network can open; a printed code would not work for guests. */
export function isLocalAddress(url: string): boolean {
  let host: string;
  try {
    host = new URL(url).hostname;
  } catch {
    return true;
  }
  return (
    /(^|\.)(localhost|local|test)$/.test(host) ||
    /^(0|10|127)\.\d+\.\d+\.\d+$/.test(host) ||
    /^192\.168\.\d+\.\d+$/.test(host) ||
    /^172\.(1[6-9]|2\d|3[01])\.\d+\.\d+$/.test(host) ||
    host === '[::1]'
  );
}
