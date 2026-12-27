import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { QR_REFUSALS } from '../../core/qr-codes';
import { PAPERS } from './qr-sheet';
import { isLocalAddress, qrFileName, qrNameError, refusalText } from './qr-text';

describe('QR code texts and rules', () => {
  it('has every text built at run time in both languages', () => {
    for (const key of [...QR_REFUSALS, 'unknown'].map((kind) => `qr.refusal.${kind}`)) {
      expect(en, key).toHaveProperty([key]);
      expect(ar, key).toHaveProperty([key]);
    }
  });

  it('has a text for every paper size', () => {
    for (const key of PAPERS.map((paper) => `qr.paper.${paper}`)) {
      expect(en, key).toHaveProperty([key]);
      expect(ar, key).toHaveProperty([key]);
    }
  });

  it('never words the permanent revoke like the cancel button next to it', () => {
    for (const texts of [en, ar]) {
      expect(texts['qr.revokeAction']).not.toContain(texts['common.cancel']);
    }
  });

  it('accepts names of 1 to 40 characters without control characters', () => {
    expect(qrNameError('Front window')).toBeNull();
    expect(qrNameError('نافذة')).toBeNull();
    expect(qrNameError(` ${'a'.repeat(40)} `)).toBeNull();
    expect(qrNameError('   ')).toBe('qr.error.nameRequired');
    expect(qrNameError('a'.repeat(41))).toBe('qr.error.name');
    expect(qrNameError('a\nb')).toBe('qr.error.name');
  });

  it('says how long to wait after too many requests', () => {
    const i18n = {
      t: (key: string, params?: Record<string, string>) => `${key} ${params?.['minutes'] ?? ''}`,
    } as I18n;
    expect(refusalText({ kind: 'rate-limited', seconds: 60 }, i18n)).toBe(
      'qr.refusal.rateLimitedOne ',
    );
    expect(refusalText({ kind: 'rate-limited', seconds: 61 }, i18n)).toBe(
      'qr.refusal.rateLimited 2',
    );
    expect(refusalText({ kind: 'forbidden' }, i18n)).toBe('qr.refusal.forbidden ');
  });

  it('builds readable, safe file names', () => {
    expect(qrFileName('downtown', 'Front window', 'png')).toBe('qr-downtown-Front-window.png');
    expect(qrFileName('downtown', '../a:b?', 'svg')).toBe('qr-downtown-a-b.svg');
    expect(qrFileName('downtown', 'النافذة', 'svg')).toBe('qr-downtown-النافذة.svg');
    expect(qrFileName('downtown', '!!!', 'png')).toBe('qr-downtown.png');
  });

  it('recognises addresses that guests cannot open', () => {
    for (const host of [
      'localhost:4300',
      'app.localhost',
      '127.0.0.1',
      '192.168.1.20:4300',
      '10.0.0.4',
      '172.20.0.1',
      '[::1]:4300',
      'menu.local',
    ]) {
      expect(isLocalAddress(`http://${host}/q/x`), host).toBe(true);
    }
    expect(isLocalAddress('not an address')).toBe(true);
    for (const host of ['menux.example.com', 'localhost.example.com', '172.32.0.1', '8.8.8.8']) {
      expect(isLocalAddress(`https://${host}/q/x`), host).toBe(false);
    }
  });
});
