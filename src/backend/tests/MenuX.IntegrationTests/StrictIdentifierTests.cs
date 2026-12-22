using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;

namespace MenuX.IntegrationTests;

/// <summary>Identifier checks accept the exact format only, without a trailing line break (TI-7, ADR-18). No host needed.</summary>
public sealed class StrictIdentifierTests
{
    [Theory]
    [InlineData("ITEM\n")]
    [InlineData("ITEM\r\n")]
    [InlineData("\nITEM")]
    public void Key_segments_reject_line_breaks(string segment)
    {
        Assert.Throws<DynamoKeyException>(() => DynamoKeys.Key(segment));
        Assert.Throws<DynamoKeyException>(() => DynamoKeys.Key(segment, "1"));
        Assert.Throws<DynamoKeyException>(() => DynamoKeys.ValidateKey($"T#x#{segment}", DynamoKeys.Pk));
    }

    [Fact]
    public void Valid_key_segments_are_still_accepted() => Assert.Equal("ITEM#a_B-9", DynamoKeys.Key("ITEM", "a_B-9"));

    [Theory]
    [InlineData("tenancy", true)]
    [InlineData("tenancy\n", false)]
    [InlineData("tenancy\r\n", false)]
    [InlineData("tenancy;", false)]
    public void Outbox_schema_names_accept_the_exact_format_only(string schema, bool expected) =>
        Assert.Equal(expected, OutboxSchemas.IsValidName(schema));
}
