using System.IO.Compression;
using System.IO.Hashing;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace LocalCloud.Server;

/// <summary>Package metadata, persisted next to the .mpak as {id}.json.</summary>
public record PackageRecord
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string OsVersion { get; init; } = "";
    public required long FileSize { get; init; }
    public required string Crc { get; init; }
    public bool HasOsBundle { get; init; }
    public long? OsBundleFileSize { get; init; }
    public string? OsBundleCrc { get; init; }
    public required DateTimeOffset UploadedAt { get; init; }
    public DateTimeOffset? LastPublishedAt { get; init; }
}

/// <summary>Upload metadata; the same fields `meadow cloud package upload` sends in its "json" form part.</summary>
public record PackageUploadMetadata
{
    public string? Description { get; init; }
    public string? OsVersion { get; init; }
    public string? Crc { get; init; }
    public long? FileSize { get; init; }
}

public class PackageUploadException(string message) : Exception(message);

/// <summary>
/// Persistent OTA package store under {DataDirectory}/packages:
///   {id}.mpak         the app package as uploaded
///   {id}_withos.mpak  app + os/ + firmware/ bundle (Meadow.Cloud's "_withos" blob)
///   {id}.json         PackageRecord metadata
/// Everything survives container restarts because DataDirectory is a host bind mount.
/// </summary>
public partial class PackageStore
{
    public const string WithOsSuffix = "_withos";

    private static readonly JsonSerializerOptions MetadataJson = new() { WriteIndented = true };
    private readonly string _directory;
    private readonly FirmwareStore _firmware;
    private readonly ILogger<PackageStore> _logger;
    private readonly object _lock = new();

    public PackageStore(IOptions<LocalCloudOptions> options, FirmwareStore firmware, ILogger<PackageStore> logger)
    {
        _directory = Path.Combine(options.Value.DataDirectory, "packages");
        _firmware = firmware;
        _logger = logger;
        Directory.CreateDirectory(_directory);
    }

