using System.Text.RegularExpressions;
using Molly.Core.ModIo;

namespace Molly.Core.Profiles;

public sealed record ArchiveCacheUsage(long TotalBytes, long UnusedBytes, int UnusedFiles, bool HasUnresolvedDependencies);

internal enum CacheAction { Inspect, TrimOldDownloads, ClearUnused }

internal sealed partial class ProfileArchiveCleanup
{
    private readonly HashSet<string> _names;
    private readonly HashSet<string> _versions;
    private readonly HashSet<long> _dependencies;
    private readonly HashSet<string> _releasedVersions = new(StringComparer.OrdinalIgnoreCase);

    private ProfileArchiveCleanup(ModProfileCollection remaining, IReadOnlyList<ProfileMod> previous)
    {
        var retained = remaining.Profiles.SelectMany(profile => profile.Mods).ToArray();
        _names = retained.Select(mod => Path.GetFileName(mod.ArchivePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _versions = retained.Where(mod => mod.ModIoId is > 0 && mod.ModIoFileId is > 0)
            .Select(mod => ModIoArchiveCache.VersionStem(mod.ModIoId!.Value, mod.ModIoFileId!.Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _dependencies = UnpinnedDependencies(previous, remaining);
    }

    internal static bool RemoveUnused(string dataDirectory, SavedModProfile previous, ModProfileCollection remaining)
    {
        try
        {
            var cache = CacheDirectory(dataDirectory);
            if (cache is null) return true;
            var keep = new ProfileArchiveCleanup(remaining, previous.Mods);
            var unused = previous.Mods
                .Where(mod => mod.ModIoId is not long id || !keep._dependencies.Contains(id))
                .Where(mod => IsManagedArchive(cache.FullName, mod) && !keep.IsReferenced(Path.GetFileName(mod.ArchivePath)))
                .Select(mod => mod.ArchivePath)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            bool complete = true;
            foreach (var path in unused)
            {
                complete &= TryRemoveArchive(path);
                // A pin protects both ZIP and PAK copies. Release both when its last reference goes away.
                keep._releasedVersions.Add(Path.GetFileNameWithoutExtension(path));
            }
            var leftover = keep.Scan(cache, CacheAction.TrimOldDownloads);
            return complete && leftover.UnusedFiles == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private bool IsReferenced(string archive) =>
        _names.Contains(archive) || _versions.Contains(Path.GetFileNameWithoutExtension(archive));

    // Only Molly's exact cache names are eligible. Never enumerate subdirectories or follow links.
    [GeneratedRegex(@"\A(?<archive>(?:modio-[1-9][0-9]{0,18}-[1-9][0-9]{0,18}|local-[a-f0-9]{64})\.(?:pak|zip))(?:\.sha256|\.thumbnail)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveFile();

    [GeneratedRegex(@"\A\.molly-[a-f0-9]{32}\.part\.(?:pak|zip)(?:\.sha256)?\z")]
    private static partial Regex PartialDownload();

    internal static ArchiveCacheUsage Scan(string dataDirectory, ModProfileCollection profiles, CacheAction action)
    {
        var cache = CacheDirectory(dataDirectory);
        if (cache is null) return new(0, 0, 0, false);

        return new ProfileArchiveCleanup(profiles, []).Scan(cache, action);
    }

    private ArchiveCacheUsage Scan(DirectoryInfo cache, CacheAction action)
    {
        var cutoff = DateTime.UtcNow.AddDays(-1);
        long total = 0, unused = 0;
        int files = 0;
        foreach (var file in cache.EnumerateFiles().OrderBy(file => file.Name.Length))
        {
            if (!TryClassify(file, action, cutoff, out var archive, out bool removable)) continue;
            long length = file.Length;
            if (removable && action != CacheAction.Inspect && TryRemoveFile(file, archive)) continue;

            total += length;
            if (!removable) continue;
            unused += length;
            files++;
        }
        return new(total, unused, files, _dependencies.Count > 0);
    }

    private bool TryClassify(FileInfo file, CacheAction action, DateTime cutoff, out string archive, out bool removable)
    {
        archive = string.Empty;
        removable = false;
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var match = ArchiveFile().Match(file.Name);
        if (!match.Success && !PartialDownload().IsMatch(file.Name)) return false;
        archive = match.Groups["archive"].Value;
        bool old = file.LastWriteTimeUtc < cutoff;
        if (action == CacheAction.TrimOldDownloads &&
            (archive.StartsWith("local-", StringComparison.OrdinalIgnoreCase) ||
             !old && !_releasedVersions.Contains(Path.GetFileNameWithoutExtension(archive)))) return false;

        removable = !_names.Contains(file.Name) && (match.Success ? CanPurge(archive) : old);
        return true;
    }

    private bool CanPurge(string archive)
    {
        // Without a complete dependency graph an older download may be an indirect prerequisite.
        if (_dependencies.Count > 0 && archive.StartsWith("modio-", StringComparison.OrdinalIgnoreCase)) return false;
        return !IsReferenced(archive);
    }

    private static bool TryRemoveFile(FileInfo file, string archive)
    {
        try
        {
            using var writer = archive.Length == 0 ? null : ModIoArchiveCache.LockForUpdate(Path.Combine(file.DirectoryName!, archive));
            // Archives sort ahead of their longer sidecar names. Keep the checksum if the archive was locked.
            if (archive.Length > 0 && file.Name.Length > archive.Length &&
                File.Exists(Path.Combine(file.DirectoryName!, archive))) return false;
            file.Delete();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Imported profiles can reference prerequisites by mod ID before their files are resolved.
    // Follow those references through the deleted profile, stopping at each survivor's own pins.
    private static HashSet<long> UnpinnedDependencies(IReadOnlyList<ProfileMod> previous, ModProfileCollection remaining)
    {
        var known = previous.ToLookup(mod => mod.ModIoId);
        var needed = new HashSet<long>();
        foreach (var profile in remaining.Profiles)
        {
            var seen = profile.Mods.Where(mod => mod.ModIoId.HasValue && mod.ModIoFileId.HasValue)
                .Select(mod => mod.ModIoId!.Value).ToHashSet();
            var pending = new Queue<long>(profile.Mods.SelectMany(mod => mod.RequiredModIoIds ?? []));
            foreach (var mod in profile.Mods)
                if (mod.ModIoId is long id && mod.ModIoFileId is null) pending.Enqueue(id);

            while (pending.TryDequeue(out var id))
            {
                if (!seen.Add(id)) continue;
                needed.Add(id);
                foreach (var child in known[id].SelectMany(mod => mod.RequiredModIoIds ?? []))
                    pending.Enqueue(child);
            }
        }
        return needed;
    }

    private static DirectoryInfo? CacheDirectory(string dataDirectory)
    {
        var cache = new DirectoryInfo(Path.Combine(dataDirectory, "Archives"));
        if (!cache.Exists) return null;
        if (((cache.Attributes | cache.Parent!.Attributes) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Molly cannot clean a redirected cache directory.");
        return cache;
    }

    private static bool IsManagedArchive(string cache, ProfileMod mod)
    {
        string name = Path.GetFileName(mod.ArchivePath);
        if (!ProfileExchange.IsArchiveFileName(name) ||
            !string.Equals(Path.Combine(cache, name), mod.ArchivePath, StringComparison.OrdinalIgnoreCase))
            return false;

        return mod.ModIoId is > 0 && mod.ModIoFileId is > 0
            ? Path.GetFileNameWithoutExtension(name).Equals(
                ModIoArchiveCache.VersionStem(mod.ModIoId.Value, mod.ModIoFileId.Value), StringComparison.OrdinalIgnoreCase)
            : ProfileExchange.LocalArchiveHash(name) is not null;
    }

    private static bool TryRemoveArchive(string path)
    {
        try
        {
            using var writer = ModIoArchiveCache.LockForUpdate(path);
            File.Delete(path);
            File.Delete(path + ".sha256");
            File.Delete(ModIoThumbnail.CachePath(path));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
