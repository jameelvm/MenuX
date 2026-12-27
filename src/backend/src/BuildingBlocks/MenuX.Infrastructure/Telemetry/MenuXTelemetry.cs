using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MenuX.Infrastructure.Telemetry;

/// <summary>
/// MenuX's own traces and metrics (NFR-OPS-03). Names follow the OpenTelemetry semantic conventions where
/// one exists (messaging.*); MenuX-specific attributes use the <c>menux.</c> prefix. Metric tags never
/// include tenant IDs (unbounded cardinality); traces and logs do.
/// </summary>
public static class MenuXTelemetry
{
    public const string SourceName = "MenuX";

    public static readonly ActivitySource Source = new(SourceName);

    public static readonly Meter Meter = new(SourceName);

    /// <summary>Attribute and log-scope keys.</summary>
    public static class Keys
    {
        public const string TenantId = "menux.tenant_id";
        public const string MessageType = "menux.message.type";
        public const string Handler = "menux.handler";
        public const string Outcome = "menux.outcome";
        public const string Module = "menux.module";
        public const string Schema = "menux.outbox.schema";
        public const string MessagingSystem = "messaging.system";
        public const string MessagingDestination = "messaging.destination.name";
        public const string MessagingOperation = "messaging.operation.type";
        public const string MessagingMessageId = "messaging.message.id";
        public const string MessagingBatchCount = "messaging.batch.message_count";
        public const string ErrorType = "error.type";

        /// <summary>Structured-log scope keys required on every line (NFR-OPS-03).</summary>
        public const string LogTenantId = "tenantId";
        public const string LogCorrelationId = "correlationId";
    }

    public const string SqsSystem = "aws_sqs";

    // Outbox relay
    public static readonly Counter<long> OutboxSent =
        Meter.CreateCounter<long>("menux.outbox.messages.sent", "{message}", "Outbox records sent to SQS");

    public static readonly Counter<long> OutboxSendFailed =
        Meter.CreateCounter<long>("menux.outbox.messages.send_failed", "{message}", "Outbox records SQS rejected (they stay unsent)");

    public static readonly Gauge<long> OutboxUnsent =
        Meter.CreateGauge<long>("menux.outbox.unsent", "{message}", "Unsent outbox records seen by the last relay pass (capped at the batch size)");

    public static readonly Gauge<double> OutboxOldestUnsentAge =
        Meter.CreateGauge<double>("menux.outbox.oldest_unsent.age", "s", "Age of the oldest unsent outbox record (relay backlog alarm, doc 06 §5.1)");

    // Consumers
    public static readonly Counter<long> MessagesProcessed =
        Meter.CreateCounter<long>("menux.messages.processed", "{message}", "SQS messages by outcome: success, failed, dropped_tenant, duplicate, no_subscribers");

    public static readonly Histogram<double> MessageDuration =
        Meter.CreateHistogram<double>("menux.messages.duration", "ms", "Time to process one SQS message");

    // Tenant deletion
    public static readonly Counter<long> PurgeRowsDeleted =
        Meter.CreateCounter<long>("menux.tenant_purge.rows_deleted", "{row}", "Rows/items deleted by tenant purges, per module");

    public static readonly Counter<long> DeletionJobs =
        Meter.CreateCounter<long>("menux.tenant_deletion.jobs", "{job}", "Tenant deletion jobs started and completed");

    /// <summary>Alarm: any increase means erasing a business is stuck and needs a person.</summary>
    public static readonly Counter<long> PurgeModulesFailing =
        Meter.CreateCounter<long>("menux.tenant_deletion.modules_failing", "{failure}", "Failed purges of a module that already failed repeatedly in a row, per module");

    /// <summary>Exports of a business's data by outcome (ready, retry, failed). Alarm: any <c>failed</c>.</summary>
    public static readonly Counter<long> TenantExports =
        Meter.CreateCounter<long>("menux.tenant_exports", "{export}", "Runs that prepared a business's export, by outcome");

    // Scheduled reconciler (slice 6c): every repair is something that should have happened on its own, so a
    // non-zero rate is the local alarm (real alarms come with the AWS phase).
    public static readonly Counter<long> ReconcilerRepairs =
        Meter.CreateCounter<long>("menux.reconciler.repairs", "{repair}", "Repairs made by the scheduled reconciler, per sweep");

    public static readonly Counter<long> ReconcilerFailures =
        Meter.CreateCounter<long>("menux.reconciler.failures", "{sweep}", "Reconciler sweeps that failed (the next pass retries)");

    // Published snapshots are stored content, not rebuildable files (slice 6d, D6-16): a missing one, or a bucket
    // without versioning, is an alarm that needs a person (restore from S3 versioning, or republish).
    public static readonly Counter<long> SnapshotsMissing =
        Meter.CreateCounter<long>("menux.publishing.snapshots_missing", "{snapshot}", "Live menus whose snapshot file is missing, per reconciler pass");

    public static readonly Counter<long> SnapshotVersioningOff =
        Meter.CreateCounter<long>("menux.publishing.snapshot_versioning_off", "{check}", "Reconciler passes that found the snapshot bucket without versioning");
}
