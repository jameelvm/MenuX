using MenuX.Menus.Domain;

namespace MenuX.IntegrationTests.Menus;

/// <summary>Fractional ranks (doc 07 §3.2 M4): any insertion point gets a rank strictly between its neighbours.</summary>
public sealed class FractionalRankTests
{
    [Fact]
    public void Ranks_sort_between_their_neighbours()
    {
        var first = FractionalRank.Between(null, null);
        var after = FractionalRank.Between(first, null);
        var before = FractionalRank.Between(null, first);
        var middle = FractionalRank.Between(first, after);
        Assert.Equal([before, first, middle, after], new[] { after, middle, first, before }.Order(StringComparer.Ordinal));
        Assert.All([first, after, before, middle], r => Assert.True(FractionalRank.IsValid(r)));
    }

    [Fact]
    public void Repeated_inserts_at_the_same_place_keep_a_strict_order()
    {
        // Always inserting at the top, at the bottom, or right after the first entry: the worst cases for growth.
        foreach (var position in new[] { "top", "bottom", "second" })
        {
            var list = new List<string> { FractionalRank.Between(null, null) };
            for (var i = 0; i < 500; i++)
            {
                var rank = position switch
                {
                    "top" => FractionalRank.Between(null, list[0]),
                    "bottom" => FractionalRank.Between(list[^1], null),
                    _ => FractionalRank.Between(list[0], list.Count > 1 ? list[1] : null),
                };
                var index = position switch { "top" => 0, "bottom" => list.Count, _ => 1 };
                list.Insert(index, rank);
            }

            Assert.Equal(list, list.Order(StringComparer.Ordinal));
            Assert.Equal(list.Count, list.Distinct(StringComparer.Ordinal).Count());
            Assert.All(list, r => Assert.True(FractionalRank.IsValid(r), r));
            // Repeatedly inserting at the very same edge grows ranks by about one character per 5 inserts
            // (each base-62 digit halves about 5–6 times); still far below DynamoDB attribute limits.
            Assert.True(list.Max(r => r.Length) <= 120, $"{position}: ranks grew to {list.Max(r => r.Length)} characters");
        }
    }

    [Fact]
    public void Random_moves_keep_a_strict_order()
    {
        var random = new Random(42);
        var list = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            var index = random.Next(list.Count + 1);
            list.Insert(index, FractionalRank.Between(index > 0 ? list[index - 1] : null, index < list.Count ? list[index] : null));
        }

        Assert.Equal(list, list.Order(StringComparer.Ordinal));
        Assert.Equal(list.Count, list.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Invalid_neighbours_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => FractionalRank.Between("b", "a"));
        Assert.Throws<ArgumentException>(() => FractionalRank.Between("a", "a"));
        Assert.Throws<ArgumentException>(() => FractionalRank.Between("a0", null)); // trailing 0 is never produced
        Assert.Throws<ArgumentException>(() => FractionalRank.Between("a#", null));
    }
}
