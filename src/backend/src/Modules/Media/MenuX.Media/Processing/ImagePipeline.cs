using SkiaSharp;

namespace MenuX.Media.Processing;

/// <summary>Why an upload was refused; stored on the asset as <c>rejectReason</c>.</summary>
public static class RejectReasons
{
    public const string TooLarge = "too_large";
    public const string UnsupportedType = "unsupported_type";
    public const string TypeMismatch = "type_mismatch";
    public const string Undecodable = "undecodable";
    public const string TooManyPixels = "too_many_pixels";
    public const string ProcessingFailed = "processing_failed";
}

/// <summary>One encoded rendition.</summary>
public sealed record EncodedRendition(int Width, int Height, byte[] Webp);

/// <summary>The pipeline's result: either renditions, or a reject reason.</summary>
public sealed record ImageResult(string? RejectReason, int Width, int Height, IReadOnlyList<EncodedRendition> Renditions)
{
    public static ImageResult Reject(string reason) => new(reason, 0, 0, []);
}

/// <summary>
/// The media pipeline (doc 09 §5; FR-MEDIA-03): checks magic bytes against the declared type (never
/// trusts the client's content type alone), checks size and pixel count before decoding fully
/// (decompression bombs), applies the EXIF orientation, and re-encodes WebP renditions. Re-encoding
/// writes pixels only, so EXIF and other metadata (GPS, camera) are stripped. Renditions are never
/// upscaled; aspect ratio is kept.
/// </summary>
public static class ImagePipeline
{
    /// <summary>The format the file's first bytes show, as a MIME type; null if none of JPEG/PNG/WebP.</summary>
    public static string? SniffContentType(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return null;
    }

    public static ImageResult Process(byte[] source, string declaredContentType, long maxBytes, long maxPixels, IReadOnlyList<int> widths, int quality)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(widths);
        if (source.LongLength > maxBytes)
        {
            return ImageResult.Reject(RejectReasons.TooLarge);
        }

        var sniffed = SniffContentType(source);
        if (sniffed is null)
        {
            return ImageResult.Reject(RejectReasons.UnsupportedType);
        }

        if (!string.Equals(sniffed, declaredContentType, StringComparison.OrdinalIgnoreCase))
        {
            return ImageResult.Reject(RejectReasons.TypeMismatch);
        }

        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return ImageResult.Reject(RejectReasons.Undecodable);
        }

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0)
        {
            return ImageResult.Reject(RejectReasons.Undecodable);
        }

        if ((long)info.Width * info.Height > maxPixels)
        {
            return ImageResult.Reject(RejectReasons.TooManyPixels);
        }

        using var decoded = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return ImageResult.Reject(RejectReasons.Undecodable);
        }

        using var oriented = Orient(decoded, codec.EncodedOrigin);
        var renditions = new List<EncodedRendition>();
        foreach (var target in widths.Select(w => Math.Min(w, oriented.Width)).Distinct().Order())
        {
            var height = Math.Max(1, (int)Math.Round((double)oriented.Height * target / oriented.Width));
            using var resized = target == oriented.Width
                ? oriented.Copy()
                : oriented.Resize(new SKImageInfo(target, height, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (resized is null)
            {
                return ImageResult.Reject(RejectReasons.ProcessingFailed);
            }

            using var image = SKImage.FromBitmap(resized);
            using var webp = image.Encode(SKEncodedImageFormat.Webp, quality);
            if (webp is null)
            {
                return ImageResult.Reject(RejectReasons.ProcessingFailed);
            }

            renditions.Add(new EncodedRendition(target, height, webp.ToArray()));
        }

        return new ImageResult(null, oriented.Width, oriented.Height, renditions);
    }

    /// <summary>Applies the EXIF orientation so the stored pixels are upright (the metadata is dropped).</summary>
    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft)
        {
            return source.Copy();
        }

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (w, h) = swap ? (source.Height, source.Width) : (source.Width, source.Height);
        var target = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(target);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: // mirror horizontally
                canvas.Translate(w, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight: // rotate 180
                canvas.Translate(w, h);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft: // mirror vertically
                canvas.Translate(0, h);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop: // transpose
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop: // rotate 90 clockwise
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom: // transverse: (x, y) → (w − y, h − x)
                canvas.SetMatrix(new SKMatrix(0, -1, w, -1, 0, h, 0, 0, 1));
                break;
            case SKEncodedOrigin.LeftBottom: // rotate 90 counter-clockwise
                canvas.Translate(0, h);
                canvas.RotateDegrees(-90);
                break;
        }

        using (var image = SKImage.FromBitmap(source))
        {
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        canvas.Flush();
        return target;
    }
}
