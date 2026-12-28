# Library choices and licences: image processing and QR codes (L6)

**Decided 2026-11-21 (product owner): SkiaSharp for image processing and QRCoder for QR codes.** Research 2026-11-21 (doc 14 §6, week 1). Nothing is installed yet; each package is added when first used. The image library is needed in week 3 (uploads + WebP renditions, doc 10 §12) and the QR library in the publishing/QR work. Doc 12 R-7 already flagged ImageSharp's split licence and suggested an MIT alternative such as SkiaSharp. Versions and licences come from NuGet package metadata on this date.

Tags: [S] stated · [D] derived · [A] assumption · [R] recommendation.

## 1. Image processing (WebP renditions)

Needs [D] (doc 09 media: magic-byte validation, EXIF stripping, WebP renditions; doc 07 MD4; doc 12: WebP only, two rendition sizes, no AVIF in MVP-1): decode common upload formats (JPEG/PNG/WebP); resize; strip metadata; encode WebP; run on Linux containers (ECS Fargate) and in CI; bounded memory for large uploads.

| Library | Version (published) | Licence | WebP | Native dependency | Notes |
|---------|---------------------|---------|------|-------------------|-------|
| **SixLabors.ImageSharp** | 4.1.3 (2026-10-09) | **Six Labors Split License 1.0**: Apache-2.0 only if the software is open source, the library is a transitive dependency, the user is a non-profit, or the user is a for-profit company with **under USD 1M annual gross revenue**; otherwise a **paid commercial licence** | Yes | None (fully managed) | Simplest to deploy. The licence becomes a cost once the business grows past the revenue threshold. No HEIC. |
| **SkiaSharp** | 4.157.0 (2026-11-18) | MIT (Skia: BSD-3-Clause) | Yes (encode and decode) | Native Skia; Linux needs `SkiaSharp.NativeAssets.Linux` (or the `.NoDependencies` variant) | Permissive, actively maintained, net10.0 target. No HEIC. |
| **NetVips** + NetVips.Native | 3.2.0 (2026-01-01) / 8.18.7 (2026-09-28) | NetVips: MIT; **libvips native binaries: LGPL-3.0-or-later** | Yes | Bundled native libvips | Fastest and lowest memory (streaming). LGPL dynamic linking is usually acceptable but needs a licence notice and the ability to swap the library; get legal confirmation. HEIC support depends on the build. |
| **Magick.NET** (Q8) | 15.1.0 (2026-11-05) | Apache-2.0 (ImageMagick licence) | Yes | Bundled native ImageMagick | Widest format support, including HEIC. Larger package, higher memory use, and ImageMagick's history of security issues means untrusted input needs a strict policy (allowed formats, resource limits). |

**[R] Recommendation:** **SkiaSharp**. It's permissive (MIT), maintained, has WebP encode and decode, and has no revenue-based licence. Trial it in the media week on the Linux container image, checking memory on a large phone photo at the maximum upload size (not yet set). Use NetVips if memory or throughput falls short (after a legal check of LGPL-3.0). Avoid ImageSharp unless a commercial licence is budgeted. *Week 3 (2026-12-06): SkiaSharp 4.159.0 added with `SkiaSharp.NativeAssets.Linux.NoDependencies`; maximum upload size 10 MB [A]. The memory check on the Linux image is still pending (container build).* HEIC isn't mentioned in the requirements [A: not needed in MVP-1]; if it becomes one, Magick.NET with a locked-down policy is the option.

## 2. QR code generation

Needs [D] (doc 14 MVP-1 scope: QR codes, 128-bit, PNG/SVG, PDF is flex; doc 04 §4.2): generate a QR code for a URL (`/q/{128-bit base64url}`); SVG and PNG output; error-correction level selectable; no network calls.

| Library | Version (published) | Licence | Output | Notes |
|---------|---------------------|---------|--------|-------|
| **QRCoder** | 1.9.0 (2026-11-19) | MIT | SVG, PNG (without System.Drawing), others | Most widely used .NET QR library; actively maintained |
| **Net.Codecrete.QrCodeGenerator** | 3.2.1 (2026-09-07) | MIT | SVG and PNG via a small helper; a port of Nayuki's reference implementation | Small and correct; fewer output helpers |
| **ZXing.Net** | 0.16.11 (2025-10-25) | Apache-2.0 | Many barcode formats; rendering through binding packages | Broader than needed; mainly useful for decoding. [R] Use for **tests** (decode the generated QR and compare the URL), not generation. |

