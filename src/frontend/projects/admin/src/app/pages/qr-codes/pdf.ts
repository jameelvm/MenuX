/** A picture on the page: 8-bit grey pixels, top row first. Lengths are in points (1/72 inch) from the top left corner. */
export interface PdfPicture {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly pixelWidth: number;
  readonly pixelHeight: number;
  readonly grey: Uint8Array<ArrayBuffer>;
}

export interface PdfPage {
  readonly title: string;
  readonly width: number;
  readonly height: number;
  readonly pictures: readonly PdfPicture[];
}

/**
 * A one-page PDF 1.4 file with black-and-white pictures, which is all the QR sheet needs, so no PDF library is used.
 * The text is part of the pictures: the browser has already joined Arabic letters and ordered mixed text.
 */
export async function buildPdf(page: PdfPage): Promise<Uint8Array<ArrayBuffer>> {
  const names = page.pictures.map((_, i) => `/I${i} ${5 + i} 0 R`).join(' ');
  const content = ascii(
    page.pictures
      .map((p, i) => {
        const y = page.height - p.y - p.height; // PDF counts from the bottom
        return `q ${num(p.width)} 0 0 ${num(p.height)} ${num(p.x)} ${num(y)} cm /I${i} Do Q\n`;
      })
      .join(''),
  );
  const objects: Uint8Array<ArrayBuffer>[][] = [
    [ascii('<< /Type /Catalog /Pages 2 0 R /ViewerPreferences << /DisplayDocTitle true >> >>')],
    [ascii('<< /Type /Pages /Kids [3 0 R] /Count 1 >>')],
    [
      ascii(
        `<< /Type /Page /Parent 2 0 R /MediaBox [0 0 ${num(page.width)} ${num(page.height)}] ` +
          `/Resources << /XObject << ${names} >> >> /Contents 4 0 R >>`,
      ),
    ],
    stream('', content),
  ];
  for (const p of page.pictures) {
    objects.push(
      stream(
        `/Type /XObject /Subtype /Image /Width ${p.pixelWidth} /Height ${p.pixelHeight} ` +
          '/ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode ',
        await deflate(p.grey),
      ),
    );
  }
  objects.push([ascii(`<< /Title ${text(page.title)} /Producer (MenuX) >>`)]);

  const parts: Uint8Array<ArrayBuffer>[] = [ascii('%PDF-1.4\n%\xe2\xe3\xcf\xd3\n')];
  const offsets: number[] = [];
  let length = parts[0].length;
  const add = (part: Uint8Array<ArrayBuffer>) => {
    parts.push(part);
    length += part.length;
  };
  objects.forEach((body, i) => {
    offsets.push(length);
    add(ascii(`${i + 1} 0 obj\n`));
    body.forEach(add);
    add(ascii('\nendobj\n'));
  });
  const xref = length;
  add(
    ascii(
      `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n` +
        offsets.map((o) => `${String(o).padStart(10, '0')} 00000 n \n`).join('') +
        `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R /Info ${objects.length} 0 R >>\n` +
        `startxref\n${xref}\n%%EOF\n`,
    ),
  );

  const file = new Uint8Array(length);
  let at = 0;
  for (const part of parts) {
    file.set(part, at);
    at += part.length;
  }
  return file;
}

function stream(entries: string, data: Uint8Array<ArrayBuffer>): Uint8Array<ArrayBuffer>[] {
  return [ascii(`<< ${entries}/Length ${data.length} >>\nstream\n`), data, ascii('\nendstream')];
}

/** One byte per character; every caller passes characters below 256 only. */
function ascii(value: string): Uint8Array<ArrayBuffer> {
  return Uint8Array.from(value, (c) => c.charCodeAt(0));
}

function num(value: number): string {
  return value.toFixed(3);
}

/** UTF-16 in hexadecimal: any script, and brackets in a name can't end the string. */
function text(value: string): string {
  let hex = 'FEFF';
  for (let i = 0; i < value.length; i++) {
    hex += value.charCodeAt(i).toString(16).padStart(4, '0').toUpperCase();
  }
  return `<${hex}>`;
}

async function deflate(data: Uint8Array<ArrayBuffer>): Promise<Uint8Array<ArrayBuffer>> {
  const packed = new Response(data).body!.pipeThrough(new CompressionStream('deflate'));
  return new Uint8Array(await new Response(packed).arrayBuffer());
}
