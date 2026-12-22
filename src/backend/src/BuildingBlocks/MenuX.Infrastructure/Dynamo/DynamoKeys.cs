using System.Text;
using System.Text.RegularExpressions;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>A table key. Built from identifiers only, never from user text (TI-7).</summary>
public sealed record DynamoItemKey(string Pk, string Sk);

/// <summary>
/// Key names and key rules (doc 07 §1 principles 2, 9, 12; TI-7, X-6):
/// <list type="bullet">
/// <item>table key segments are <c>[A-Za-z0-9_-]</c>, joined by <c>#</c>; <c>|</c> never occurs in table keys;</item>
/// <item><c>TENANT_PK = T#{tenantId}</c>, <c>TENANT_SK = {PK}|{SK}</c> (unique by construction, ≤ 1,024 bytes);</item>
/// <item>tenant-owned partition keys start with <c>T#{tenantId}</c> (exact) or <c>T#{tenantId}#</c>.</item>
/// </list>
/// </summary>
public static partial class DynamoKeys
{
    public const string Pk = "PK";
    public const string Sk = "SK";
    public const string TenantPk = "TENANT_PK";
    public const string TenantSk = "TENANT_SK";
    public const string Gsi1Pk = "GSI1PK";
    public const string Gsi1Sk = "GSI1SK";
    public const string Gsi2Pk = "GSI2PK";
    public const string Gsi2Sk = "GSI2SK";
    public const string Version = "version";

    public const string TenantIndex = "TenantIndex";
    public const string Gsi1Index = "GSI1";
    public const string WorkIndex = "WorkIndex";

    /// <summary>GSI and table key byte limit (sort keys); TENANT_SK must fit (doc 07 principle 12).</summary>
    public const int MaxKeyBytes = 1024;

    /// <summary>Attributes only the writer sets; callers can't set or remove them.</summary>
    public static IReadOnlySet<string> WriterOwned { get; } = new HashSet<string>(StringComparer.Ordinal) { Pk, Sk, TenantPk, TenantSk };

    /// <summary><c>T#{tenantId}</c>, the tenant's root partition and its TENANT_PK.</summary>
    public static string TenantPartition(Guid tenantId) => $"T#{tenantId:D}";

    /// <summary>Joins validated segments with <c>#</c>, e.g. <c>Key("ITEM", itemId)</c> → <c>ITEM#…</c>.</summary>
    public static string Key(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0)
        {
            throw new ArgumentException("A key needs at least one segment.", nameof(segments));
        }

        foreach (var segment in segments)
        {
            if (!IsValidSegment(segment))
            {
                throw new DynamoKeyException($"Key segment '{segment}' is not allowed: use [A-Za-z0-9_-] only (TI-7).");
            }
        }

        return string.Join('#', segments);
    }

    /// <summary>Validates a table key (or GSI partition key): segments, delimiters and byte length.</summary>
    public static void ValidateKey(string value, string attribute)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new DynamoKeyException($"{attribute} is empty.");
        }

        if (value.Split('#').Any(segment => !IsValidSegment(segment)))
        {
            throw new DynamoKeyException(
                $"{attribute} '{Truncate(value)}' breaks the key rules: '#'-separated segments of [A-Za-z0-9_-], no user text (TI-7).");
        }

        if (Encoding.UTF8.GetByteCount(value) > MaxKeyBytes)
        {
            throw new DynamoKeyException($"{attribute} is longer than {MaxKeyBytes} bytes.");
        }
    }

    /// <summary><c>{PK}|{SK}</c>, checked against the GSI sort-key limit.</summary>
    public static string TenantSortKey(DynamoItemKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var value = $"{key.Pk}|{key.Sk}";
        if (Encoding.UTF8.GetByteCount(value) > MaxKeyBytes)
        {
            throw new DynamoKeyException($"{TenantSk} for '{Truncate(key.Pk)}' is longer than {MaxKeyBytes} bytes.");
        }

        return value;
    }

    /// <summary>True when the partition key belongs to the tenant: exactly <c>T#{t}</c> or below <c>T#{t}#</c>.</summary>
    public static bool BelongsToTenant(string pk, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(pk);
        var root = TenantPartition(tenantId);
        return pk == root || pk.StartsWith(root + "#", StringComparison.Ordinal);
    }

    private static bool IsValidSegment(string? segment) => segment is { Length: > 0 } && Segment().IsMatch(segment);

    private static string Truncate(string value) => value.Length <= 60 ? value : value[..60] + "…";

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();
}

/// <summary>A key or attribute violates the DynamoDB writer rules (a programming error, not user input).</summary>
public sealed class DynamoKeyException : InvalidOperationException
{
    public DynamoKeyException()
    {
    }

    public DynamoKeyException(string message)
        : base(message)
    {
    }

    public DynamoKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
