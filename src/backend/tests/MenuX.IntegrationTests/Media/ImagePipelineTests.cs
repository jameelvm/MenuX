using MenuX.Media.Processing;
using SkiaSharp;

namespace MenuX.IntegrationTests.Media;

/// <summary>The media pipeline (doc 09 §5, FR-MEDIA-03): magic bytes, limits, orientation, EXIF stripping, WebP renditions.</summary>
public sealed class ImagePipelineTests
{
    private const long MaxBytes = 10 * 1024 * 1024;
    private const long MaxPixels = 40_000_000;
    private static readonly int[] Widths = [400, 1200];

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public void Magic_bytes_identify_the_supported_formats(SKEncodedImageFormat format, string expected) =>
        Assert.Equal(expected, ImagePipeline.SniffContentType(TestImages.Create(10, 10, format)));

    [Fact]
    public void Anything_else_is_unsupported_whatever_the_client_claims()
    {
        Assert.Null(ImagePipeline.SniffContentType("<svg xmlns='http://www.w3.org/2000/svg'/>"u8));
        Assert.Equal(RejectReasons.UnsupportedType, Process("GIF89a-not-allowed"u8.ToArray(), "image/png").RejectReason);
    }

    [Fact]
    public void A_file_whose_bytes_contradict_its_declared_type_is_rejected() =>
        Assert.Equal(RejectReasons.TypeMismatch, Process(TestImages.Create(20, 20, SKEncodedImageFormat.Png), "image/jpeg").RejectReason);

    [Fact]
    public void A_truncated_file_with_valid_magic_bytes_is_rejected()
    {
        var png = TestImages.Create(20, 20, SKEncodedImageFormat.Png);
        Assert.Equal(RejectReasons.Undecodable, Process(png[..12], "image/png").RejectReason);
    }

    [Fact]
    public void Size_and_pixel_limits_are_checked_before_decoding()
    {
        var jpeg = TestImages.Create(300, 200);
        Assert.Equal(RejectReasons.TooLarge, ImagePipeline.Process(jpeg, "image/jpeg", jpeg.Length - 1, MaxPixels, Widths, 80).RejectReason);
        Assert.Equal(RejectReasons.TooManyPixels, ImagePipeline.Process(jpeg, "image/jpeg", MaxBytes, 300 * 200 - 1, Widths, 80).RejectReason);
    }

    [Fact]
    public void Two_webp_renditions_keep_the_aspect_ratio()
    {
        var result = Process(TestImages.Create(1600, 1000), "image/jpeg");

        Assert.Null(result.RejectReason);
        Assert.Equal((1600, 1000), (result.Width, result.Height));
        Assert.Equal([(400, 250), (1200, 750)], result.Renditions.Select(r => (r.Width, r.Height)));
        Assert.All(result.Renditions, r => Assert.Equal("image/webp", ImagePipeline.SniffContentType(r.Webp)));
    }

    [Fact]
    public void Small_images_are_never_upscaled()
    {
        var result = Process(TestImages.Create(300, 150, SKEncodedImageFormat.Png), "image/png");
        var only = Assert.Single(result.Renditions);
        Assert.Equal((300, 150), (only.Width, only.Height));
    }

    [Fact]
    public void Exif_orientation_is_applied_and_all_metadata_is_stripped()
    {
        // 400×200 photo stored sideways: orientation 6 means "rotate 90° clockwise to display".
        var jpeg = TestImages.WithExif(TestImages.Create(400, 200), orientation: 6, marker: "GPS-48.8584N-2.2945E");
        Assert.True(TestImages.Contains(jpeg, "Exif"));

        var result = Process(jpeg, "image/jpeg");

        Assert.Null(result.RejectReason);
        Assert.Equal((200, 400), (result.Width, result.Height));
        var rendition = Assert.Single(result.Renditions); // 200 wide: below both widths, so one rendition
        Assert.Equal((200, 400), (rendition.Width, rendition.Height));
        Assert.False(TestImages.Contains(rendition.Webp, "Exif"));
        Assert.False(TestImages.Contains(rendition.Webp, "GPS-48.8584N"));

        // Rotated clockwise, the red top-left quadrant ends up top-right.
        using var decoded = SKBitmap.Decode(rendition.Webp);
        Assert.True(decoded.GetPixel(150, 50).Red > 200 && decoded.GetPixel(150, 50).Green < 80, "top-right should be red");
        Assert.True(decoded.GetPixel(50, 50).Green > 200, "top-left should be white");
    }

    private static ImageResult Process(byte[] source, string declared) =>
        ImagePipeline.Process(source, declared, MaxBytes, MaxPixels, Widths, 80);
}
