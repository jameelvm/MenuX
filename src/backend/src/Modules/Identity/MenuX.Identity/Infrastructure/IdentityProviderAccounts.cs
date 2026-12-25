using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace MenuX.Identity.Infrastructure;

/// <summary>
/// Access to the identity provider's accounts, only to delete them (section <c>IdentityProvider</c>; worker only).
/// Keycloak locally; the Cognito version comes with the AWS phase.
/// </summary>
public sealed class IdentityProviderOptions
{
    public const string Section = "IdentityProvider";

    /// <summary>Issuer of the accounts, e.g. <c>http://localhost:8080/realms/menux</c>.</summary>
    public string Issuer { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;
}

/// <summary>Deletes login accounts at the identity provider (TI-12).</summary>
public interface IIdentityProviderAccounts
{
    /// <summary>Deletes the account; succeeds if it no longer exists. Throws if that can't be confirmed.</summary>
    Task DeleteAsync(string issuer, string subject, CancellationToken cancellationToken);
}

/// <summary>Keycloak's admin API with a service account that may only manage users.</summary>
public sealed class KeycloakAccounts(HttpClient http, IOptions<IdentityProviderOptions> options) : IIdentityProviderAccounts
{
    private const string RealmsSegment = "/realms/";

    public async Task DeleteAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        var settings = options.Value;
        var realm = settings.Issuer.IndexOf(RealmsSegment, StringComparison.Ordinal);

        // Fail, never skip: an account that silently stays would be reported as deleted.
        if (realm < 0 || string.IsNullOrEmpty(settings.ClientId) || issuer != settings.Issuer)
        {
            throw new InvalidOperationException($"No access to the identity provider '{issuer}' is configured (section {IdentityProviderOptions.Section}).");
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = settings.ClientId,
            ["client_secret"] = settings.ClientSecret,
        });
        using var login = await http.PostAsync(new Uri($"{settings.Issuer}/protocol/openid-connect/token"), form, cancellationToken).ConfigureAwait(false);
        login.EnsureSuccessStatusCode();
        var token = await login.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken).ConfigureAwait(false);

        var url = $"{settings.Issuer[..realm]}/admin{settings.Issuer[realm..]}/users/{Uri.EscapeDataString(subject)}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(url));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token?.AccessToken);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken);
}
