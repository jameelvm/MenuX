using MenuX.Menus.Domain;

namespace MenuX.Menus.Infrastructure;

public enum PublishReadOutcome
{
    Found,
    NotFound,

    /// <summary>The draft kept changing during every attempt; nothing consistent was read.</summary>
    Unstable,
}

/// <summary>Result of <see cref="MenuStore.ReadPublishSourceAsync"/>; <see cref="Draft"/> only when <see cref="PublishReadOutcome.Found"/>.</summary>
public sealed record PublishRead(PublishReadOutcome Outcome, MenuDraft? Draft, int Attempts);

public enum PublishReadStepKind
{
    AfterFirstMeta,
    AfterHeader,

    /// <summary>After a page of the menu-partition query that has more pages (<see cref="PublishReadStep.Page"/> = 1, 2, …).</summary>
    AfterPage,
    BeforeSecondMeta,
}

public sealed record PublishReadStep(Guid MenuId, int Attempt, PublishReadStepKind Kind, int Page);

/// <summary>
/// Test hook (D5-16): called between the reads of <see cref="MenuStore.ReadPublishSourceAsync"/> so a test can
/// commit an edit at an exact point. The default does nothing; only tests register another one.
/// </summary>
public interface IMenuPublishReadObserver
{
    Task OnStepAsync(PublishReadStep readStep, CancellationToken cancellationToken);
}

internal sealed class NoPublishReadObserver : IMenuPublishReadObserver
{
    public Task OnStepAsync(PublishReadStep readStep, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Menus read settings, section <c>Menus:Read</c>.</summary>
public sealed class MenuReadOptions
{
    public const string Section = "Menus:Read";

    /// <summary>
    /// Test hook (D5-16): <c>Limit</c> for menu-partition queries, so tests get many pages from a small menu.
    /// Null (the default) = DynamoDB's own 1 MB pages.
    /// </summary>
    public int? QueryPageSize { get; set; }
}