**[R] Recommendation:** **QRCoder** (MIT) for generation, with a test that decodes the output (for example with ZXing.Net in the test project only) and checks the exact URL. *Slice 6e (2026-12-21): QRCoder 1.10.0 added to Publishing (`PngByteQRCode`, `SvgQRCode`; no System.Drawing), ZXing.Net 0.16.11 to the integration tests only (decodes the PNG through SkiaSharp).*

## 2a. Admin web fonts (added 2026-12-06)

Product owner, 2026-12-06: the admin app uses the Menu Studio design's fonts, self-hosted (no third-party font service, so no visitor data goes to a font provider).

| Package | Version | Licence | Notes |
|---------|---------|---------|-------|
| **@fontsource-variable/inter** | 5.3.1 | OFL-1.1 (npm licence field) | Inter variable font, served from the app bundle |
| **@fontsource-variable/readex-pro** | 5.3.1 | OFL-1.1 (npm licence field) | Guest app font for English and Arabic, served from the app bundle |
| **@fontsource/noto-serif** | 5.3.1 | OFL-1.1 (npm licence field) | Guest app headings in English, served from the app bundle; weight 500 only with the Garden Fresh and Modern Bistro designs |
| **@fontsource/crimson-pro** | 6.0.1 | OFL-1.1 (npm licence field) | English text or headings of Classic Heritage, Rustic Vintage, Contemporary Arabic, Dark Elegance and Rustic Bistro; loaded only with these designs |
| **@fontsource-variable/markazi-text** | 6.0.1 | OFL-1.1 (npm licence field) | Arabic text of Classic Heritage, Rustic Vintage and Dark Elegance; loaded only with these designs |
| **@fontsource/playfair-display** | 6.0.1 | OFL-1.1 (npm licence field and LICENSE file) | Headings of Café Sign, Gallery, Printing Press and Luxury Editorial. Reserved Font Name: the file must stay unchanged; loaded only with these font combinations |
| **@fontsource/cormorant-garamond** | 6.0.1 | OFL-1.1 (npm licence field and LICENSE file) | Headings of Elegant Heritage and Calligrapher; loaded only with these font combinations |
| **@fontsource/lora** | 6.0.1 | OFL-1.1 (npm licence field and LICENSE file) | Trattoria, and texts of Elegant Heritage. Reserved Font Name: the files must stay unchanged; loaded only with these font combinations |
| **@fontsource/dm-sans** | 6.0.0 | OFL-1.1 (npm licence field and LICENSE file) | Texts of five combinations; headings of Fresh Market; loaded only with these font combinations |
| **@fontsource/el-messiri** | 6.0.0 | OFL-1.1 (npm licence field and LICENSE file) | Arabic headings; Arabic texts of Trattoria and Elegant Heritage; loaded only with these font combinations |
| **@fontsource/tajawal** | 6.0.0 | OFL-1.1 (npm licence field and LICENSE file) | Arabic texts; Arabic headings of Fresh Market; loaded only with these font combinations |
| **@fontsource/noto-sans-arabic** | 5.3.1 | OFL-1.1 (npm licence field) | Weights 400 and 600 only |

OFL-1.1 allows bundling and redistribution with the application; the font files can't be sold on their own. Include both in the third-party notices file.

## 2b. Guest app checks (added 2026-12-24, slice 7e)

Development only: never part of either app.

| Package | Version | Licence (npm field) | Used for |
|---------|---------|---------------------|----------|
| **@playwright/test** | 1.66.1 | Apache-2.0 | Browser checks; downloads its own Chromium, WebKit and Firefox |
| **@axe-core/playwright** | 4.14.1 | MPL-2.0 | Accessibility checks; used unmodified |
| **lighthouse** | 13.9.1 | Apache-2.0 | Speed check |
| **chrome-launcher** | 1.2.3 | Apache-2.0 | Starts Chrome for Lighthouse |

## 2c. Email (added 2026-12-26, slice 8e-1)

| Package | Version | Licence (NuGet field) | Used for |
|---------|---------|-----------------------|----------|
| **MailKit** | 5.2.0 | MIT | Sends the invitation emails (SMTP) |
| **MimeKit.Core** | 5.2.0 | MIT | Dependency of MailKit; builds the message |

Approved by the product owner on 2026-12-26 subject to this check. .NET's own `SmtpClient` isn't recommended by Microsoft for new development.

## 3. Licence follow-ups (L6)

- Keep a third-party notices file when the first runtime package is added.
- NetVips (LGPL-3.0 native) or ImageSharp (split licence) would need a legal or commercial check before adoption.
- Re-check versions and licences when each library is actually added.
