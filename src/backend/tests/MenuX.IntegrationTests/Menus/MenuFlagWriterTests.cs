using System.Text.RegularExpressions;

namespace MenuX.IntegrationTests.Menus;

/// <summary>
/// D5-2, D5-15, D5-16 (doc 13 §1h): <c>MenuStore.ClearUnpublishedAsync</c> is the only code that sets the
/// menu header's <c>hasUnpublishedChanges</c> to false, and the header counters are never written from a
/// header the application read. A source-level guard, next to the behavioural tests in
/// <c>MenuChangeSeqTests</c>. Protected test group: consistency (doc 10 §12.2 item 4).
/// </summary>
public sealed class MenuFlagWriterTests
{
    private static readonly string SourceRoot = Path.Combine(FindBackendRoot(), "src");

    private static readonly string StorePath =
        Path.Combine(SourceRoot, "Modules", "Menus", "MenuX.Menus", "Infrastructure", "MenuStore.cs");

    [Fact]
    public void Only_MenuStore_names_the_flag_and_the_counters()
    {
        var offenders = SourceFiles()
            .Where(f => !string.Equals(f, StorePath, StringComparison.OrdinalIgnoreCase))
            .Where(f => HeaderFieldLiteralPattern.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceRoot, f))
            .ToList();
        Assert.True(offenders.Count == 0, $"Only MenuStore may write the flag or the counters; found in: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Only_ClearUnpublishedAsync_sets_the_flag_to_false()
    {
        var source = File.ReadAllText(StorePath);
        var falseWrites = FalseFlagWritePattern.Matches(source);
        Assert.Single(falseWrites);
        Assert.Equal("ClearUnpublishedAsync", EnclosingMethod(source, falseWrites[0].Index));

        // The header's own flag value is written only when the header is created; UpdateHeader always sets true.
        var update = MethodBody(source, "public DynamoWrite UpdateHeader(");
        Assert.Contains("or FlagAttribute)", update, StringComparison.Ordinal);
        Assert.Contains(".Set(FlagAttribute, new AttributeValue { BOOL = true })", update, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateHeader_never_sets_the_counters()
    {
        var source = File.ReadAllText(StorePath);
        var update = MethodBody(source, "public DynamoWrite UpdateHeader(");
        Assert.Contains("!CounterAttributes.Contains(a.Key)", update, StringComparison.Ordinal);
        Assert.Contains(".Add(ChangeSeqAttribute, Number(1))", update, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\.Set\((ChangeSeqAttribute|PublishedChangeSeqAttribute|PublicationRevisionAttribute)", update);

        // The counters SET anywhere are SET only by the conditional publication-event updates.
        foreach (Match set in CounterSetPattern.Matches(source))
        {
            Assert.Contains(EnclosingMethod(source, set.Index), new[] { "ClearUnpublishedAsync", "MarkPublicationChangedAsync" });
        }
    }

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    /// <summary>The name of the method whose declaration is the last one before <paramref name="index"/>.</summary>
    private static string EnclosingMethod(string source, int index) =>
        MethodDeclarationPattern.Matches(source[..index]).Last().Groups["name"].Value;

    private static string MethodBody(string source, string declaration)
    {
        var start = source.IndexOf(declaration, StringComparison.Ordinal);
        Assert.True(start >= 0, declaration);
        var next = MethodDeclarationPattern.Match(source, start + declaration.Length);
        return next.Success ? source[start..next.Index] : source[start..];
    }

    private static readonly Regex HeaderFieldLiteralPattern = new("\"(hasUnpublishedChanges|changeSeq|publishedChangeSeq|publicationRevision)\"", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex FalseFlagWritePattern = new(@"FlagAttribute\s*,\s*new AttributeValue\s*\{\s*BOOL\s*=\s*false", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex CounterSetPattern = new(@"\.Set\((ChangeSeqAttribute|PublishedChangeSeqAttribute|PublicationRevisionAttribute)", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex MethodDeclarationPattern = new(@"(public|private|internal)\s+(static\s+)?(async\s+)?[\w<>\[\]?,\s]+?\s(?<name>\w+)\(", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("global.json not found above the test output folder.");
    }
}
