import { formatSize } from './file-size';

describe('formatSize', () => {
  it.each([
    [0, '1 kB'],
    [840_200, '840 kB'],
    [12_400_000, '12.4 MB'],
    [3_000_000_000, '3 GB'],
  ])('shows %i bytes as %s', (bytes, text) => {
    expect(formatSize(bytes, 'en')).toBe(text);
  });
});
