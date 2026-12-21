using MenuX.Publishing.Domain;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Slice 6e (ADR-11 accepted 2026-12-21; D6-20, D6-22): the code format and its pure rules, without a host. A code is
/// 16 random bytes in base64url: 22 characters, 128 bits.
/// </summary>
public sealed class QrCodeFormatTests
{
    [Fact]
    public void Codes_are_22_url_safe_characters_and_100000_never_repeat()
    {
        var generator = new RandomQrCodeGenerator();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var characters = new HashSet<char>();
        for (var i = 0; i < 100_000; i++)
        {
            var code = generator.NewCode();
            Assert.True(QrCodes.IsWellFormed(code), code);
            Assert.True(seen.Add(code), $"repeated code {code}");
            characters.UnionWith(code);
        }

        Assert.Subset("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_".ToHashSet(), characters);
        Assert.Equal(64, characters.Count); // the whole alphabet is used: no character is stuck
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("Ab3_-xYz0123456789AbCd", true)]
    [InlineData("", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAA", false)] // 21
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAA", false)] // 23
    [InlineData("AAAAAAAAAAAAAAAAAAAAA=", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAA+", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAA/", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAA#", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAé", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA\n", false)]
    public void Only_the_exact_format_is_accepted(string code, bool expected) =>
        Assert.Equal(expected, QrCodes.IsWellFormed(code));

    [Fact]
    public void The_registry_hash_is_the_sha256_of_the_code_and_never_contains_it()
    {
        var code = new RandomQrCodeGenerator().NewCode();
        var hash = QrCodes.Hash(code);
        Assert.Equal(32, hash.Length);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(code)), hash);
        Assert.DoesNotContain(code, Convert.ToBase64String(hash), StringComparison.Ordinal);
        Assert.Equal("https://menu.example.test/q/" + code, QrCodes.Url("https://menu.example.test/", code));
    }

    [Theory]
    [InlineData("  Table 4  ", "Table 4")]
    [InlineData("Bar", "Bar")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Table\u00074", null)]
    [InlineData("Line\nbreak", null)]
    public void Names_are_trimmed_and_control_characters_refused(string name, string? expected) =>
        Assert.Equal(expected, QrCodes.NormalizeName(name));

    [Fact]
    public void Names_longer_than_40_characters_are_refused()
    {
        Assert.Equal(new string('x', 40), QrCodes.NormalizeName(new string('x', 40)));
        Assert.Null(QrCodes.NormalizeName(new string('x', 41)));
    }
}
