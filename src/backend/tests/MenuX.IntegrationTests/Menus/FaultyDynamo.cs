using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace MenuX.IntegrationTests.Menus;

/// <summary>Cancels the next N <c>TransactWriteItems</c> calls with a given reason, then lets them through.</summary>
public sealed class TransactionFaults
{
    private readonly Lock _gate = new();
    private string _code = "TransactionConflict";
    private int _remaining;
    private bool _counting;

    /// <summary>Transaction calls seen since <see cref="Fail"/> (failed and passed).</summary>
    public int Attempts { get; private set; }

    public void Fail(string code, int times)
    {
        lock (_gate)
        {
            (_code, _remaining, _counting, Attempts) = (code, times, true, 0);
        }
    }

    internal Exception? Next(TransactWriteItemsRequest request)
    {
        lock (_gate)
        {
            if (!_counting)
            {
                return null;
            }

            Attempts++;
            if (_remaining == 0)
            {
                return null;
            }

            _remaining--;
            var reasons = request.TransactItems.Select((_, i) => new CancellationReason { Code = i == 0 ? _code : "None" }).ToList();
            return new TransactionCanceledException($"Injected: {_code}") { CancellationReasons = reasons };
        }
    }
}

/// <summary>An <see cref="IAmazonDynamoDB"/> that injects <see cref="TransactionFaults"/> (R1 tests, D5-16); everything else passes through.</summary>
public class FaultyDynamo : DispatchProxy
{
    private IAmazonDynamoDB _inner = null!;
    private TransactionFaults _faults = null!;

    public static IAmazonDynamoDB Wrap(IAmazonDynamoDB inner, TransactionFaults faults)
    {
        var proxy = Create<IAmazonDynamoDB, FaultyDynamo>();
        var self = (FaultyDynamo)(object)proxy;
        (self._inner, self._faults) = (inner, faults);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IAmazonDynamoDB.TransactWriteItemsAsync)
            && args is [TransactWriteItemsRequest request, ..]
            && _faults.Next(request) is { } fault)
        {
            return Task.FromException<TransactWriteItemsResponse>(fault);
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }
}
