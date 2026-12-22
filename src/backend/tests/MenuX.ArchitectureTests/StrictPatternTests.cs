using System.Text.RegularExpressions;

namespace MenuX.ArchitectureTests;

/// <summary>
/// In .NET, <c>$</c> also matches before a final line break, so a validation pattern ending in <c>$</c> accepts
/// <c>"value\n"</c>. Production patterns end in <c>\z</c>, which matches only at the very end.
/// </summary>
public sealed partial class StrictPatternTests
{
    [Fact]
    public void Production_patterns_end_in_a_strict_anchor()
    {
        var files = Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
            .ToList();
        Assert.NotEmpty(files);

        var violations = files
            .SelectMany(f => File.ReadLines(f).Select((text, i) => (File: Path.GetFileName(f), Line: i + 1, Text: text)))
            .Where(l => IsLoose(l.Text))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}")
            .ToList();

        Assert.True(violations.Count == 0, "Use \\z instead of $ at the end of:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData("[GeneratedRegex(\"^[a-z]+$\")]", true)]
    [InlineData("[GeneratedRegex(@\"^[a-z]+$\", RegexOptions.CultureInvariant)]", true)]
    [InlineData("Regex.IsMatch(value, \"^[a-z]+$\")", true)]
    [InlineData("[GeneratedRegex(@\"^[a-z]+\\z\")]", false)]
    [InlineData("new Regex($\"{prefix}[a-z]\")", false)]
    public void The_rule_recognises_loose_patterns(string line, bool loose) => Assert.Equal(loose, IsLoose(line));

    private static bool IsLoose(string line) =>
        line.Contains("Regex", StringComparison.Ordinal) && LooseEnding().IsMatch(line);

    [GeneratedRegex("""\$"\s*[,)]""")]
    private static partial Regex LooseEnding();

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MenuX.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("MenuX.slnx not found."), "src");
    }
}
