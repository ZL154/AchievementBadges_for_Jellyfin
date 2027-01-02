using System;
using System.IO;
using Jellyfin.Plugin.AchievementBadges.Models;
using Jellyfin.Plugin.AchievementBadges.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AchievementBadges.Tests;

/// <summary>
/// The best streak was only raised from the streak ending at the newest watch
/// date, so a streak further back in replayed history was never credited.
/// </summary>
public class BestStreakFromHistoryTests : IDisposable
{
    private const string User = "88888888-8888-8888-8888-888888888888";

    private readonly string _dataDir;
    private readonly AchievementBadgeService _badges;

    public BestStreakFromHistoryTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "abbeststreakfromhistorytests_" + Guid.NewGuid().ToString("N"));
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

    private void Watch(params string[] days)
    {
        foreach (var day in days)
        {
            _badges.RecordPlayback(new PlaybackContext
            {
                UserId = User,
                IsEpisode = true,
                Silent = true,
                PlayedAt = DateTimeOffset.Parse(day + "T20:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture),
                PlayedAtIsReal = true
            });
        }
    }

    private int Best() => _badges.GetOrCreateProfileDirect(User).Counters.BestWatchStreak;

    [Fact]
    public void AnOlderStreakCountsWhenANewerDayWasRecordedFirst()
    {
        Watch("2026-06-01", "2026-03-10", "2026-03-11", "2026-03-12", "2026-03-13");
        Assert.Equal(4, Best());
    }

    [Fact]
    public void TheOrderDaysArriveInDoesNotMatter()
    {
        Watch("2026-06-01", "2026-03-12", "2026-03-10", "2026-03-13", "2026-03-11");
        Assert.Equal(4, Best());
    }

    [Fact]
    public void AGapStillEndsAStreakAndAShorterOneDoesNotLowerTheBest()
    {
        Watch("2026-03-10", "2026-03-11", "2026-03-12", "2026-05-01", "2026-05-02");
        Assert.Equal(3, Best());
    }
}
