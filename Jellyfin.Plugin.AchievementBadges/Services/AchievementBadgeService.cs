using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AchievementBadges.Helpers;
using Jellyfin.Plugin.AchievementBadges.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AchievementBadges.Services;

public class AchievementBadgeService : IDisposable
{
    private readonly string _dataFilePath;
    // Set to true if Load() fails to deserialise the store. While true,
    // Save() refuses to run so we never overwrite a good-but-unparseable
    // file with an empty in-memory state (see v1.7.2 data-loss fix).
    private bool _loadFailed;
    private readonly object _lock = new();
    private readonly AsyncLocal<string?> _backfillUserId = new();

    /// <summary>Marks this execution flow as a history scan for one user.
    /// Completion recomputes in the same scan must also defer period awards.</summary>
    public IDisposable BeginHistoryBackfill(string userId)
    {
        var previous = _backfillUserId.Value;
        _backfillUserId.Value = NormalizeUserId(userId);
        return new HistoryBackfillScope(_backfillUserId, previous);
    }

    private sealed class HistoryBackfillScope(AsyncLocal<string?> state, string? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            state.Value = previous;
            _disposed = true;
        }
    }

    // v1.8.60: WriteIndented=false. The store file can grow to several MB on
    // a busy server with many users; pretty-printing roughly doubles bytes
    // and serialize time. JSON is still readable in any modern editor with
    // format-on-paste, and admin export endpoints can pretty-print on demand.
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = false };
    private readonly ILogger<AchievementBadgeService> _logger;
    private readonly IUserManager _userManager;
    private readonly TracearrCreditLedger? _tracearrLedger;
    private readonly WebhookNotifier? _webhookNotifier;
    private readonly AuditLogService? _auditLog;

    private Dictionary<string, UserAchievementProfile> _userProfiles = new();

    // v2.0 - Power-up + Shop services optional-injected. Optional so old
    // tests + partial DI scenarios still construct the service; null at
    // runtime is treated as "no power-up effects, no shop milestones".
    private readonly PowerUpService? _powerUps;
    private readonly ShopService? _shop;
    // [v2.1.0 "Open Library" M4] Admin-defined badges with compound
    // criteria. Optional so existing constructors still resolve in tests
    // that don't wire the service.
    private readonly CustomBadgeService? _customBadges;
    // [issue #138] Reads HideUsersHiddenFromLogin. Injectable so tests can turn
    // the option on without setting Plugin.Instance, a singleton every other
    // test running in parallel would see.
    private readonly Func<bool> _hideUsersHiddenFromLogin;

    public AchievementBadgeService(
        IApplicationPaths applicationPaths,
        IUserManager userManager,
        WebhookNotifier webhookNotifier,
        AuditLogService auditLog,
        ILogger<AchievementBadgeService> logger,
        PowerUpService? powerUps = null,
        ShopService? shop = null,
        CustomBadgeService? customBadges = null,
        TracearrCreditLedger? tracearrLedger = null,
        Func<bool>? hideUsersHiddenFromLogin = null)
    {
        _logger = logger;
        _tracearrLedger = tracearrLedger;
        _userManager = userManager;
        _webhookNotifier = webhookNotifier;
        _auditLog = auditLog;
        _powerUps = powerUps;
        _shop = shop;
        _customBadges = customBadges;
        _hideUsersHiddenFromLogin = hideUsersHiddenFromLogin
            ?? (() => Plugin.Instance?.Configuration?.HideUsersHiddenFromLogin == true);

        var pluginDataPath = Path.Combine(applicationPaths.PluginConfigurationsPath, "achievementbadges");
        Directory.CreateDirectory(pluginDataPath);

        _dataFilePath = Path.Combine(pluginDataPath, "badges.json");
        Load();
    }

    public object CompareUsers(string userIdA, string userIdB, string? viewerUserId = null)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !config.CompareEnabled)
        {
            return new { Error = "Compare feature is disabled." };
        }

        if (config?.ForcePrivacyMode ?? false)
        {
            return new { Error = "Privacy mode is enabled server-wide." };
        }

        userIdA = NormalizeUserId(userIdA);
        userIdB = NormalizeUserId(userIdB);
        lock (_lock)
        {
            var pa = _userProfiles.TryGetValue(userIdA, out var profileA) ? profileA : null;
            var pb = _userProfiles.TryGetValue(userIdB, out var profileB) ? profileB : null;
            // [issue #138] An account this viewer may not see reads as missing,
            // the same answer as an id without a profile, so compare cannot be
            // used to probe for hidden accounts.
            if (pa is null || pb is null || !CanSee(viewerUserId, userIdA) || !CanSee(viewerUserId, userIdB))
            {
                return new { Error = "One or both users not found." };
            }

            if ((pa.Preferences?.HideFromCompare ?? false) || (pb.Preferences?.HideFromCompare ?? false))
            {
                return new { Error = "One or both users have disabled profile comparison." };
            }

            EvaluateBadges(pa, userIdA, silent: true);
            EvaluateBadges(pb, userIdB, silent: true);

            var enabledA = pa.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
            var enabledB = pb.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();

            var unlockedA = enabledA.Count(b => b.Unlocked);
            var unlockedB = enabledB.Count(b => b.Unlocked);
            var scoreA = (int)Math.Round(AchievementScoreHelper.GetTotalUnlockedScore(enabledA) * (1 + 0.5 * pa.PrestigeLevel));
            var scoreB = (int)Math.Round(AchievementScoreHelper.GetTotalUnlockedScore(enabledB) * (1 + 0.5 * pb.PrestigeLevel));

            var unlockedSetA = enabledA.Where(b => b.Unlocked).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unlockedSetB = enabledB.Where(b => b.Unlocked).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            return new
            {
                UserA = new
                {
                    UserId = userIdA,
                    UserName = ResolveUserName(userIdA),
                    Score = scoreA,
                    Unlocked = unlockedA,
                    Total = enabledA.Count,
                    PrestigeLevel = pa.PrestigeLevel,
                    pa.Counters.TotalItemsWatched,
                    pa.Counters.MoviesWatched,
                    pa.Counters.SeriesCompleted,
                    pa.Counters.BestWatchStreak,
                    pa.Counters.TotalMinutesWatched,
                    pa.Counters.LateNightSessions,
                    pa.Counters.WeekendSessions,
                    pa.Counters.UniqueGenresWatched,
                    pa.Counters.UniqueLibrariesVisited
                },
                UserB = new
                {
                    UserId = userIdB,
                    UserName = ResolveUserName(userIdB),
                    Score = scoreB,
                    Unlocked = unlockedB,
                    Total = enabledB.Count,
                    PrestigeLevel = pb.PrestigeLevel,
                    pb.Counters.TotalItemsWatched,
                    pb.Counters.MoviesWatched,
                    pb.Counters.SeriesCompleted,
                    pb.Counters.BestWatchStreak,
                    pb.Counters.TotalMinutesWatched,
                    pb.Counters.LateNightSessions,
                    pb.Counters.WeekendSessions,
                    pb.Counters.UniqueGenresWatched,
                    pb.Counters.UniqueLibrariesVisited
                },
                OnlyA = unlockedSetA.Except(unlockedSetB).Count(),
                OnlyB = unlockedSetB.Except(unlockedSetA).Count(),
                Both = unlockedSetA.Intersect(unlockedSetB).Count()
            };
        }
    }

    public object GetActivityFeed(int page = 1, int pageSize = 20, string? filterUserId = null, string? requestingUserId = null)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !config.ActivityFeedEnabled)
        {
            return new { Page = 1, PageSize = pageSize, TotalPages = 0, TotalEntries = 0, Entries = new List<object>() };
        }

        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 20;
        if (pageSize > 100) pageSize = 100;
        var canon = string.IsNullOrWhiteSpace(filterUserId) ? null : NormalizeUserId(filterUserId);
        var requestingCanon = string.IsNullOrWhiteSpace(requestingUserId) ? null : NormalizeUserId(requestingUserId);

        lock (_lock)
        {
            var entries = new List<(DateTimeOffset At, string UserId, string UserName, AchievementBadge Badge)>();
            foreach (var profile in _userProfiles.Values)
            {
                if (canon != null && !string.Equals(profile.UserId, canon, StringComparison.OrdinalIgnoreCase)) continue;
                // Users who opted out are excluded from others' views, but can always see their own entries.
                // This checks current preferences at display time so toggling retroactively hides/shows entries.
                bool isOwnProfile = requestingCanon != null && string.Equals(profile.UserId, requestingCanon, StringComparison.OrdinalIgnoreCase);
                if (!isOwnProfile && profile.Preferences != null && !profile.Preferences.AppearInActivityFeed) continue;
                // [issue #138] Same rule for an account hidden from the login screen.
                if (!CanSee(requestingCanon, profile.UserId)) continue;
                foreach (var b in profile.Badges)
                {
                    if (b.Unlocked && b.UnlockedAt.HasValue && IsBadgeEnabled(b.Id))
                    {
                        entries.Add((b.UnlockedAt.Value, profile.UserId, ResolveUserName(profile.UserId), b));
                    }
                }
            }
            var total = entries.Count;
            var totalPages = (int)Math.Ceiling((double)total / pageSize);
            var skip = (page - 1) * pageSize;
            var pageEntries = entries.OrderByDescending(e => e.At)
                .Skip(skip)
                .Take(pageSize)
                .Select(e => (object)new
                {
                    At = e.At,
                    UserId = e.UserId,
                    UserName = e.UserName,
                    BadgeId = e.Badge.Id,
                    Title = e.Badge.Title,
                    Rarity = e.Badge.Rarity,
                    Icon = e.Badge.Icon,
                    Category = e.Badge.Category
                })
                .ToList();
            return new { Page = page, PageSize = pageSize, TotalPages = totalPages, TotalEntries = total, Entries = pageEntries };
        }
    }

    public object CheckMilestones(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new { NewlyReached = Array.Empty<int>() };
            var enabled = profile.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
            if (enabled.Count == 0) return new { NewlyReached = Array.Empty<int>() };
            var pct = (int)Math.Floor(100.0 * enabled.Count(b => b.Unlocked) / enabled.Count);
            var newlyReached = new List<int>();
            foreach (var milestone in new[] { 25, 50, 75, 100 })
            {
                if (pct >= milestone && !profile.CompletionMilestonesReached.Contains(milestone))
                {
                    profile.CompletionMilestonesReached.Add(milestone);
                    newlyReached.Add(milestone);
                }
            }
            if (newlyReached.Count > 0) Save();
            return new { NewlyReached = newlyReached, CurrentPercent = pct };
        }
    }

    public object GetPersonalRecords(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new { };
            var c = profile.Counters;
            return new
            {
                TotalItemsWatched = c.TotalItemsWatched,
                MoviesWatched = c.MoviesWatched,
                SeriesCompleted = c.SeriesCompleted,
                BestWatchStreak = c.BestWatchStreak,
                MaxEpisodesInSingleDay = c.MaxEpisodesInSingleDay,
                MaxMoviesInSingleDay = c.MaxMoviesInSingleDay,
                LongestItemMinutes = c.LongestItemMinutes,
                TotalMinutesWatched = c.TotalMinutesWatched,
                TotalHoursWatched = c.TotalMinutesWatched / 60,
                LateNightSessions = c.LateNightSessions,
                EarlyMorningSessions = c.EarlyMorningSessions,
                WeekendSessions = c.WeekendSessions,
                UniqueLibrariesVisited = c.UniqueLibrariesVisited,
                UniqueGenresWatched = c.UniqueGenresWatched,
                UniqueDecadesWatched = c.UniqueDecadesWatched,
                UniqueCountriesWatched = c.UniqueCountriesWatched,
                UniqueLanguagesWatched = c.UniqueLanguagesWatched,
                DaysWatched = c.DaysWatched,
                DaysLoggedIn = c.DaysLoggedIn,
                BestLoginStreak = c.BestLoginStreak,
                ShortItemsWatched = c.ShortItemsWatched,
                LongSeriesCompleted = c.LongSeriesCompleted,
                VeryLongSeriesCompleted = c.VeryLongSeriesCompleted,
                RewatchCount = c.RewatchCount,
                BestComboCount = profile.BestComboCount,
                PrestigeLevel = profile.PrestigeLevel,
                LifetimeScore = profile.LifetimeScore
            };
        }
    }

    public List<object> GetCategoryProgress(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new List<object>();
            EvaluateBadges(profile, userId, silent: true);
            return profile.Badges
                .Where(b => IsBadgeEnabled(b.Id))
                .GroupBy(b => b.Category ?? "General")
                .Select(g => (object)new
                {
                    Category = g.Key,
                    Total = g.Count(),
                    Unlocked = g.Count(b => b.Unlocked),
                    Percent = g.Count() == 0 ? 0 : (int)Math.Round(100.0 * g.Count(b => b.Unlocked) / g.Count())
                })
                .OrderByDescending(o => (int)o.GetType().GetProperty("Percent")!.GetValue(o)!)
                .ToList();
        }
    }

    public object GetPrestigeLeaderboard(int limit = 10, string? viewerUserId = null)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !config.PrestigeEnabled)
        {
            return new List<object>();
        }

        if (config?.ForcePrivacyMode ?? false)
        {
            return new List<object>();
        }

        lock (_lock)
        {
            return _userProfiles.Values
                .Where(p => (p.PrestigeLevel > 0 || p.LifetimeScore > 0) && !(p.Preferences?.HideFromPrestigeBoard ?? false) && UserExists(p.UserId) && CanSee(viewerUserId, p.UserId))
                .OrderByDescending(p => p.PrestigeLevel)
                .ThenByDescending(p => p.LifetimeScore)
                .Take(limit)
                .Select(p => (object)new
                {
                    UserId = p.UserId,
                    UserName = ResolveUserName(p.UserId),
                    PrestigeLevel = p.PrestigeLevel,
                    LifetimeScore = p.LifetimeScore,
                    CurrentScore = (int)Math.Round(AchievementScoreHelper.GetTotalUnlockedScore(p.Badges.Where(b => IsBadgeEnabled(b.Id))) * (1 + 0.5 * p.PrestigeLevel))
                })
                .ToList();
        }
    }

    public List<object> GetRecentUnlocks(string userId, int limit = 20)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new List<object>();
            return profile.Badges
                .Where(b => b.Unlocked && b.UnlockedAt.HasValue && IsBadgeEnabled(b.Id))
                .OrderByDescending(b => b.UnlockedAt)
                .Take(limit)
                .Select(b => (object)new
                {
                    BadgeId = b.Id,
                    b.Title,
                    b.Rarity,
                    b.Icon,
                    b.Category,
                    UnlockedAt = b.UnlockedAt
                })
                .ToList();
        }
    }

    public object GetStreakCalendar(string userId, int weeks = 53)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile))
                return new { Weeks = weeks, Days = Array.Empty<object>(), CurrentStreak = 0, BestStreak = 0, ActiveDays = 0 };

            var watched = new HashSet<DateOnly>();
            foreach (var d in profile.Counters.WatchDates)
            {
                if (DateOnly.TryParse(d, out var parsed)) watched.Add(parsed);
            }

            var today = DateOnly.FromDateTime(DateTime.Today);
            var totalDays = weeks * 7;
            var start = today.AddDays(-(totalDays - 1));

            var days = new List<object>();
            var activeInWindow = 0;
            for (var i = 0; i < totalDays; i++)
            {
                var date = start.AddDays(i);
                var isWatched = watched.Contains(date);
                if (isWatched) activeInWindow++;
                days.Add(new { D = date.ToString("yyyy-MM-dd"), W = isWatched });
            }

            // Current streak: count back from today (or yesterday) until we hit a non-watch day
            var currentStreak = 0;
            var anchor = today;
            // Allow a 1-day gap if today wasn't watched yet
            if (!watched.Contains(anchor)) anchor = anchor.AddDays(-1);
            while (watched.Contains(anchor))
            {
                currentStreak++;
                anchor = anchor.AddDays(-1);
            }

            return new
            {
                Weeks = weeks,
                Days = days,
                CurrentStreak = currentStreak,
                BestStreak = profile.Counters.BestWatchStreak,
                ActiveDays = activeInWindow
            };
        }
    }

    public object GetSmartGoals(string userId, int limit = 5)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new { Goals = Array.Empty<object>() };
            EvaluateBadges(profile, userId, silent: true);

            var defs = GetActiveDefinitions().ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);
            var goals = new List<object>();

            // Priority 1: badges with ETA <= 3 days (hot goals)
            var daysActive = CalendarDaysSinceFirstWatch(profile.Counters);
            var close = profile.Badges
                .Where(b => !b.Unlocked && IsBadgeEnabled(b.Id))
                .Select(b => new { Badge = b, Def = defs.TryGetValue(b.Id, out var d) ? d : null })
                .Where(x => x.Def != null && x.Def.TargetValue > 0)
                .Select(x => new
                {
                    x.Badge,
                    x.Def,
                    Remaining = x.Def!.TargetValue - x.Badge.CurrentValue,
                    Pct = (double)x.Badge.CurrentValue / x.Def!.TargetValue
                })
                .Where(x => x.Remaining > 0 && x.Pct >= 0.4)
                .OrderByDescending(x => x.Pct)
                .Take(limit)
                .ToList();

            foreach (var item in close)
            {
                var action = GenerateGoalAction(item.Def!.Metric, item.Remaining);
                goals.Add(new
                {
                    BadgeId = item.Badge.Id,
                    Title = item.Badge.Title,
                    Action = action,
                    Remaining = item.Remaining,
                    Target = item.Def!.TargetValue,
                    Current = item.Badge.CurrentValue,
                    Rarity = item.Badge.Rarity
                });
            }

            // Add a streak preservation goal if the user has a streak going
            var watchedToday = profile.Counters.WatchDates.Contains(DateTime.Today.ToString("yyyy-MM-dd"));
            if (!watchedToday && profile.Counters.LastWatchDate.HasValue)
            {
                var yesterday = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
                if (profile.Counters.LastWatchDate.Value >= yesterday)
                {
                    var streak = profile.Counters.BestWatchStreak;
                    goals.Insert(0, new
                    {
                        BadgeId = (string?)null,
                        Title = "Keep your streak alive",
                        Action = "Watch any item today to keep the streak going",
                        Remaining = 1,
                        Target = 1,
                        Current = 0,
                        Rarity = "Legendary"
                    });
                }
            }

            return new { Goals = goals };
        }
    }

    private static string GenerateGoalAction(AchievementMetric metric, int remaining)
    {
        return metric switch
        {
            AchievementMetric.MoviesWatched => "Watch " + remaining + " more movie" + (remaining == 1 ? "" : "s"),
            AchievementMetric.TotalItemsWatched => "Watch " + remaining + " more item" + (remaining == 1 ? "" : "s"),
            AchievementMetric.SeriesCompleted => "Finish " + remaining + " more series",
            AchievementMetric.LateNightSessions => "Have " + remaining + " more late-night session" + (remaining == 1 ? "" : "s"),
            AchievementMetric.EarlyMorningSessions => "Catch " + remaining + " more early-morning session" + (remaining == 1 ? "" : "s"),
            AchievementMetric.WeekendSessions => "Have " + remaining + " more weekend session" + (remaining == 1 ? "" : "s"),
            AchievementMetric.UniqueDecadesWatched => "Watch from " + remaining + " new decade" + (remaining == 1 ? "" : "s"),
            AchievementMetric.UniqueCountriesWatched => "Watch from " + remaining + " new countr" + (remaining == 1 ? "y" : "ies"),
            AchievementMetric.UniqueLanguagesWatched => "Watch in " + remaining + " new language" + (remaining == 1 ? "" : "s"),
            AchievementMetric.UniqueGenresWatched => "Explore " + remaining + " new genre" + (remaining == 1 ? "" : "s"),
            AchievementMetric.UniqueLibrariesVisited => "Watch from " + remaining + " new librar" + (remaining == 1 ? "y" : "ies"),
            AchievementMetric.TotalMinutesWatched => "Watch " + Math.Round(remaining / 60.0) + " more hour" + (remaining < 120 ? "" : "s"),
            AchievementMetric.DaysWatched => "Watch on " + remaining + " more day" + (remaining == 1 ? "" : "s"),
            AchievementMetric.RewatchCount => "Rewatch " + remaining + " more item" + (remaining == 1 ? "" : "s"),
            // [issue #115] Games.
            AchievementMetric.GamePlays => "Play " + remaining + " more game session" + (remaining == 1 ? "" : "s"),
            AchievementMetric.GamePlayHours => "Play " + remaining + " more hour" + (remaining == 1 ? "" : "s"),
            AchievementMetric.GameHours => "Play " + remaining + " more hour" + (remaining == 1 ? "" : "s") + " of this game",
            AchievementMetric.UniqueGamesPlayed => "Play " + remaining + " new game" + (remaining == 1 ? "" : "s"),
            AchievementMetric.UniqueGamePlatforms => "Play on " + remaining + " new platform" + (remaining == 1 ? "" : "s"),
            AchievementMetric.GamePlatformGames => "Play " + remaining + " more game" + (remaining == 1 ? "" : "s") + " on this platform",
            AchievementMetric.GameStudioGames => "Play " + remaining + " more game" + (remaining == 1 ? "" : "s") + " from this studio",
            _ => remaining + " more needed"
        };
    }

    public void RecordCompareHistory(string userIdA, string userIdB)
    {
        userIdA = NormalizeUserId(userIdA);
        userIdB = NormalizeUserId(userIdB);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userIdA, out var profileA)) return;
            if (!_userProfiles.TryGetValue(userIdB, out var profileB)) return;

            profileA.CompareHistory.RemoveAll(e => e.OtherUserId.Equals(userIdB, StringComparison.OrdinalIgnoreCase));
            profileA.CompareHistory.Insert(0, new CompareHistoryEntry
            {
                OtherUserId = userIdB,
                OtherUserName = ResolveUserName(userIdB),
                At = DateTimeOffset.UtcNow
            });
            if (profileA.CompareHistory.Count > 10) profileA.CompareHistory = profileA.CompareHistory.Take(10).ToList();
            Save();
        }
    }

    public List<CompareHistoryEntry> GetCompareHistory(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            return _userProfiles.TryGetValue(userId, out var profile)
                ? profile.CompareHistory.ToList()
                : new List<CompareHistoryEntry>();
        }
    }

    public UserNotificationPreferences GetUserPreferences(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new UserNotificationPreferences();
            return profile.Preferences;
        }
    }

    public void SaveUserPreferences(string userId, UserNotificationPreferences prefs)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            profile.Preferences = prefs ?? new UserNotificationPreferences();
            profile.Preferences.ToastPlaybackMuteDefaultMigrated = true;
            profile.Preferences.ToastPositionDefaultMigrated = true;
            Save();
        }
    }

    public object RecordCoWatch(string itemId, string userIdA, string userIdB)
    {
        userIdA = NormalizeUserId(userIdA);
        userIdB = NormalizeUserId(userIdB);
        lock (_lock)
        {
            var a = GetOrCreateProfile(userIdA);
            var b = GetOrCreateProfile(userIdB);
            if (!a.Preferences.EnableCoWatchBonus || !b.Preferences.EnableCoWatchBonus)
                return new { Success = false };
            var bonus = 20;
            a.ScoreBank += bonus;
            b.ScoreBank += bonus;
            Save();
            _auditLog?.Log(userIdA, ResolveUserName(userIdA), "co-watch", "with " + ResolveUserName(userIdB) + " (+" + bonus + " bank)");
            _auditLog?.Log(userIdB, ResolveUserName(userIdB), "co-watch", "with " + ResolveUserName(userIdA) + " (+" + bonus + " bank)");
            return new { Success = true, Bonus = bonus };
        }
    }

    public object GetBadgeEtas(string userId, int limit = 20)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile))
                return new { Etas = Array.Empty<object>() };

            EvaluateBadges(profile, userId, silent: true);
            var c = profile.Counters;
            var daysActive = CalendarDaysSinceFirstWatch(c);

            var perDay = new Dictionary<AchievementMetric, double>
            {
                [AchievementMetric.TotalItemsWatched] = (double)c.TotalItemsWatched / daysActive,
                [AchievementMetric.MoviesWatched] = (double)c.MoviesWatched / daysActive,
                [AchievementMetric.SeriesCompleted] = (double)c.SeriesCompleted / daysActive,
                [AchievementMetric.LateNightSessions] = (double)c.LateNightSessions / daysActive,
                [AchievementMetric.EarlyMorningSessions] = (double)c.EarlyMorningSessions / daysActive,
                [AchievementMetric.WeekendSessions] = (double)c.WeekendSessions / daysActive,
                [AchievementMetric.DaysWatched] = 1.0,
                [AchievementMetric.DaysLoggedIn] = (double)c.DaysLoggedIn / Math.Max(1, daysActive),
                [AchievementMetric.TotalMinutesWatched] = (double)c.TotalMinutesWatched / daysActive,
                [AchievementMetric.RewatchCount] = (double)c.RewatchCount / daysActive
            };

            var unlockedDefs = GetActiveDefinitions().ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);
            var etas = new List<object>();

            foreach (var badge in profile.Badges.Where(b => !b.Unlocked && IsBadgeEnabled(b.Id)))
            {
                if (!unlockedDefs.TryGetValue(badge.Id, out var def)) continue;
                var remaining = def.TargetValue - badge.CurrentValue;
                if (remaining <= 0) continue;

                int? daysRemaining = null;
                if (perDay.TryGetValue(def.Metric, out var rate) && rate > 0)
                {
                    daysRemaining = (int)Math.Ceiling(remaining / rate);
                    if (daysRemaining > 9999) daysRemaining = 9999;
                }

                etas.Add(new
                {
                    BadgeId = badge.Id,
                    Title = badge.Title,
                    Current = badge.CurrentValue,
                    Target = def.TargetValue,
                    DaysRemaining = daysRemaining,
                    Velocity = perDay.TryGetValue(def.Metric, out var v) ? v : (double?)null
                });
            }

            return new { Etas = etas };
        }
    }

    public object GetYearlyWrapped(string userId, int year)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile))
                return new { Year = year, Empty = true };

            var c = profile.Counters;
            var prefix = year + "-";

            int moviesInYear = 0, episodesInYear = 0, daysActiveInYear = 0, latestMaxInDay = 0;
            string? topDay = null;
            var dayTotals = new Dictionary<string, int>();
            var monthTotals = new Dictionary<int, int>();
            var dowTotals = new Dictionary<int, int>();

            foreach (var kvp in c.MoviesByDate)
            {
                if (!kvp.Key.StartsWith(prefix)) continue;
                moviesInYear += kvp.Value;
                dayTotals.TryGetValue(kvp.Key, out var dt);
                dayTotals[kvp.Key] = dt + kvp.Value;
            }
            foreach (var kvp in c.EpisodesByDate)
            {
                if (!kvp.Key.StartsWith(prefix)) continue;
                episodesInYear += kvp.Value;
                dayTotals.TryGetValue(kvp.Key, out var dt);
                dayTotals[kvp.Key] = dt + kvp.Value;
            }

            foreach (var kvp in dayTotals)
            {
                if (kvp.Value > latestMaxInDay) { latestMaxInDay = kvp.Value; topDay = kvp.Key; }
                if (DateOnly.TryParse(kvp.Key, out var d))
                {
                    monthTotals.TryGetValue(d.Month, out var m);
                    monthTotals[d.Month] = m + kvp.Value;
                    dowTotals.TryGetValue((int)d.DayOfWeek, out var dw);
                    dowTotals[(int)d.DayOfWeek] = dw + kvp.Value;
                }
            }

            daysActiveInYear = c.WatchDates.Count(d => d.StartsWith(prefix));

            var topMonth = monthTotals.OrderByDescending(kvp => kvp.Value).FirstOrDefault();
            var topDow = dowTotals.OrderByDescending(kvp => kvp.Value).FirstOrDefault();
            var monthNames = new[] { "", "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };
            var dowNames = new[] { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

            // Profiles from before the per-year tallies have none until the
            // next history scan. Empty lists then, not lifetime totals
            // presented as this year's.
            var topGenres = TopForYear(c.GenreItemCountsByYear, year);
            var topDirectors = TopForYear(c.DirectorItemCountsByYear, year);
            var topActors = TopForYear(c.ActorItemCountsByYear, year);
            var minutesInYear = c.MinutesByDate
                .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Sum(kvp => (long)kvp.Value);

            return new
            {
                Year = year,
                Empty = (moviesInYear + episodesInYear) == 0,
                MoviesWatched = moviesInYear,
                EpisodesWatched = episodesInYear,
                TotalItemsWatched = moviesInYear + episodesInYear,
                ActiveDays = daysActiveInYear,
                BiggestDay = topDay,
                BiggestDayCount = latestMaxInDay,
                TopMonth = topMonth.Key > 0 ? monthNames[topMonth.Key] : null,
                TopMonthCount = topMonth.Value,
                TopDayOfWeek = topDow.Key >= 0 && topDow.Key < dowNames.Length ? dowNames[topDow.Key] : null,
                TopDayOfWeekCount = topDow.Value,
                TopGenres = topGenres,
                TopDirectors = topDirectors,
                TopActors = topActors,
                BestStreak = c.BestWatchStreak,
                TotalHoursWatched = minutesInYear / 60
            };
        }
    }

    private static string YearPrefix(int year)
        => year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "|";

    private static List<object> TopForYear(Dictionary<string, int> counts, int year)
    {
        var prefix = YearPrefix(year);
        return counts
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .Select(kv => (object)new { Name = kv.Key[prefix.Length..], Count = kv.Value })
            .ToList();
    }

    // Past maxPerYear names, keeps that year's keepPerYear most watched: the
    // same cap the lifetime director and actor tallies have.
    private static void CountForYear(
        Dictionary<string, int> counts, string prefix, IEnumerable<string>? names, int maxPerYear, int keepPerYear)
    {
        if (names is null) return;

        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var key = prefix + name.Trim();
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
        }

        if (counts.Count <= maxPerYear) return;
        var ofYear = counts.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (ofYear.Count <= maxPerYear) return;
        foreach (var kv in ofYear.OrderByDescending(kv => kv.Value).Skip(keepPerYear))
        {
            counts.Remove(kv.Key);
        }
    }

    public Dictionary<int, int> GetWatchHourClock(string userId)
    {
        userId = NormalizeUserId(userId);
        var result = new Dictionary<int, int>();
        for (var h = 0; h < 24; h++) result[h] = 0;
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return result;
            var c = profile.Counters;
            // We don't store per-hour data directly; approximate using LateNight (23-5),
            // EarlyMorning (5-9), evening, etc. distributed across known windows.
            var totalKnown = c.LateNightSessions + c.EarlyMorningSessions + c.WeekendSessions;
            // Late night spread across 23, 0, 1, 2, 3, 4
            var lnHours = new[] { 23, 0, 1, 2, 3, 4 };
            foreach (var h in lnHours) result[h] += c.LateNightSessions / lnHours.Length;
            // Early morning spread across 5, 6, 7, 8
            var emHours = new[] { 5, 6, 7, 8 };
            foreach (var h in emHours) result[h] += c.EarlyMorningSessions / emHours.Length;
            // Other items distributed proportionally to remaining hours (9-22) using prime time weight
            var remaining = Math.Max(0, c.TotalItemsWatched - c.LateNightSessions - c.EarlyMorningSessions);
            var primeWeights = new int[] { 1, 1, 1, 1, 1, 1, 2, 3, 4, 5, 5, 4, 3, 2 }; // 9..22
            var weightSum = 0; foreach (var w in primeWeights) weightSum += w;
            for (var i = 0; i < primeWeights.Length; i++)
            {
                var hour = 9 + i;
                result[hour] += (int)Math.Round((double)remaining * primeWeights[i] / weightSum);
            }
            return result;
        }
    }

    public object PinBadge(string userId, string badgeId, bool pinned)
    {
        userId = NormalizeUserId(userId);
        // Reject obviously bogus badge ids. A legitimate id fits in ~80 chars
        // and contains only safe chars (letters / digits / dash / underscore).
        if (string.IsNullOrWhiteSpace(badgeId) || badgeId.Length > 128)
        {
            return new { Success = false, Message = "Invalid badge id." };
        }
        foreach (var ch in badgeId)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                return new { Success = false, Message = "Invalid badge id." };
            }
        }
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            if (pinned)
            {
                // Only allow pinning badges that actually exist on the user's
                // profile — prevents attackers from bloating the pinned list
                // with arbitrary strings.
                var exists = profile.Badges.Any(b => string.Equals(b.Id, badgeId, StringComparison.OrdinalIgnoreCase));
                if (!exists) return new { Success = false, Message = "Badge not found." };
                // Cap total pinned entries to bound profile size.
                if (profile.PinnedBadgeIds.Count >= 50)
                {
                    return new { Success = false, Message = "Pin limit reached (50)." };
                }
                if (!profile.PinnedBadgeIds.Any(id => id.Equals(badgeId, StringComparison.OrdinalIgnoreCase)))
                {
                    profile.PinnedBadgeIds.Add(badgeId);
                }
            }
            else
            {
                profile.PinnedBadgeIds.RemoveAll(id => id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            }
            Save();
            return new { Success = true, Pinned = profile.PinnedBadgeIds };
        }
    }

    public object EquipTitle(string userId, string? badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            if (string.IsNullOrEmpty(badgeId))
            {
                profile.EquippedTitleBadgeId = null;
            }
            else
            {
                var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
                if (badge is null || !badge.Unlocked) return new { Success = false, Message = "Badge not unlocked." };
                profile.EquippedTitleBadgeId = badge.Id;
            }
            Save();
            return new { Success = true, EquippedTitleBadgeId = profile.EquippedTitleBadgeId };
        }
    }

    public object GetEquippedTitle(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return new { };
            if (string.IsNullOrEmpty(profile.EquippedTitleBadgeId)) return new { Title = (string?)null };
            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(profile.EquippedTitleBadgeId, StringComparison.OrdinalIgnoreCase));
            return new { Title = badge?.Title, Rarity = badge?.Rarity };
        }
    }

    public Dictionary<string, int> GetWatchCalendar(string userId, int days = 90)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var result = new Dictionary<string, int>();
            if (!_userProfiles.TryGetValue(userId, out var profile))
            {
                return result;
            }

            var c = profile.Counters;
            var cutoff = DateOnly.FromDateTime(DateTime.Today.AddDays(-days));

            foreach (var kvp in c.MoviesByDate)
            {
                if (!DateOnly.TryParse(kvp.Key, out var d) || d < cutoff) continue;
                result.TryGetValue(kvp.Key, out var cur);
                result[kvp.Key] = cur + kvp.Value;
            }

            foreach (var kvp in c.EpisodesByDate)
            {
                if (!DateOnly.TryParse(kvp.Key, out var d) || d < cutoff) continue;
                result.TryGetValue(kvp.Key, out var cur);
                result[kvp.Key] = cur + kvp.Value;
            }

            // Also include WatchDates that weren't captured in MoviesByDate/EpisodesByDate (legacy)
            foreach (var date in c.WatchDates)
            {
                if (!DateOnly.TryParse(date, out var d) || d < cutoff) continue;
                if (!result.ContainsKey(date))
                {
                    result[date] = 1;
                }
            }

            return result;
        }
    }

    public int EvaluateAllProfiles()
    {
        lock (_lock)
        {
            var count = 0;
            // Startup unlocks get stamped to the Unix epoch (1970). Any client
            // polling `/unlocks-since?since=<lastSeen>` will have a `since`
            // cutoff far newer than 1970, so these backfill unlocks are
            // *always* excluded from the toast stream. This prevents the
            // update-cascade bug: on a plugin update, a newly-added badge
            // definition whose counters already exceed its threshold legit
            // unlocks, but we don't want every one of those to pop a toast
            // at the user. They'll see the new state on the badges page;
            // toasts are reserved for unlocks that happen *while playing*.
            var stamp = DateTimeOffset.UnixEpoch;
            foreach (var profile in _userProfiles.Values.ToList())
            {
                try
                {
                    SyncDefinitions(profile, profile.UserId);
                    EvaluateBadges(profile, profile.UserId, silent: true, unlockTimestamp: stamp);
                    count++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[AchievementBadges] EvaluateAll failed for user {UserId}", profile.UserId);
                }
            }
            Save();
            _logger.LogInformation("[AchievementBadges] Re-evaluated {Count} user profiles on startup.", count);
            return count;
        }
    }

    public UserAchievementProfile? PeekProfile(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            return _userProfiles.TryGetValue(userId, out var profile) ? profile : null;
        }
    }

    // Public accessor for services that need to create-on-demand (e.g. friend
    // list, which adds a follower to a user that may not yet have a profile).
    public UserAchievementProfile GetOrCreateProfileDirect(string userId)
    {
        lock (_lock)
        {
            return GetOrCreateProfile(userId);
        }
    }

    // v2.0: snapshot of all known profiles. Used by admin backfill tools
    // (one-shot milestone re-check across all users after a release).
    public IReadOnlyList<UserAchievementProfile> EnumerateAllProfiles()
    {
        lock (_lock)
        {
            return _userProfiles.Values.ToList();
        }
    }

    public void SaveProfileDirect(UserAchievementProfile profile)
    {
        lock (_lock)
        {
            _userProfiles[NormalizeUserId(profile.UserId)] = profile;
            Save();
        }
    }

    // [issue #24] Remove a deleted custom badge's earned + equipped records
    // from every user profile. The evaluator persists each custom badge into a
    // user's profile.Badges (keyed by the badge Id) when it's first seen /
    // unlocked; deleting only the sidecar definition previously left those
    // per-user copies behind, so users kept seeing badges the admin had
    // removed. Called by the custom-badge delete endpoint AFTER the definition
    // is removed from the store (so re-evaluation can't resurrect it). Returns
    // the number of profiles changed.
    public int PurgeCustomBadge(string badgeId)
    {
        if (string.IsNullOrWhiteSpace(badgeId))
        {
            return 0;
        }

        var affected = 0;
        lock (_lock)
        {
            foreach (var profile in _userProfiles.Values)
            {
                var changed = profile.Badges.RemoveAll(
                    b => string.Equals(b.Id, badgeId, StringComparison.OrdinalIgnoreCase)) > 0;

                changed |= profile.EquippedBadgeIds.RemoveAll(
                    id => string.Equals(id, badgeId, StringComparison.OrdinalIgnoreCase)) > 0;

                if (string.Equals(profile.EquippedTitleBadgeId, badgeId, StringComparison.OrdinalIgnoreCase))
                {
                    profile.EquippedTitleBadgeId = null;
                    changed = true;
                }

                if (changed)
                {
                    affected++;
                }
            }

            if (affected > 0)
            {
                Save();
            }
        }

        return affected;
    }

    // [issue #24] One-time migration that folds legacy admin-defined custom
    // badges out of PluginConfiguration.CustomBadges (the old flat
    // AchievementDefinition store the visual builder used to POST to) and into
    // the sidecar CustomBadgeService store that the management list/delete UI
    // reads. Before this, badges created via the visual builder landed in a
    // store the list couldn't see or delete — the reporter's "custom badges
    // won't fully delete". Ids are PRESERVED so any earned copies already in
    // user profiles stay linked to the migrated definition. Naturally
    // idempotent: config.CustomBadges is cleared on success, so a later boot
    // finds nothing to migrate. Best-effort per badge — one malformed legacy
    // definition can't abort the whole migration.
    public int MigrateLegacyConfigCustomBadges()
    {
        if (_customBadges is null)
        {
            return 0;
        }

        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        var legacy = config?.CustomBadges;
        if (plugin is null || config is null || legacy is null || legacy.Count == 0)
        {
            return 0;
        }

        var migrated = 0;
        foreach (var def in legacy)
        {
            if (def is null || string.IsNullOrWhiteSpace(def.Id) || string.IsNullOrWhiteSpace(def.Title))
            {
                continue;
            }

            try
            {
                _customBadges.Upsert(new Models.CustomBadge
                {
                    Id = def.Id, // preserve so earned profile copies stay linked
                    Name = def.Title,
                    Description = def.Description,
                    Rarity = string.IsNullOrWhiteSpace(def.Rarity) ? "Common" : def.Rarity,
                    IconUrl = string.IsNullOrWhiteSpace(def.Icon) ? string.Empty : def.Icon,
                    Media = def.Media,
                    Enabled = true,
                    TimeWindow = def.TimeWindow,
                    Criteria = new Models.CustomBadgeCriteria
                    {
                        Metric = def.Metric,
                        Threshold = Math.Max(1, def.TargetValue),
                        MetricParameter = string.IsNullOrWhiteSpace(def.MetricParameter) ? null : def.MetricParameter,
                    },
                });
                migrated++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AchievementBadges] Failed to migrate legacy custom badge {Id} ({Title}); leaving it in place.", def.Id, def.Title);
            }
        }

        // Only clear the legacy store once every convertible badge moved across.
        // If some failed to migrate we keep the whole legacy list so the admin
        // doesn't silently lose definitions; they can be retried next boot.
        var convertible = legacy.Count(d => d is not null && !string.IsNullOrWhiteSpace(d.Id) && !string.IsNullOrWhiteSpace(d.Title));
        if (migrated > 0 && migrated == convertible)
        {
            config.CustomBadges = new List<AchievementDefinition>();
            plugin.UpdateConfiguration(config);
            _logger.LogInformation("[AchievementBadges] Migrated {Count} legacy custom badge(s) into the sidecar store and cleared the legacy config list.", migrated);
        }
        else if (migrated > 0)
        {
            _logger.LogWarning("[AchievementBadges] Migrated {Migrated}/{Convertible} legacy custom badges; kept the legacy list for a retry next boot.", migrated, convertible);
        }

        return migrated;
    }

    public object PrestigeReset(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var currentScore = AchievementScoreHelper.GetTotalUnlockedScore(profile.Badges.Where(b => IsBadgeEnabled(b.Id)));
            if (currentScore < 12000)
            {
                return new { Success = false, Message = "You need at least 12000 score (Legend rank) to prestige." };
            }

            profile.PrestigeLevel++;
            profile.LifetimeScore += currentScore;
            profile.ScoreBank = Math.Max(profile.ScoreBank, 0);

            // Reset counters + badges but preserve prestige/lifetime/bank/bought
            profile.Counters = new UserAchievementCounters();
            profile.Badges = GetActiveDefinitions().Select(def => CreateBadgeFromDefinition(def, userId)).ToList();
            profile.EquippedBadgeIds = new List<string>();
            profile.BoughtBadgeIds = new List<string>();

            Save();
            return new { Success = true, PrestigeLevel = profile.PrestigeLevel, LifetimeScore = profile.LifetimeScore };
        }
    }

    public object SpendScoreForBadge(string userId, string badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var def = GetActiveDefinitions().FirstOrDefault(d => d.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            if (def is null) return new { Success = false, Message = "Badge not found." };

            var cost = GetPurchaseCost(def.Rarity);
            if (profile.ScoreBank < cost)
            {
                return new { Success = false, Message = $"Not enough score bank. Need {cost}, have {profile.ScoreBank}." };
            }

            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            if (badge is null || badge.Unlocked)
            {
                return new { Success = false, Message = "Already unlocked or missing." };
            }

            profile.ScoreBank -= cost;
            badge.Unlocked = true;
            badge.UnlockedAt = DateTimeOffset.UtcNow;
            badge.CurrentValue = badge.TargetValue;
            profile.BoughtBadgeIds.Add(badge.Id);
            Save();
            return new { Success = true, Cost = cost, RemainingBank = profile.ScoreBank };
        }
    }

    public object GiftScore(string fromUserId, string toUserId, int amount)
    {
        if (amount <= 0) return new { Success = false, Message = "Amount must be positive." };
        fromUserId = NormalizeUserId(fromUserId);
        toUserId = NormalizeUserId(toUserId);
        if (fromUserId == toUserId) return new { Success = false, Message = "Can't gift to yourself." };

        lock (_lock)
        {
            var from = GetOrCreateProfile(fromUserId);
            var to = GetOrCreateProfile(toUserId);
            if (from.ScoreBank < amount) return new { Success = false, Message = "Insufficient score bank." };

            from.ScoreBank -= amount;
            to.ScoreBank += amount;
            Save();
            return new { Success = true, FromRemaining = from.ScoreBank, ToBalance = to.ScoreBank };
        }
    }

    public object ExportProfile(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            return _userProfiles.TryGetValue(userId, out var profile)
                ? (object)profile
                : new { };
        }
    }

    public void ImportProfile(string userId, UserAchievementProfile profile)
    {
        userId = NormalizeUserId(userId);
        if (profile is null) return;
        profile.UserId = userId;
        lock (_lock)
        {
            _userProfiles[userId] = profile;
            SyncDefinitions(profile, userId);
            EvaluateBadges(profile, userId);
            Save();
        }
    }

    public void ResetBadge(string userId, string badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            if (badge is null) return;
            badge.Unlocked = false;
            badge.UnlockedAt = null;
            badge.CurrentValue = 0;
            profile.EquippedBadgeIds.RemoveAll(id => id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            profile.BoughtBadgeIds.RemoveAll(id => id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            Save();
        }
    }

    public void InjectCounters(string userId, Dictionary<string, long> updates)
    {
        if (updates is null) return;
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var c = profile.Counters;
            foreach (var kvp in updates)
            {
                switch (kvp.Key)
                {
                    case nameof(c.TotalItemsWatched): c.TotalItemsWatched = (int)kvp.Value; break;
                    case nameof(c.MoviesWatched): c.MoviesWatched = (int)kvp.Value; break;
                    case nameof(c.SeriesCompleted): c.SeriesCompleted = (int)kvp.Value; break;
                    case nameof(c.LateNightSessions): c.LateNightSessions = (int)kvp.Value; break;
                    case nameof(c.EarlyMorningSessions): c.EarlyMorningSessions = (int)kvp.Value; break;
                    case nameof(c.WeekendSessions): c.WeekendSessions = (int)kvp.Value; break;
                    case nameof(c.BestWatchStreak): c.BestWatchStreak = (int)kvp.Value; break;
                    case nameof(c.TotalMinutesWatched): c.TotalMinutesWatched = kvp.Value; break;
                    case nameof(c.LongestItemMinutes): c.LongestItemMinutes = (int)kvp.Value; break;
                    case nameof(c.ShortItemsWatched): c.ShortItemsWatched = (int)kvp.Value; break;
                    case nameof(c.RewatchCount): c.RewatchCount = (int)kvp.Value; break;
                    case nameof(c.LongSeriesCompleted): c.LongSeriesCompleted = (int)kvp.Value; break;
                    case nameof(c.VeryLongSeriesCompleted): c.VeryLongSeriesCompleted = (int)kvp.Value; break;
                    case nameof(c.BestLoginStreak): c.BestLoginStreak = (int)kvp.Value; break;
                }
            }
            EvaluateBadges(profile, userId);
            Save();
        }
    }

    private static int GetPurchaseCost(string? rarity)
    {
        return (rarity ?? string.Empty).ToLowerInvariant() switch
        {
            "common" => 150,
            "uncommon" => 300,
            "rare" => 600,
            "epic" => 1200,
            "legendary" => 2500,
            "mythic" => 5000,
            _ => 400
        };
    }

    public void UpdateLibraryCompletionPercents(string userId, Dictionary<string, int> percents)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            profile.Counters.LibraryCompletionPercents = percents ?? new Dictionary<string, int>();
            EvaluateBadges(profile, userId);
            Save();
        }
    }

    /// <summary>
    /// [issue #79] Replaces the per-artist discography percentages. Same
    /// contract as the library one above: computed elsewhere from the library,
    /// written here in one shot, badges re-evaluated immediately.
    /// </summary>
    public void UpdateArtistCompletionPercents(string userId, Dictionary<string, int> percents)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            profile.Counters.ArtistCompletionPercents = percents ?? new Dictionary<string, int>();
            EvaluateBadges(profile, userId);
            Save();
        }
    }

    /// <summary>
    /// Merge variant for the live playback path, which recomputes only the
    /// artists of the track that just finished. Replace semantics there would
    /// wipe every other artist's percentage on each play; only the full scan,
    /// which recomputes everyone, may replace.
    /// </summary>
    public void MergeArtistCompletionPercents(string userId, Dictionary<string, int> percents)
    {
        if (percents is null || percents.Count == 0)
        {
            return;
        }

        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            foreach (var kv in percents)
            {
                profile.Counters.ArtistCompletionPercents[kv.Key] = kv.Value;
            }

            EvaluateBadges(profile, userId);
            Save();
        }
    }

    /// <summary>
    /// [issue #107] Merge variant for the live path, which recomputes only the
    /// targets containing the item whose played flag just changed. Replace
    /// semantics here would wipe every other target's progress on each play,
    /// which is the defect fixed for artists in 3c23df4.
    /// </summary>
    public void MergeContainerCompletionPercents(string userId, Dictionary<string, int> percents)
    {
        MergeTargetMap(userId, percents, static c => c.ContainerCompletionPercents);
    }

    /// <summary>
    /// [issue #107] Same merge contract as the container map above.
    /// </summary>
    public void MergeItemPlayCounts(string userId, Dictionary<string, int> counts)
    {
        MergeTargetMap(userId, counts, static c => c.ItemPlayCounts);
    }

    private void MergeTargetMap(
        string userId,
        Dictionary<string, int> values,
        Func<UserAchievementCounters, Dictionary<string, int>> selector)
    {
        if (values is null || values.Count == 0)
        {
            return;
        }

        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var map = selector(profile.Counters);
            foreach (var kv in values)
            {
                map[kv.Key] = kv.Value;
            }

            EvaluateBadges(profile, userId);
            Save();
        }
    }

    public void RegisterLogin(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var key = today.ToString("yyyy-MM-dd");

            profile.Counters.LoginDates.Add(key);

            var streak = profile.Counters.CurrentLoginStreak;
            if (streak > profile.Counters.BestLoginStreak)
            {
                profile.Counters.BestLoginStreak = streak;
            }

            profile.Counters.LastLoginDate = today;
            EvaluateBadges(profile, userId);
            Save();
        }
    }

    public List<AchievementDefinition> GetActiveDefinitions()
    {
        var all = new List<AchievementDefinition>(AchievementDefinitions.All);

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return all;
        }

        foreach (var custom in config.CustomBadges ?? new())
        {
            if (string.IsNullOrWhiteSpace(custom.Id)) continue;
            custom.IsCustom = true;
            all.Add(custom);
        }

        var now = DateTimeOffset.Now;
        foreach (var challenge in config.Challenges ?? new())
        {
            if (string.IsNullOrWhiteSpace(challenge.Id)) continue;
            challenge.IsChallenge = true;
            var started = !challenge.ChallengeStart.HasValue || challenge.ChallengeStart.Value <= now;
            var notEnded = !challenge.ChallengeEnd.HasValue || challenge.ChallengeEnd.Value >= now;
            if (started && notEnded)
            {
                all.Add(challenge);
            }
            else if (!notEnded)
            {
                // Keep ended challenges visible so users who earned them keep the badge.
                all.Add(challenge);
            }
        }

        return all;
    }

    public List<AchievementBadge> GetBadgesForUser(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);
            Save();
            return GetEnabledBadgeClones(profile);
        }
    }

    public List<AchievementBadge> GetAllBadgesForUserIncludingDisabled(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);
            Save();
            return profile.Badges.Select(CloneBadge).ToList();
        }
    }

    public AchievementBadge? GetBadge(string userId, string badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);

            if (!IsBadgeEnabled(badgeId))
            {
                return null;
            }

            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
            if (badge is null) return null;

            var clone = CloneBadge(badge);
            // Localize title/description for the user's language.
            Helpers.BadgeLocalizer.Localize(clone, profile.Preferences?.Language);

            // Apply spoiler mode and secret badge filtering (same as GetEnabledBadgeClones)
            var defsById = GetActiveDefinitions()
                .ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);
            var isSecret = defsById.TryGetValue(clone.Id, out var def) && def.IsSecret;
            var userSpoilerMode = profile.Preferences?.SpoilerMode ?? false;
            var adminForceSpoiler = Plugin.Instance?.Configuration?.ForceSpoilerMode ?? false;
            var spoilerMode = userSpoilerMode || adminForceSpoiler;
            var userExtremeSpoiler = profile.Preferences?.ExtremeSpoilerMode ?? false;
            var adminForceExtremeSpoiler = Plugin.Instance?.Configuration?.ForceExtremeSpoilerMode ?? false;
            var extremeSpoilerMode = userExtremeSpoiler || adminForceExtremeSpoiler;

            if (extremeSpoilerMode && !clone.Unlocked)
            {
                return null;
            }

            if (isSecret && !clone.Unlocked)
            {
                clone.Title = "???";
                clone.Description = "Hidden achievement — keep watching to discover it.";
                clone.Icon = "help";
            }
            else if (spoilerMode && !clone.Unlocked)
            {
                clone.Description = "???";
            }

            return clone;
        }
    }

    public List<AchievementBadge> GetEquippedBadges(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);

            // Localize titles/descriptions to the user's preferred language
            // (the rest of the badge-fetch endpoints go through GetEnabledBadgeClones
            // which already calls BadgeLocalizer, but GetEquippedBadges was
            // shipping raw English text — so changing language in settings
            // would flip all UI strings to French/Portuguese/etc. but the
            // equipped-badges row would stay English until next unlock).
            var lang = profile.Preferences?.Language;
            var equipped = profile.EquippedBadgeIds
                .Where(IsBadgeEnabled)
                .Select(id => profile.Badges.FirstOrDefault(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                .Where(b => b is not null)
                .Select(b =>
                {
                    var clone = CloneBadge(b!);
                    Helpers.BadgeLocalizer.Localize(clone, lang);
                    return clone;
                })
                .ToList();

            return equipped;
        }
    }

    public bool EquipBadge(string userId, string badgeId, out string message)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);

            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));

            if (badge is null)
            {
                message = "Badge not found.";
                return false;
            }

            if (!badge.Unlocked)
            {
                message = "Only unlocked badges can be equipped.";
                return false;
            }

            if (profile.EquippedBadgeIds.Any(x => x.Equals(badgeId, StringComparison.OrdinalIgnoreCase)))
            {
                message = "Badge is already equipped.";
                return true;
            }

            var config = Plugin.Instance?.Configuration;
            var serverMax = config?.MaxEquippedBadges ?? 5;
            var userSlots = Math.Clamp(profile.Preferences?.EquippedBadgeSlots ?? 5, 1, 10);
            var effectiveMax = Math.Min(userSlots, serverMax);

            if (profile.EquippedBadgeIds.Count >= effectiveMax)
            {
                message = $"You can only equip up to {effectiveMax} badges.";
                return false;
            }

            profile.EquippedBadgeIds.Add(badge.Id);
            Save();

            _logger.LogInformation("Equipped badge {BadgeId} for user {UserId}", badgeId, userId);

            message = "Badge equipped.";
            return true;
        }
    }

    public bool UnequipBadge(string userId, string badgeId, out string message)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);

            var removed = profile.EquippedBadgeIds.RemoveAll(x => x.Equals(badgeId, StringComparison.OrdinalIgnoreCase));

            if (removed == 0)
            {
                message = "Badge was not equipped.";
                return false;
            }

            Save();

            _logger.LogInformation("Unequipped badge {BadgeId} for user {UserId}", badgeId, userId);

            message = "Badge unequipped.";
            return true;
        }
    }

    public AchievementBadge? UpdateProgress(string userId, string badgeId, int amount)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));

            if (badge is null)
            {
                return null;
            }

            if (!badge.Unlocked)
            {
                badge.CurrentValue = Math.Clamp(badge.CurrentValue + amount, 0, badge.TargetValue);

                if (badge.CurrentValue >= badge.TargetValue)
                {
                    badge.CurrentValue = badge.TargetValue;
                    badge.Unlocked = true;
                    badge.UnlockedAt = DateTimeOffset.UtcNow;
                    _logger.LogInformation("Unlocked badge {BadgeId} for user {UserId}", badgeId, userId);
                }

                Save();

                _logger.LogInformation(
                    "Updated badge {BadgeId} for user {UserId}: {Current}/{Target}",
                    badgeId,
                    userId,
                    badge.CurrentValue,
                    badge.TargetValue);
            }

            return CloneBadge(badge);
        }
    }

    public AchievementBadge? UnlockBadge(string userId, string badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));

            if (badge is null)
            {
                return null;
            }

            if (!badge.Unlocked)
            {
                badge.Unlocked = true;
                badge.UnlockedAt = DateTimeOffset.UtcNow;
                badge.CurrentValue = badge.TargetValue;
                Save();
                _logger.LogInformation("Force unlocked badge {BadgeId} for user {UserId}", badgeId, userId);
            }

            return CloneBadge(badge);
        }
    }

    // v1.9.8 — Admin-initiated badge revoke. Use case: a user was found to
    // have gamed the system before the integrity fixes; admin clicks Revoke
    // in the audit log row and the badge gets un-awarded. We reset Unlocked
    // + CurrentValue but DO NOT decrement the underlying watch counters
    // (those are derived from real-or-fake playback records and the audit
    // log already pinpoints the suspect activity for further investigation).
    public AchievementBadge? RevokeBadge(string userId, string badgeId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(badgeId, StringComparison.OrdinalIgnoreCase));

            if (badge is null)
            {
                return null;
            }

            if (badge.Unlocked || badge.CurrentValue > 0)
            {
                badge.Unlocked = false;
                badge.UnlockedAt = null;
                badge.CurrentValue = 0;
                // Also un-equip if it was equipped — a revoked badge should
                // not stay visible in the user's showcase.
                profile.EquippedBadgeIds.RemoveAll(x => x.Equals(badgeId, StringComparison.OrdinalIgnoreCase));
                Save();
                _logger.LogInformation("Revoked badge {BadgeId} for user {UserId}", badgeId, userId);
            }

            return CloneBadge(badge);
        }
    }

    public List<AchievementBadge> ResetBadgesForUser(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            _userProfiles.TryGetValue(userId, out var previous);

            var profile = CreateProfile(userId);
            if (previous is not null)
            {
                PreserveNonDerivedState(previous, profile);
            }

            _userProfiles[userId] = profile;

            // [issue #45 button] The Tracearr ledger records which plays were
            // already counted, so a standalone sync cannot count them twice.
            // A reset wipes the counters those plays fed, so they genuinely
            // need crediting again: keeping the ledger here would leave the
            // user permanently missing them.
            _tracearrLedger?.Forget(userId);

            Save();
            _logger.LogInformation("Reset badges for user {UserId}", userId);
            return profile.Badges.Select(CloneBadge).ToList();
        }
    }

    /// <summary>
    /// Deep copies the current counters for a user, or null when the user has
    /// no profile yet. Taken by the backfill right before it resets a profile
    /// so the rebuilt counters can be floored at their pre scan values (fork
    /// companion to issue #48, see <see cref="CounterFloor"/>).
    /// </summary>
    public UserAchievementCounters? SnapshotCountersForUser(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile))
            {
                return null;
            }

            var json = JsonSerializer.Serialize(profile.Counters, _jsonOptions);
            return JsonSerializer.Deserialize<UserAchievementCounters>(json, _jsonOptions);
        }
    }

    /// <summary>
    /// Floors the user's counters at a snapshot taken before a rebuild, so a
    /// watch history scan can only move totals forward. Deliberately does not
    /// re evaluate badge unlocks here: unlocked badges already survive the
    /// reset, and still locked badges will unlock on the next genuine
    /// playback event that touches their counter.
    /// </summary>
    public void ApplyCounterFloor(string userId, UserAchievementCounters? previous)
    {
        if (previous is null)
        {
            return;
        }

        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile))
            {
                return;
            }

            CounterFloor.Apply(previous, profile.Counters);
            Save();
        }
    }

    /// <summary>
    /// Reads the user's current score bank, or zero when the user has no
    /// profile yet. Companion to <see cref="SnapshotCountersForUser"/>, taken
    /// by the backfill right before it resets a profile.
    /// </summary>
    public int SnapshotScoreBankForUser(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            return _userProfiles.TryGetValue(userId, out var profile) ? profile.ScoreBank : 0;
        }
    }

    /// <summary>
    /// Floors the user's score bank at a snapshot taken before a rebuild.
    /// <para>
    /// The bank is not derived from badges, so carrying unlocks over does not
    /// carry it: it accrues per watched item, which means a rebuild recomputes
    /// it from whatever playback the replay can still see. Media deleted since
    /// it was watched is invisible to that replay, so without a floor a scan
    /// quietly spends the user's balance for them, and a user whose watched
    /// media is all gone drops to zero while keeping every badge. That is the
    /// same loss window issue #48 closed for counters.
    /// </para>
    /// </summary>
    public void ApplyScoreBankFloor(string userId, int previousScoreBank)
    {
        if (previousScoreBank <= 0)
        {
            return;
        }

        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)
                || profile.ScoreBank >= previousScoreBank)
            {
                return;
            }

            profile.ScoreBank = previousScoreBank;
            Save();
        }
    }

    /// <summary>Keeps quest progress unchanged when a scan repairs its counters.</summary>
    public void RebaseQuestsAfterHistoryBackfill(string userId, UserAchievementCounters? previous)
    {
        if (previous is null) return;
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(userId, out var profile)) return;
            QuestService.RebaseAfterHistoryBackfill(profile, previous);
            Save();
        }
    }

    /// <summary>
    /// Carry over everything a watch-history rebuild cannot reconstruct.
    /// <para>
    /// The reset exists so the backfill can recompute counters from playback
    /// history. Counters are therefore left to be rebuilt, which is the point.
    /// Everything else in the profile was never derived from playback: the
    /// social graph, the shop inventory, the deliberate showcase, the user's
    /// settings. Dropping it turns a scan into silent data loss, and the loss
    /// is unrecoverable because the source it would be rebuilt from does not
    /// exist.
    /// </para>
    /// <para>
    /// Unlocks are carried over too. An unlock is a historical event, and
    /// media that has since been deleted from the library can never be
    /// counted again, so a rebuild would revoke badges the user genuinely
    /// earned. Admins who need to un-award a badge have <c>RevokeBadge</c>
    /// and the audit cleanup tool, which are explicit about it.
    /// </para>
    /// </summary>
    private static void PreserveNonDerivedState(UserAchievementProfile previous, UserAchievementProfile profile)
    {
        profile.Preferences = previous.Preferences;

        // These represent earned or purchased state, not a replayable counter.
        profile.LifetimeScore = previous.LifetimeScore;
        profile.LastPlaybackAt = previous.LastPlaybackAt;
        profile.ComboCount = previous.ComboCount;
        profile.BestComboCount = previous.BestComboCount;
        profile.ActiveXpBoostUntil = previous.ActiveXpBoostUntil;
        profile.DoubleCreditPending = previous.DoubleCreditPending;
        profile.LastLoginBonusDate = previous.LastLoginBonusDate;
        profile.CompletionMilestonesReached = new List<int>(previous.CompletionMilestonesReached);
        profile.DailyQuestId = previous.DailyQuestId;
        profile.DailyQuestDate = previous.DailyQuestDate;
        profile.DailyQuestCompleted = previous.DailyQuestCompleted;
        profile.DailyQuestStartValue = previous.DailyQuestStartValue;
        profile.WeeklyQuestId = previous.WeeklyQuestId;
        profile.WeeklyQuestWeek = previous.WeeklyQuestWeek;
        profile.WeeklyQuestCompleted = previous.WeeklyQuestCompleted;
        profile.WeeklyQuestStartValue = previous.WeeklyQuestStartValue;
        profile.DailyQuests = previous.DailyQuests.Select(CloneQuest).ToList();
        profile.WeeklyQuests = previous.WeeklyQuests.Select(CloneQuest).ToList();
        profile.DailyQuestRerollsUsed = previous.DailyQuestRerollsUsed;
        profile.DailyQuestRerollDate = previous.DailyQuestRerollDate;
        profile.WeeklyQuestRerollsUsed = previous.WeeklyQuestRerollsUsed;
        profile.WeeklyQuestRerollWeek = previous.WeeklyQuestRerollWeek;

        static QuestState CloneQuest(QuestState quest) => new()
        {
            Id = quest.Id, Period = quest.Period, Completed = quest.Completed, StartValue = quest.StartValue
        };

        // Deliberate presentation choices.
        profile.EquippedBadgeIds = new List<string>(previous.EquippedBadgeIds);
        profile.PinnedBadgeIds = new List<string>(previous.PinnedBadgeIds);
        profile.EquippedTitleBadgeId = previous.EquippedTitleBadgeId;
        profile.EquippedThemeId = previous.EquippedThemeId;
        profile.EquippedBadgeFrameId = previous.EquippedBadgeFrameId;
        profile.EquippedCustomTitleId = previous.EquippedCustomTitleId;
        profile.EquippedAvatarId = previous.EquippedAvatarId;
        profile.EquippedBackgroundId = previous.EquippedBackgroundId;
        profile.EquippedProfileBorderId = previous.EquippedProfileBorderId;

        // Purchases and prestige. Spending happened; it cannot be replayed.
        profile.OwnedCosmetics = new List<string>(previous.OwnedCosmetics);
        profile.BoughtBadgeIds = new List<string>(previous.BoughtBadgeIds);
        profile.PowerUpInventory = new Dictionary<string, int>(previous.PowerUpInventory);
        profile.LifetimeScoreSpent = previous.LifetimeScoreSpent;
        profile.StreakFreezesBanked = previous.StreakFreezesBanked;
        profile.PrestigeLevel = previous.PrestigeLevel;

        // Social graph. Nothing here comes from playback.
        profile.Friends = new List<string>(previous.Friends);
        profile.FriendRequestsSent = new List<string>(previous.FriendRequestsSent);
        profile.FriendRequestsReceived = new List<string>(previous.FriendRequestsReceived);
        profile.CompareHistory = new List<CompareHistoryEntry>(previous.CompareHistory);

        // Already-earned badges stay earned.
        var earned = previous.Badges
            .Where(b => b.Unlocked)
            .ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var badge in profile.Badges)
        {
            if (!earned.TryGetValue(badge.Id, out var before))
            {
                continue;
            }

            badge.Unlocked = true;
            badge.UnlockedAt = before.UnlockedAt;
            badge.UnlockDeviceId = before.UnlockDeviceId;
            badge.EarnSource = before.EarnSource;
        }
    }

    public List<AchievementBadge> RecordPlayback(
        string userId,
        bool isMovie = false,
        bool isEpisode = false,
        bool seriesCompleted = false,
        string? libraryName = null,
        DateTimeOffset? playedAt = null)
    {
        return RecordPlayback(new PlaybackContext
        {
            UserId = userId,
            IsMovie = isMovie,
            IsEpisode = isEpisode,
            SeriesCompleted = seriesCompleted,
            LibraryName = libraryName,
            PlayedAt = playedAt
        });
    }

    public List<AchievementBadge> RecordPlayback(PlaybackContext context)
    {
        var userId = NormalizeUserId(context.UserId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            var counters = profile.Counters;
            var replayingHistory = _backfillUserId.Value == userId;
            var timestamp = context.PlayedAt ?? DateTimeOffset.Now;
            var dayKey = timestamp.ToString("yyyy-MM-dd");
            var today = DateOnly.FromDateTime(timestamp.DateTime);

            // Rebuild calendar counters only from recorded dates. A missing
            // LastPlayedDate falls back to scan time and must not cluster old
            // plays into today (issue #27). The recompute tool audits awards;
            // it does not reconstruct these buckets from history.
            var skipDateCounters = context.Silent
                && (Plugin.Instance?.Configuration?.BackfillSkipTimeWindowedBadges ?? true)
                && (!context.PlayedAtIsReal || !context.PlayedAt.HasValue);

            // v2.0 - Consume pending Double Credit so this single playback
            // counts twice toward the main per-item counters. Multiplier is
            // 1 (normal) or 2 (DoubleCredit consumed).
            var creditMultiplier = replayingHistory ? 1 : (_powerUps?.ConsumeDoubleCreditIfPending(profile) ?? 1);

            counters.TotalItemsWatched += creditMultiplier;
            if (!skipDateCounters)
            {
                counters.WatchDates.Add(dayKey);

                if (counters.LastWatchDate == null)
                {
                    counters.LastWatchDate = today;
                }
                else
                {
                    var diff = today.DayNumber - counters.LastWatchDate.Value.DayNumber;

                    // v2.0.1 - Streak Freeze: consume one banked freeze per
                    // missed day (up to the number banked) and backfill the
                    // WatchDate for each so the streak math treats the gap as
                    // filled. Earlier versions only handled a 1-day gap which
                    // meant a 2+ day gap never consumed any freezes, leaving
                    // banked freezes appearing to "persist forever". Multi-day
                    // gaps now spend freezes one-per-day; if there aren't
                    // enough to cover the whole gap, freezes still get spent
                    // for the days they can cover (matches Duolingo's model).
                    if (!replayingHistory && diff >= 2)
                    {
                        var missedDays = diff - 1;
                        var consumed = 0;
                        while (consumed < missedDays
                               && _powerUps?.TryConsumeStreakFreeze(profile) == true)
                        {
                            counters.WatchDates.Add(
                                counters.LastWatchDate.Value
                                    .AddDays(consumed + 1)
                                    .ToString("yyyy-MM-dd"));
                            consumed++;
                        }
                    }

                    if (diff >= 1)
                    {
                        counters.LastWatchDate = today;
                    }
                }

                var currentStreak = GetCurrentWatchStreak(counters);
                if (currentStreak > counters.BestWatchStreak)
                {
                    counters.BestWatchStreak = currentStreak;
                }
            }

            if (!string.IsNullOrWhiteSpace(context.LibraryName))
            {
                counters.LibrariesVisited.Add(context.LibraryName.Trim());
            }

            if (context.IsMovie)
            {
                counters.MoviesWatched += creditMultiplier;

                if (!skipDateCounters)
                {
                    if (!counters.MoviesByDate.ContainsKey(dayKey))
                    {
                        counters.MoviesByDate[dayKey] = 0;
                    }

                    counters.MoviesByDate[dayKey] += creditMultiplier;
                }
            }

            if (context.IsEpisode && !skipDateCounters)
            {
                if (!counters.EpisodesByDate.ContainsKey(dayKey))
                {
                    counters.EpisodesByDate[dayKey] = 0;
                }

                counters.EpisodesByDate[dayKey] += creditMultiplier;
            }

            // ── v2.1.0 "Open Library" — Music / Audiobook / Book increments ──
            // Routes per PluginConfiguration.AudiobookCounting:
            //   BooksOnly  → audiobook = book progress only
            //   MusicOnly  → audiobook = music progress only
            //   Both       → audiobook bumps both music + book counters
            // Decade is computed from ProductionYear if available
            // (defensive — some music files have no year metadata).
            var audiobookPolicy = Plugin.Instance?.Configuration?.AudiobookCounting
                ?? Configuration.AudiobookCounting.BooksOnly;
            var creditAsMusic = context.IsMusic
                || (context.IsAudiobook && audiobookPolicy != Configuration.AudiobookCounting.BooksOnly);
            var creditAsBook = context.IsBook
                || (context.IsAudiobook && audiobookPolicy != Configuration.AudiobookCounting.MusicOnly);

            if (creditAsMusic)
            {
                counters.MusicPlays += creditMultiplier;
                var listenSec = (context.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond;
                counters.MusicListeningSeconds += listenSec * creditMultiplier;

                if (!string.IsNullOrWhiteSpace(context.Album))
                    counters.MusicAlbumsListened.Add(context.Album.Trim());

                // Prefer AlbumArtists (canonical) then fall back to track Artists
                foreach (var a in context.AlbumArtists ?? context.Artists ?? Array.Empty<string>())
                    if (!string.IsNullOrWhiteSpace(a))
                        counters.MusicArtistsListened.Add(a.Trim());

                foreach (var g in context.Genres ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(g)) continue;
                    var gt = g.Trim();
                    counters.MusicGenresListened.Add(gt);
                    // [issue #24] Per-genre play count + listening seconds so
                    // genre-specific music badges ("play 50 disco tracks") can
                    // actually filter, instead of the distinct-genre set only.
                    counters.MusicGenrePlayCounts.TryGetValue(gt, out var gPlays);
                    counters.MusicGenrePlayCounts[gt] = gPlays + creditMultiplier;
                    counters.MusicGenreListeningSeconds.TryGetValue(gt, out var gSecs);
                    counters.MusicGenreListeningSeconds[gt] = gSecs + (listenSec * creditMultiplier);
                }

                if (context.ProductionYear is int musicYear && musicYear > 0)
                    counters.MusicDecadesListened.Add(musicYear / 10 * 10);
            }

            // [issue #115] A game session reported by JellyEmu. IsBook is
            // false on these contexts, so a game never counts as a finished
            // ebook; the seconds are already clamped by the tracker.
            if (context.IsGame)
            {
                counters.GamePlays += creditMultiplier;
                var gameSeconds = Math.Max(context.GamePlaySeconds, 0) * creditMultiplier;
                counters.GamePlaySeconds += gameSeconds;

                var gameKey = Guid.TryParse(context.ItemId, out var gameGuid) ? gameGuid.ToString("N") : null;
                if (gameKey is not null)
                {
                    counters.GamesPlayed.Add(gameKey);
                    counters.GameSecondsByItem.TryGetValue(gameKey, out var soFar);
                    counters.GameSecondsByItem[gameKey] = soFar + gameSeconds;

                    var platform = context.GamePlatform;
                    if (!string.IsNullOrWhiteSpace(platform)
                        && !string.Equals(platform, Helpers.GameSession.UnknownPlatform, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!counters.GamesByPlatform.TryGetValue(platform, out var onPlatform))
                        {
                            onPlatform = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            counters.GamesByPlatform[platform] = onPlatform;
                        }

                        onPlatform.Add(gameKey);
                    }

                    // Developer and publisher both arrive as studios from the
                    // IGDB / RAWG providers; either is a fair "games by X".
                    foreach (var studio in context.Studios ?? Array.Empty<string>())
                    {
                        if (string.IsNullOrWhiteSpace(studio)) continue;
                        var s = studio.Trim();
                        if (!counters.GamesByStudio.TryGetValue(s, out var fromStudio))
                        {
                            fromStudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            counters.GamesByStudio[s] = fromStudio;
                        }

                        fromStudio.Add(gameKey);
                    }
                }
            }

            if (creditAsBook)
            {
                counters.BooksCompleted += creditMultiplier;
                // Audiobook listening time also tracked separately so
                // "listening hours" badges differentiate from ebook reads.
                if (context.IsAudiobook)
                {
                    var aSec = (context.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond;
                    counters.AudiobookListeningSeconds += aSec * creditMultiplier;
                }
            }

            if (context.SeriesCompleted)
            {
                counters.SeriesCompleted++;

                if (context.CompletedSeriesEpisodeCount >= 50)
                {
                    counters.LongSeriesCompleted++;
                }

                if (context.CompletedSeriesEpisodeCount >= 100)
                {
                    counters.VeryLongSeriesCompleted++;
                }
            }

            if (context.IsRewatch)
            {
                counters.RewatchCount++;
            }

            if (context.ProductionYear is int year && year > 0)
            {
                var decade = year / 10 * 10;
                counters.DecadesWatched.Add(decade);
                var decadeKey = decade.ToString();
                counters.DecadeItemCounts.TryGetValue(decadeKey, out var decCount);
                counters.DecadeItemCounts[decadeKey] = decCount + 1;
            }

            if (!skipDateCounters)
            {
                // Day-of-week count
                var dowKey = timestamp.DayOfWeek.ToString();
                counters.DayOfWeekItemCounts.TryGetValue(dowKey, out var dowCount);
                counters.DayOfWeekItemCounts[dowKey] = dowCount + 1;
            }

            // Per-day minutes from recorded dates, unless the admin permits fallback.
            if (!skipDateCounters && context.RunTimeTicks is long rtTicks && rtTicks > 0)
            {
                var minutes = (int)(rtTicks / TimeSpan.TicksPerMinute);
                counters.MinutesByDate.TryGetValue(dayKey, out var dayMins);
                counters.MinutesByDate[dayKey] = dayMins + minutes;
            }

            if (context.ProductionLocations is { Count: > 0 })
            {
                foreach (var loc in context.ProductionLocations)
                {
                    if (!string.IsNullOrWhiteSpace(loc))
                    {
                        counters.CountriesWatched.Add(loc.Trim());
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(context.OriginalLanguage))
            {
                counters.LanguagesWatched.Add(context.OriginalLanguage.Trim().ToLowerInvariant());
            }

            // Follow-up to #154: the genre and studio badges are credited once
            // per item, before the per-name counters below take this item.
            var badgeTargets = context.Genres is { Count: > 0 } || context.Studios is { Count: > 0 }
                ? CollectBadgeTargets(counters)
                : default;

            if (context.Genres is { Count: > 0 })
            {
                CreditTargets(counters.GenreTargetCounts, counters.GenreItemCounts, badgeTargets.Genres, context.Genres, IsVideoGenreMatch, GenreHistoryBaseline);

                foreach (var genre in context.Genres)
                {
                    if (string.IsNullOrWhiteSpace(genre)) continue;
                    var trimmed = genre.Trim();
                    counters.GenresWatched.Add(trimmed);
                    counters.GenreItemCounts.TryGetValue(trimmed, out var gc);
                    counters.GenreItemCounts[trimmed] = gc + 1;
                }
            }

            if (context.Directors is { Count: > 0 })
            {
                foreach (var director in context.Directors)
                {
                    if (string.IsNullOrWhiteSpace(director)) continue;
                    var trimmed = director.Trim();
                    counters.DirectorItemCounts.TryGetValue(trimmed, out var dc);
                    counters.DirectorItemCounts[trimmed] = dc + 1;
                }

                if (counters.DirectorItemCounts.Count > 200)
                {
                    var keep = counters.DirectorItemCounts
                        .OrderByDescending(kvp => kvp.Value)
                        .Take(100)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    counters.DirectorItemCounts = keep;
                }
            }

            if (context.Actors is { Count: > 0 })
            {
                foreach (var actor in context.Actors)
                {
                    if (string.IsNullOrWhiteSpace(actor)) continue;
                    var trimmed = actor.Trim();
                    counters.ActorItemCounts.TryGetValue(trimmed, out var ac);
                    counters.ActorItemCounts[trimmed] = ac + 1;
                }

                if (counters.ActorItemCounts.Count > 500)
                {
                    var keep = counters.ActorItemCounts
                        .OrderByDescending(kvp => kvp.Value)
                        .Take(200)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    counters.ActorItemCounts = keep;
                }
            }

            // Same tallies for Year Wrapped, from recorded dates only.
            if (!skipDateCounters)
            {
                var yearPrefix = YearPrefix(timestamp.Year);
                CountForYear(counters.GenreItemCountsByYear, yearPrefix, context.Genres, int.MaxValue, int.MaxValue);
                CountForYear(counters.DirectorItemCountsByYear, yearPrefix, context.Directors, 200, 100);
                CountForYear(counters.ActorItemCountsByYear, yearPrefix, context.Actors, 500, 200);
            }

            if (!string.IsNullOrWhiteSpace(context.LibraryName))
            {
                var libKey = context.LibraryName.Trim();
                counters.LibraryItemCounts.TryGetValue(libKey, out var lc);
                counters.LibraryItemCounts[libKey] = lc + 1;
            }

            if (context.RunTimeTicks is long ticks && ticks > 0)
            {
                var minutes = (int)(ticks / TimeSpan.TicksPerMinute);
                counters.TotalMinutesWatched += minutes;

                if (minutes > counters.LongestItemMinutes)
                {
                    counters.LongestItemMinutes = minutes;
                }

                if (minutes > 0 && minutes < 30)
                {
                    counters.ShortItemsWatched++;
                }
            }

            if (!skipDateCounters && (timestamp.Month == 12 && timestamp.Day == 25))
            {
                counters.WatchedOnChristmas = true;
            }

            if (!skipDateCounters && (timestamp.Month == 1 && timestamp.Day == 1))
            {
                counters.WatchedOnNewYear = true;
            }

            if (!skipDateCounters && (timestamp.Month == 10 && timestamp.Day == 31))
            {
                counters.WatchedOnHalloween = true;
            }

            if (!skipDateCounters && (IsEidWindow(timestamp)))
            {
                counters.WatchedOnEid = true;
            }

            // v1.9.3 — Holiday expansion. Each is a one-shot bool like the
            // four above. Variable-date holidays use small lookup tables /
            // a closed-form formula — see helpers further down the file.
            if (!skipDateCounters && (timestamp.Month == 2 && timestamp.Day == 14))
            {
                counters.WatchedOnValentines = true;
            }

            if (!skipDateCounters && (IsEaster(timestamp)))
            {
                counters.WatchedOnEaster = true;
            }

            if (!skipDateCounters && (IsLunarNewYear(timestamp)))
            {
                counters.WatchedOnLunarNewYear = true;
            }

            if (!skipDateCounters && (IsDiwali(timestamp)))
            {
                counters.WatchedOnDiwali = true;
            }

            if (!skipDateCounters && (IsUsThanksgiving(timestamp)))
            {
                counters.WatchedOnThanksgiving = true;
            }

            if (!skipDateCounters && (timestamp.Month == 7 && timestamp.Day == 4))
            {
                counters.WatchedOnIndependenceDayUS = true;
            }

            if (!skipDateCounters && (timestamp.Month == 11 && timestamp.Day == 5))
            {
                counters.WatchedOnBonfireNight = true;
            }

            if (!skipDateCounters && (timestamp.Month == 12 && timestamp.Day == 26))
            {
                counters.WatchedOnBoxingDay = true;
            }

            if (!skipDateCounters && (IsMothersDayUS(timestamp)))
            {
                counters.WatchedOnMothersDay = true;
            }

            if (!skipDateCounters && (IsFathersDay(timestamp)))
            {
                counters.WatchedOnFathersDay = true;
            }

            var hour = timestamp.Hour;

            if (!skipDateCounters && (hour >= 23 || hour < 5))
            {
                counters.LateNightSessions++;
            }

            if (!skipDateCounters && (hour >= 5 && hour < 9))
            {
                counters.EarlyMorningSessions++;
            }

            // v1.9.3 — fillers for the 12–17 and 19–22 windows that
            // previously had no time-of-day badge surface.
            if (!skipDateCounters && (hour >= 12 && hour < 17))
            {
                counters.AfternoonSessions++;
            }

            if (!skipDateCounters && (hour >= 19 && hour < 22))
            {
                counters.PrimeTimeSessions++;
            }

            if (!skipDateCounters && (timestamp.DayOfWeek == DayOfWeek.Saturday || timestamp.DayOfWeek == DayOfWeek.Sunday))
            {
                counters.WeekendSessions++;
            }

            // [v2.1.0 "Open Library", issue #25] Anime detection — Daemon-
            // Network reported false-negatives. Root cause: v2.0.x only read
            // Genres on the item itself, but (a) many libraries classify
            // anime via Tags rather than Genres, and (b) Episodes typically
            // don't inherit Genres from their parent Series — so a Series
            // tagged "Anime" produced Episodes with empty genre arrays at
            // playback. v2.1.0 now checks BOTH Genres and Tags from BOTH
            // the played item and its parent Series (the
            // PlaybackCompletionTracker unions them via GetEffectiveGenres
            // / GetEffectiveTags), AND admins can configure the matching
            // strings + a library-name allowlist for libraries dedicated
            // to anime that don't tag individual items.
            if (IsAnimeContent(context))
            {
                counters.AnimeItemsWatched++;
            }

            // v1.9.3 — Studio specialists. Bumps a per-studio counter so
            // GetMetricValue(StudioItemsWatched, parameter) can answer.
            if (context.Studios is { Count: > 0 })
            {
                CreditTargets(counters.StudioTargetCounts, counters.StudioItemCounts, badgeTargets.Studios, context.Studios, IsStudioMatch, StudioHistoryBaseline);

                foreach (var s in context.Studios)
                {
                    if (string.IsNullOrWhiteSpace(s)) continue;
                    var key = s.Trim();
                    counters.StudioItemCounts.TryGetValue(key, out var sc);
                    counters.StudioItemCounts[key] = sc + 1;
                }

                if (counters.StudioItemCounts.Count > 200)
                {
                    counters.StudioItemCounts = counters.StudioItemCounts
                        .OrderByDescending(kvp => kvp.Value)
                        .Take(100)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                }
            }

            // v1.9.3 — Pilot vs completer. Episodes only. If S1E1, mark the
            // series as "pilot watched". If any other episode of a series
            // whose pilot has already been watched plays, graduate the series
            // into "ContinuedPastPilot".
            if (context.IsEpisode && !string.IsNullOrWhiteSpace(context.SeriesId))
            {
                var sid = context.SeriesId!;
                var isPilot = context.SeasonNumber == 1 && context.EpisodeNumber == 1;
                if (isPilot)
                {
                    counters.SeriesPilotsWatched.Add(sid);
                }
                else if (counters.SeriesPilotsWatched.Contains(sid))
                {
                    counters.SeriesContinuedPastPilot.Add(sid);
                }
            }

            // Combo multiplier: if watched within 15 minutes of last playback, extend the combo
            var comboMultiplier = 1.0;
            if (!replayingHistory)
            {
                if (profile.LastPlaybackAt is DateTimeOffset last &&
                    (timestamp - last).TotalMinutes > 0 &&
                    (timestamp - last).TotalMinutes < 15)
                {
                    profile.ComboCount++;
                    if (profile.ComboCount > profile.BestComboCount)
                    {
                        profile.BestComboCount = profile.ComboCount;
                    }
                    comboMultiplier = 1.0 + Math.Min(profile.ComboCount * 0.1, 1.0);
                }
                else
                {
                    profile.ComboCount = 1;
                }
                profile.LastPlaybackAt = timestamp;
            }
            else if (context.PlayedAtIsReal && context.PlayedAt is DateTimeOffset recorded
                && (!profile.LastPlaybackAt.HasValue || recorded > profile.LastPlaybackAt.Value))
            {
                profile.LastPlaybackAt = recorded;
            }

            // Base score accrual into the bank: 5 points per watched item, scaled by combo
            var earned = (int)Math.Round(5 * comboMultiplier);

            // v2.0 - XP Boost doubles score for the active 60-minute window.
            if (!replayingHistory && _powerUps?.IsXpBoostActive(profile, timestamp) == true)
            {
                earned = (int)Math.Round(earned * PowerUpDefinitions.XpBoostMultiplier);
            }

            // v2.0 - Daily Login Bonus. First >=80% real watch of a UTC day
            // grants +10 score + a random power-up. Guarded by
            // LastLoginBonusDate so a single day can't double-claim.
            var loginBonusKey = timestamp.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (!replayingHistory && _powerUps != null && profile.LastLoginBonusDate != loginBonusKey)
            {
                profile.LastLoginBonusDate = loginBonusKey;
                earned += 10;
                // Deterministic-random pick keyed on (userId, day) so the
                // award feels surprising without needing an RNG singleton.
                var hash = unchecked((uint)(userId.GetHashCode() ^ loginBonusKey.GetHashCode()));
                var puTypes = Enum.GetValues<PowerUpType>();
                var pick = puTypes[(int)(hash % (uint)puTypes.Length)];
                _powerUps.Grant(profile, pick);
                _logger.LogInformation(
                    "[AchievementBadges] Daily login bonus granted to {UserId}: +10 score, +1 {PowerUp}.",
                    userId, pick);
            }

            profile.ScoreBank += earned;

            // v2.0 - Score-milestone cosmetic auto-unlocks (Cinephile at
            // 1000, Marathoner at 2500, Curator at 5000). Idempotent;
            // already-owned cosmetics are skipped.
            var grantedCosmetics = _shop?.CheckMilestones(profile, profile.ScoreBank);

            // Tell the user. These are gated behind months of play and used to
            // arrive with no signal at all, so the only way to discover one was
            // to notice it later in the inventory. Gated on !Silent for the
            // same reason badge unlocks are: a backfill re-grants every
            // milestone the user has ever crossed, and announcing those would
            // mean a burst of messages per rebuild.
            if (grantedCosmetics is { Count: > 0 } && !context.Silent)
            {
                var cosmeticUserName = ResolveUserName(userId);
                foreach (var cosmetic in grantedCosmetics)
                {
                    _webhookNotifier?.NotifyCosmeticUnlock(cosmeticUserName, cosmetic, profile.ScoreBank);
                    _auditLog?.Log(userId, cosmeticUserName, "cosmetic-unlock", cosmetic.DisplayName);
                }
            }

            // For historical backfills, use the original played date as the unlock stamp so the
            // toast poller's "UnlockedAt > LAST_SEEN" check won't match (stops scan-spam toasts).
            var unlockStamp = context.Silent ? timestamp : (DateTimeOffset?)null;
            // [v2.1.0 "Open Library", issue #27] When the call comes from
            // the backfill scan (context.Silent = true) and the admin
            // hasn't opted out via BackfillSkipTimeWindowedBadges, skip
            // any badge with a TimeWindow set — see EvaluateBadges'
            // skipTimeWindowed branch + the AchievementDefinitions
            // InferTimeWindow mapping. Earn-source also stamps as
            // Backfill so the M6 audit-cleanup tool can identify these
            // as bulk-load awards rather than realtime earnings.
            var inBackfill = context.Silent;
            var skipTw = inBackfill && (Plugin.Instance?.Configuration?.BackfillSkipTimeWindowedBadges ?? true);
            var src = inBackfill ? EarnSource.Backfill : EarnSource.RealTime;
            EvaluateBadges(profile, userId, silent: context.Silent, unlockTimestamp: unlockStamp,
                           skipTimeWindowed: skipTw, earnSource: src,
                           unlockDeviceId: context.Silent ? null : context.OriginDeviceId);
            Save();

            _logger.LogInformation(
                "[AchievementBadges] Recorded playback user={UserId} movie={IsMovie} ep={IsEpisode} seriesDone={SeriesCompleted} library={LibraryName} combo={Combo} earned={Earned}",
                userId,
                context.IsMovie,
                context.IsEpisode,
                context.SeriesCompleted,
                context.LibraryName ?? string.Empty,
                profile.ComboCount,
                earned);

            return GetEnabledBadgeClones(profile);
        }
    }

    public object GetSummary(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            var profile = GetOrCreateProfile(userId);
            EvaluateBadges(profile, userId);

            var enabledBadges = profile.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
            var unlocked = enabledBadges.Count(b => b.Unlocked);
            var total = enabledBadges.Count;
            var percentage = total == 0 ? 0 : Math.Round((double)unlocked / total * 100.0, 1);
            var baseScore = AchievementScoreHelper.GetTotalUnlockedScore(enabledBadges);
            var multiplier = 1.0 + 0.5 * profile.PrestigeLevel;
            var score = (int)Math.Round(baseScore * multiplier);
            var equippedCount = profile.EquippedBadgeIds.Count(IsBadgeEnabled);

            return new BadgeSummary
            {
                Unlocked = unlocked,
                Total = total,
                Percentage = percentage,
                EquippedCount = equippedCount,
                Score = score,
                CurrentWatchStreak = GetCurrentWatchStreak(profile.Counters),
                BestWatchStreak = profile.Counters.BestWatchStreak
            };
        }
    }

    public object GetLeaderboardByCategory(string category, int limit = 10, string? viewerUserId = null)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !config.LeaderboardEnabled)
        {
            return new List<object>();
        }

        var forcePrivacy = config?.ForcePrivacyMode ?? false;
        if (forcePrivacy)
        {
            return new List<object>();
        }

        lock (_lock)
        {
            var projected = _userProfiles.Values
                .Where(profile => !(profile.Preferences?.HideFromLeaderboard ?? false) && UserExists(profile.UserId) && CanSee(viewerUserId, profile.UserId))
                .Select(profile =>
            {
                EvaluateBadges(profile, profile.UserId);
                var counters = profile.Counters;
                var enabled = profile.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
                return new
                {
                    UserId = profile.UserId,
                    UserName = ResolveUserName(profile.UserId),
                    Score = AchievementScoreHelper.GetTotalUnlockedScore(enabled),
                    Unlocked = enabled.Count(b => b.Unlocked),
                    Counters = counters,
                    Equipped = BuildEquippedPreview(profile)
                };
            }).ToList();

            IEnumerable<object> ordered = category?.ToLowerInvariant() switch
            {
                "movies" => projected.OrderByDescending(x => x.Counters.MoviesWatched)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Counters.MoviesWatched, x.Equipped }),
                "episodes" => projected.OrderByDescending(x => x.Counters.TotalItemsWatched - x.Counters.MoviesWatched)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Counters.TotalItemsWatched - x.Counters.MoviesWatched, x.Equipped }),
                "streak" => projected.OrderByDescending(x => x.Counters.BestWatchStreak)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Counters.BestWatchStreak, x.Equipped }),
                "hours" => projected.OrderByDescending(x => x.Counters.TotalMinutesWatched)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Counters.TotalMinutesWatched / 60, x.Equipped }),
                "series" => projected.OrderByDescending(x => x.Counters.SeriesCompleted)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Counters.SeriesCompleted, x.Equipped }),
                "unlocked" => projected.OrderByDescending(x => x.Unlocked)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Unlocked, x.Equipped }),
                _ => projected.OrderByDescending(x => x.Score)
                    .Take(limit).Select(x => (object)new { x.UserId, x.UserName, Value = x.Score, x.Equipped })
            };

            return ordered.ToList();
        }
    }

    public object GetLeaderboard(int limit = 10, string? viewerUserId = null)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !config.LeaderboardEnabled)
        {
            return new List<object>();
        }

        var forcePrivacy = config?.ForcePrivacyMode ?? false;
        if (forcePrivacy)
        {
            return new List<object>();
        }

        lock (_lock)
        {
            var entries = _userProfiles.Values
                .Where(profile => !(profile.Preferences?.HideFromLeaderboard ?? false) && UserExists(profile.UserId) && CanSee(viewerUserId, profile.UserId))
                .Select(profile =>
                {
                    EvaluateBadges(profile, profile.UserId);
                    var enabled = profile.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
                    var unlocked = enabled.Count(b => b.Unlocked);
                    var total = enabled.Count;
                    var percentage = total == 0 ? 0 : Math.Round((double)unlocked / total * 100.0, 1);
                    var score = AchievementScoreHelper.GetTotalUnlockedScore(enabled);
                    // [issue #42] Published here first, so the public summary
                    // only ever repeats what the leaderboard already shows.
                    var cosmetics = BuildPublicCosmetics(profile);

                    return new
                    {
                        UserId = profile.UserId,
                        UserName = ResolveUserName(profile.UserId),
                        Unlocked = unlocked,
                        Total = total,
                        Percentage = percentage,
                        Score = score,
                        BestWatchStreak = profile.Counters.BestWatchStreak,
                        Equipped = BuildEquippedPreview(profile),
                        CustomTitle = cosmetics.CustomTitle,
                        BadgeFrameId = cosmetics.BadgeFrameId
                    };
                })
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.BestWatchStreak)
                .ThenByDescending(x => x.Unlocked)
                .ThenByDescending(x => x.Percentage)
                .Take(limit)
                .ToList();

            return entries;
        }
    }

    /// <summary>
    /// The privacy gate shared by every public projection of what a user
    /// equipped. Any one of these toggles hides the equipped badges, and
    /// [issue #42] the custom title and badge frame with them: a user who hid
    /// their showcase shows no bling either. Previously the equipped preview
    /// only checked the showcase toggle, which let the pills leak for users
    /// who had only set HideFromCompare / HideFromLeaderboard.
    /// </summary>
    private static bool ShowcaseHidden(UserAchievementProfile profile)
    {
        var prefs = profile.Preferences;
        if (prefs?.ShowEquippedShowcase == false) return true;
        if (prefs?.HideFromLeaderboard == true) return true;
        if (prefs?.HideFromCompare == true) return true;
        var cfg = Plugin.Instance?.Configuration;
        return cfg?.ForceHideEquippedShowcase == true;
    }

    /// <summary>
    /// [issue #42] The equipped custom title and badge frame, resolved against
    /// the shop catalog so an unknown or stale id never reaches markup, and
    /// hidden under the same toggles as the equipped badge preview. Without a
    /// ShopService there is no catalog to resolve against, so nothing shows.
    /// The default frame reads as no frame: it is what everyone has.
    /// </summary>
    private PublicCosmetics BuildPublicCosmetics(UserAchievementProfile profile)
    {
        if (_shop is null || ShowcaseHidden(profile)) return PublicCosmetics.None;

        var catalog = _shop.GetCatalog().Cosmetics;

        string? title = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedCustomTitleId))
        {
            title = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.RankTitle
                && string.Equals(c.Id, profile.EquippedCustomTitleId, StringComparison.Ordinal))?.DisplayName;
        }

        string? frame = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedBadgeFrameId)
            && !string.Equals(profile.EquippedBadgeFrameId, "frame-default", StringComparison.Ordinal))
        {
            frame = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.BadgeFrame
                && string.Equals(c.Id, profile.EquippedBadgeFrameId, StringComparison.Ordinal))?.Id;
        }

        // [issue #42 follow-up] The theme is the cosmetic TsunamicFlame named
        // first ("Pastel"), and the one #119 left out. The default theme is
        // what everyone has, so it reads as no theme, same as the frame.
        string? theme = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedThemeId)
            && !string.Equals(profile.EquippedThemeId, "theme-default", StringComparison.Ordinal))
        {
            theme = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.ProfileTheme
                && string.Equals(c.Id, profile.EquippedThemeId, StringComparison.Ordinal))?.Id;
        }

        // The remaining three kinds the shop sells: avatar (its glyph),
        // animated background and profile border. Same rule for each: only
        // a catalog id ever leaves here, and the "none" entries read as none.
        string? avatarGlyph = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedAvatarId))
        {
            avatarGlyph = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.Avatar
                && string.Equals(c.Id, profile.EquippedAvatarId, StringComparison.Ordinal))?.PreviewColor;
        }

        string? background = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedBackgroundId)
            && !string.Equals(profile.EquippedBackgroundId, "bg-none", StringComparison.Ordinal))
        {
            background = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.Background
                && string.Equals(c.Id, profile.EquippedBackgroundId, StringComparison.Ordinal))?.Id;
        }

        string? border = null;
        if (!string.IsNullOrWhiteSpace(profile.EquippedProfileBorderId)
            && !string.Equals(profile.EquippedProfileBorderId, "border-none", StringComparison.Ordinal))
        {
            border = catalog.FirstOrDefault(c => c.Kind == CosmeticKind.ProfileBorder
                && string.Equals(c.Id, profile.EquippedProfileBorderId, StringComparison.Ordinal))?.Id;
        }

        return new PublicCosmetics
        {
            CustomTitle = string.IsNullOrWhiteSpace(title) ? null : title,
            BadgeFrameId = frame,
            ProfileThemeId = theme,
            AvatarGlyph = string.IsNullOrWhiteSpace(avatarGlyph) ? null : avatarGlyph,
            BackgroundId = background,
            ProfileBorderId = border,
        };
    }

    /// <summary>
    /// [issue #42] What the shareable card may show of a user's shop
    /// cosmetics. Same privacy answer as the public summary: privacy mode or
    /// an unknown user reads as nothing, never as an error.
    /// </summary>
    public PublicCosmetics GetPublicCosmetics(string userId)
    {
        userId = NormalizeUserId(userId);
        var config = Plugin.Instance?.Configuration;
        if (config?.ForcePrivacyMode == true) return PublicCosmetics.None;

        lock (_lock)
        {
            return _userProfiles.TryGetValue(userId, out var profile)
                ? BuildPublicCosmetics(profile)
                : PublicCosmetics.None;
        }
    }

    /// <summary>
    /// Small read-only projection of a user's equipped badges safe to expose
    /// in leaderboards / compare / public profile views. Only ships the three
    /// display fields — never Id, internal state, or unlock date.
    /// Returns an empty list when the target has opted out of showcases.
    /// </summary>
    private List<object> BuildEquippedPreview(UserAchievementProfile profile)
    {
        if (ShowcaseHidden(profile)) return new List<object>();
        var prefs = profile.Preferences;

        var result = new List<object>();
        var lang = prefs?.Language;
        foreach (var id in profile.EquippedBadgeIds)
        {
            if (!IsBadgeEnabled(id)) continue;
            var b = profile.Badges.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (b == null || !b.Unlocked) continue;
            // Localize the equipped-preview title too so leaderboard dots /
            // compare-header dots / public equipped endpoint show titles in
            // the viewing user's language (sort of — this projection uses
            // the TARGET user's language pref, which is the best we can do
            // without a per-viewer context). Matches what GetEquippedBadges
            // does for the owning user.
            var (localTitle, _) = Helpers.BadgeLocalizer.Lookup(b.Id, lang);
            result.Add(new
            {
                Icon = b.Icon,
                Title = localTitle ?? b.Title,
                Rarity = b.Rarity
            });
        }
        return result;
    }

    /// <summary>
    /// Public equipped-badge view for another user. Respects both the target's
    /// HideFromLeaderboard / ShowEquippedShowcase prefs and the admin-level
    /// ForcePrivacyMode / ForceHideEquippedShowcase toggles.
    /// </summary>
    public List<object> GetPublicEquippedPreview(string targetUserId, string? viewerUserId = null)
    {
        targetUserId = NormalizeUserId(targetUserId);
        var cfg = Plugin.Instance?.Configuration;
        if (cfg?.ForcePrivacyMode == true) return new List<object>();
        if (cfg?.ForceHideEquippedShowcase == true) return new List<object>();
        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(targetUserId, out var profile)) return new List<object>();
            // [issue #138] Nothing for an account this viewer may not see.
            if (!CanSee(viewerUserId, targetUserId)) return new List<object>();
            EvaluateBadges(profile, targetUserId);
            // BuildEquippedPreview already checks HideFromLeaderboard /
            // HideFromCompare / ShowEquippedShowcase — don't need to duplicate.
            return BuildEquippedPreview(profile);
        }
    }

    /// <summary>
    /// [issue #42] Public summary of another user, for the card shown when you
    /// hover or click a name in the friends drawer.
    /// <para>
    /// Projects exactly the fields the leaderboard already publishes to every
    /// user, and gates on the same two switches: the admin's ForcePrivacyMode
    /// and the target's own HideFromLeaderboard. So this cannot reveal
    /// anything that was not already visible, and anyone who opted out of
    /// being listed stays opted out here too.
    /// </para>
    /// <para>
    /// Returns null both for a user who opted out and for a user who does not
    /// exist, so a caller cannot tell the two apart and probe for ids.
    /// </para>
    /// </summary>
    public object? GetPublicProfileSummary(string targetUserId, string? viewerUserId = null)
    {
        targetUserId = NormalizeUserId(targetUserId);
        var config = Plugin.Instance?.Configuration;
        if (config?.ForcePrivacyMode == true) return null;

        lock (_lock)
        {
            if (!_userProfiles.TryGetValue(targetUserId, out var profile)) return null;
            if (profile.Preferences?.HideFromLeaderboard ?? false) return null;
            // [issue #138] The same null for an account this viewer may not see.
            if (!CanSee(viewerUserId, targetUserId)) return null;

            EvaluateBadges(profile, targetUserId);
            var enabled = profile.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList();
            var unlocked = enabled.Count(b => b.Unlocked);
            var total = enabled.Count;
            // [issue #42] Same two fields the leaderboard publishes.
            var cosmetics = BuildPublicCosmetics(profile);

            return new
            {
                UserId = profile.UserId,
                UserName = ResolveUserName(profile.UserId),
                Unlocked = unlocked,
                Total = total,
                Percentage = total == 0 ? 0 : Math.Round((double)unlocked / total * 100.0, 1),
                Score = AchievementScoreHelper.GetTotalUnlockedScore(enabled),
                BestWatchStreak = profile.Counters.BestWatchStreak,
                Equipped = BuildEquippedPreview(profile),
                CustomTitle = cosmetics.CustomTitle,
                BadgeFrameId = cosmetics.BadgeFrameId,
                ProfileThemeId = cosmetics.ProfileThemeId,
                AvatarGlyph = cosmetics.AvatarGlyph,
                ProfileBorderId = cosmetics.ProfileBorderId,
                BackgroundId = cosmetics.BackgroundId
            };
        }
    }

    /// <summary>
    /// For each enabled badge id, returns the percentage of users on this
    /// server who have unlocked it. Cached for 5 minutes so the per-badge-
    /// card render on the achievements page doesn't re-scan every profile
    /// on every fetch.
    /// </summary>
    private Dictionary<string, double>? _rarityCache;
    private DateTimeOffset _rarityCachedAt = DateTimeOffset.MinValue;
    public Dictionary<string, double> GetBadgeRarityPercentages()
    {
        lock (_lock)
        {
            if (_rarityCache != null && (DateTimeOffset.UtcNow - _rarityCachedAt).TotalMinutes < 5)
            {
                return _rarityCache;
            }
            var totalUsers = Math.Max(1, _userProfiles.Count);
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in GetActiveDefinitions())
            {
                if (!IsBadgeEnabled(def.Id)) continue;
                var unlockCount = 0;
                foreach (var p in _userProfiles.Values)
                {
                    var b = p.Badges.FirstOrDefault(x => x.Id.Equals(def.Id, StringComparison.OrdinalIgnoreCase));
                    if (b != null && b.Unlocked) unlockCount++;
                }
                result[def.Id] = Math.Round(100.0 * unlockCount / totalUsers, 1);
            }
            _rarityCache = result;
            _rarityCachedAt = DateTimeOffset.UtcNow;
            return result;
        }
    }

    public object GetServerStats()
    {
        lock (_lock)
        {
            // Count and aggregate over live accounts only — a deleted user's stale
            // profile must not inflate the server totals (see UserExists).
            var live = _userProfiles.Values.Where(p => UserExists(p.UserId)).ToList();
            var totalUsers = live.Count;
            var totalBadgesUnlocked = live.Sum(p => p.Badges.Count(b => b.Unlocked && IsBadgeEnabled(b.Id)));
            var totalItemsWatched = live.Sum(p => p.Counters.TotalItemsWatched);
            var totalMoviesWatched = live.Sum(p => p.Counters.MoviesWatched);
            var totalSeriesCompleted = live.Sum(p => p.Counters.SeriesCompleted);
            var totalAchievementScore = live.Sum(p => AchievementScoreHelper.GetTotalUnlockedScore(p.Badges.Where(b => IsBadgeEnabled(b.Id)).ToList()));

            var mostCommonBadge = live
                .SelectMany(p => p.Badges.Where(b => b.Unlocked && IsBadgeEnabled(b.Id)))
                .GroupBy(b => b.Id)
                .OrderByDescending(g => g.Count())
                .Select(g => g.First().Title)
                .FirstOrDefault() ?? "None";

            return new ServerStats
            {
                TotalUsers = totalUsers,
                TotalBadgesUnlocked = totalBadgesUnlocked,
                TotalItemsWatched = totalItemsWatched,
                TotalMoviesWatched = totalMoviesWatched,
                TotalSeriesCompleted = totalSeriesCompleted,
                MostCommonBadge = mostCommonBadge,
                TotalAchievementScore = totalAchievementScore
            };
        }
    }

    private static string NormalizeUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return string.Empty;
        }

        if (Guid.TryParse(userId, out var guid))
        {
            return guid.ToString("D");
        }

        return userId.Trim();
    }

    // A profile can outlive the Jellyfin account it belongs to: deleting a user
    // does not delete their achievement profile, so stale profiles accumulate in
    // _userProfiles. They must not appear in any public projection — otherwise a
    // deleted account shows on the leaderboard as its raw GUID (ResolveUserName
    // has no username left to return) and inflates the server user count.
    private bool UserExists(string userId)
    {
        try { return Guid.TryParse(userId, out var guid) && _userManager.GetUserById(guid) != null; }
        catch { return false; }
    }

    private string ResolveUserName(string userId)
    {
        try
        {
            if (Guid.TryParse(userId, out var guid))
            {
                var user = _userManager.GetUserById(guid);
                if (user != null && !string.IsNullOrWhiteSpace(user.Username))
                {
                    return user.Username;
                }
            }
        }
        catch
        {
        }

        return userId;
    }

    /// <summary>
    /// [issue #138] Whether <paramref name="viewerUserId"/> may see
    /// <paramref name="targetUserId"/> in anything this plugin shows about other
    /// users. With HideUsersHiddenFromLogin off, and for every account that is
    /// not hidden from Jellyfin's login screen, the answer is always yes. A
    /// hidden account is seen only by itself, administrators, other hidden
    /// accounts and the accounts it is already friends with: the option keeps
    /// it out of strangers' sight, it does not silently undo a friendship both
    /// sides accepted. An unknown viewer sees no hidden account.
    /// </summary>
    public bool CanSee(string? viewerUserId, string targetUserId)
    {
        if (!_hideUsersHiddenFromLogin()) return true;
        if (!Guid.TryParse(targetUserId, out var target)) return true;
        if (!HasJellyfinPermission(target, PermissionKind.IsHidden)) return true;

        var knownViewer = Guid.TryParse(viewerUserId, out var viewer) && viewer != Guid.Empty;
        return IsVisibleToViewer(
            optionOn: true,
            targetHidden: true,
            isSelf: knownViewer && viewer == target,
            viewerIsAdministrator: knownViewer && HasJellyfinPermission(viewer, PermissionKind.IsAdministrator),
            viewerHidden: knownViewer && HasJellyfinPermission(viewer, PermissionKind.IsHidden),
            explicitFriends: knownViewer && AreExplicitFriends(viewer, target));
    }

    /// <summary>
    /// [issue #138] The rule behind <see cref="CanSee"/>, without any lookup, so
    /// every combination can be tested.
    /// </summary>
    public static bool IsVisibleToViewer(
        bool optionOn,
        bool targetHidden,
        bool isSelf,
        bool viewerIsAdministrator,
        bool viewerHidden,
        bool explicitFriends)
        => !optionOn || !targetHidden || isSelf || viewerIsAdministrator || viewerHidden || explicitFriends;

    /// <summary>
    /// [issue #138] Every Jellyfin account this viewer may see, for the friend
    /// search and the compare picker. They read Jellyfin's own /Users before,
    /// which lists hidden accounts to any signed-in user. Same shape the
    /// clients mapped out of /Users: the id without hyphens and the name.
    /// </summary>
    public List<object> GetUserDirectory(string? viewerUserId)
    {
        return _userManager.EnumerateAll()
            .Where(u => CanSee(viewerUserId, u.Id.ToString("D")))
            // [issue #167] Nobody can friend or message a restricted account.
            .Where(u => !SocialRestriction.IsRestricted(u.Id.ToString("N")))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => (object)new { Id = u.Id.ToString("N"), Name = u.Username })
            .ToList();
    }

    private bool HasJellyfinPermission(Guid userId, PermissionKind permission)
    {
        try { return _userManager.GetUserById(userId)?.HasPermission(permission) == true; }
        catch { return false; }
    }

    // Explicit friendship only: FriendsSimpleMode treats everyone as a friend,
    // which would make every hidden account visible to everyone.
    private bool AreExplicitFriends(Guid a, Guid b)
    {
        lock (_lock)
        {
            return _userProfiles.TryGetValue(a.ToString("D"), out var pa)
                && _userProfiles.TryGetValue(b.ToString("D"), out var pb)
                && ListsFriend(pa, b)
                && ListsFriend(pb, a);
        }
    }

    private static bool ListsFriend(UserAchievementProfile profile, Guid friend)
        => (profile.Friends ?? new List<string>()).Any(f => Guid.TryParse(f, out var g) && g == friend);

    private UserAchievementProfile GetOrCreateProfile(string userId)
    {
        // Normalise before the lookup. The store is keyed by the hyphenated
        // GUID and every other entry point calls NormalizeUserId first; this
        // one trusted its caller. FriendsService and MessagingService hand out
        // ids as Id.ToString("N") and the client strips hyphens the same way,
        // so the compact form reaches create-on-demand routinely, misses the
        // live profile and writes an empty one beside it. The duplicates then
        // collapse on the next load, where the empty twin can win.
        userId = NormalizeUserId(userId);

        if (!_userProfiles.TryGetValue(userId, out var profile))
        {
            profile = CreateProfile(userId);
            _userProfiles[userId] = profile;
            Save();
            _logger.LogInformation("Created achievement profile for user {UserId}", userId);
        }
        else
        {
            SyncDefinitions(profile, userId);
            SanitizeEquippedBadges(profile);
        }

        return profile;
    }

    private static UserAchievementProfile MergeProfiles(UserAchievementProfile a, UserAchievementProfile b)
    {
        // Prefer the profile with more watch activity; union the rest.
        var primary = b.Counters.TotalItemsWatched > a.Counters.TotalItemsWatched ? b : a;
        var secondary = ReferenceEquals(primary, a) ? b : a;

        foreach (var lib in secondary.Counters.LibrariesVisited)
        {
            primary.Counters.LibrariesVisited.Add(lib);
        }

        foreach (var date in secondary.Counters.WatchDates)
        {
            primary.Counters.WatchDates.Add(date);
        }

        foreach (var pair in secondary.Counters.MoviesByDate)
        {
            if (!primary.Counters.MoviesByDate.ContainsKey(pair.Key) ||
                primary.Counters.MoviesByDate[pair.Key] < pair.Value)
            {
                primary.Counters.MoviesByDate[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in secondary.Counters.EpisodesByDate)
        {
            if (!primary.Counters.EpisodesByDate.ContainsKey(pair.Key) ||
                primary.Counters.EpisodesByDate[pair.Key] < pair.Value)
            {
                primary.Counters.EpisodesByDate[pair.Key] = pair.Value;
            }
        }

        foreach (var badge in secondary.Badges)
        {
            var existing = primary.Badges.FirstOrDefault(x => x.Id.Equals(badge.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                primary.Badges.Add(badge);
                continue;
            }

            if (badge.CurrentValue > existing.CurrentValue)
            {
                existing.CurrentValue = badge.CurrentValue;
            }

            if (badge.Unlocked && !existing.Unlocked)
            {
                existing.Unlocked = true;
                existing.UnlockedAt = badge.UnlockedAt ?? existing.UnlockedAt;
            }
        }

        foreach (var equipped in secondary.EquippedBadgeIds)
        {
            if (!primary.EquippedBadgeIds.Contains(equipped, StringComparer.OrdinalIgnoreCase))
            {
                primary.EquippedBadgeIds.Add(equipped);
            }
        }

        return primary;
    }

    private UserAchievementProfile CreateProfile(string userId)
    {
        return new UserAchievementProfile
        {
            UserId = userId,
            Counters = new UserAchievementCounters(),
            Badges = GetActiveDefinitions().Select(def => CreateBadgeFromDefinition(def, userId)).ToList(),
            EquippedBadgeIds = new List<string>(),
            Preferences = new UserNotificationPreferences
            {
                ToastPlaybackMuteDefaultMigrated = true,
                ToastPositionDefaultMigrated = true
            }
        };
    }

    private void SyncDefinitions(UserAchievementProfile profile, string userId)
    {
        foreach (var def in GetActiveDefinitions())
        {
            var existing = profile.Badges.FirstOrDefault(b => b.Id.Equals(def.Id, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                profile.Badges.Add(CreateBadgeFromDefinition(def, userId));
                continue;
            }

            existing.Key = def.Key;
            existing.Title = def.Title;
            existing.Description = def.Description;
            existing.Icon = def.Icon;
            existing.Category = def.Category;
            existing.Rarity = def.Rarity;
            existing.TargetValue = def.TargetValue;
        }
    }

    private static void SanitizeEquippedBadges(UserAchievementProfile profile)
    {
        var config = Plugin.Instance?.Configuration;
        var serverMax = config?.MaxEquippedBadges ?? 5;
        var userSlots = Math.Clamp(profile.Preferences?.EquippedBadgeSlots ?? 5, 1, 10);
        var effectiveMax = Math.Min(userSlots, serverMax);

        var unlockedIds = profile.Badges
            .Where(b => b.Unlocked && IsBadgeEnabled(b.Id))
            .Select(b => b.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        profile.EquippedBadgeIds = profile.EquippedBadgeIds
            .Where(id => unlockedIds.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(effectiveMax)
            .ToList();
    }

    private void EvaluateBadges(
        UserAchievementProfile profile,
        string userId,
        bool silent = false,
        DateTimeOffset? unlockTimestamp = null,
        bool skipTimeWindowed = false,
        EarnSource earnSource = EarnSource.RealTime,
        string? unlockDeviceId = null)
    {
        skipTimeWindowed |= _backfillUserId.Value == NormalizeUserId(userId)
            && (Plugin.Instance?.Configuration?.BackfillSkipTimeWindowedBadges ?? true);
        var newlyUnlocked = new List<AchievementBadge>();
        var stamp = unlockTimestamp ?? DateTimeOffset.UtcNow;
        var disabledCategories = Plugin.Instance?.Configuration?.DisabledBadgeCategories;

        foreach (var def in GetActiveDefinitions())
        {
            if (IsBadgeCategoryDisabled(def.Category, disabledCategories)) continue;

            // History scans rebuild recorded calendar counters but defer
            // period awards until a real playback. The recompute tool only
            // audits and removes earlier suspicious awards (issue #27).
            if (skipTimeWindowed && def.TimeWindow is not null) continue;

            var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(def.Id, StringComparison.OrdinalIgnoreCase));
            if (badge is null)
            {
                badge = CreateBadgeFromDefinition(def, userId);
                profile.Badges.Add(badge);
            }

            var current = Math.Clamp(GetMetricValue(profile.Counters, def.Metric, def.MetricParameter, profile), 0, def.TargetValue);

            var wasUnlocked = badge.Unlocked;
            badge.CurrentValue = current;

            if (!badge.Unlocked && current >= def.TargetValue)
            {
                badge.Unlocked = true;
                badge.UnlockedAt = stamp;
                badge.UnlockDeviceId = string.IsNullOrWhiteSpace(unlockDeviceId)
                    ? null
                    : unlockDeviceId.Trim();
                // [v2.1.0 "Open Library"] Stamp the earn source so the M6
                // audit-cleanup tool can tell apart genuine real-time
                // earnings (RealTime) from backfill artefacts (Backfill).
                badge.EarnSource = earnSource;
                _logger.LogInformation("Unlocked badge {BadgeId} for user {UserId} (silent={Silent} source={Source})", def.Id, userId, silent, earnSource);
                newlyUnlocked.Add(badge);
            }

            if (wasUnlocked && badge.UnlockedAt is null)
            {
                badge.UnlockedAt = stamp;
            }
        }

        // ── [v2.1.0 "Open Library" M4] Evaluate admin-defined custom badges ──
        // Built-in evaluation above iterates AchievementDefinitions catalogue.
        // Custom badges are stored separately (sidecar JSON via
        // CustomBadgeService) with their own compound AND/OR criteria.
        // Skip-time-windowed-during-backfill applies identically. On unlock
        // we stamp the same EarnSource so the M6 audit-cleanup tool treats
        // built-ins and custom badges uniformly.
        if (_customBadges is not null)
        {
            foreach (var cb in _customBadges.GetEnabled())
            {
                if (skipTimeWindowed && cb.TimeWindow is not null) continue;

                var badge = profile.Badges.FirstOrDefault(b => b.Id.Equals(cb.Id, StringComparison.OrdinalIgnoreCase));
                if (badge is null)
                {
                    badge = new AchievementBadge
                    {
                        Id = cb.Id,
                        UserId = userId,
                        Key = cb.Id,
                        Title = cb.Name,
                        Description = cb.Description,
                        Icon = string.IsNullOrEmpty(cb.IconUrl) ? "emoji_events" : cb.IconUrl,
                        Category = "Custom",
                        Rarity = cb.Rarity,
                    };
                    profile.Badges.Add(badge);
                }
                else
                {
                    // Keep display fields in sync with any admin edits.
                    badge.Title = cb.Name;
                    badge.Description = cb.Description;
                    badge.Icon = string.IsNullOrEmpty(cb.IconUrl) ? "emoji_events" : cb.IconUrl;
                    badge.Rarity = cb.Rarity;
                }

                int Getter(AchievementMetric m, string? p) => GetMetricValue(profile.Counters, m, p, profile);

                var (current, target) = CustomBadgeService.ProgressSignal(cb.Criteria, Getter);
                badge.CurrentValue = current;
                badge.TargetValue = target;

                if (!badge.Unlocked && CustomBadgeService.Evaluate(cb.Criteria, Getter))
                {
                    badge.Unlocked = true;
                    badge.UnlockedAt = stamp;
                    badge.UnlockDeviceId = string.IsNullOrWhiteSpace(unlockDeviceId)
                        ? null
                        : unlockDeviceId.Trim();
                    badge.EarnSource = earnSource;
                    _logger.LogInformation("Unlocked custom badge {BadgeId} ({Name}) for user {UserId} (source={Source})",
                        cb.Id, cb.Name, userId, earnSource);
                    newlyUnlocked.Add(badge);
                }
            }
        }

        SanitizeEquippedBadges(profile);

        // Auto-equip newly unlocked badges if user preference is enabled
        if (newlyUnlocked.Count > 0 && (profile.Preferences?.AutoEquipNewUnlocks ?? true))
        {
            var config = Plugin.Instance?.Configuration;
            var serverMax = config?.MaxEquippedBadges ?? 5;
            var userSlots = Math.Clamp(profile.Preferences?.EquippedBadgeSlots ?? 5, 1, 10);
            var effectiveMax = Math.Min(userSlots, serverMax);

            foreach (var badge in newlyUnlocked)
            {
                if (profile.EquippedBadgeIds.Count >= effectiveMax) break;
                if (!IsBadgeEnabled(badge.Id)) continue;
                if (!profile.EquippedBadgeIds.Contains(badge.Id, StringComparer.OrdinalIgnoreCase))
                {
                    profile.EquippedBadgeIds.Add(badge.Id);
                }
            }
        }

        if (newlyUnlocked.Count > 0 && !silent)
        {
            var userName = ResolveUserName(userId);
            foreach (var badge in newlyUnlocked)
            {
                if (!IsBadgeEnabled(badge.Id)) continue;
                _webhookNotifier?.NotifyUnlock(userName, badge);
                _auditLog?.Log(userId, userName, "unlock", badge.Title + " (" + badge.Rarity + ")");
            }
        }
    }

    // [issue #24] Genre-name lookup that tolerates casing differences between
    // the badge's parameter ("disco") and the library's tag ("Disco"). Fast
    // exact-match first, then a one-pass case-insensitive scan. Overloaded for
    // the int (play-count) and long (listening-seconds) counter dictionaries.
    private static int LookupGenreCountCaseInsensitive(Dictionary<string, int> dict, string key)
    {
        if (dict.TryGetValue(key, out var exact)) return exact;
        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }

        return 0;
    }

    private static long LookupGenreCountCaseInsensitive(Dictionary<string, long> dict, string key)
    {
        if (dict.TryGetValue(key, out var exact)) return exact;
        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }

        return 0;
    }

    private static readonly char[] GenreDelimiters = ['&', '/', ',', ';'];

    // Follow-up to #154. GenreItemsWatched and StudioItemsWatched match names
    // loosely, and one item often carries several names for the same badge
    // ("Action" and "Action & Adventure", or "HBO" and "HBO Documentary
    // Films"). The per-name counters only keep a total per name, so the
    // match runs when the playback is recorded and credits each badge target
    // once per item (GenreTargetCounts / StudioTargetCounts). A target with
    // no count yet, from a profile older than this or a badge created later,
    // starts from the per-name history: see the two baselines below.
    private static string TargetKey(string target) => target.Trim().ToLowerInvariant();

    // Every genre and studio a badge can ask about: the catalogue, legacy
    // custom badges and challenges, the criteria of the custom badges, and
    // any target already counted, so a target keeps its count up to date
    // while no badge uses it.
    private (HashSet<string> Genres, HashSet<string> Studios) CollectBadgeTargets(UserAchievementCounters counters)
    {
        var genres = new HashSet<string>(counters.GenreTargetCounts.Keys, StringComparer.Ordinal);
        var studios = new HashSet<string>(counters.StudioTargetCounts.Keys, StringComparer.Ordinal);

        void Add(AchievementMetric? metric, string? parameter)
        {
            if (string.IsNullOrWhiteSpace(parameter)) return;
            if (metric == AchievementMetric.GenreItemsWatched) genres.Add(TargetKey(parameter));
            else if (metric == AchievementMetric.StudioItemsWatched) studios.Add(TargetKey(parameter));
        }

        void Walk(CustomBadgeCriteria? criteria)
        {
            if (criteria is null) return;
            Add(criteria.Metric, criteria.MetricParameter);
            if (criteria.Children is null) return;
            foreach (var child in criteria.Children) Walk(child);
        }

        foreach (var def in GetActiveDefinitions()) Add(def.Metric, def.MetricParameter);
        if (_customBadges is not null)
        {
            foreach (var custom in _customBadges.GetEnabled()) Walk(custom.Criteria);
        }

        return (genres, studios);
    }

    // Seeds each target this profile has not counted yet from the per-name
    // history, then adds one for every target this item matches, however
    // many of its names match it. Called before the per-name counters take
    // this item, so a seed is history only.
    private static void CreditTargets(
        Dictionary<string, int> targetCounts,
        Dictionary<string, int> perName,
        IEnumerable<string> targets,
        IReadOnlyList<string> names,
        Func<string, string, bool> isMatch,
        Func<Dictionary<string, int>, string, int> historyBaseline)
    {
        foreach (var target in targets)
        {
            if (!targetCounts.TryGetValue(target, out var count))
            {
                count = historyBaseline(perName, target);
            }

            if (names.Any(name => !string.IsNullOrWhiteSpace(name) && isMatch(name.Trim(), target)))
            {
                count++;
            }

            targetCounts[target] = count;
        }
    }

    // History for a genre target: the sum of every matching name. A plain
    // genre and its composite come from different providers (TMDb gives
    // movies "Action" and series "Action & Adventure"), so they rarely sit
    // on the same item and adding them up is close to exact.
    private static int GenreHistoryBaseline(Dictionary<string, int> perName, string target)
    {
        var total = 0;
        foreach (var kv in perName)
        {
            if (IsVideoGenreMatch(kv.Key, target)) total += kv.Value;
        }

        return total;
    }

    private static bool IsVideoGenreMatch(string candidateGenre, string targetGenre)
    {
        if (string.IsNullOrWhiteSpace(candidateGenre) || string.IsNullOrWhiteSpace(targetGenre))
            return false;

        if (string.Equals(candidateGenre, targetGenre, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(targetGenre, "Science Fiction", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(candidateGenre, "Sci-Fi", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(candidateGenre, "Sci Fi", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Check compound genres: split by '&', '/', ',', ';'
        var parts = candidateGenre.Split(GenreDelimiters, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                if (string.Equals(trimmed, targetGenre, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (string.Equals(targetGenre, "Science Fiction", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(trimmed, "Sci-Fi", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(trimmed, "Sci Fi", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // History for a studio target: the largest matching name. A company's
    // labels usually sit on the same item ("Walt Disney Pictures" with "Walt
    // Disney Animation Studios"), so adding them up would count those items
    // twice; the largest one never does, and is never below the exact-name
    // count this badge read before.
    private static int StudioHistoryBaseline(Dictionary<string, int> perName, string target)
    {
        var largest = 0;
        foreach (var kv in perName)
        {
            if (kv.Value > largest && IsStudioMatch(kv.Key, target)) largest = kv.Value;
        }

        return largest;
    }

    private static bool IsStudioMatch(string candidateStudio, string targetStudio)
    {
        if (string.IsNullOrWhiteSpace(candidateStudio) || string.IsNullOrWhiteSpace(targetStudio))
            return false;

        if (string.Equals(candidateStudio, targetStudio, StringComparison.OrdinalIgnoreCase))
            return true;

        if (ContainsWord(candidateStudio, targetStudio))
            return true;

        if (string.Equals(targetStudio, "HBO", StringComparison.OrdinalIgnoreCase) &&
            ContainsWord(candidateStudio, "Home Box Office"))
        {
            return true;
        }

        if (string.Equals(targetStudio, "BBC", StringComparison.OrdinalIgnoreCase) &&
            ContainsWord(candidateStudio, "British Broadcasting Corporation"))
        {
            return true;
        }

        if ((string.Equals(targetStudio, "Studio Ghibli", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(targetStudio, "Ghibli", StringComparison.OrdinalIgnoreCase)) &&
            ContainsWord(candidateStudio, "Ghibli"))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsWord(string text, string word)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(word))
            return false;

        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = index + word.Length;
            var startOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk) return true;
            index += word.Length;
        }
        return false;
    }

    private static int GetMetricValue(UserAchievementCounters counters, AchievementMetric metric, string? parameter = null, UserAchievementProfile? profile = null)
    {
        if (metric == AchievementMetric.PrestigeLevel)
        {
            return profile?.PrestigeLevel ?? 0;
        }

        if (metric == AchievementMetric.LifetimeScore)
        {
            return profile?.LifetimeScore ?? 0;
        }

        if (metric == AchievementMetric.BestComboCount)
        {
            return profile?.BestComboCount ?? 0;
        }

        if (metric == AchievementMetric.LibrariesAt100Percent)
        {
            return counters.LibrariesAt100PercentCount;
        }

        if (metric == AchievementMetric.BadgesUnlockedPercent && profile != null)
        {
            var enabled = profile.Badges.Count;
            if (enabled == 0) return 0;
            var unlocked = profile.Badges.Count(b => b.Unlocked);
            return (int)Math.Floor(100.0 * unlocked / enabled);
        }

        if (metric == AchievementMetric.MaxLibraryItemCount)
        {
            return counters.MaxLibraryItemCountValue;
        }

        if (metric == AchievementMetric.MaxMinutesInSingleDay)
        {
            return counters.MaxMinutesInSingleDay;
        }

        if (metric == AchievementMetric.DecadeItemsWatched && !string.IsNullOrWhiteSpace(parameter))
        {
            return counters.DecadeItemCounts.TryGetValue(parameter, out var dec) ? dec : 0;
        }

        if (metric == AchievementMetric.DayOfWeekItemsWatched && !string.IsNullOrWhiteSpace(parameter))
        {
            return counters.DayOfWeekItemCounts.TryGetValue(parameter, out var dow) ? dow : 0;
        }

        // Genre specialists: counted once per item when the playback is
        // recorded; a target with no count yet reads its history. See
        // CollectBadgeTargets.
        if (metric == AchievementMetric.GenreItemsWatched && !string.IsNullOrWhiteSpace(parameter))
        {
            var key = TargetKey(parameter!);
            return counters.GenreTargetCounts.TryGetValue(key, out var g)
                ? g
                : GenreHistoryBaseline(counters.GenreItemCounts, key);
        }

        // [issue #24] Parametrized MUSIC-genre metrics. Case-insensitive so a
        // "disco" badge unlocks against a "Disco"-tagged library — genre casing
        // is a common footgun and the admin shouldn't have to match it exactly.
        if (metric == AchievementMetric.MusicGenrePlays && !string.IsNullOrWhiteSpace(parameter))
        {
            return LookupGenreCountCaseInsensitive(counters.MusicGenrePlayCounts, parameter!);
        }

        if (metric == AchievementMetric.MusicGenreListeningHours && !string.IsNullOrWhiteSpace(parameter))
        {
            return (int)(LookupGenreCountCaseInsensitive(counters.MusicGenreListeningSeconds, parameter!) / 3600);
        }

        // Studio specialists. The parameter matches a studio name whole-word and
        // case-insensitively, plus a few aliases (see IsStudioMatch), so "Walt
        // Disney Pictures" counts for "Disney" and "HBO Max" for "HBO". Counted
        // once per item like the genres above.
        if (metric == AchievementMetric.StudioItemsWatched && !string.IsNullOrWhiteSpace(parameter))
        {
            var key = TargetKey(parameter!);
            return counters.StudioTargetCounts.TryGetValue(key, out var s)
                ? s
                : StudioHistoryBaseline(counters.StudioItemCounts, key);
        }

        if (metric == AchievementMetric.PersonItemsWatched && !string.IsNullOrWhiteSpace(parameter))
        {
            if (counters.DirectorItemCounts.TryGetValue(parameter, out var d)) return d;
            if (counters.ActorItemCounts.TryGetValue(parameter, out var a)) return a;
            return 0;
        }

        if (metric == AchievementMetric.LibraryCompletionPercent)
        {
            if (!string.IsNullOrWhiteSpace(parameter))
            {
                return counters.LibraryCompletionPercents.TryGetValue(parameter, out var p) ? p : 0;
            }
            return counters.BestLibraryCompletionPercent;
        }

        // [issue #79] Same two readings as the library metric above: a named
        // artist via MetricParameter, or the user's best artist when the badge
        // does not name one.
        if (metric == AchievementMetric.ArtistCompletionPercent)
        {
            if (!string.IsNullOrWhiteSpace(parameter))
            {
                return counters.ArtistCompletionPercents.TryGetValue(parameter, out var a) ? a : 0;
            }
            return counters.BestArtistCompletionPercent;
        }

        // [issue #107] Targeted metrics. A parameter with no GUID yet reads as
        // zero rather than throwing: the badge was authored by name and the
        // next recompute resolves it and rewrites the parameter.
        if (metric == AchievementMetric.ContainerCompletionPercent)
        {
            var containerKey = Helpers.TargetRef.KeyOf(parameter);
            return containerKey is not null
                && counters.ContainerCompletionPercents.TryGetValue(containerKey, out var pct)
                ? pct
                : 0;
        }

        if (metric == AchievementMetric.ItemPlayCount)
        {
            var itemKey = Helpers.TargetRef.KeyOf(parameter);
            return itemKey is not null
                && counters.ItemPlayCounts.TryGetValue(itemKey, out var plays)
                ? plays
                : 0;
        }

        // [issue #115] Games. The platform and studio readings match the
        // parameter case-insensitively, like the music genre ones: "snes"
        // and "SNES" are the same shelf. GameHours reads one target's seconds.
        if (metric == AchievementMetric.GamePlatformGames && !string.IsNullOrWhiteSpace(parameter))
        {
            return LookupGameSetCount(counters.GamesByPlatform, parameter!);
        }

        if (metric == AchievementMetric.GameStudioGames && !string.IsNullOrWhiteSpace(parameter))
        {
            return LookupGameSetCount(counters.GamesByStudio, parameter!);
        }

        if (metric == AchievementMetric.GameHours)
        {
            var gameKey = Helpers.TargetRef.KeyOf(parameter);
            return gameKey is not null
                && counters.GameSecondsByItem.TryGetValue(gameKey, out var seconds)
                ? (int)(seconds / 3600)
                : 0;
        }

        return GetSingleMetricValue(counters, metric);
    }

    private static int GetSingleMetricValue(UserAchievementCounters counters, AchievementMetric metric)
    {
        return metric switch
        {
            AchievementMetric.TotalItemsWatched => counters.TotalItemsWatched,
            AchievementMetric.MoviesWatched => counters.MoviesWatched,
            AchievementMetric.SeriesCompleted => counters.SeriesCompleted,
            AchievementMetric.LateNightSessions => counters.LateNightSessions,
            AchievementMetric.EarlyMorningSessions => counters.EarlyMorningSessions,
            AchievementMetric.WeekendSessions => counters.WeekendSessions,
            AchievementMetric.UniqueLibrariesVisited => counters.UniqueLibrariesVisited,
            AchievementMetric.DaysWatched => counters.DaysWatched,
            AchievementMetric.CurrentWatchStreak => GetCurrentWatchStreak(counters),
            AchievementMetric.BestWatchStreak => counters.BestWatchStreak,
            AchievementMetric.MaxEpisodesInSingleDay => counters.MaxEpisodesInSingleDay,
            AchievementMetric.MaxMoviesInSingleDay => counters.MaxMoviesInSingleDay,
            AchievementMetric.UniqueDecadesWatched => counters.UniqueDecadesWatched,
            AchievementMetric.UniqueCountriesWatched => counters.UniqueCountriesWatched,
            AchievementMetric.UniqueLanguagesWatched => counters.UniqueLanguagesWatched,
            AchievementMetric.UniqueGenresWatched => counters.UniqueGenresWatched,
            AchievementMetric.TotalMinutesWatched => counters.TotalMinutesWatched > int.MaxValue ? int.MaxValue : (int)counters.TotalMinutesWatched,
            AchievementMetric.LongestItemMinutes => counters.LongestItemMinutes,
            AchievementMetric.ShortItemsWatched => counters.ShortItemsWatched,
            AchievementMetric.WatchedOnChristmas => counters.WatchedOnChristmas ? 1 : 0,
            AchievementMetric.WatchedOnNewYear => counters.WatchedOnNewYear ? 1 : 0,
            AchievementMetric.WatchedOnHalloween => counters.WatchedOnHalloween ? 1 : 0,
            AchievementMetric.WatchedOnEid => counters.WatchedOnEid ? 1 : 0,
            AchievementMetric.LongSeriesCompleted => counters.LongSeriesCompleted,
            AchievementMetric.VeryLongSeriesCompleted => counters.VeryLongSeriesCompleted,
            AchievementMetric.RewatchCount => counters.RewatchCount,
            AchievementMetric.DaysLoggedIn => counters.DaysLoggedIn,
            AchievementMetric.CurrentLoginStreak => counters.CurrentLoginStreak,
            AchievementMetric.BestLoginStreak => counters.BestLoginStreak,
            AchievementMetric.TopDirectorCount => counters.TopDirectorCount,
            AchievementMetric.TopActorCount => counters.TopActorCount,
            // v1.9.3 — new bucket counters and one-shot holiday flags.
            AchievementMetric.AfternoonSessions => counters.AfternoonSessions,
            AchievementMetric.PrimeTimeSessions => counters.PrimeTimeSessions,
            AchievementMetric.WatchedOnValentines => counters.WatchedOnValentines ? 1 : 0,
            AchievementMetric.WatchedOnEaster => counters.WatchedOnEaster ? 1 : 0,
            AchievementMetric.WatchedOnLunarNewYear => counters.WatchedOnLunarNewYear ? 1 : 0,
            AchievementMetric.WatchedOnDiwali => counters.WatchedOnDiwali ? 1 : 0,
            AchievementMetric.WatchedOnThanksgiving => counters.WatchedOnThanksgiving ? 1 : 0,
            AchievementMetric.WatchedOnIndependenceDayUS => counters.WatchedOnIndependenceDayUS ? 1 : 0,
            AchievementMetric.WatchedOnBonfireNight => counters.WatchedOnBonfireNight ? 1 : 0,
            AchievementMetric.WatchedOnBoxingDay => counters.WatchedOnBoxingDay ? 1 : 0,
            AchievementMetric.WatchedOnMothersDay => counters.WatchedOnMothersDay ? 1 : 0,
            AchievementMetric.WatchedOnFathersDay => counters.WatchedOnFathersDay ? 1 : 0,
            // v1.9.3 — Anime + pilot/completer.
            AchievementMetric.AnimeItemsWatched => counters.AnimeItemsWatched,
            AchievementMetric.SeriesSampledOnly => counters.SeriesSampledOnlyCount,
            AchievementMetric.SeriesBingedAfterPilot => counters.SeriesBingedAfterPilotCount,

            // ── v2.1.0 "Open Library" — Music + Book metrics ──────────
            AchievementMetric.MusicPlaysTotal => counters.MusicPlays,
            AchievementMetric.MusicListeningHours => counters.MusicListeningHours,
            AchievementMetric.UniqueMusicAlbums => counters.UniqueMusicAlbumsCount,
            AchievementMetric.UniqueMusicArtists => counters.UniqueMusicArtistsCount,
            AchievementMetric.UniqueMusicGenres => counters.UniqueMusicGenresCount,
            AchievementMetric.UniqueMusicDecades => counters.UniqueMusicDecadesCount,
            AchievementMetric.BooksCompleted => counters.BooksCompleted,
            AchievementMetric.AudiobookListeningHours => counters.AudiobookListeningHours,
            AchievementMetric.UniqueBookSeriesCompleted => counters.BookSeriesCompleted.Count,
            // [issue #115] Games.
            AchievementMetric.GamePlays => counters.GamePlays,
            AchievementMetric.GamePlayHours => counters.GamePlayHours,
            AchievementMetric.UniqueGamesPlayed => counters.UniqueGamesPlayed,
            AchievementMetric.UniqueGamePlatforms => counters.UniqueGamePlatforms,

            _ => 0
        };
    }

    // [issue #115] Distinct games behind a platform or studio key, matched
    // case-insensitively so a badge parameter does not have to reproduce the
    // provider's capitalisation.
    private static int LookupGameSetCount(Dictionary<string, HashSet<string>> dict, string key)
    {
        if (dict.TryGetValue(key, out var exact)) return exact.Count;
        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value.Count;
        }

        return 0;
    }

    // Approximate Saudi-calendar Eid al-Fitr and Eid al-Adha start dates.
    // Real dates depend on moon sighting and shift ±1 day regionally; the
    // window below expands each anchor by -1/+2 days so the full
    // celebration period and sighting variance are covered.
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2024 = { (4, 10), (6, 16) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2025 = { (3, 30), (6, 6) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2026 = { (3, 20), (5, 27) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2027 = { (3, 9), (5, 17) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2028 = { (2, 26), (5, 5) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2029 = { (2, 14), (4, 24) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2030 = { (2, 4), (4, 13) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2031 = { (1, 24), (4, 2) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2032 = { (1, 14), (3, 22) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2033 = { (1, 2), (3, 11), (12, 23) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2034 = { (12, 12), (2, 28) };
    private static readonly (int Month, int Day)[] _eidAnchorsByYear2035 = { (12, 2), (2, 18) };

    private static (int Month, int Day)[] GetEidAnchors(int year)
    {
        return year switch
        {
            2024 => _eidAnchorsByYear2024,
            2025 => _eidAnchorsByYear2025,
            2026 => _eidAnchorsByYear2026,
            2027 => _eidAnchorsByYear2027,
            2028 => _eidAnchorsByYear2028,
            2029 => _eidAnchorsByYear2029,
            2030 => _eidAnchorsByYear2030,
            2031 => _eidAnchorsByYear2031,
            2032 => _eidAnchorsByYear2032,
            2033 => _eidAnchorsByYear2033,
            2034 => _eidAnchorsByYear2034,
            2035 => _eidAnchorsByYear2035,
            _ => Array.Empty<(int, int)>()
        };
    }

    // ── v1.9.3 holiday helpers ──────────────────────────────────────────
    // Anonymous Gregorian algorithm for Western Easter Sunday.
    private static DateTime ComputeEaster(int year)
    {
        int a = year % 19;
        int b = year / 100;
        int c = year % 100;
        int d = b / 4;
        int e = b % 4;
        int f = (b + 8) / 25;
        int g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4;
        int k = c % 4;
        int l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31;
        int day = ((h + l - 7 * m + 114) % 31) + 1;
        return new DateTime(year, month, day);
    }

    private static bool IsEaster(DateTimeOffset timestamp)
    {
        var d = ComputeEaster(timestamp.Year);
        return timestamp.Month == d.Month && timestamp.Day == d.Day;
    }

    // Lunar New Year (Chinese) — table-based since the date depends on the
    // lunar calendar. Covers 2020–2035; outside that returns false (badge
    // simply won't unlock). Extend annually.
    private static readonly Dictionary<int, (int Month, int Day)> _lunarNewYearByYear = new()
    {
        { 2020, (1, 25) }, { 2021, (2, 12) }, { 2022, (2, 1) },  { 2023, (1, 22) },
        { 2024, (2, 10) }, { 2025, (1, 29) }, { 2026, (2, 17) }, { 2027, (2, 6) },
        { 2028, (1, 26) }, { 2029, (2, 13) }, { 2030, (2, 3) },  { 2031, (1, 23) },
        { 2032, (2, 11) }, { 2033, (1, 31) }, { 2034, (2, 19) }, { 2035, (2, 8) }
    };

    private static bool IsLunarNewYear(DateTimeOffset timestamp)
    {
        return _lunarNewYearByYear.TryGetValue(timestamp.Year, out var d)
            && timestamp.Month == d.Month && timestamp.Day == d.Day;
    }

    // Diwali (varies — usually Oct/Nov). Table covers 2020–2035.
    private static readonly Dictionary<int, (int Month, int Day)> _diwaliByYear = new()
    {
        { 2020, (11, 14) }, { 2021, (11, 4) },  { 2022, (10, 24) }, { 2023, (11, 12) },
        { 2024, (11, 1) },  { 2025, (10, 20) }, { 2026, (11, 8) },  { 2027, (10, 29) },
        { 2028, (11, 17) }, { 2029, (11, 5) },  { 2030, (10, 26) }, { 2031, (11, 14) },
        { 2032, (11, 2) },  { 2033, (10, 22) }, { 2034, (11, 10) }, { 2035, (10, 30) }
    };

    private static bool IsDiwali(DateTimeOffset timestamp)
    {
        return _diwaliByYear.TryGetValue(timestamp.Year, out var d)
            && timestamp.Month == d.Month && timestamp.Day == d.Day;
    }

    // US Thanksgiving — 4th Thursday of November.
    private static bool IsUsThanksgiving(DateTimeOffset timestamp)
    {
        if (timestamp.Month != 11) return false;
        var firstOfMonth = new DateTime(timestamp.Year, 11, 1);
        // Days until first Thursday
        int offset = ((int)DayOfWeek.Thursday - (int)firstOfMonth.DayOfWeek + 7) % 7;
        var fourthThursday = firstOfMonth.AddDays(offset + 21);
        return timestamp.Day == fourthThursday.Day;
    }

    // Mother's Day (US convention) — 2nd Sunday of May.
    private static bool IsMothersDayUS(DateTimeOffset timestamp)
    {
        if (timestamp.Month != 5) return false;
        var firstOfMay = new DateTime(timestamp.Year, 5, 1);
        int offset = ((int)DayOfWeek.Sunday - (int)firstOfMay.DayOfWeek + 7) % 7;
        var secondSunday = firstOfMay.AddDays(offset + 7);
        return timestamp.Day == secondSunday.Day;
    }

    // Father's Day — 3rd Sunday of June (US/UK/most countries).
    private static bool IsFathersDay(DateTimeOffset timestamp)
    {
        if (timestamp.Month != 6) return false;
        var firstOfJune = new DateTime(timestamp.Year, 6, 1);
        int offset = ((int)DayOfWeek.Sunday - (int)firstOfJune.DayOfWeek + 7) % 7;
        var thirdSunday = firstOfJune.AddDays(offset + 14);
        return timestamp.Day == thirdSunday.Day;
    }

    private static bool IsEidWindow(DateTimeOffset timestamp)
    {
        var date = timestamp.Date;
        foreach (var anchor in GetEidAnchors(date.Year))
        {
            var anchorDate = new DateTime(date.Year, anchor.Month, anchor.Day);
            var diff = (date - anchorDate).TotalDays;
            if (diff >= -1 && diff <= 3)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsBadgeEnabled(string badgeId)
    {
        var config = Plugin.Instance?.Configuration;
        if (config?.DisabledBadgeIds is null || config.DisabledBadgeIds.Count == 0)
        {
            return true;
        }

        return !config.DisabledBadgeIds.Contains(badgeId, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsBadgeCategoryDisabled(string? category, List<string>? disabledCategories)
    {
        if (disabledCategories is null || disabledCategories.Count == 0) return false;
        if (string.IsNullOrWhiteSpace(category)) return false;
        return disabledCategories.Contains(category, StringComparer.OrdinalIgnoreCase);
    }

    public bool ResetUserProgress(string userId)
    {
        userId = NormalizeUserId(userId);
        lock (_lock)
        {
            if (!_userProfiles.Remove(userId))
            {
                return false;
            }

            Save();
            _logger.LogInformation("Reset achievement progress for user {UserId}", userId);
            _auditLog?.Log(userId, ResolveUserName(userId), "admin-reset", "Progress reset by admin");
            return true;
        }
    }

    /// <summary>
    /// Permanently removes achievement profiles whose Jellyfin account no longer
    /// exists. The read-time <see cref="UserExists"/> filters already hide these
    /// from leaderboards and server stats; this reclaims their on-disk storage.
    /// Returns the count pruned.
    /// </summary>
    public int PruneDeletedUsers()
    {
        lock (_lock)
        {
            var stale = _userProfiles.Values
                .Where(p => !UserExists(p.UserId))
                .Select(p => p.UserId)
                .ToList();

            var pruned = 0;
            foreach (var id in stale)
            {
                if (_userProfiles.Remove(id))
                {
                    pruned++;
                }
            }

            if (pruned > 0)
            {
                Save();
                _logger.LogInformation("[AchievementBadges] Pruned {Count} achievement profile(s) for deleted accounts.", pruned);
                _auditLog?.Log(string.Empty, string.Empty, "admin-prune", $"Pruned {pruned} deleted-account profile(s)");
            }

            return pruned;
        }
    }

    private List<AchievementBadge> GetEnabledBadgeClones(UserAchievementProfile profile)
    {
        var defsById = GetActiveDefinitions()
            .ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);

        var userSpoilerMode = profile.Preferences?.SpoilerMode ?? false;
        var adminForceSpoiler = Plugin.Instance?.Configuration?.ForceSpoilerMode ?? false;
        var spoilerMode = userSpoilerMode || adminForceSpoiler;
        var userExtremeSpoiler = profile.Preferences?.ExtremeSpoilerMode ?? false;
        var adminForceExtremeSpoiler = Plugin.Instance?.Configuration?.ForceExtremeSpoilerMode ?? false;
        var extremeSpoilerMode = userExtremeSpoiler || adminForceExtremeSpoiler;
        var disabledCategories = Plugin.Instance?.Configuration?.DisabledBadgeCategories;
        var lang = profile.Preferences?.Language ?? "default";

        var result = new List<AchievementBadge>();
        foreach (var b in profile.Badges)
        {
            if (!IsBadgeEnabled(b.Id)) continue;
            if (IsBadgeCategoryDisabled(b.Category, disabledCategories)) continue;

            // Extreme spoiler mode: completely omit locked badges from the list
            if (extremeSpoilerMode && !b.Unlocked) continue;

            var isSecret = defsById.TryGetValue(b.Id, out var def) && def.IsSecret;

            var clone = CloneBadge(b);
            // Localize before applying spoiler masking — spoilers take precedence
            // so "???" shouldn't be localized away.
            Helpers.BadgeLocalizer.Localize(clone, lang);

            if (isSecret && !clone.Unlocked)
            {
                clone.Title = "???";
                clone.Description = "Hidden achievement — keep watching to discover it.";
                clone.Icon = "help";
            }
            else if (spoilerMode && !clone.Unlocked)
            {
                clone.Description = "???";
            }

            result.Add(clone);
        }
        return result;
    }

    /// <summary>
    /// Consecutive days of watch activity ending at the most recent one.
    /// Public so QuestService can read the same number the profile shows
    /// instead of substituting the all-time best.
    /// </summary>
    public static int GetCurrentWatchStreak(UserAchievementCounters counters)
    {
        if (counters.WatchDates.Count == 0)
        {
            return 0;
        }

        var dates = counters.WatchDates
            .Select(d => DateOnly.TryParse(d, out var parsed) ? parsed : default)
            .Where(d => d != default)
            .OrderByDescending(d => d)
            .ToList();

        if (dates.Count == 0)
        {
            return 0;
        }

        var streak = 1;
        var current = dates[0];

        for (var i = 1; i < dates.Count; i++)
        {
            if (dates[i] == current.AddDays(-1))
            {
                streak++;
                current = dates[i];
            }
            else if (dates[i] == current)
            {
                continue;
            }
            else
            {
                break;
            }
        }

        return streak;
    }

    // Additional safety-net file paths. Kept next to badges.json.
    // - .bak: rolling backup written before every Save. Last-known-good.
    // - .recovery: where we dump in-session state when the primary file is
    //   quarantined, so the user's play-session progress isn't lost
    //   forever on the next restart.
    private string BakPath => _dataFilePath + ".bak";
    private string RecoveryPath => _dataFilePath + ".recovery";

    // Summary of what Load() did this process, surfaced via the /test
    // endpoint so the admin can see recovery activity. Written from a
    // single Load() callsite during plugin init and read concurrently
    // afterwards — Volatile semantics not required because reference
    // assignment is atomic on .NET and the only writer runs before any
    // controller method that reads it.
    public static string LastLoadSummary { get; internal set; } = "not loaded yet";

    private bool TryParseStore(string path, out UserBadgeStore? store, out string? error)
    {
        store = null;
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "missing"; return false; }
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) { error = "empty"; return false; }
            store = JsonSerializer.Deserialize<UserBadgeStore>(json, _jsonOptions);
            return store != null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void Load()
    {
        if (!File.Exists(_dataFilePath) && !File.Exists(BakPath) && !File.Exists(RecoveryPath))
        {
            _userProfiles = new Dictionary<string, UserAchievementProfile>();
            LastLoadSummary = "Fresh install — no badges.json on disk.";
            _logger.LogInformation("[AchievementBadges] {Summary}", LastLoadSummary);
            return;
        }

        // Recovery chain — try primary, then .bak, then .recovery. Only
        // after all three fail do we quarantine and give up. This replaces
        // the v1.7.2 quarantine-or-die logic that left users with no way
        // back from a single corrupt primary file.
        UserBadgeStore? store;
        string? primaryErr;
        string? bakErr = null;
        string? recErr = null;
        var loadedFromFallback = false;
        string loadedFrom = "primary";

        if (!TryParseStore(_dataFilePath, out store, out primaryErr))
        {
            _logger.LogWarning("[AchievementBadges] Primary badges.json unreadable ({Err}). Trying .bak...", primaryErr);
            if (TryParseStore(BakPath, out store, out bakErr))
            {
                loadedFromFallback = true;
                loadedFrom = ".bak";
                _logger.LogWarning("[AchievementBadges] Recovered from badges.json.bak. Will re-promote to primary on first successful Save.");
            }
            else
            {
                _logger.LogWarning("[AchievementBadges] .bak also unreadable ({Err}). Trying .recovery...", bakErr);
                if (TryParseStore(RecoveryPath, out store, out recErr))
                {
                    loadedFromFallback = true;
                    loadedFrom = ".recovery";
                    _logger.LogWarning("[AchievementBadges] Recovered from badges.json.recovery. Will re-promote to primary on first successful Save.");
                }
                else
                {
                    // All three failed. Quarantine primary + set _loadFailed.
                    _loadFailed = true;
                    _userProfiles = new Dictionary<string, UserAchievementProfile>();
                    try
                    {
                        if (File.Exists(_dataFilePath))
                        {
                            var quarantine = _dataFilePath + ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
                            File.Copy(_dataFilePath, quarantine, overwrite: false);
                            LastLoadSummary = "ALL 3 files unreadable. Quarantined primary to " + Path.GetFileName(quarantine) + ". Primary=" + primaryErr + " bak=" + bakErr + " recovery=" + recErr + ". SAVES DISABLED — restart after restoring a .corrupt-* or .bak file.";
                        }
                        else
                        {
                            LastLoadSummary = "Primary missing, .bak=" + bakErr + ", .recovery=" + recErr + ". SAVES DISABLED this session.";
                        }
                        _logger.LogCritical("[AchievementBadges] {Summary}", LastLoadSummary);
                    }
                    catch (Exception copyEx)
                    {
                        LastLoadSummary = "All recovery attempts failed + quarantine copy failed: " + copyEx.Message;
                        _logger.LogCritical(copyEx, "[AchievementBadges] {Summary}", LastLoadSummary);
                    }
                    return;
                }
            }
        }

        // If we only loaded from a fallback, capture that in the summary
        // so the admin sees it surfaced via /test or logs.
        if (loadedFromFallback)
        {
            LastLoadSummary = "Primary badges.json unreadable (" + primaryErr + "); successfully loaded from " + loadedFrom + ".";
        }

        var rawProfiles = store?.UserProfiles ?? new Dictionary<string, UserAchievementProfile>();
        _userProfiles = new Dictionary<string, UserAchievementProfile>();
        var migrated = false;

        foreach (var pair in rawProfiles)
        {
            // Per-profile try: one corrupt profile must NOT poison the whole
            // load. Previously a single bad entry triggered the outer catch
            // and every user's progress was lost on the next Save().
            try
            {
                var canonicalKey = NormalizeUserId(pair.Key);
                var profile = pair.Value;
                if (profile == null) continue;
                profile.UserId = canonicalKey;
                profile.Preferences ??= new UserNotificationPreferences();

                // v1.9.8: previous builds accidentally defaulted the visual
                // "Mute toasts while watching" preference to enabled. That
                // made achievement popups disappear during movies/episodes
                // even though the global toast setting was on. Migrate old
                // profiles once so playback toasts show again by default;
                // users who prefer hiding them can re-enable the setting.
                if (profile.Preferences.ToastPlaybackMuteDefaultMigrated != true)
                {
                    profile.Preferences.MuteToastsDuringPlayback = false;
                    profile.Preferences.ToastPlaybackMuteDefaultMigrated = true;
                    migrated = true;
                }

                // [#136] ToastPosition used to default to "top-right" for every
                // profile, so a stored "top-right" is indistinguishable from
                // "never chose". Read it as no choice once, so existing users
                // follow the admin's DefaultToastPosition until they pick one.
                // That default is itself top-right unless the admin changes
                // it, so nothing moves on upgrade. The marker keeps a later
                // explicit top-right from being reinterpreted.
                if (profile.Preferences.ToastPositionDefaultMigrated != true)
                {
                    if (string.Equals(profile.Preferences.ToastPosition?.Trim(), ToastPlacement.TopRight, StringComparison.OrdinalIgnoreCase))
                    {
                        profile.Preferences.ToastPosition = ToastPlacement.ServerDefault;
                    }
                    profile.Preferences.ToastPositionDefaultMigrated = true;
                    migrated = true;
                }

                if (_userProfiles.TryGetValue(canonicalKey, out var existing))
                {
                    _userProfiles[canonicalKey] = MergeProfiles(existing, profile);
                    migrated = true;
                }
                else
                {
                    _userProfiles[canonicalKey] = profile;
                }

                if (!string.Equals(pair.Key, canonicalKey, StringComparison.Ordinal))
                {
                    migrated = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AchievementBadges] Skipped corrupt profile entry for key {Key}.", pair.Key);
            }
        }

        // SyncDefinitions / EvaluateBadges per profile in its OWN try so a
        // single broken profile doesn't prevent every other user from being
        // loaded.
        //
        // CRITICAL: pass silent=true + UnixEpoch timestamp so any badge
        // that newly unlocks during the load pass (because a new definition
        // was added in this release whose threshold the user's existing
        // counters already meet) does NOT fire a webhook, audit entry, or
        // client toast. v1.8.7 patched the same issue in EvaluateAllProfiles
        // but missed this synchronous load-path call, which runs BEFORE the
        // 8s-delayed SafeStartupRunner and was the true origin of the
        // "update = every achievement re-toasts" cascade.
        var epochStamp = DateTimeOffset.UnixEpoch;
        foreach (var profile in _userProfiles.Values)
        {
            try
            {
                SyncDefinitions(profile, profile.UserId);
                EvaluateBadges(profile, profile.UserId, silent: true, unlockTimestamp: epochStamp);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AchievementBadges] Error evaluating badges for user {User} on load; keeping stored profile as-is.", profile.UserId);
            }
        }

        if (migrated)
        {
            _logger.LogInformation("Canonicalized achievement profile user keys.");
            Save();
        }

        _logger.LogInformation("Loaded achievement data for {UserCount} users.", _userProfiles.Count);
    }

    // v1.8.57: debounce. Save() used to write the entire user store on every
    // playback event — 27 call sites, frequently inside lock(_lock). With
    // multiple users watching, that's a serialise-and-rename storm.
    // The debouncer collapses back-to-back saves within DebounceMs into a
    // single disk write. In-memory state is always current; the worst-case
    // crash window shifts from instant to ~1.5s of unpersisted progress.
    // Flush() is called from FlushPendingSave() at shutdown / on demand.
    private const int DebounceMs = 1500;
    private readonly object _saveLock = new();
    private Timer? _saveTimer;
    private bool _savePending;

    /// <summary>[v2.1.0 "Open Library" M6] Public hook for services that
    /// mutate badge state outside the normal RecordPlayback /
    /// EvaluateBadges pipeline (e.g. <c>TimeWindowedRecomputeService</c>
    /// cleanup). Forces an immediate persist to the badges.json sidecar
    /// so admin-initiated changes survive a restart.</summary>
    public void SaveExternallyChangedProfiles()
    {
        lock (_lock)
        {
            Save();
        }
    }

    private void Save()
    {
        if (_loadFailed)
        {
            // Loaded into a quarantined state — write straight to .recovery
            // immediately (no debounce) so manual recovery has the latest.
            SaveImmediate();
            return;
        }
        lock (_saveLock)
        {
            _savePending = true;
            if (_saveTimer == null)
            {
                _saveTimer = new Timer(_ => FlushDebouncedSave(), null, DebounceMs, Timeout.Infinite);
            }
            else
            {
                _saveTimer.Change(DebounceMs, Timeout.Infinite);
            }
        }
    }

    private void FlushDebouncedSave()
    {
        bool shouldRun;
        lock (_saveLock)
        {
            shouldRun = _savePending;
            _savePending = false;
        }
        if (!shouldRun) return;
        try
        {
            // SaveImmediate takes _lock to snapshot _userProfiles safely.
            lock (_lock)
            {
                SaveImmediate();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AchievementBadges] Debounced Save flush failed.");
        }
    }

    // v1.9.7: release the debounce Timer on plugin unload so it doesn't
    // keep a delegate rooted to `this` across reloads.
    public void Dispose()
    {
        FlushDebouncedSave();
        lock (_saveLock)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Flush any pending debounced save synchronously. Call before shutdown
    /// or when the caller absolutely needs the disk to be current (e.g. an
    /// admin export endpoint).
    /// </summary>
    public void FlushPendingSave()
    {
        FlushDebouncedSave();
    }

    private void SaveImmediate()
    {
        var store = new UserBadgeStore
        {
            UserProfiles = _userProfiles
        };
        var json = JsonSerializer.Serialize(store, _jsonOptions);

        // When Load() quarantined the primary file, we no longer refuse to
        // save — that meant a user playing during the session never had
        // their progress persisted, so "restart Jellyfin" felt like another
        // reset. Instead, write in-session state to `.recovery` next to
        // the primary. On next startup Load() will try primary, then .bak,
        // then .recovery (see TryParseStore chain), so session progress
        // survives. Primary is NEVER touched while _loadFailed so the
        // quarantined-or-corrupt original is preserved for manual recovery.
        if (_loadFailed)
        {
            try
            {
                var tmpR = RecoveryPath + ".tmp";
                File.WriteAllText(tmpR, json);
                File.Move(tmpR, RecoveryPath, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AchievementBadges] Failed to write recovery file during _loadFailed session.");
            }
            return;
        }

        // Atomic write: serialize to .tmp then rename. Prevents JSON corruption
        // if the process is killed / machine loses power mid-write, which would
        // otherwise wipe every user's unlocked badges.
        var tmp = _dataFilePath + ".tmp";
        File.WriteAllText(tmp, json);

        // Rolling backup — before the atomic replace, copy the current good
        // file to badges.json.bak. On a future bad in-memory state this gives
        // the admin a one-step revert (cp badges.json.bak badges.json).
        try
        {
            if (File.Exists(_dataFilePath))
            {
                var bak = _dataFilePath + ".bak";
                File.Copy(_dataFilePath, bak, overwrite: true);
            }
        }
        catch { /* backup is best-effort; don't block the real save */ }

        // Once per UTC day, keep a dated copy of the previous state
        // under {pluginData}/backups. The .bak above rotates on every save,
        // so its recovery window is minutes; the dated snapshots let an
        // accidental scan or a corrupted write be rolled back days later.
        try
        {
            WriteDailySnapshot();
        }
        catch { /* snapshot housekeeping must never block the real save */ }

        File.Move(tmp, _dataFilePath, overwrite: true);
    }

    private void WriteDailySnapshot()
    {
        var retention = Plugin.Instance?.Configuration?.SnapshotRetentionDays ?? 14;
        WriteDailySnapshotCore(_dataFilePath, DateOnly.FromDateTime(DateTime.UtcNow), retention);
    }

    /// <summary>
    /// Testable core of the daily snapshot: copies the current data file to
    /// backups/badges-yyyy-MM-dd.json at most once per day, then prunes
    /// snapshots older than the retention window. Pruning matches by file
    /// name date, never by file timestamps, so copied or restored files
    /// behave predictably. A retention of zero disables the feature.
    /// </summary>
    public static void WriteDailySnapshotCore(string dataFilePath, DateOnly today, int retentionDays)
    {
        if (retentionDays <= 0 || !File.Exists(dataFilePath))
        {
            return;
        }

        var parent = Path.GetDirectoryName(dataFilePath);
        if (string.IsNullOrEmpty(parent))
        {
            return;
        }

        var dir = Path.Combine(parent, "backups");
        var snapshot = Path.Combine(dir, "badges-" + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");
        if (File.Exists(snapshot))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        File.Copy(dataFilePath, snapshot);

        var cutoff = today.AddDays(-retentionDays);
        foreach (var file in Directory.GetFiles(dir, "badges-*.json"))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            var datePart = stem.Length > 7 ? stem[7..] : string.Empty;
            if (DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate)
                && fileDate < cutoff)
            {
                File.Delete(file);
            }
        }
    }

    private static int CalendarDaysSinceFirstWatch(UserAchievementCounters c)
    {
        if (c.WatchDates.Count == 0) return 1;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly earliest = today;
        foreach (var d in c.WatchDates)
        {
            if (DateOnly.TryParse(d, out var parsed) && parsed < earliest)
                earliest = parsed;
        }
        return Math.Max(1, today.DayNumber - earliest.DayNumber);
    }

    private static AchievementBadge CreateBadgeFromDefinition(AchievementDefinition def, string userId)
    {
        return new AchievementBadge
        {
            Id = def.Id,
            UserId = userId,
            Key = def.Key,
            Title = def.Title,
            Description = def.Description,
            Icon = def.Icon,
            Category = def.Category,
            Unlocked = false,
            UnlockedAt = null,
            CurrentValue = 0,
            TargetValue = def.TargetValue,
            Rarity = def.Rarity
        };
    }

    private static AchievementBadge CloneBadge(AchievementBadge badge)
    {
        return new AchievementBadge
        {
            Id = badge.Id,
            UserId = badge.UserId,
            Key = badge.Key,
            Title = badge.Title,
            Description = badge.Description,
            Icon = badge.Icon,
            Category = badge.Category,
            Unlocked = badge.Unlocked,
            UnlockedAt = badge.UnlockedAt,
            UnlockDeviceId = badge.UnlockDeviceId,
            CurrentValue = badge.CurrentValue,
            TargetValue = badge.TargetValue,
            Rarity = badge.Rarity
        };
    }

    /// <summary>[v2.1.0 "Open Library", issue #25] Decides whether a played
    /// item counts as anime. Three signals, OR'd together:
    /// <list type="bullet">
    ///   <item>LibraryName matches any entry in <c>AnimeLibraries</c>
    ///         (case-insensitive equality).</item>
    ///   <item>Any of the item's Genres contains any of <c>AnimeGenres</c>
    ///         as a case-insensitive substring (default: "anime").</item>
    ///   <item>Any of the item's Tags contains any of <c>AnimeTags</c>
    ///         as a case-insensitive substring (default: "anime").</item>
    /// </list>
    /// Genres / Tags include both the item's own values AND those of its
    /// parent Series (unioned in <c>PlaybackCompletionTracker.GetEffective*</c>).
    /// </summary>
    private static bool IsAnimeContent(PlaybackContext context)
    {
        var cfg = Plugin.Instance?.Configuration;

        // Library-name allowlist — case-insensitive equality.
        var animeLibs = cfg?.AnimeLibraries;
        if (animeLibs is { Count: > 0 } && !string.IsNullOrWhiteSpace(context.LibraryName))
        {
            foreach (var lib in animeLibs)
            {
                if (!string.IsNullOrWhiteSpace(lib)
                    && string.Equals(context.LibraryName.Trim(), lib.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // Substring match against Genres or Tags. v2.0.x only checked
        // Genres with a hard-coded "anime" — v2.1.0 reads the
        // admin-configured lists (default ["anime"] for both) and
        // matches case-insensitively against both fields.
        var animeGenreSubstrings = cfg?.AnimeGenres;
        var animeTagSubstrings = cfg?.AnimeTags;

        if (ContainsAnySubstring(context.Genres, animeGenreSubstrings)) return true;
        if (ContainsAnySubstring(context.Tags, animeTagSubstrings)) return true;

        return false;
    }

    /// <summary>[v2.1.0 "Open Library"] Case-insensitive substring sweep —
    /// returns true when any value in <paramref name="haystack"/> contains
    /// any of the <paramref name="needles"/>. Empty / null inputs return
    /// false (no false-positives from missing config).</summary>
    private static bool ContainsAnySubstring(System.Collections.Generic.IReadOnlyList<string>? haystack,
                                             System.Collections.Generic.IReadOnlyList<string>? needles)
    {
        if (haystack is null || haystack.Count == 0) return false;
        if (needles is null || needles.Count == 0) return false;
        foreach (var hay in haystack)
        {
            if (string.IsNullOrWhiteSpace(hay)) continue;
            foreach (var needle in needles)
            {
                if (string.IsNullOrWhiteSpace(needle)) continue;
                if (hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
        }
        return false;
    }
}
