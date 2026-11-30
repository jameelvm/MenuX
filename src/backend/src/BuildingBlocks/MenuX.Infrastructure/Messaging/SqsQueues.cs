using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Messaging;

/// <summary>Creates the SQS client. Emulator only until the final AWS phase (see <see cref="SqsOptions"/>).</summary>
public static class SqsClientFactory
{
    public static IAmazonSQS Create(SqsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            // The AWS path (IAM role credentials, no static keys) is added in the final AWS phase (doc 10 §12.7).
            throw new InvalidOperationException(
                "Sqs:ServiceUrl is not set. Until the final AWS phase only a local SQS emulator (LocalStack) is supported.");
        }

        var config = new AmazonSQSConfig
        {
            ServiceURL = options.ServiceUrl,
            AuthenticationRegion = options.Region,
        };

        // Explicit dummy credentials: the SDK must never read ~/.aws or the environment's AWS credentials.
        return new AmazonSQSClient(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
    }
}

/// <summary>Resolves queue names to URLs (cached).</summary>
public sealed class SqsQueueDirectory(IAmazonSQS sqs, IOptions<SqsOptions> options)
{
    private readonly ConcurrentDictionary<string, string> _urls = new(StringComparer.Ordinal);

    public async Task<string> GetUrlAsync(string queue, CancellationToken cancellationToken = default)
    {
        if (_urls.TryGetValue(queue, out var url))
        {
            return url;
        }

        var response = await sqs.GetQueueUrlAsync(options.Value.QueueName(queue), cancellationToken).ConfigureAwait(false);
        _urls[queue] = response.QueueUrl;
        return response.QueueUrl;
    }

    public async Task<string> GetDeadLetterUrlAsync(string queue, CancellationToken cancellationToken = default)
    {
        var response = await sqs.GetQueueUrlAsync(options.Value.DeadLetterQueueName(queue), cancellationToken).ConfigureAwait(false);
        return response.QueueUrl;
    }
}

/// <summary>
/// Creates the queues and their DLQs in the local emulator, with the settings Terraform will use in AWS:
/// redrive after <see cref="SqsOptions.MaxReceiveCount"/> failed receives, DLQ retention 14 days
/// (ADR-18 §5, doc 06 §5.1). Idempotent.
/// </summary>
public static class SqsQueueProvisioner
{
    public static async Task EnsureQueuesAsync(IAmazonSQS sqs, SqsOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sqs);
        ArgumentNullException.ThrowIfNull(options);
        foreach (var queue in QueueNames.All)
        {
            var dlq = await sqs.CreateQueueAsync(new CreateQueueRequest
            {
                QueueName = options.DeadLetterQueueName(queue),
                Attributes = new Dictionary<string, string>
                {
                    [QueueAttributeName.MessageRetentionPeriod] = Invariant(options.DeadLetterRetentionSeconds),
                },
            }, cancellationToken).ConfigureAwait(false);

            var dlqArn = (await sqs.GetQueueAttributesAsync(dlq.QueueUrl, [QueueAttributeName.QueueArn], cancellationToken)
                .ConfigureAwait(false)).QueueARN;

            var redrive = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["deadLetterTargetArn"] = dlqArn,
                ["maxReceiveCount"] = Invariant(options.MaxReceiveCount),
            });

            var main = await sqs.CreateQueueAsync(new CreateQueueRequest { QueueName = options.QueueName(queue) }, cancellationToken)
                .ConfigureAwait(false);

            // Set (not create-time) attributes so existing local queues pick up changed settings.
            await sqs.SetQueueAttributesAsync(main.QueueUrl, new Dictionary<string, string>
            {
                [QueueAttributeName.VisibilityTimeout] = Invariant(options.VisibilityTimeoutSeconds),
                [QueueAttributeName.MessageRetentionPeriod] = Invariant(options.RetentionSeconds),
                [QueueAttributeName.ReceiveMessageWaitTimeSeconds] = Invariant(options.WaitTimeSeconds),
                [QueueAttributeName.RedrivePolicy] = redrive,
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
