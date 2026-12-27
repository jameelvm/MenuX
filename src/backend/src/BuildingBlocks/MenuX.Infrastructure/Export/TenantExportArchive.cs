using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MenuX.Infrastructure.Export;

/// <summary>
/// One module's part of a business's export (D8-2; doc 07 §7.4). Every module that stores data of a business registers
/// one, like its <see cref="Deletion.ITenantDataPurge"/>. Runs in the worker, only reads, and only the given tenant.
/// </summary>
public interface ITenantDataExport
{
    /// <summary>The same key as the module's purge, e.g. <c>catalog</c>.</summary>
    string ModuleKey { get; }

    Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken);
}

/// <summary>The ZIP file being written: JSON files and stored files, one after the other.</summary>
public sealed class TenantExportArchive(ZipArchive zip)
{
    // The file is for people too: Arabic stays readable instead of \u escapes. It is never embedded in a web page.
    private static readonly JsonWriterOptions Json = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<string> _missing = [];

    /// <summary>Files named in the data whose content is no longer stored; listed in the export instead of failing it.</summary>
    public IReadOnlyList<string> Missing => _missing;

    public int Files { get; private set; }

    public async Task AddJsonAsync(string path, Action<Utf8JsonWriter> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var stream = await OpenAsync(path, CompressionLevel.Optimal, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var writer = new Utf8JsonWriter(stream, Json);
            await using (writer.ConfigureAwait(false))
            {
                write(writer);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Adds JSON text (e.g. built by PostgreSQL), formatted like the other files.</summary>
    public async Task AddJsonAsync(string path, string json, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(json);
        await AddJsonAsync(path, document.RootElement.WriteTo, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddTextAsync(string path, string text, CancellationToken cancellationToken)
    {
        var stream = await OpenAsync(path, CompressionLevel.Optimal, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies a stored file unchanged. Photos are already compressed, so they aren't compressed again.</summary>
    public async Task AddFileAsync(string path, Stream content, bool compress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var stream = await OpenAsync(path, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            await content.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }
    }

    public void ReportMissing(string path) => _missing.Add(path);

    private Task<Stream> OpenAsync(string path, CompressionLevel level, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Files++;
        return zip.CreateEntry(path, level).OpenAsync(cancellationToken);
    }
}
