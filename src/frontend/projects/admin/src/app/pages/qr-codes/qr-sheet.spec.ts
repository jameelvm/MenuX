import { buildPdf } from './pdf';
import { fitText, isRightToLeft, usualPaper } from './qr-sheet';

describe('QR sheet PDF', () => {
  const read = (bytes: Uint8Array) => Array.from(bytes, (b) => String.fromCharCode(b)).join('');

  it('writes a file whose table points at every object', async () => {
    const picture = { pixelWidth: 2, pixelHeight: 1, grey: new Uint8Array([0, 255]) };
    const file = read(
      await buildPdf({
        title: 'مقهى (نور)',
        width: 612,
        height: 792,
        pictures: [
          { ...picture, x: 100, y: 50, width: 200, height: 20 },
          { ...picture, x: 0, y: 0, width: 10, height: 10 },
        ],
      }),
    );
    expect(file.startsWith('%PDF-1.4\n')).toBe(true);
    const start = Number(/startxref\n(\d+)\n%%EOF\n$/.exec(file)![1]);
    const rows = file.slice(start).match(/\d{10} 00000 n /g)!;
    expect(rows).toHaveLength(7); // catalog, pages, page, content, two pictures, title
    rows.forEach((row, i) => {
      expect(file.slice(Number(row.slice(0, 10)))).toMatch(new RegExp(`^${i + 1} 0 obj\n`));
    });
    expect(file).toContain('/MediaBox [0 0 612.000 792.000]');
    expect(file).toContain('q 200.000 0 0 20.000 100.000 722.000 cm /I0 Do Q'); // 792 - 50 - 20
    for (const [, length, body] of file.matchAll(
      /\/Length (\d+) >>\nstream\n([^]*?)\nendstream/g,
    )) {
      expect(body).toHaveLength(Number(length));
    }
    expect(file).toContain('/Title <FEFF0645064206470649002000280646064806310029>');
  });

  it('starts with the usual paper of the country', () => {
    expect(usualPaper('US')).toBe('letter');
    expect(usualPaper('AE')).toBe('a4');
    expect(usualPaper(undefined)).toBe('a4');
  });

  it('wraps a long name, then makes it smaller, then cuts it', () => {
    const measure = (line: string, scale: number) => line.length * 10 * scale;
    expect(fitText('Palm Court', 100, measure)).toEqual({ lines: ['Palm Court'], scale: 1 });
    expect(fitText('Palm Court Kitchen', 100, measure)).toEqual({
      lines: ['Palm Court', 'Kitchen'],
      scale: 1,
    });
    const smaller = fitText('Palm Court Kitchen Riverside', 100, measure);
    expect(smaller.lines).toHaveLength(2);
    expect(smaller.scale).toBeLessThan(1);
    const cut = fitText('x'.repeat(60), 100, measure);
    expect(cut.lines).toHaveLength(1);
    expect(cut.lines[0].endsWith('…')).toBe(true);
    expect(measure(cut.lines[0], cut.scale)).toBeLessThanOrEqual(100);
  });

  it('takes the direction from the first letter', () => {
    expect(isRightToLeft('مطعم Palm')).toBe(true);
    expect(isRightToLeft('12 مطعم')).toBe(true);
    expect(isRightToLeft('Palm مطعم')).toBe(false);
  });
});
