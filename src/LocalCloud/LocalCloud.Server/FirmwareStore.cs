using Microsoft.Extensions.Options;

namespace LocalCloud.Server;

/// <summary>
/// Read-only view of a Meadow CLI firmware cache (one folder per OS version), used to
/// build "app + OS" bundles the way Meadow.Cloud does from its S3 firmware bucket.
/// On macOS the CLI cache is ~/Library/Application Support/WildernessLabs/Firmware.
/// </summary>
public class FirmwareStore
{
    /// <summary>Files Meadow.Cloud places in the bundle's os/ folder.</summary>
    public static readonly string[] OsFiles = { "Meadow.OS.Runtime.bin", "Meadow.OS.Update.bin" };

    /// <summary>ESP32 network co-processor files placed in the bundle's firmware/ folder.</summary>
    public static readonly string[] NetworkFiles = { "bootloader.bin", "partition-table.bin", "MeadowComms.bin" };

    private readonly string _root;

    public FirmwareStore(IOptions<LocalCloudOptions> options)
    {
        _root = options.Value.FirmwareDirectory;
    }

    public string Root => _root;

    public IEnumerable<object> List()
    {
        if (!Directory.Exists(_root)) return Array.Empty<object>();

        return Directory.EnumerateDirectories(_root)
            .Select(d => new { version = Path.GetFileName(d), bundleable = Find(Path.GetFileName(d)) != null })
            .OrderByDescending(v => v.version, StringComparer.Ordinal)
            .Cast<object>()
            .ToList();
    }

    /// <summary>
    /// Returns the files to bundle for an OS version as (zip folder, file path) pairs,
    /// or null when the cache does not hold a complete set.
    /// </summary>
    public IReadOnlyList<(string Folder, string Path)>? Find(string osVersion)
    {
        if (string.IsNullOrWhiteSpace(osVersion) || osVersion.Contains("..") || osVersion.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            return null;
        }

        var dir = Path.Combine(_root, osVersion);
        var files = new List<(string, string)>();

        foreach (var name in OsFiles)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) return null;
            files.Add(("os", path));
        }

        foreach (var name in NetworkFiles)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) return null;
            files.Add(("firmware", path));
        }

        return files;
    }
}
