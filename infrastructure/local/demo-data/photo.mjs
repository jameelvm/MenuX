// Draws a simple placeholder photo (a dish on a table) as a PNG: no downloads, no licences, the same every time.
import { crc32, deflateSync } from 'node:zlib';

const WIDTH = 1200;
const HEIGHT = 900;

function hsl(h, s, l) {
  const f = (n) => {
    const k = (n + h / 30) % 12;
    return Math.round(255 * (l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1))));
  };
  return [f(0), f(8), f(4)];
}

function chunk(type, data) {
  const body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
  const out = Buffer.alloc(body.length + 8);
  out.writeUInt32BE(data.length, 0);
  body.copy(out, 4);
  out.writeUInt32BE(crc32(body), body.length + 4);
  return out;
}

export function drawPhoto(index) {
  const hue = (index * 47) % 360;
  const table = hsl((hue + 200) % 360, 0.18, 0.32);
  const food = hsl(hue, 0.62, 0.52);
  const garnish = hsl((hue + 110) % 360, 0.5, 0.38);
  const spots = Array.from({ length: 5 + (index % 4) }, (_, i) => {
    const angle = i * 2.4 + index;
    const distance = 60 + ((i * 53 + index * 17) % 110);
    return [WIDTH / 2 + Math.cos(angle) * distance, HEIGHT / 2 + Math.sin(angle) * distance, 22 + ((i * 7 + index) % 20)];
  });
  const raw = Buffer.alloc((WIDTH * 3 + 1) * HEIGHT);
  let p = 0;
  for (let y = 0; y < HEIGHT; y++) {
    raw[p++] = 0;
    for (let x = 0; x < WIDTH; x++) {
      const r = Math.hypot(x - WIDTH / 2, y - HEIGHT / 2);
      let color = table;
      if (r < 380) color = r < 300 ? [250, 249, 245] : [232, 229, 221];
      if (r < 235) color = food;
      if (r < 235 && spots.some(([sx, sy, size]) => Math.hypot(x - sx, y - sy) < size)) color = garnish;
      raw[p++] = color[0];
      raw[p++] = color[1];
      raw[p++] = color[2];
    }
  }

  const header = Buffer.alloc(13);
  header.writeUInt32BE(WIDTH, 0);
  header.writeUInt32BE(HEIGHT, 4);
  header.set([8, 2, 0, 0, 0], 8); // 8-bit RGB
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', header), chunk('IDAT', deflateSync(raw, { level: 6 })), chunk('IEND', Buffer.alloc(0)),
  ]);
}
