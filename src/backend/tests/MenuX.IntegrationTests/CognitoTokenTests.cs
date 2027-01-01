using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MenuX.Host.Api.Bff;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MenuX.IntegrationTests;

/// <summary>
/// Token contract for Cognito (doc 12 §9.5 item 11, R-5; ADR-06): the real sign-in of the admin app against answers
/// shaped as the Cognito documentation shows them. Differences to Keycloak: no pushed request, the code comes back in
/// the address, <c>cognito:</c> claims and <c>token_use</c>. The check against a real user pool is pending AWS (A7).
/// </summary>
public sealed class CognitoTokenTests(PostgresFixture db) : IDisposable
{
    private const string Client = "4exampleclientid";
    private const string Pool = "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_Example";

    private readonly FakeCognito _cognito = new();
    private readonly List<IDisposable> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _open.ForEach(o => o.Dispose());
        _cognito.Dispose();
    }

    [Theory]
    [InlineData("a boolean")]
    [InlineData("a text")]
    public async Task A_cognito_sign_in_opens_a_session_with_issuer_and_subject(string verifiedAs)
    {
        var subject = Guid.NewGuid().ToString();
        using var app = App();
        var signedIn = await SignInAsync(app, claims =>
        {
            claims["sub"] = subject;
            claims["email"] = $"{subject}@example.test";
            claims["email_verified"] = verifiedAs == "a text" ? "true" : true;
        });
        Assert.Equal("/menus", signedIn.Headers.Location?.OriginalString);

        var session = await app.GetFromJsonAsync<BffEndpoints.SessionResponse>(new Uri("/bff/session", UriKind.Relative), Ct);
        Assert.Equal((Pool, subject), (session!.Issuer, session.Subject));
        var me = await app.GetFromJsonAsync<JsonElement>(new Uri("/api/me", UriKind.Relative), Ct);
        Assert.Equal("Casey Cognito", me.GetProperty("displayName").GetString());
    }

    [Theory]
    [InlineData("unverified email", "email_not_verified")]
    [InlineData("access token", "login_failed")]
    [InlineData("other app", "login_failed")]
    [InlineData("other pool", "login_failed")]
    [InlineData("expired", "login_failed")]
    [InlineData("other sign-in", "login_failed")]
    [InlineData("forged", "login_failed")]
    public async Task A_token_that_is_not_for_this_sign_in_opens_no_session(string wrong, string reason)
    {
        using var app = App();
        using var otherKey = RSA.Create(2048);
        if (wrong == "forged")
        {
            _cognito.SigningKey = otherKey; // same key ID, not the pool's key
        }

        var answer = await SignInAsync(app, claims =>
        {
            switch (wrong)
            {
                case "unverified email":
                    claims["email_verified"] = false;
                    break;
                case "access token": // no aud, no email, no nonce
                    claims.Remove("aud");
                    claims.Remove("email");
                    claims.Remove("nonce");
                    claims["token_use"] = "access";
                    claims["client_id"] = Client;
                    break;
                case "other app":
                    claims["aud"] = "another-client";
                    break;
                case "other pool":
                    claims["iss"] = Pool + "2";
                    break;
                case "expired":
                    claims["exp"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
                    break;
                case "other sign-in":
                    claims["nonce"] = "from-another-sign-in";
                    break;
            }
        });
        Assert.Equal($"/?loginError={reason}", answer.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(new Uri("/bff/session", UriKind.Relative), Ct)).StatusCode);
    }

    private HttpClient App()
    {
        var factory = new WebApplicationFactory<OidcOptions>().WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Oidc:Authority"] = Pool,
                ["Oidc:ClientId"] = Client,
                ["Oidc:ClientSecret"] = "test-only",
                ["Oidc:RequireHttpsMetadata"] = "true",
                ["ConnectionStrings:App"] = db.App(),
            }))
            .ConfigureTestServices(services => services.Configure<OpenIdConnectOptions>(
                OpenIdConnectDefaults.AuthenticationScheme, o => o.BackchannelHttpHandler = _cognito)));
        _open.Add(factory);
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        });
    }

    /// <summary>The browser's part: to Cognito and back, with the code and the state in the address.</summary>
    private async Task<HttpResponseMessage> SignInAsync(HttpClient app, Action<Dictionary<string, object>> change)
    {
        var challenge = await app.GetAsync(new Uri("/bff/login?returnUrl=%2Fmenus", UriKind.Relative), Ct);
        var authorize = challenge.Headers.Location!;
        Assert.StartsWith(FakeCognito.Domain + "/oauth2/authorize", authorize.ToString(), StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal(("code", "S256", "openid email profile"), (query["response_type"].ToString(), query["code_challenge_method"].ToString(), query["scope"].ToString()));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var subject = Guid.NewGuid().ToString();
        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject, ["cognito:groups"] = new[] { "example-group" }, ["email_verified"] = true,
            ["iss"] = Pool, ["cognito:username"] = subject, ["given_name"] = "Casey", ["family_name"] = "Cognito",
            ["nonce"] = query["nonce"].ToString(), ["origin_jti"] = Guid.NewGuid().ToString(), ["aud"] = Client, ["event_id"] = Guid.NewGuid().ToString(),
            ["token_use"] = "id", ["auth_time"] = now, ["exp"] = now + 3600, ["iat"] = now, ["jti"] = Guid.NewGuid().ToString(),
            ["email"] = $"{subject}@example.test",
        };
        change(claims);
        _cognito.IdToken = claims;
        return await app.GetAsync(new Uri($"/signin-oidc?code=example-code&state={Uri.EscapeDataString(query["state"].ToString())}", UriKind.Relative), Ct);
    }

    /// <summary>The pool's discovery document, public keys and token endpoint.</summary>
    private sealed class FakeCognito : HttpMessageHandler
    {
        public const string Domain = "https://menux-example.auth.us-east-1.amazoncognito.com";
        private const string KeyId = "example-key";

        private readonly RSA _poolKey = RSA.Create(2048);

        public Dictionary<string, object> IdToken { get; set; } = [];

        public RSA? SigningKey { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.ToString())
            {
                case Pool + "/.well-known/openid-configuration":
                    return Answer(new
                    {
                        issuer = Pool,
                        authorization_endpoint = Domain + "/oauth2/authorize",
                        token_endpoint = Domain + "/oauth2/token",
                        userinfo_endpoint = Domain + "/oauth2/userInfo",
                        jwks_uri = Pool + "/.well-known/jwks.json",
                        id_token_signing_alg_values_supported = new[] { "RS256" },
                        response_types_supported = new[] { "code", "token" },
                        scopes_supported = new[] { "openid", "email", "phone", "profile" },
                        subject_types_supported = new[] { "public" },
                        token_endpoint_auth_methods_supported = new[] { "client_secret_basic", "client_secret_post" },
                    });
                case Pool + "/.well-known/jwks.json":
                    var key = _poolKey.ExportParameters(false);
                    return Answer(new
                    {
                        keys = new[]
                        {
                            new { alg = "RS256", kid = KeyId, kty = "RSA", use = "sig", e = Base64UrlEncoder.Encode(key.Exponent), n = Base64UrlEncoder.Encode(key.Modulus) },
                        },
                    });
                case Domain + "/oauth2/token":
                    var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                    Assert.Equal(("authorization_code", "example-code"), (form["grant_type"].ToString(), form["code"].ToString()));
                    Assert.False(string.IsNullOrEmpty(form["code_verifier"]));
                    if (IdToken["token_use"] is "id")
                    {
                        IdToken["at_hash"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes("example"))[..16]); // of the access token
                    }

                    var credentials = new SigningCredentials(new RsaSecurityKey(SigningKey ?? _poolKey) { KeyId = KeyId, CryptoProviderFactory = new() { CacheSignatureProviders = false } }, "RS256");
                    return Answer(new
                    {
                        id_token = new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(IdToken), credentials),
                        access_token = "example", refresh_token = "example", expires_in = 3600, token_type = "Bearer",
                    });
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _poolKey.Dispose();
            }

            base.Dispose(disposing);
        }

        private static HttpResponseMessage Answer(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
