namespace MenuX.Identity.Application;

/// <summary>Limits of staff invitations (section <c>Invitations</c>; D8-8, product owner 2026-12-26).</summary>
public sealed class InvitationOptions
{
    public const string Section = "Invitations";

    public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>At most one email per invitation in this time.</summary>
    public TimeSpan ResendAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>New invitations per business in 24 hours.</summary>
    public int PerBusinessPerDay { get; set; } = 50;
}
