// CloudFront Functions (runtime cloudfront-js-2.0), viewer request, on the public hostname (slice 6e, ADR-11, D6-20).
// Prepared locally; deployed with the public distribution in the AWS phase (pending AWS, doc 10 §12.7).
//
// Only well-formed QR requests reach the bucket, so a guessing client can't make misses at the origin:
//   /q/{code}               -> the guest app's entry page
//   /m/{business}/{location} -> the same page, for shared links (slice 7c)
//   /data/qr/{code}.json    -> passed through unchanged
// {code} is exactly 22 characters of [A-Za-z0-9_-] (16 random bytes, base64url); the two names are slugs of a-z, 0-9 and
// hyphens. The guest app checks the same formats (projects/public/src/app/address.ts). Anything else under these paths
// answers 404 at the edge. The per-IP rate rule (about 1,000 requests per 5 minutes, a planning value) and the
// guessing alarm are WAF/CloudWatch settings, also AWS phase.
var CODE = '[A-Za-z0-9_-]{22}';
var PAGE = new RegExp('^/q/' + CODE + '$');
var SHARED = /^\/m\/[a-z0-9-]+\/[a-z0-9-]+$/;
var FILE = new RegExp('^/data/qr/' + CODE + '\\.json$');

function handler(event) {
    var request = event.request;
    var uri = request.uri;
    if (uri === '/q' || uri.indexOf('/q/') === 0 || uri === '/m' || uri.indexOf('/m/') === 0) {
        if (!PAGE.test(uri) && !SHARED.test(uri)) {
            return notFound();
        }
        request.uri = '/index.html';
        return request;
    }
    if (uri.indexOf('/data/qr/') === 0 && !FILE.test(uri)) {
        return notFound();
    }
    return request;
}

function notFound() {
    return {
        statusCode: 404,
        statusDescription: 'Not Found',
        headers: { 'cache-control': { value: 'public, max-age=300' } },
    };
}
