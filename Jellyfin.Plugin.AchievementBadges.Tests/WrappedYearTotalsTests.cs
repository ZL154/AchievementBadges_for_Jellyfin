using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.AchievementBadges.Helpers;
using Jellyfin.Plugin.AchievementBadges.Models;
using Jellyfin.Plugin.AchievementBadges.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AchievementBadges.Tests;

/// <summary>
/// Year Wrapped showed the lifetime hours, genres, directors and actors under
/// whichever year was picked. Each of them has to come from that year alone.
/// </summary>
public class WrappedYearTotalsTests : IDisposable
{
    private const string User = "88888888-8888-8888-8888-888888888888";

    private readonly string _dataDir;
    private readonly AchievementBadgeService _badges;

    public WrappedYearTotalsTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "abwrappedyeartotalstests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);

        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_dataDir);

        _badges = new AchievementBadgeService(
            paths.Object,
            new Mock<IUserManager>().Object,
            new WebhookNotifier(NullLogger<WebhookNotifier>.Instance),
            new AuditLogService(paths.Object, NullLogger<AuditLogService>.Instance),
            NullLogger<AchievementBadgeService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private void Watch(string day, string genre, string director, string actor, int minutes, bool realDate = true)
        => _badges.RecordPlayback(new PlaybackContext
        {
            UserId = User,
            IsMovie = true,
            Silent = true,
            Genres = new[] { genre },
            Directors = new[] { director },
            Actors = new[] { actor },
            RunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks,
            PlayedAt = DateTimeOffset.Parse(day + "T20:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture),
            PlayedAtIsReal = realDate
        });

    private JsonElement Wrapped(int year)
        => JsonSerializer.SerializeToElement(_badges.GetYearlyWrapped(User, year));

    private static string[] Names(JsonElement wrapped, string list)
        => wrapped.GetProperty(list).EnumerateArray()
            .Select(x => x.GetProperty("Name").GetString() + "=" + x.GetProperty("Count").GetInt32())
            .ToArray();

    [Fact]
    public void HoursAndFavouritesComeFromTheRequestedYearOnly()
    {
        Watch("2025-04-01", "Drama", "Director A", "Actor A", 180);
        Watch("2025-04-02", "Drama", "Director A", "Actor A", 180);
        Watch("2026-04-01", "Comedy", "Director B", "Actor B", 120);

        var w = Wrapped(2026);
        Assert.Equal(2, w.GetProperty("TotalHoursWatched").GetInt64());
        Assert.Equal(new[] { "Comedy=1" }, Names(w, "TopGenres"));
        Assert.Equal(new[] { "Director B=1" }, Names(w, "TopDirectors"));
        Assert.Equal(new[] { "Actor B=1" }, Names(w, "TopActors"));

        Assert.Equal(6, Wrapped(2025).GetProperty("TotalHoursWatched").GetInt64());
        Assert.Equal(new[] { "Drama=2" }, Names(Wrapped(2025), "TopGenres"));
    }

    [Fact]
    public void AYearWithoutPlaysShowsNothingFromOtherYears()
    {
        Watch("2025-04-01", "Drama", "Director A", "Actor A", 180);

        var w = Wrapped(2024);
        Assert.Equal(0, w.GetProperty("TotalHoursWatched").GetInt64());
        Assert.Empty(Names(w, "TopGenres"));
        Assert.Empty(Names(w, "TopDirectors"));
        Assert.Empty(Names(w, "TopActors"));
    }

    [Fact]
    public void TheYearTalliesSurviveAHistoryRebuild()
    {
        Watch("2026-04-01", "Comedy", "Director B", "Actor B", 120);

        var rebuilt = new UserAchievementCounters();
        CounterFloor.Apply(_badges.SnapshotCountersForUser(User)!, rebuilt);

        Assert.Equal(1, rebuilt.GenreItemCountsByYear["2026|Comedy"]);
        Assert.Equal(1, rebuilt.DirectorItemCountsByYear["2026|Director B"]);
        Assert.Equal(1, rebuilt.ActorItemCountsByYear["2026|Actor B"]);
    }

    [Fact]
    public void ManyNamesInOneYearKeepTheMostWatchedAndLeaveOtherYearsAlone()
    {
        Watch("2025-04-01", "Drama", "Director A", "Old Actor", 90);
        Watch("2026-01-01", "Drama", "Director A", "Favourite", 90);
        Watch("2026-01-02", "Drama", "Director A", "Favourite", 90);
        for (var i = 0; i < 520; i++)
        {
            Watch("2026-02-01", "Drama", "Director A", "Actor " + i, 90);
        }

        var counts = _badges.GetOrCreateProfileDirect(User).Counters.ActorItemCountsByYear;
        Assert.True(counts.Count(kv => kv.Key.StartsWith("2026|", StringComparison.Ordinal)) <= 500);
        Assert.Equal(2, counts["2026|Favourite"]);
        Assert.Equal(1, counts["2025|Old Actor"]);
    }
}
