namespace MenuX.Infrastructure.Messaging;

/// <summary>The SQS queues (ADR-18 §2). Each has its own dead-letter queue (<c>{name}-dlq</c>).</summary>
public static class QueueNames
{
    public const string Publishing = "publishing";
    public const string Media = "media";
    public const string Tenancy = "tenancy";
    public const string Events = "events";

    /// <summary>Emails (D8-8): on its own queue, so a long export doesn't delay an invitation.</summary>
    public const string Notifications = "notifications";

    public static IReadOnlyList<string> All { get; } = [Publishing, Media, Tenancy, Events, Notifications];
}

/// <summary>
/// SQS settings (section <c>Sqs</c>). Until the final AWS phase (weeks 9–12) only a local emulator
/// endpoint (<see cref="ServiceUrl"/>) is allowed: the client never falls back to the default AWS
/// credential chain, so the developer's existing <c>~/.aws</c> profile is never read.
/// </summary>
public sealed class SqsOptions
{
    public const string Section = "Sqs";

    /// <summary>Emulator endpoint, e.g. http://localhost:4566 (LocalStack). Required for now.</summary>
    public string ServiceUrl { get; set; } = string.Empty;

    /// <summary>Region for request signing against the emulator. Not the ADR-17 region decision.</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Dummy emulator credentials (LocalStack accepts any). Never real keys (no static AWS keys).</summary>
    public string AccessKey { get; set; } = "test";

    public string SecretKey { get; set; } = "test";

    /// <summary>Per-environment queue name prefix (ADR-18 §2), e.g. <c>menux-local</c> → <c>menux-local-tenancy</c>.</summary>
    public string QueuePrefix { get; set; } = "menux-local";

    /// <summary>Create the queues and DLQs on start (emulator only; Terraform owns them in AWS).</summary>
    public bool ProvisionQueues { get; set; }

    /// <summary>Long-polling wait (1–20 s).</summary>
    public int WaitTimeSeconds { get; set; } = 20;

    /// <summary>Messages per receive (1–10).</summary>
    public int MaxMessages { get; set; } = 10;

    /// <summary>Visibility timeout per queue, longer than the slowest handler (ADR-18 §5).</summary>
    public int VisibilityTimeoutSeconds { get; set; } = 300;

    /// <summary>Back-off after a failed attempt: base × 2^(receiveCount − 1), capped (ADR-18 §5).</summary>
    public int RetryBaseDelaySeconds { get; set; } = 10;

    public int RetryMaxDelaySeconds { get; set; } = 900;

    /// <summary>Failed receives before a message moves to the DLQ (product owner, 2026-11-21).</summary>
    public int MaxReceiveCount { get; set; } = 5;

    /// <summary>DLQ retention: 14 days (product owner, 2026-11-21).</summary>
    public int DeadLetterRetentionSeconds { get; set; } = 1_209_600;

    /// <summary>Main-queue retention (4 days, the SQS default): longer than the reconciler's threshold.</summary>
    public int RetentionSeconds { get; set; } = 345_600;

    /// <summary>Outbox relay: pause when no unsent records were found.</summary>
    public int RelayIdleDelayMilliseconds { get; set; } = 1000;

    public string QueueName(string queue) => $"{QueuePrefix}-{queue}";

    public string DeadLetterQueueName(string queue) => $"{QueuePrefix}-{queue}-dlq";

    public TimeSpan RetryDelay(int receiveCount)
    {
        var exponent = Math.Clamp(receiveCount - 1, 0, 16);
        var seconds = Math.Min((long)RetryBaseDelaySeconds << exponent, RetryMaxDelaySeconds);
        return TimeSpan.FromSeconds(seconds);
    }
}