    public async Task<(PackageRecord Package, List<string> Warnings)> SaveAsync(
        string? requestedId, string fileName, Stream content, PackageUploadMetadata meta, CancellationToken ct)
    {
        var id = string.IsNullOrWhiteSpace(requestedId) ? Guid.NewGuid().ToString("N") : SanitizeId(requestedId);
        var warnings = new List<string>();

        var temp = Path.Combine(_directory, $".upload-{Guid.NewGuid():N}");
        try
        {
            await using (var file = File.Create(temp))
            {
                await content.CopyToAsync(file, ct);
            }

            var size = new FileInfo(temp).Length;
            var crc = ComputeMeadowCrc(temp);

            if (meta.FileSize.HasValue && meta.FileSize.Value != size)
                throw new PackageUploadException($"fileSize mismatch: metadata says {meta.FileSize}, received {size} bytes");
            if (!string.IsNullOrWhiteSpace(meta.Crc) && !string.Equals(meta.Crc, crc, StringComparison.OrdinalIgnoreCase))
                throw new PackageUploadException($"crc mismatch: metadata says {meta.Crc}, received file has {crc}");

            // Core extracts the mpak as a zip, so reject anything that isn't one.
            var info = ReadPackageInfo(temp);

            // Same rule as Meadow.Cloud's CreateOsBundle: an explicit osVersion must match info.json.
            var osVersion = meta.OsVersion ?? info?.OsVersion ?? "";
            if (!string.IsNullOrEmpty(meta.OsVersion) && !string.IsNullOrEmpty(info?.OsVersion) && meta.OsVersion != info.OsVersion)
                throw new PackageUploadException($"osVersion mismatch: request says {meta.OsVersion}, info.json says {info.OsVersion}");

            string? bundleTemp = null;
            if (!string.IsNullOrEmpty(osVersion))
            {
                var firmwareFiles = _firmware.Find(osVersion);
                if (firmwareFiles == null)
                {
                    warnings.Add($"No complete firmware for OS {osVersion} in {_firmware.Root}; package stored without an OS bundle. " +
                                 $"Run 'meadow firmware download -v {osVersion}' on the host to add it, then re-upload.");
                }
                else
                {
                    bundleTemp = temp + WithOsSuffix;
                    File.Copy(temp, bundleTemp);
                    using var archive = ZipFile.Open(bundleTemp, ZipArchiveMode.Update);
                    foreach (var (folder, path) in firmwareFiles)
                    {
                        archive.CreateEntryFromFile(path, $"{folder}/{Path.GetFileName(path)}", CompressionLevel.Optimal);
                    }
                }
            }

            PackageRecord record;
            lock (_lock)
            {
                File.Move(temp, MpakPath(id, false), overwrite: true);
                var bundlePath = MpakPath(id, true);
                if (bundleTemp != null)
                {
                    File.Move(bundleTemp, bundlePath, overwrite: true);
                }
                else if (File.Exists(bundlePath))
                {
                    File.Delete(bundlePath); // stale bundle from a previous upload with this id
                }

                record = new PackageRecord
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(fileName) ? $"{id}.mpak" : Path.GetFileName(fileName),
                    Description = meta.Description ?? "",
                    OsVersion = osVersion,
                    FileSize = size,
                    Crc = crc,
                    HasOsBundle = bundleTemp != null,
                    OsBundleFileSize = bundleTemp != null ? new FileInfo(bundlePath).Length : null,
                    OsBundleCrc = bundleTemp != null ? ComputeMeadowCrc(bundlePath) : null,
                    UploadedAt = DateTimeOffset.UtcNow,
                };
                WriteRecord(record);
            }

            _logger.LogInformation("Stored package {Id} ({Size} bytes, crc {Crc}, os {Os}, bundle {Bundle})",
                id, record.FileSize, record.Crc, osVersion == "" ? "-" : osVersion, record.HasOsBundle);
            return (record, warnings);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(temp + WithOsSuffix)) File.Delete(temp + WithOsSuffix);
        }
    }

    public PackageRecord? Get(string id)
    {
        var path = RecordPath(SanitizeId(id));
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<PackageRecord>(File.ReadAllText(path));
    }

    public IReadOnlyList<PackageRecord> List() =>
        Directory.EnumerateFiles(_directory, "*.json")
            .Select(p => JsonSerializer.Deserialize<PackageRecord>(File.ReadAllText(p))!)
            .OrderByDescending(p => p.UploadedAt)
            .ToList();

    public PackageRecord MarkPublished(PackageRecord record)
    {
        lock (_lock)
        {
            var updated = record with { LastPublishedAt = DateTimeOffset.UtcNow };
            WriteRecord(updated);
            return updated;
        }
    }

    public bool Delete(string id)
    {
        id = SanitizeId(id);
        lock (_lock)
        {
            var existed = false;
            foreach (var path in new[] { RecordPath(id), MpakPath(id, false), MpakPath(id, true) })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    existed = true;
                }
            }
            return existed;
        }
    }

    public string MpakPath(string id, bool withOs) =>
        Path.Combine(_directory, $"{SanitizeId(id)}{(withOs ? WithOsSuffix : "")}.mpak");

    /// <summary>
    /// CRC32 rendered the way Meadow.Core's UpdateStore.GetFileHash (and Meadow.Cloud) render it:
    /// big-endian, lowercase hex. Served as "Content-Digest: meadowCrc=&lt;hex&gt;".
    /// </summary>
    public static string ComputeMeadowCrc(string path)
    {
        var crc = new Crc32();
        using var fs = File.OpenRead(path);
        crc.Append(fs);
        return crc.GetCurrentHashAsUInt32().ToString("x8");
    }

    private record MpakInfo(
        [property: JsonPropertyName("v")] string? Version,
        [property: JsonPropertyName("osVersion")] string? OsVersion);

    private static MpakInfo? ReadPackageInfo(string mpakPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(mpakPath);
            var entry = archive.Entries.FirstOrDefault(e => e.FullName == "info.json");
            if (entry == null) return null;
            using var stream = entry.Open();
            return JsonSerializer.Deserialize<MpakInfo>(stream);
        }
        catch (InvalidDataException)
        {
            throw new PackageUploadException("File is not a valid .mpak (zip archive)");
        }
        catch (JsonException ex)
        {
            throw new PackageUploadException($"info.json in the mpak is not valid JSON: {ex.Message}");
        }
    }

    private void WriteRecord(PackageRecord record) =>
        File.WriteAllText(RecordPath(record.Id), JsonSerializer.Serialize(record, MetadataJson));

    private string RecordPath(string id) => Path.Combine(_directory, $"{id}.json");

    private static string SanitizeId(string id)
    {
        if (id.EndsWith(".mpak", StringComparison.OrdinalIgnoreCase)) id = id[..^5];
        var clean = InvalidIdChars().Replace(id, "_");
        if (string.IsNullOrEmpty(clean) || clean.Trim('.').Length == 0 || clean.StartsWith('.'))
            throw new PackageUploadException($"Invalid package id '{id}'");
        if (clean.EndsWith(WithOsSuffix, StringComparison.OrdinalIgnoreCase))
            throw new PackageUploadException($"Package id may not end with '{WithOsSuffix}'");
        return clean;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex InvalidIdChars();
}
