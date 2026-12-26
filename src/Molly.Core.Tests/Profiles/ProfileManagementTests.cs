using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileManagementTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-management-");
    private DirectoryInfo Cache => _root.CreateSubdirectory("Archives");
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void RenameKeepsIdentityAndDuplicateOwnsItsDependencyList()
    {
        var source = ModProfileCollection.CreateDefault(new ModProfile("Source", null,
            [CachedMod(10, 1, 20), CachedMod(20, 2) with { Enabled = false }]));
        var renamed = source.RenameActive(" source ");
        var copy = renamed.Create("Copy", copyCurrent: true);

        Assert.Equal(source.ActiveProfileId, renamed.ActiveProfileId);
        Assert.Equal("source", renamed.ActiveProfile.Name);
        Assert.Equal("Source", source.ActiveProfile.Name);
        Assert.Equal([10L, 20L], copy.ActiveProfile.Mods.Select(mod => mod.ModIoId!.Value));
        Assert.False(copy.ActiveProfile.Mods[1].Enabled);
        Assert.Equal(2, copy.ActiveProfile.Mods[1].ModIoFileId);
        copy.ActiveProfile.Mods[0].RequiredModIoIds![0] = 99;
        Assert.Equal(20, source.ActiveProfile.Mods[0].RequiredModIoIds![0]);
        Assert.Throws<InvalidOperationException>(() => copy.RenameActive(" SOURCE "));
        Assert.Throws<ArgumentException>(() => copy.RenameActive(" "));
        Assert.Throws<ArgumentException>(() => copy.RenameActive("name\nname"));
        Assert.Throws<ArgumentException>(() => copy.RenameActive(new string('m', 65)));
    }

    [Fact]
    public async Task DeletingMiddleProfileKeepsSharedDependenciesDisabledModsAndOtherVersions()
    {
        var store = new ProfileStore(_root.FullName);
        var dependency = CachedMod(20, 2);
        var disabled = CachedMod(30, 3) with { Enabled = false };
        var pinned = CachedMod(40, 4);
        var unused = CachedMod(40, 5);
        var profiles = ModProfileCollection.CreateDefault(new ModProfile("Keep", null,
            [CachedMod(10, 1, 20, 40), dependency, disabled, pinned]));
        var target = AddProfile(profiles, "Delete", [dependency, disabled with { Enabled = true }, unused]);
        var next = target.Create("Next", copyCurrent: false);
        await store.SaveAsync(next.Select(target.ActiveProfileId), Cancellation);

        var (result, cleaned) = await store.DeleteActiveAsync(target.ActiveProfileId, Cancellation);

        Assert.True(cleaned);
        Assert.Equal(next.ActiveProfileId, result.ActiveProfileId);
        var reopened = await new ProfileStore(_root.FullName).LoadAsync(Cancellation);
        Assert.Equal(["Keep", "Next"], reopened.Profiles.Select(profile => profile.Name));
        var kept = reopened.Select(profiles.ActiveProfileId).BuildProfile();
        kept.EnsureEnabledDependencies();
        Assert.Equal(profiles.ActiveProfile.Mods.Select(mod => mod.Id), kept.Mods.Select(mod => mod.Id));
        Assert.False(kept.Mods[2].Enabled);
        Assert.All(kept.Mods, mod => AssertCached(mod, true));
        AssertCached(unused, false);
    }

    [Fact]
    public async Task ReplacingAndRemovingDownloadsPrunesOnlyUnusedVersions()
    {
        var store = new ProfileStore(_root.FullName);
        var old = CachedMod(10, 1);
        var pin = CachedMod(20, 2);
        var first = ModProfileCollection.CreateDefault(new ModProfile("Pin", null, [pin with { Enabled = false }]));
        var working = AddProfile(first, "Active", [old, pin]);
        await store.SaveAsync(working, Cancellation);
        var updated = CachedMod(10, 3);
        var otherPin = CachedMod(20, 4);
        var changed = working.WithBuildProfile(working.BuildProfile() with { Mods = [updated, otherPin] });

        Assert.True(await store.SaveAsync(changed, Cancellation));
        AssertCached(old, false);
        AssertCached(updated, true);
        AssertCached(otherPin, true);
        AssertCached(pin, true);

        await store.SaveAsync(changed.WithBuildProfile(changed.BuildProfile().WithoutMods([otherPin.Id])), Cancellation);
        AssertCached(updated, true);
        AssertCached(otherPin, false);
        AssertCached(pin, true);
    }

    [Fact]
    public async Task CacheReviewAndClearRespectPinsPendingDependenciesAndTemporaryFiles()
    {
        var store = new ProfileStore(_root.FullName);
        var old = CachedMod(10, 1);
        var active = CachedMod(10, 2) with { Enabled = false };
        var untracked = CachedFile("unmanaged.zip");
        var pending = CachedMod(20, 1, 10);
        var partial = Path.Combine(Cache.FullName, $".molly-{Guid.NewGuid():N}.part.zip");
        await File.WriteAllTextAsync(partial, "current", Cancellation);
        var collection = ModProfileCollection.CreateDefault(new ModProfile("Pinned", null, [active, pending with { Enabled = false }]));
        await store.SaveAsync(collection, Cancellation);

        var usage = await store.GetCacheUsageAsync();
        Assert.Equal(3, usage.UnusedFiles);
        Assert.Equal(21, usage.UnusedBytes);
        Assert.Equal(70, usage.TotalBytes);
        AssertCached(old, true);
        var after = await store.ClearUnusedCacheAsync(Cancellation);

        Assert.Equal(0, after.UnusedFiles);
        Assert.Equal(usage.TotalBytes - usage.UnusedBytes, after.TotalBytes);
        AssertCached(old, false);
        AssertCached(active, true);
        AssertCached(pending, true);
        AssertCached(untracked, true);
        Assert.True(File.Exists(partial));
    }

    [Fact]
    public async Task OldAbandonedDownloadsAreTrimmedButLocalImportsAndFreshFilesWaitForConfirmation()
    {
        var store = new ProfileStore(_root.FullName);
        var previous = ModProfileCollection.CreateDefault();
        await store.SaveAsync(previous, Cancellation);
        var partial = Path.Combine(Cache.FullName, $".molly-{Guid.NewGuid():N}.part.pak");
        await File.WriteAllTextAsync(partial, "stale", Cancellation);
        var old = CachedMod(10, 1);
        var local = CachedFile($"local-{new string('b', 64)}.zip");
        foreach (var path in Files(old).Concat(Files(local)).Append(partial))
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var recent = CachedMod(50, 5);
        var used = CachedMod(60, 6);

        await store.SaveAsync(previous.WithBuildProfile(previous.BuildProfile() with { Mods = [used] }), Cancellation);
        AssertCached(old, false);
        Assert.False(File.Exists(partial));
        AssertCached(local, true);
        AssertCached(recent, true);

        await store.ClearUnusedCacheAsync(Cancellation);
        AssertCached(local, false);
        AssertCached(recent, false);
        AssertCached(used, true);
    }

    [Fact]
    public async Task LockedUnusedArchiveRetainsChecksumAndCanBeCleanedLater()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ProfileStore(_root.FullName);
        await store.LoadAsync(Cancellation);
        var mod = CachedMod(10, 1);
        await using (File.Open(mod.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var remaining = await store.ClearUnusedCacheAsync(Cancellation);
            Assert.Equal(3, remaining.UnusedFiles);
            AssertCached(mod, true);
        }

        Assert.Equal(0, (await store.ClearUnusedCacheAsync(Cancellation)).UnusedFiles);
        AssertCached(mod, false);
    }

    [Fact]
    public async Task PendingDependenciesProtectTransitiveFilesEvenWithCyclesAndDisabledMods()
    {
        var store = new ProfileStore(_root.FullName);
        var keep = ModProfileCollection.CreateDefault(new ModProfile("Keep", null,
            [CachedMod(10, 1, 20) with { Enabled = false }]));
        var direct = CachedMod(20, 2, 30);
        var indirect = CachedMod(30, 3, 20);
        var unused = CachedMod(40, 4);
        var target = AddProfile(keep, "Delete", [direct, indirect, unused]);
        await store.SaveAsync(target, Cancellation);

        await store.DeleteActiveAsync(target.ActiveProfileId, Cancellation);

        var usage = await store.ClearUnusedCacheAsync(Cancellation);
        Assert.True(usage.HasUnresolvedDependencies);
        AssertCached(direct, true);
        AssertCached(indirect, true);
        AssertCached(unused, false);
    }

    [Fact]
    public async Task LastReferenceRemovesLocalCacheButNeverOriginalOrArbitraryFiles()
    {
        var store = new ProfileStore(_root.FullName);
        string file = $"local-{new string('a', 64)}.pak";
        var cached = CachedFile(file);
        var other = CachedFile("unmanaged.pak");
        var original = Path.Combine(_root.FullName, file);
        await File.WriteAllTextAsync(original, "original", Cancellation);
        var outside = new ProfileMod(Guid.NewGuid(), "External archive", original);
        var settings = new AppSettingsStore(_root.FullName);
        await settings.SaveAsync(new AppSettings { DisableBuiltInModdingOnApply = false, GamePakPath = "stock.pak" }, Cancellation);
        var originalProfile = ModProfileCollection.CreateDefault(new ModProfile("Original", null,
            [cached, other, outside, outside with { Id = Guid.NewGuid(), ArchivePath = Path.Combine(Cache.FullName, "..", file) }]))
            with { AppliedProfile = new AppliedModProfile("stock.pak", "Original") };
        var copy = originalProfile.Create("Duplicate", copyCurrent: true);
        await store.SaveAsync(copy, Cancellation);

        await store.DeleteActiveAsync(copy.ActiveProfileId, Cancellation);
        AssertCached(cached, true);
        var (last, cleaned) = await store.DeleteActiveAsync(originalProfile.ActiveProfileId, Cancellation);

        Assert.True(cleaned);
        AssertCached(cached, false);
        AssertCached(other, true);
        Assert.Equal("original", await File.ReadAllTextAsync(original, Cancellation));
        var reopened = await store.LoadAsync(Cancellation);
        Assert.Equal(last.ActiveProfileId, reopened.ActiveProfileId);
        Assert.NotEqual(originalProfile.ActiveProfileId, reopened.ActiveProfileId);
        Assert.Equal("Default profile", Assert.Single(reopened.Profiles).Name);
        Assert.Empty(reopened.ActiveProfile.Mods);
        Assert.Equal(originalProfile.AppliedProfile, reopened.AppliedProfile);
        var preferences = await settings.LoadAsync(Cancellation);
        Assert.False(preferences.DisableBuiltInModdingOnApply);
        Assert.Equal("stock.pak", preferences.GamePakPath);
    }

    [Fact]
    public async Task UnsavedEditsCannotReleaseSavedArchivesDuringCacheCleanup()
    {
        var store = new ProfileStore(_root.FullName);
        var pinned = CachedMod(10, 1);
        var unused = CachedMod(20, 1);
        var profiles = ModProfileCollection.CreateDefault(new("Saved", null, [pinned]));
        await store.SaveAsync(profiles, Cancellation);

        profiles.ActiveProfile.Mods.Clear();
        Assert.Equal(3, (await store.GetCacheUsageAsync()).UnusedFiles);
        Assert.Equal(0, (await store.ClearUnusedCacheAsync(Cancellation)).UnusedFiles);
        AssertCached(pinned, true);
        AssertCached(unused, false);

        await store.SaveAsync(profiles, Cancellation);
        AssertCached(pinned, false);
    }

    [Fact]
    public async Task FailedSaveCannotChangeWhichFilesCleanupProtects()
    {
        var store = new ProfileStore(_root.FullName);
        var pinned = CachedFile($"local-{new string('a', 64)}.pak");
        var profiles = ModProfileCollection.CreateDefault(new("Saved", null, [pinned]));
        await store.SaveAsync(profiles, Cancellation);
        var loaded = await store.LoadAsync(Cancellation);
        loaded.Profiles.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(loaded, Cancellation));

        await store.ClearUnusedCacheAsync(Cancellation);

        AssertCached(pinned, true);
        Assert.Equal(pinned.Id, Assert.Single((await store.LoadAsync(Cancellation)).ActiveProfile.Mods).Id);
    }

    [Fact]
    public async Task DeletingAnotherProfilePreservesSavedDependencyIdsAndArchives()
    {
        var store = new ProfileStore(_root.FullName);
        var keep = ModProfileCollection.CreateDefault(new("Keep", null, [CachedMod(10, 1, 20)]));
        var dependency = CachedMod(20, 2);
        var profiles = AddProfile(keep, "Delete", [dependency]);
        await store.SaveAsync(profiles, Cancellation);
        var loaded = await store.LoadAsync(Cancellation);
        loaded.Select(keep.ActiveProfileId).ActiveProfile.Mods[0].RequiredModIoIds![0] = 99;

        var (remaining, _) = await store.DeleteActiveAsync(loaded.ActiveProfileId, Cancellation);

        AssertCached(dependency, true);
        Assert.Equal([20L], Assert.Single(remaining.ActiveProfile.Mods).RequiredModIoIds!);
        var reopened = await store.LoadAsync(Cancellation);
        Assert.Equal([20L], Assert.Single(reopened.ActiveProfile.Mods).RequiredModIoIds!);
    }

    [Fact]
    public async Task StaleWindowCannotDeleteNewlySharedFilesOrResurrectRemovedProfiles()
    {
        var mod = CachedMod(10, 1);
        var original = ModProfileCollection.CreateDefault(new ModProfile("Shared", null, [mod]));
        var first = new ProfileStore(_root.FullName);
        var second = new ProfileStore(_root.FullName);
        await first.SaveAsync(original, Cancellation);
        var copy = (await second.LoadAsync(Cancellation)).Create("Copy", copyCurrent: true);
        await second.SaveAsync(copy, Cancellation);

        await Assert.ThrowsAsync<ProfileLibraryChangedException>(() => first.DeleteActiveAsync(original.ActiveProfileId, Cancellation));
        await Assert.ThrowsAsync<ProfileLibraryChangedException>(() => first.ClearUnusedCacheAsync(Cancellation));
        AssertCached(mod, true);
        await first.LoadAsync(Cancellation);
        await first.DeleteActiveAsync(copy.ActiveProfileId, Cancellation);
        await Assert.ThrowsAsync<ProfileLibraryChangedException>(() => second.SaveAsync(copy, Cancellation));
        Assert.Single((await second.LoadAsync(Cancellation)).Profiles);
        AssertCached(mod, true);
    }

    [Fact]
    public async Task FailedSaveOrChangedSelectionLeavesArchivesIntact()
    {
        var mod = CachedMod(10, 1);
        var collection = ModProfileCollection.CreateDefault(new ModProfile("Locked", null, [mod]));
        var store = new ProfileStore(_root.FullName);
        await store.SaveAsync(collection, Cancellation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteActiveAsync(Guid.NewGuid(), Cancellation));
        await using (File.Open(Path.Combine(_root.FullName, "profiles.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => store.DeleteActiveAsync(collection.ActiveProfileId, Cancellation));
        }
        AssertCached(mod, true);
        Assert.Equal(collection.ActiveProfileId, (await store.LoadAsync(Cancellation)).ActiveProfileId);
    }

    [Fact]
    public async Task CleanupFailureIsReportedWithoutLosingSuccessfulDeletion()
    {
        var mod = CachedMod(10, 1);
        var blocked = CachedMod(20, 2);
        File.Delete(blocked.ArchivePath);
        Directory.CreateDirectory(blocked.ArchivePath);
        var collection = ModProfileCollection.CreateDefault(new ModProfile("Blocked", null, [blocked, mod]));
        var store = new ProfileStore(_root.FullName);
        await store.SaveAsync(collection, Cancellation);

        var (result, cleaned) = await store.DeleteActiveAsync(collection.ActiveProfileId, Cancellation);

        Assert.False(cleaned);
        Assert.True(Directory.Exists(blocked.ArchivePath));
        AssertCached(mod, false);
        Assert.Equal(result.ActiveProfileId, (await store.LoadAsync(Cancellation)).ActiveProfileId);
    }

    private static ModProfileCollection AddProfile(ModProfileCollection profiles, string name, List<ProfileMod> mods)
    {
        var next = profiles.Create(name, copyCurrent: false);
        return next.WithBuildProfile(next.BuildProfile() with { Mods = mods });
    }

    private ProfileMod CachedMod(long id, long file, params long[] dependencies) =>
        CachedFile($"modio-{id}-{file}.zip") with { ModIoId = id, ModIoFileId = file, RequiredModIoIds = dependencies };

    private ProfileMod CachedFile(string name)
    {
        var mod = new ProfileMod(Guid.NewGuid(), name, Path.Combine(Cache.FullName, name));
        foreach (var path in Files(mod)) File.WriteAllText(path, "fixture");
        return mod;
    }

    private static string[] Files(ProfileMod mod) => [mod.ArchivePath, mod.ArchivePath + ".sha256", mod.ArchivePath + ".thumbnail"];

    private static void AssertCached(ProfileMod mod, bool exists) =>
        Assert.All(Files(mod), path => Assert.Equal(exists, File.Exists(path)));

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TransferThenDeletePreservesDestinationPinsUntilLastReference(bool move, bool deleteDestinationFirst)
    {
        var store = new ProfileStore(_root.FullName);
        var root = CachedMod(1, 10, 2);
        var originalPin = CachedMod(2, 20, 3);
        var originalChild = CachedMod(3, 30);
        var destinationPin = CachedMod(2, 21, 4) with { Enabled = false };
        var destinationChild = CachedMod(4, 40) with { Enabled = false };
        var source = ModProfileCollection.CreateDefault(new("Source", null, [root, originalPin, originalChild]));
        var target = AddProfile(source, "Destination", [destinationPin, destinationChild]);
        var destinationId = target.ActiveProfileId;
        var sourceId = source.ActiveProfileId;
        var library = target.Select(sourceId);
        await store.SaveAsync(library, Cancellation);

        var transfer = move ? library.MoveModsTo(destinationId, [root.Id]) : library.CopyModsTo(destinationId, [root.Id]);
        Assert.True(await store.SaveAsync(transfer.Collection, Cancellation));
        var reader = new ProfileStore(_root.FullName);
        var reopened = await reader.LoadAsync(Cancellation);
        var destination = reopened.Select(destinationId).BuildProfile();
        Assert.Equal([21L, 40L, 10L], destination.Mods.Select(mod => mod.ModIoFileId!.Value));
        Assert.All(destination.Mods, mod => Assert.True(mod.Enabled));
        destination.EnsureEnabledDependencies();
        var remaining = reopened.Select(sourceId).BuildProfile();
        remaining.EnsureEnabledDependencies();
        Assert.Equal(move ? new long[] { 20, 30 } : [10, 20, 30], remaining.Mods.Select(mod => mod.ModIoFileId!.Value));

        var firstId = deleteDestinationFirst ? destinationId : sourceId;
        await reader.SaveAsync(reopened.Select(firstId), Cancellation);
        var (survivor, cleaned) = await reader.DeleteActiveAsync(firstId, Cancellation);
        Assert.True(cleaned);
        survivor.BuildProfile().EnsureEnabledDependencies();
        AssertCached(root, !move || !deleteDestinationFirst);
        AssertCached(originalPin, deleteDestinationFirst);
        AssertCached(originalChild, deleteDestinationFirst);
        AssertCached(destinationPin, !deleteDestinationFirst);
        AssertCached(destinationChild, !deleteDestinationFirst);

        await reader.DeleteActiveAsync(survivor.ActiveProfileId, Cancellation);
        Assert.Empty(Cache.GetFiles());
        Assert.Empty((await store.LoadAsync(Cancellation)).ActiveProfile.Mods);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlternateArchiveFormatsStayProtectedUntilLastVersionReference(bool removeZipFirst)
    {
        var store = new ProfileStore(_root.FullName);
        var zip = CachedMod(1, 11);
        var pak = CachedFile("modio-1-11.pak") with { ModIoId = 1, ModIoFileId = 11, Enabled = false };
        var first = ModProfileCollection.CreateDefault(new("Zip", null, [zip]));
        var both = AddProfile(first, "Pak", [pak]);
        var selected = removeZipFirst ? both.Select(first.ActiveProfileId) : both;
        await store.SaveAsync(selected, Cancellation);
        var (survivor, cleaned) = await store.DeleteActiveAsync(selected.ActiveProfileId, Cancellation);
        Assert.True(cleaned);
        AssertCached(pak, true);
        AssertCached(zip, true);
        Assert.Equal(0, (await store.ClearUnusedCacheAsync(Cancellation)).UnusedFiles);

        await store.DeleteActiveAsync(survivor.ActiveProfileId, Cancellation);
        AssertCached(zip, false);
        AssertCached(pak, false);
    }

    [Fact]
    public async Task CanceledLibraryChangesCannotReleaseAnyArchivesOrUpdateSavedState()
    {
        var store = new ProfileStore(_root.FullName);
        var mod = CachedMod(1, 11);
        var unused = CachedMod(2, 22);
        var original = ModProfileCollection.CreateDefault(new("Original", null, [mod]));
        await store.SaveAsync(original, Cancellation);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearUnusedCacheAsync(canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DeleteActiveAsync(original.ActiveProfileId, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(original.RenameActive("Changed"), canceled.Token));

        var reopened = await new ProfileStore(_root.FullName).LoadAsync(Cancellation);
        Assert.Equal("Original", reopened.ActiveProfile.Name);
        Assert.Equal(mod.Id, Assert.Single(reopened.ActiveProfile.Mods).Id);
        AssertCached(mod, true);
        AssertCached(unused, true);
    }

    [Fact]
    public async Task ClearingUnusedFilesSkipsAnArchiveBeingPublishedAndCanRetryLater()
    {
        var store = new ProfileStore(_root.FullName);
        await store.SaveAsync(ModProfileCollection.CreateDefault(), Cancellation);
        var busy = CachedMod(20, 1);
        var idle = CachedMod(21, 1);
        await using (new FileStream(busy.ArchivePath + ".lock", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            await store.ClearUnusedCacheAsync(Cancellation);
            AssertCached(busy, true);
            AssertCached(idle, false);
        }
        await store.ClearUnusedCacheAsync(Cancellation);
        AssertCached(busy, false);
    }

    [Theory]
    [InlineData("modio-1-2.pak")]
    [InlineData("modio-1-3.zip")]
    [InlineData("modio-1-2.zip.bak")]
    [InlineData("modio-1-2.zip.notes")]
    [InlineData("modio-01-2.zip")]
    public async Task LastReferenceCleanupNeverRemovesAnExplicitlyRetainedOrUnmanagedFile(string name)
    {
        var store = new ProfileStore(_root.FullName);
        var removed = CachedMod(1, 2);
        var keep = CachedFile(name);
        var original = ModProfileCollection.CreateDefault(new("Remove", null, [removed]));
        var remaining = AddProfile(original, "Keep", [keep]);
        await store.SaveAsync(remaining.Select(original.ActiveProfileId), Cancellation);

        var (_, cleaned) = await store.DeleteActiveAsync(original.ActiveProfileId, Cancellation);
        Assert.True(cleaned);
        AssertCached(removed, false);
        AssertCached(keep, true);
        await store.ClearUnusedCacheAsync(Cancellation);
        AssertCached(keep, true);
    }
}
