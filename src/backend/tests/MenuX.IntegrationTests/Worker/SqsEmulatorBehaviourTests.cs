using System.Diagnostics;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Messaging;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// The SQS behaviour ADR-18 relies on, checked against the pinned LocalStack 4.14.0 image before the code
/// depends on it (versions.md §1.1, reassessment trigger 2): queue settings, long polling, visibility
/// timeout, ChangeMessageVisibility, DLQ after maxReceiveCount, and DLQ redrive. Confirmed against real
/// AWS in the final AWS phase (doc 10 §12.7, A5).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class SqsEmulatorBehaviourTests(PostgresFixture db, LocalStackFixture localStack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Provisioned_queues_have_the_agreed_DLQ_settings()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        foreach (var queue in QueueNames.All)
        {
            var main = await worker.Sqs.GetQueueAttributesAsync(await worker.QueueUrlAsync(queue), ["All"], Ct);
            var dlq = await worker.Sqs.GetQueueAttributesAsync(await worker.DeadLetterUrlAsync(queue), ["All"], Ct);

            Assert.Contains("\"maxReceiveCount\":\"5\"", main.Attributes["RedrivePolicy"].Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains(dlq.QueueARN, main.Attributes["RedrivePolicy"], StringComparison.Ordinal);
            Assert.Equal(1_209_600, dlq.MessageRetentionPeriod);
            Assert.Equal(30, main.VisibilityTimeout);
        }
    }

    [Fact]
    public async Task Long_polling_waits_for_a_message_and_returns_it_when_it_arrives()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var url = await worker.QueueUrlAsync(QueueNames.Events);

        var empty = Stopwatch.StartNew();
        var none = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 2 }, Ct);
        empty.Stop();
        Assert.Empty(none.Messages ?? []);
        Assert.True(empty.Elapsed >= TimeSpan.FromSeconds(1.5), $"An empty long poll returned after {empty.Elapsed}.");

        var receive = worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 10 }, Ct);
        await Task.Delay(500, Ct);
        var sent = Stopwatch.StartNew();
        await worker.Sqs.SendMessageAsync(url, "{}", Ct);
        var received = await receive;
        Assert.Single(received.Messages);
        Assert.True(sent.Elapsed < TimeSpan.FromSeconds(5), "The long poll did not return promptly after the message arrived.");
    }

    [Fact]
    public async Task Received_message_stays_invisible_until_the_visibility_timeout_or_ChangeMessageVisibility()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var url = await worker.QueueUrlAsync(QueueNames.Media);
        await worker.Sqs.SendMessageAsync(url, "{}", Ct);

        var first = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 1, VisibilityTimeout = 2 }, Ct);
        var message = Assert.Single(first.Messages);

        // Hidden while the visibility timeout runs...
        var hidden = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 1 }, Ct);
        Assert.Empty(hidden.Messages ?? []);

        // ...visible again after it expires.
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        var again = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = url, WaitTimeSeconds = 2, VisibilityTimeout = 60, MessageSystemAttributeNames = ["ApproximateReceiveCount"],
        }, Ct);
        var redelivered = Assert.Single(again.Messages);
        Assert.Equal(message.MessageId, redelivered.MessageId);
        Assert.Equal("2", redelivered.Attributes["ApproximateReceiveCount"]);

        // ChangeMessageVisibility(0) releases it immediately despite the 60 s timeout.
        await worker.Sqs.ChangeMessageVisibilityAsync(url, redelivered.ReceiptHandle, 0, Ct);
        var released = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 1 }, Ct);
        Assert.Single(released.Messages);
    }

    [Fact]
    public async Task Message_moves_to_the_DLQ_after_five_failed_receives_and_can_be_redriven()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var url = await worker.QueueUrlAsync(QueueNames.Publishing);
        var dlqUrl = await worker.DeadLetterUrlAsync(QueueNames.Publishing);
        await worker.Sqs.SendMessageAsync(url, "{\"poison\":true}", Ct);

        var receives = 0;
        for (var i = 0; i < 10; i++)
        {
            var response = await worker.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 1 }, Ct);
            foreach (var m in response.Messages ?? [])
            {
                receives++;
                await worker.Sqs.ChangeMessageVisibilityAsync(url, m.ReceiptHandle, 0, Ct); // simulated handler failure
            }
        }

        Assert.Equal(5, receives);
        Assert.Single(await worker.PeekAsync(dlqUrl));
        Assert.Empty(await worker.PeekAsync(url));

        // Redrive (doc 06 §5.1): StartMessageMoveTask moves DLQ messages back to the source queue.
        var dlqArn = (await worker.Sqs.GetQueueAttributesAsync(dlqUrl, ["QueueArn"], Ct)).QueueARN;
        await worker.Sqs.StartMessageMoveTaskAsync(new StartMessageMoveTaskRequest { SourceArn = dlqArn }, Ct);
        List<Message> back = [];
        for (var i = 0; i < 10 && back.Count == 0; i++)
        {
            back = await worker.PeekAsync(url);
        }

        Assert.Single(back);
        Assert.Equal("{\"poison\":true}", back[0].Body);
    }

    /// <summary>The helper the other tests rely on: one receive returns at most 10 messages.</summary>
    [Fact]
    public async Task Looking_into_a_queue_sees_every_message_and_leaves_them_visible()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var url = (await worker.Sqs.CreateQueueAsync($"peek-{Guid.NewGuid():N}", Ct)).QueueUrl;
        for (var i = 0; i < 25; i++)
        {
            await worker.Sqs.SendMessageAsync(url, "{}", Ct);
        }

        Assert.Equal(25, (await worker.PeekAsync(url)).DistinctBy(m => m.MessageId).Count());
        Assert.Equal(25, (await worker.PeekAsync(url)).DistinctBy(m => m.MessageId).Count());
        await worker.Sqs.DeleteQueueAsync(url, Ct);
    }
}
