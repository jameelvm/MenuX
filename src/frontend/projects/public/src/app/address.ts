/** The routing file for a page address, or null when no menu can have that address (doc 04 §4.2). */
export function routingFile(pathname: string): string | null {
  // The same formats as the edge function in infrastructure/cloudfront: 22 base64url characters; lowercase slugs.
  const code = /^\/q\/([A-Za-z0-9_-]{22})$/.exec(pathname);
  if (code) {
    return `data/qr/${code[1]}.json`;
  }
  const slugs = /^\/m\/([a-z0-9-]+)\/([a-z0-9-]+)$/.exec(pathname);
  return slugs ? `data/routes/${slugs[1]}/${slugs[2]}.json` : null;
}
