using System.Buffers;
using BGPLite.Configuration;
using Microsoft.Extensions.Logging;

namespace BGPLite.Providers;

/// <summary>Loads prefixes from a local CIDR file (Kind = <c>"file"</c>).
/// Conditional reload: when <paramref name="lastModified"/> matches the file's
/// <c>LastWriteTimeUtc</c>, returns <see cref="SourceLoadResult.NotModified"/> = true (no re-parse).</summary>
public sealed class FilePrefixProvider(ILogger<FilePrefixProvider> logger) : IPrefixSourceProvider
{
    public string Kind => "file";

    /// <summary>File mtime comparison is a zero-cost conditional check.</summary>
    public bool SupportsConditionalRequests => true;

    public async Task<SourceLoadResult> LoadAsync(
        PrefixSourceConfig source,
        string? etag = null,
        DateTimeOffset? lastModified = null,
        CancellationToken ct = default)
    {
        var path = source.Path;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"Prefix source '{source.Name}': Kind=file requires a Path.");

        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(AppContext.BaseDirectory, path);

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Prefix file not found for source '{source.Name}': {fullPath}", fullPath);

        // Conditional check — if the file hasn't been modified since the last load, skip re-parsing.
        var fileMtime = new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
        if (lastModified is not null && fileMtime == lastModified)
        {
            logger.LogDebug("Source '{Name}' (file): unchanged (mtime match)", source.Name);
            return SourceLoadResult.NotModifiedResult(lastModified: fileMtime);
        }

        // Async read with the caller's token — a sync ReadAllText would hold a threadpool
        // thread under the per-source gate for the whole file. The metadata probes above stay
        // sync: they are single stat calls, not reads.
        // Cap held at parity with the HTTP paths (HttpPrefixProvider.MaxResponseBytes),
        // enforced WHILE reading — a length probe alone races a concurrent writer extending the
        // file between the stat and the read.
        string text;
        await using (var fs = File.OpenRead(fullPath))
        {
            if (fs.Length > HttpPrefixProvider.MaxResponseBytes)
                throw new InvalidOperationException(
                    $"Prefix file for source '{source.Name}' is {fs.Length} bytes — over the {HttpPrefixProvider.MaxResponseBytes}-byte cap.");
            using var ms = new MemoryStream(capacity: (int)Math.Min(fs.Length, HttpPrefixProvider.MaxResponseBytes));
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                int read;
                long total = 0;
                while ((read = await fs.ReadAsync(buffer.AsMemory(0, 81920), ct)) > 0)
                {
                    total += read;
                    if (total > HttpPrefixProvider.MaxResponseBytes)
                        throw new InvalidOperationException(
                            $"Prefix file for source '{source.Name}' grew past the {HttpPrefixProvider.MaxResponseBytes}-byte cap while reading.");
                    ms.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            text = System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        var prefixes = PrefixListParser.Parse(text);
        logger.LogInformation("Source '{Name}' (file): loaded {Count} prefixes from {Path}", source.Name, prefixes.Count, fullPath);
        return SourceLoadResult.Ok(prefixes, lastModified: fileMtime);
    }
}
