using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit.Abstractions;

namespace Sportarr.Api.Tests.SearchValidation;

[Collection(IndexerStatusFixtureCollection.Name)]
public sealed class ExternalFileReplacementRssTests(ITestOutputHelper output)
{
    private const string FileStem = "Diamond League - Womens 100 metres Final sportarr-ev-2336155";
    private const int OriginalSize = 4096;
    private const int ReplacementSize = 2048;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RssDoesNotGrabWhileAnExternalReplacementIsInProgress(bool useWatcher)
    {
        await using var rig = await CreateRigAsync();
        var original = await SeedHeldFileAsync(rig);
        var staging = Path.Combine(Path.GetDirectoryName(rig.LibraryFolder)!, "staging");
        Directory.CreateDirectory(staging);
        var stagedReplacement = Path.Combine(staging, FileStem + ".mkv");
        var replacement = Path.Combine(rig.LibraryFolder, Path.GetFileName(stagedReplacement));

        // The media contents are irrelevant until import. The two files have
        // different sizes so the scanner cannot treat the swap as a rename.
        await File.WriteAllBytesAsync(stagedReplacement, new byte[ReplacementSize]);
        File.SetLastWriteTimeUtc(stagedReplacement, rig.Now.AddMinutes(-2));

        await SyncRssAsync(rig);
        Assert.Empty(await rig.Db.DownloadQueue.AsNoTracking().ToListAsync());
        Assert.Empty(Directory.GetFiles(rig.DropFolder, "*.torrent"));

        // Await the production handler directly to put RSS between the two
        // filesystem operations without racing a watcher or scan timer.
        File.Delete(original);
        if (useWatcher)
        {
            using var watcher = new FileWatcherService(rig.Services,
                rig.Services.GetRequiredService<ILogger<FileWatcherService>>());
            await InvokeFileCheckAsync(watcher, "HandleDeletedFileAsync", original);
        }
        else
        {
            await ScanAsync(rig);
        }

        await SyncRssAsync(rig);
        File.Move(stagedReplacement, replacement);

        var grabs = await rig.Db.GrabHistory.AsNoTracking().ToListAsync();
        var downloads = await rig.Db.DownloadQueue.AsNoTracking().ToListAsync();
        var descriptors = Directory.GetFiles(rig.DropFolder, "*.torrent");
        Assert.True(grabs.Count == 0 && downloads.Count == 0 && descriptors.Length == 0,
            $"RSS grabbed during the file swap after {(useWatcher ? "watcher deletion" : "disk scan")}: " +
            $"{grabs.Count} grab-history rows, {downloads.Count} queue rows, {descriptors.Length} torrent files. " +
            $"Queued release: {string.Join(", ", downloads.Select(download => download.Title))}");

        await ScanAsync(rig);
        await AssertReplacementAsync(rig, replacement);
        await SyncRssAsync(rig);
        Assert.Empty(await rig.Db.GrabHistory.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task DiskScanTracksACompletedExternalReplacement(string extension)
    {
        await using var rig = await CreateRigAsync();
        var original = await SeedHeldFileAsync(rig);
        var replacement = Path.Combine(rig.LibraryFolder, FileStem + extension);

        // The whole swap happens between scans, including when the new
        // contents occupy exactly the same path as the old file.
        File.Delete(original);
        await File.WriteAllBytesAsync(replacement, new byte[ReplacementSize]);
        File.SetLastWriteTimeUtc(replacement, rig.Now.AddMinutes(-2));
        await ScanAsync(rig);

        await AssertReplacementAsync(rig, replacement);
    }

    [Fact]
    public async Task AmbiguousReplacementsStayAvailableForManualImportWhenTheHoldExpires()
    {
        var clock = new TestClock();
        await using var rig = await CreateRigAsync(clock);
        var original = await SeedHeldFileAsync(rig);
        var first = Path.Combine(rig.LibraryFolder, FileStem + ".mkv");
        var second = Path.Combine(rig.LibraryFolder, FileStem + ".avi");

        File.Delete(original);
        await ScanAsync(rig);
        await File.WriteAllBytesAsync(first, new byte[ReplacementSize]);
        await File.WriteAllBytesAsync(second, new byte[ReplacementSize + 512]);
        File.SetLastWriteTimeUtc(first, rig.Now.AddMinutes(-2));
        File.SetLastWriteTimeUtc(second, rig.Now.AddMinutes(-2));

        await ScanAsync(rig);
        await SyncRssAsync(rig);
        var grabsDuringWindow = await rig.Db.GrabHistory.CountAsync();

        clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync(rig);
        await SyncRssAsync(rig);

        var candidatePaths = new[] { first, second };
        Assert.False(await rig.Db.EventFiles.AnyAsync(file => file.Exists && candidatePaths.Contains(file.FilePath)),
            "Neither candidate can be attached automatically when both match.");
        var pendingPaths = await rig.Db.PendingImports
            .Where(pending => pending.DownloadClientId == null && pending.Status == PendingImportStatus.Pending)
            .Select(pending => pending.FilePath)
            .ToListAsync();
        Assert.Equal(candidatePaths.Order(StringComparer.Ordinal), pendingPaths.Order(StringComparer.Ordinal));
        Assert.All(candidatePaths, path => Assert.True(File.Exists(path)));
        Assert.True(grabsDuringWindow == 0, "Ambiguity must not allow a grab during the replacement window.");
        Assert.Single(await rig.Db.GrabHistory.AsNoTracking().ToListAsync());
        Assert.Single(Directory.GetFiles(rig.DropFolder, "*.torrent"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIdentifiableGrowingReplacementDefersRssUntilStableOrPastTheCap(bool becomesStable)
    {
        var clock = new TestClock();
        await using var rig = await CreateRigAsync(clock);
        var original = await SeedHeldFileAsync(rig);
        var replacement = Path.Combine(rig.LibraryFolder, FileStem + ".mkv");

        File.Delete(original);
        await ScanAsync(rig);
        await AppendReplacementBytesAsync(replacement, 1024, clock);
        await ScanAsync(rig);

        // Keep the candidate growing across the proposed short discovery
        // window, while still inside the proposed 60-second cap.
        clock.Advance(TimeSpan.FromSeconds(5));
        await AppendReplacementBytesAsync(replacement, 512, clock);
        await ScanAsync(rig);
        clock.Advance(TimeSpan.FromSeconds(15));
        await AppendReplacementBytesAsync(replacement, 512, clock);
        await ScanAsync(rig);
        await SyncRssAsync(rig);
        var linkedWhileGrowing = await rig.Db.EventFiles
            .AnyAsync(file => file.FilePath == replacement && file.Exists);
        var grabsWhileGrowing = await rig.Db.GrabHistory.CountAsync();

        if (becomesStable)
        {
            clock.Advance(TimeSpan.FromSeconds(25));
        }
        else
        {
            clock.Advance(TimeSpan.FromHours(1));
            await AppendReplacementBytesAsync(replacement, 512, clock);
        }

        await ScanAsync(rig);
        await SyncRssAsync(rig);

        Assert.False(linkedWhileGrowing, "The replacement must be stable before it can be linked.");
        Assert.True(grabsWhileGrowing == 0, "A clear candidate must keep RSS on hold past the discovery deadline.");
        if (becomesStable)
        {
            await AssertReplacementAsync(rig, replacement);
            Assert.Empty(await rig.Db.GrabHistory.AsNoTracking().ToListAsync());
        }
        else
        {
            Assert.False(await rig.Db.EventFiles.AnyAsync(file => file.FilePath == replacement && file.Exists));
            Assert.Single(await rig.Db.GrabHistory.AsNoTracking().ToListAsync());
            Assert.Single(Directory.GetFiles(rig.DropFolder, "*.torrent"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APreviouslyHeldFileThatStaysMissingFollowsDeletionPolicyAfterTheSwapWindow(
        bool unmonitorDeletedEvents)
    {
        var clock = new TestClock();
        await using var rig = await CreateRigAsync(clock);
        var original = await SeedHeldFileAsync(rig);
        rig.Db.MediaManagementSettings.Add(new MediaManagementSettings
        {
            UnmonitorDeletedEvents = unmonitorDeletedEvents
        });
        await rig.Db.SaveChangesAsync();

        File.Delete(original);
        await ScanAsync(rig);
        await SyncRssAsync(rig);
        var eventDuringWindow = await rig.Db.Events.AsNoTracking().SingleAsync();
        var grabsDuringWindow = await rig.Db.GrabHistory.CountAsync();

        // Advance well past either replacement deadline while keeping the
        // fixture release within the RSS lookback.
        clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync(rig);
        await SyncRssAsync(rig);
        var eventAfterWindow = await rig.Db.Events.AsNoTracking().SingleAsync();
        var grabsAfterWindow = await rig.Db.GrabHistory.CountAsync();

        Assert.True(eventDuringWindow.Monitored, "A provisional deletion must not unmonitor the event.");
        Assert.True(grabsDuringWindow == 0,
            $"A previously held event was grabbed {grabsDuringWindow} time(s) before the replacement deadline.");
        Assert.Equal(!unmonitorDeletedEvents, eventAfterWindow.Monitored);
        Assert.Equal(unmonitorDeletedEvents ? 0 : 1, grabsAfterWindow);
        Assert.Equal(grabsAfterWindow, Directory.GetFiles(rig.DropFolder, "*.torrent").Length);
    }

    [Fact]
    public async Task RssCanGrabTheSameReleaseForAnEventWithNoLibraryFile()
    {
        await using var rig = await CreateRigAsync();

        await SyncRssAsync(rig);

        var download = Assert.Single(await rig.Db.DownloadQueue.AsNoTracking().ToListAsync());
        Assert.Equal(rig.Event.Id, download.EventId);
        Assert.Equal(CompetitionDateRouteHarness.ExactTitle, download.Title);
        Assert.Single(await rig.Db.GrabHistory.AsNoTracking().ToListAsync());
        Assert.Single(Directory.GetFiles(rig.DropFolder, "*.torrent"));
    }

    [Fact]
    public async Task RssCanGrabMissingPrelimsWhileTheMainCardIsBeingReplaced()
    {
        await using var rig = await CreateRigAsync();
        using var scope = rig.Services.CreateScope();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var config = await configService.GetConfigAsync();
        config.EnableMultiPartEpisodes = true;
        await configService.SaveConfigAsync(config);

        rig.Event.Title = "UFC 335 Oliveira vs Lopes";
        rig.Event.EventDate = rig.Now.Date.AddDays(-2);
        rig.Event.Sport = "Fighting";
        rig.Event.League!.Name = "UFC";
        rig.Event.League.Sport = "Fighting";
        rig.Event.League.MonitoredParts = "Prelims,Main Card";
        var original = await SeedHeldFileAsync(rig, "Main Card", partNumber: 3);

        var mainCard = rig.Release(2);
        mainCard.Title = $"UFC.335.{rig.Event.EventDate:yyyy.MM.dd}.Main.Card.720p.WEB-DL.H264";
        mainCard.Guid = "fixture-main-card";
        var prelims = rig.Release(2);
        prelims.Title = $"UFC.335.{rig.Event.EventDate:yyyy.MM.dd}.Prelims.720p.WEB-DL.H264";
        prelims.Guid = "fixture-prelims";
        prelims.DownloadUrl = $"http://{rig.Transport.Host}/payload/prelims-offer";
        rig.Transport.Results = _ => [mainCard, prelims];

        File.Delete(original);
        await ScanAsync(rig);
        await SyncRssAsync(rig);

        var downloads = await rig.Db.DownloadQueue.AsNoTracking().ToListAsync();
        Assert.True(downloads.Count == 1 && downloads[0].Part == "Prelims",
            "RSS should acquire only the genuinely missing Prelims during the Main Card swap. " +
            $"Queued parts: {string.Join(", ", downloads.Select(download => download.Part))}");
    }

    private static async Task<CompetitionDateRouteHarness> CreateRigAsync(TimeProvider? timeProvider = null)
    {
        var rig = await CompetitionDateRouteHarness.CreateAsync(2, useSqlite: true, timeProvider: timeProvider);
        rig.Event.League!.AutomaticUpgradeEnabled = false;
        rig.Transport.DescriptorSucceeds = true;
        rig.Transport.Results = _ => [rig.Release(2)];
        await rig.Db.SaveChangesAsync();
        return rig;
    }

    private static async Task<string> SeedHeldFileAsync(CompetitionDateRouteHarness rig,
        string? partName = null, int? partNumber = null)
    {
        var name = partName == null ? FileStem : $"{rig.Event.Title} - pt{partNumber} - {partName}";
        var path = Path.Combine(rig.LibraryFolder, name + ".mp4");
        await File.WriteAllBytesAsync(path, new byte[OriginalSize]);
        await File.WriteAllTextAsync(Path.Combine(rig.LibraryFolder, "keep-root-reachable.txt"), "fixture");
        rig.Event.HasFile = partName == null;
        rig.Event.FilePath = path;
        rig.Event.FileSize = OriginalSize;
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id,
            FilePath = path,
            Size = OriginalSize,
            PartName = partName,
            PartNumber = partNumber,
            Exists = true
        });
        await rig.Db.SaveChangesAsync();
        return path;
    }

    private static async Task AssertReplacementAsync(CompetitionDateRouteHarness rig, string replacement)
    {
        var trackedFiles = await rig.Db.EventFiles.AsNoTracking()
            .Where(file => file.EventId == rig.Event.Id && file.Exists)
            .ToListAsync();
        var tracked = Assert.Single(trackedFiles);
        Assert.Equal(replacement, tracked.FilePath);
        Assert.Equal((long)ReplacementSize, tracked.Size);
        var persisted = await rig.Db.Events.AsNoTracking().SingleAsync();
        Assert.True(persisted.HasFile);
        Assert.True(persisted.Monitored);
        Assert.Equal(replacement, persisted.FilePath);
        Assert.Equal((long)ReplacementSize, persisted.FileSize);
        Assert.False(await rig.Db.PendingImports
            .AnyAsync(pending => pending.FilePath == replacement && pending.Status == PendingImportStatus.Pending));
    }

    private static Task ScanAsync(CompetitionDateRouteHarness rig) =>
        InvokeFileCheckAsync(rig.Services.GetRequiredService<DiskScanService>(),
            "ScanAllFilesAsync", CancellationToken.None);

    private static async Task AppendReplacementBytesAsync(string path, int size, TimeProvider clock)
    {
        await using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            await file.WriteAsync(new byte[size]);
        File.SetLastWriteTimeUtc(path, clock.GetUtcNow().UtcDateTime);
    }

    private async Task SyncRssAsync(CompetitionDateRouteHarness rig)
    {
        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);
        Assert.NotEmpty(rig.Transport.Searches);
        while (rig.Logs.Lines.TryDequeue(out var line))
            output.WriteLine(JsonSerializer.Serialize(line));
    }

    private static Task InvokeFileCheckAsync(object service, string method, object argument) =>
        (Task)service.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [argument])!;

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
