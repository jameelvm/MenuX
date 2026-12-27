import { Injectable } from '@angular/core';
import { PdfPicture, buildPdf } from './pdf';

export type Paper = 'a4' | 'letter';
export const PAPERS: readonly Paper[] = ['a4', 'letter'];

const MM = 72 / 25.4;
const PAGE: Readonly<Record<Paper, { readonly width: number; readonly height: number }>> = {
  a4: { width: 210 * MM, height: 297 * MM },
  letter: { width: 612, height: 792 },
};

/** Like the print sheet in styles.scss. */
const QR_SIZE = 100 * MM;
const GAP = 5 * MM; // plus the room around the text
const MARGIN = 20 * MM;
const BUSINESS = { size: 28, weight: 700 };
const LOCATION = { size: 18, weight: 400 };

const DOTS = 600 / 72; // text at 600 dots per inch
const LINE_HEIGHT = 1.4;
const ROOM = 0.4; // above and below the text: browsers place Arabic letters with dots or marks differently
const MAX_LINES = 2;
const MIN_SCALE = 0.5;

/** Countries whose usual paper is US Letter (Unicode CLDR, paper size). Only the first choice; the user can change it. */
const LETTER = 'BZ CA CL CO CR GT MX NI PA PH PR SV US VE'.split(' ');

export function usualPaper(countryCode: string | undefined): Paper {
  return LETTER.includes(countryCode ?? '') ? 'letter' : 'a4';
}

export interface QrSheetContent {
  readonly qrPng: Blob;
  readonly businessName: string;
  readonly locationName: string;
  readonly paper: Paper;
}

/** The printable page for one code: business, QR code, location (D6-23). Made in the browser; nothing is uploaded. */
@Injectable({ providedIn: 'root' })
export class QrSheet {
  async pdf(content: QrSheetContent): Promise<Blob> {
    const page = PAGE[content.paper];
    const maxWidth = page.width - 2 * MARGIN;
    const business = await textPicture(content.businessName, BUSINESS, maxWidth);
    const qr = await qrPicture(content.qrPng);
    const location = await textPicture(content.locationName, LOCATION, maxWidth);
    const blocks = [business, qr, location].filter((b) => b !== null);

    const total = blocks.reduce((sum, b) => sum + b.height, 0) + GAP * (blocks.length - 1);
    let y = (page.height - total) / 2;
    const pictures = blocks.map((block): PdfPicture => {
      const placed = { ...block, x: (page.width - block.width) / 2, y };
      y += block.height + GAP;
      return placed;
    });
    const title = [content.businessName, content.locationName].filter((t) => t.trim()).join(' - ');
    return new Blob([await buildPdf({ title, ...page, pictures })], { type: 'application/pdf' });
  }
}

type Block = Omit<PdfPicture, 'x' | 'y'>;

async function qrPicture(png: Blob): Promise<Block> {
  const image = await createImageBitmap(png);
  const context = canvas(image.width, image.height);
  context.drawImage(image, 0, 0); // pixel for pixel, so the edges stay sharp
  image.close();
  return { ...pixels(context), width: QR_SIZE, height: QR_SIZE };
}

async function textPicture(
  raw: string,
  style: { readonly size: number; readonly weight: number },
  maxWidth: number,
): Promise<Block | null> {
  const value = raw.trim().replace(/\s+/g, ' ');
  if (value === '') {
    return null;
  }
  const family = getComputedStyle(document.body).fontFamily;
  const font = (scale: number) => `${style.weight} ${style.size * DOTS * scale}px ${family}`;
  await document.fonts.load(font(1), value); // each script has its own font file

  const measure = canvas(1, 1);
  const fit = fitText(value, maxWidth * DOTS, (line, scale) => {
    measure.font = font(scale);
    return measure.measureText(line).width;
  });

  const lineHeight = Math.ceil(style.size * DOTS * fit.scale * LINE_HEIGHT);
  const room = Math.ceil(style.size * DOTS * fit.scale * ROOM);
  const context = canvas(Math.floor(maxWidth * DOTS), lineHeight * fit.lines.length + 2 * room);
  context.font = font(fit.scale);
  context.fillStyle = '#000';
  context.textAlign = 'center';
  context.textBaseline = 'middle';
  context.direction = isRightToLeft(value) ? 'rtl' : 'ltr';
  fit.lines.forEach((line, i) =>
    context.fillText(line, context.canvas.width / 2, room + lineHeight * (i + 0.5)),
  );
  const { width, height } = context.canvas;
  return { ...pixels(context), width: width / DOTS, height: height / DOTS };
}

/** At most two lines: first at full size, then smaller. A name that still doesn't fit is cut with "…". */
export function fitText(
  value: string,
  maxWidth: number,
  measure: (line: string, scale: number) => number,
): { readonly lines: readonly string[]; readonly scale: number } {
  for (let scale = 1; scale >= MIN_SCALE; scale -= 0.1) {
    const lines = wrap(value, (line) => measure(line, scale) <= maxWidth);
    if (lines) {
      return { lines, scale };
    }
  }
  const letters = [...value];
  while (letters.length > 1 && measure(`${letters.join('')}…`, MIN_SCALE) > maxWidth) {
    letters.pop();
  }
  return { lines: [`${letters.join('').trimEnd()}…`], scale: MIN_SCALE };
}

function wrap(value: string, fits: (line: string) => boolean): string[] | null {
  const lines: string[] = [];
  let line = '';
  for (const word of value.split(' ')) {
    const longer = line === '' ? word : `${line} ${word}`;
    if (fits(longer)) {
      line = longer;
      continue;
    }
    if (line === '' || !fits(word)) {
      return null;
    }
    lines.push(line);
    line = word;
  }
  lines.push(line);
  return lines.length <= MAX_LINES ? lines : null;
}

/** Like dir="auto": the first letter decides. */
export function isRightToLeft(value: string): boolean {
  const first = /\p{L}/u.exec(value)?.[0] ?? '';
  return /[\p{Script=Arabic}\p{Script=Hebrew}\p{Script=Syriac}\p{Script=Thaana}]/u.test(first);
}

function canvas(width: number, height: number): CanvasRenderingContext2D {
  const element = document.createElement('canvas');
  element.width = width;
  element.height = height;
  const context = element.getContext('2d', { willReadFrequently: true });
  if (!context) {
    throw new Error('No canvas.');
  }
  context.fillStyle = '#fff';
  context.fillRect(0, 0, width, height);
  return context;
}

function pixels(
  context: CanvasRenderingContext2D,
): Pick<Block, 'pixelWidth' | 'pixelHeight' | 'grey'> {
  const { width, height } = context.canvas;
  const { data } = context.getImageData(0, 0, width, height);
  const grey = new Uint8Array(width * height);
  for (let i = 0; i < grey.length; i++) {
    grey[i] = data[i * 4]; // black on white: red, green and blue are the same
  }
  return { pixelWidth: width, pixelHeight: height, grey };
}
