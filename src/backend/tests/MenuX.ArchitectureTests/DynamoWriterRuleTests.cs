using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using ArchUnitNET.Loader;

namespace MenuX.ArchitectureTests;

/// <summary>
/// ADR-09 (accepted 2026-12-02), TI-2: <c>DynamoItemWriter</c> is the only DynamoDB write path. No other
/// type may call an SDK write operation (Put/Update/Delete/BatchWrite/TransactWrite, PartiQL) or use the
/// SDK's object-persistence or document models, which write without the writer's tenant tagging.
/// Protected test group: tenant isolation (doc 10 §12.2).
/// </summary>
public sealed class DynamoWriterRuleTests
{
    private const string Writer = "MenuX.Infrastructure.Dynamo.DynamoItemWriter";

    private static readonly HashSet<string> WriteOperations = new(StringComparer.Ordinal)
    {
        "PutItem", "UpdateItem", "DeleteItem", "BatchWriteItem", "TransactWriteItems",
        "ExecuteStatement", "BatchExecuteStatement", "ExecuteTransaction",
    };

    private static readonly string[] ForbiddenNamespaces = ["Amazon.DynamoDBv2.DataModel", "Amazon.DynamoDBv2.DocumentModel"];

    private static readonly Architecture Solution = new ArchLoader().LoadAssemblies(Modules.Assemblies).Build();

    [Fact]
    public void Only_DynamoItemWriter_calls_DynamoDB_write_operations()
    {
        var violations = Violations(Solution).Where(v => !v.Caller.StartsWith(Writer, StringComparison.Ordinal)).ToList();
        Assert.True(violations.Count == 0,
            "DynamoDB writes outside DynamoItemWriter (ADR-09, TI-2):\n" + string.Join('\n', violations.Select(v => $"{v.Caller} -> {v.Target}")));
    }

    [Fact]
    public void The_rule_sees_the_writers_own_calls()
    {
        // Guards against the rule passing vacuously (e.g. if external calls stopped being visible).
        var writerCalls = Violations(Solution).Where(v => v.Caller.StartsWith(Writer, StringComparison.Ordinal)).Select(v => v.Operation).ToHashSet();
        Assert.Superset(new HashSet<string> { "PutItem", "UpdateItem", "DeleteItem", "BatchWriteItem", "TransactWriteItems" }, writerCalls);
    }

    [Fact]
    public void The_rule_catches_a_raw_SDK_write_outside_the_writer()
    {
        var withViolation = new ArchLoader().LoadAssemblies(typeof(RawDynamoWriteViolation).Assembly).Build();
        var found = Violations(withViolation).Where(v => v.Caller.StartsWith(typeof(RawDynamoWriteViolation).FullName!, StringComparison.Ordinal)).ToList();
        Assert.Contains(found, v => v.Operation == "PutItem");
        Assert.Contains(found, v => v.Operation == "DocumentModel");
    }

    private static IEnumerable<(string Caller, string Target, string Operation)> Violations(Architecture architecture)
    {
        foreach (var type in architecture.Types)
        {
            foreach (var dependency in type.Dependencies)
            {
                if (dependency is MethodCallDependency call
                    && call.TargetMember.DeclaringType.Namespace.FullName.StartsWith("Amazon.DynamoDBv2", StringComparison.Ordinal))
                {
                    var operation = call.TargetMember.Name.Split('(')[0];
                    operation = operation.EndsWith("Async", StringComparison.Ordinal) ? operation[..^5] : operation;
                    if (WriteOperations.Contains(operation))
                    {
                        yield return (type.FullName, call.TargetMember.FullName, operation);
                    }
                }

                var target = dependency.Target.Namespace.FullName;
                if (ForbiddenNamespaces.Any(ns => target.StartsWith(ns, StringComparison.Ordinal)))
                {
                    yield return (type.FullName, dependency.Target.FullName, target.EndsWith("DocumentModel", StringComparison.Ordinal) ? "DocumentModel" : "DataModel");
                }
            }
        }
    }
}

/// <summary>Deliberate violation used only to prove the rule detects raw SDK writes. Never called.</summary>
internal static class RawDynamoWriteViolation
{
    public static Task WriteAsync(IAmazonDynamoDB dynamo) =>
        dynamo.PutItemAsync(new PutItemRequest { TableName = "x", Item = [] });

    public static Amazon.DynamoDBv2.DocumentModel.Document NewDocument() => [];
}
