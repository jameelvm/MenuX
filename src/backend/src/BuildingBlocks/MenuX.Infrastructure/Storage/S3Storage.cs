using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Storage;

/// <summary>
/// S3 settings (section <c>S3</c>). Until the final AWS phase only a local endpoint (LocalStack 4.14.0)
/// is allowed; the client uses explicit dummy credentials and never the default credential chain or
/// <c>~/.aws</c> (doc 10 §12.7).
/// </summary>
public sealed class S3Options
{
    public const string Section = "S3";

    /// <summary>Local endpoint, e.g. http://localhost:4566 (LocalStack). Required for now.</summary>
    public string ServiceUrl { get; set; } = string.Empty;

    /// <summary>Signing region for the emulator. Not the ADR-17 region decision.</summary>
    public string Region { get; set; } = "us-east-1";

    public string AccessKey { get; set; } = "test";

    public string SecretKey { get; set; } = "test";

    /// <summary>Per-environment bucket prefix: <c>{prefix}-{bucket}</c>, e.g. <c>menux-local-media</c>.</summary>
    public string BucketPrefix { get; set; } = "menux-local";

    /// <summary>Create the registered buckets on start (emulator only; Terraform owns them in AWS).</summary>
    public bool ProvisionBuckets { get; set; }

    public string BucketName(string bucket) => $"{BucketPrefix}-{bucket}";
}

/// <summary>Logical bucket names registered by modules (e.g. <c>media</c>).</summary>
public sealed class S3BucketRegistry
{
    private readonly HashSet<string> _buckets = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> All => _buckets;

    public void Add(string bucket) => _buckets.Add(bucket);
}

public static class S3ClientFactory
{
    public static IAmazonS3 Create(S3Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            throw new InvalidOperationException("S3:ServiceUrl is not set. Until the final AWS phase only LocalStack is supported.");
        }

        var config = new AmazonS3Config
        {
            ServiceURL = options.ServiceUrl,
            AuthenticationRegion = options.Region,
            ForcePathStyle = true, // LocalStack; path-style keeps bucket names out of DNS
        };
        return new AmazonS3Client(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
    }
}

/// <summary>Creates the registered buckets locally: private, versioned (doc 09 §4.4, TI-11).</summary>
public static class S3BucketProvisioner
{
    public static async Task EnsureBucketsAsync(IAmazonS3 s3, S3Options options, S3BucketRegistry registry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        foreach (var bucket in registry.All)
        {
            var name = options.BucketName(bucket);
            try
            {
                await s3.PutBucketAsync(new PutBucketRequest { BucketName = name }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
            {
                // Idempotent start.
            }

            await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = name,
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            }, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Deletes every object version and delete marker under a tenant prefix (doc 07 §7.3; TI-11: versioned
/// buckets keep old versions, so a plain delete would leave data behind). One call deletes up to
/// <paramref name="maxKeys"/> versions; callers repeat until it returns 0.
/// </summary>
public static class S3PrefixPurge
{
    public static async Task<int> PurgeOnceAsync(IAmazonS3 s3, string bucket, string prefix, int maxKeys = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (!prefix.EndsWith('/'))
        {
            throw new ArgumentException("A purge prefix must end with '/'.", nameof(prefix));
        }

        return await DeleteVersionsAsync(s3, bucket, prefix, exactKey: null, maxKeys, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes up to <paramref name="maxKeys"/> versions (delete markers included) of exactly one object, for files
    /// kept outside a tenant prefix (QR and route files, slice 6e). Callers repeat until it returns 0.
    /// </summary>
    public static async Task<int> PurgeKeyOnceAsync(IAmazonS3 s3, string bucket, string key, int maxKeys = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.EndsWith('/'))
        {
            throw new ArgumentException("A single object key can't end with '/'.", nameof(key));
        }

        return await DeleteVersionsAsync(s3, bucket, key, exactKey: key, maxKeys, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> DeleteVersionsAsync(IAmazonS3 s3, string bucket, string prefix, string? exactKey, int maxKeys, CancellationToken cancellationToken)
    {
        var page = await s3.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = prefix, MaxKeys = maxKeys }, cancellationToken).ConfigureAwait(false);
        var versions = (page.Versions ?? []).Where(v => exactKey is null || v.Key == exactKey)
            .Select(v => new KeyVersion { Key = v.Key, VersionId = v.VersionId }).ToList();
        if (versions.Count == 0)
        {
            return 0;
        }

        var response = await s3.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = versions, Quiet = true }, cancellationToken).ConfigureAwait(false);
        if (response.DeleteErrors is { Count: > 0 } errors)
        {
            throw new InvalidOperationException($"S3 purge of {prefix}: {errors.Count} object(s) not deleted ({errors[0].Code}).");
        }

        return versions.Count;
    }
}

/// <summary>
/// Presigned single-object uploads (doc 09 §5): the URL is valid for one key, one content type (a signed
/// header the client must send unchanged) and a short time. Presigning is local; it makes no S3 call.
/// </summary>
public static class S3Presigner
{
    /// <summary>A download link for one object, saved by the browser as <paramref name="fileName"/>.</summary>
    public static string PresignDownload(IAmazonS3 s3, S3Options options, string bucket, string key, string fileName, DateTime expiresUtc)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentNullException.ThrowIfNull(options);
        return s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = options.BucketName(bucket),
            Key = key,
            Verb = HttpVerb.GET,
            Expires = expiresUtc,
            Protocol = options.ServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentDisposition = $"attachment; filename=\"{fileName}\"",
                CacheControl = "no-store",
            },
        });
    }

