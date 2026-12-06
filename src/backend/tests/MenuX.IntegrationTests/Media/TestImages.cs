using System.Text;
using SkiaSharp;

namespace MenuX.IntegrationTests.Media;

/// <summary>Generated test images (no binary fixtures in the repo).</summary>
public static class TestImages
{
    public static byte[] Create(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, width / 2f, height / 2f, red); // top-left quadrant red: shows orientation
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>
    /// Inserts an EXIF APP1 segment (orientation <paramref name="orientation"/>) right after the JPEG SOI
    /// marker, followed by <paramref name="marker"/> as stand-in for private metadata such as GPS.
    /// </summary>
    public static byte[] WithExif(byte[] jpeg, ushort orientation, string marker)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        var payload = new List<byte>();
        payload.AddRange("Exif\0\0"u8.ToArray());
        payload.AddRange([0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08]); // big-endian TIFF, IFD0 at 8
        payload.AddRange([0x00, 0x01]);                                     // one entry
        payload.AddRange([0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01]); // Orientation, SHORT, count 1
        payload.AddRange([(byte)(orientation >> 8), (byte)orientation, 0x00, 0x00]);
        payload.AddRange([0x00, 0x00, 0x00, 0x00]);                         // no next IFD
        payload.AddRange(Encoding.ASCII.GetBytes(marker));
        var length = payload.Count + 2;
        var segment = new List<byte> { 0xFF, 0xE1, (byte)(length >> 8), (byte)length };
        segment.AddRange(payload);
        return [.. jpeg[..2], .. segment, .. jpeg[2..]];
    }

    public static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.ASCII.GetBytes(needle)) >= 0;
}
