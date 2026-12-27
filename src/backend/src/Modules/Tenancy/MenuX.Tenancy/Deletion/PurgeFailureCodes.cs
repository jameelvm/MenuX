using System.Net.Http;
using Amazon.Runtime;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>
/// Safe codes for the Tenant Deletion Monitor (D8-7), instead of the raw error. A short fixed list: a code says which kind of
/// problem it was, never a name, an address or a message.
/// </summary>
public static class PurgeFailureCodes
{
    public const string Storage = "storage_unavailable";
    public const string LoginService = "login_service_unavailable";
    public const string Database = "database_unavailable";
    public const string Timeout = "timeout";
    public const string Unexpected = "unexpected";

    public static IReadOnlyList<string> All { get; } = [Storage, LoginService, Database, Timeout, Unexpected];

    /// <summary>From the outside in: a timeout inside an AWS or HTTP error is the more useful answer.</summary>
    public static string From(Exception error)
    {
        var code = Unexpected;
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException or TimeoutException)
            {
                return Timeout;
            }

            if (code == Unexpected)
            {
                code = e switch
                {
                    AmazonServiceException or AmazonClientException => Storage, // S3 and DynamoDB: their answer, or no answer
                    NpgsqlException => Database,
                    HttpRequestException => LoginService, // the identity provider is the only plain HTTP call of the erase
                    _ => Unexpected,
                };
            }
        }

        return code;
    }
}