    /// <summary>
    /// Swaps the scheme and host of a presigned URL for <paramref name="baseUrl"/> (local dev proxy), keeping the
    /// signed path and query exactly as presigned. An empty base URL returns the URL unchanged.
    /// </summary>
    public static string ForBrowser(string presignedUrl, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(presignedUrl);
        if (string.IsNullOrEmpty(baseUrl))
        {
            return presignedUrl;
        }

        var schemeEnd = presignedUrl.IndexOf("://", StringComparison.Ordinal);
        var pathStart = schemeEnd < 0 ? -1 : presignedUrl.IndexOf('/', schemeEnd + 3);
        return pathStart < 0
            ? throw new InvalidOperationException("Unexpected presigned URL format.")
            : baseUrl.TrimEnd('/') + presignedUrl[pathStart..];
    }

    public static string PresignPut(IAmazonS3 s3, S3Options options, string bucket, string key, string contentType, DateTime expiresUtc)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentNullException.ThrowIfNull(options);
        return s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = options.BucketName(bucket),
            Key = key,
            Verb = HttpVerb.PUT,
            ContentType = contentType,
            Expires = expiresUtc,
            Protocol = options.ServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
        });
    }
}

public static class S3ServiceCollectionExtensions
{
    /// <summary>S3 client (LocalStack until the final AWS phase) and the bucket registry; optional local provisioning.</summary>
    public static IServiceCollection AddMenuXS3(this IServiceCollection services, IConfiguration configuration, bool provisionOnStart = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<S3Options>(configuration.GetSection(S3Options.Section));
        services.AddSingleton(sp => S3ClientFactory.Create(sp.GetRequiredService<IOptions<S3Options>>().Value));
        Registry(services);
        if (provisionOnStart)
        {
            services.AddHostedService<S3BucketProvisioningService>();
        }

        return services;
    }

    /// <summary>Registers a module bucket (called by the owning module).</summary>
    public static IServiceCollection AddS3Bucket(this IServiceCollection services, string bucket)
    {
        Registry(services).Add(bucket);
        return services;
    }

    private static S3BucketRegistry Registry(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.FirstOrDefault(d => d.ServiceType == typeof(S3BucketRegistry))?.ImplementationInstance is S3BucketRegistry existing)
        {
            return existing;
        }

        var registry = new S3BucketRegistry();
        services.AddSingleton(registry);
        return registry;
    }
}

internal sealed class S3BucketProvisioningService(IAmazonS3 s3, IOptions<S3Options> options, S3BucketRegistry registry) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        options.Value.ProvisionBuckets ? S3BucketProvisioner.EnsureBucketsAsync(s3, options.Value, registry, cancellationToken) : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
