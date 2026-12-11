using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.AchievementBadges.Helpers;

/// <summary>
/// [issue #167] Accounts an admin has taken out of Friends and messaging, for
/// a shared family account a young child uses, say. Such an account has no
/// Friends button and cannot send or receive friend requests or messages, and
/// it does not appear in anyone's friend search or friends list. It keeps
/// everything else: badges, leaderboards, quests.
/// <para>
/// Narrower than <c>HideUsersHiddenFromLogin</c> (#138), which hides an
/// account from every social surface, leaderboards included, and only from
/// strangers.
/// </para>
/// </summary>
public static class SocialRestriction
{
    /// <summary>The most ids the setting keeps; a server has far fewer accounts.</summary>
    public const int MaxEntries = 500;

    private static readonly AsyncLocal<IEnumerable<string>?> TestList = new();

    /// <summary>Whether the plugin's configuration restricts this account.</summary>
    public static bool IsRestricted(string? userId)
        => IsRestricted(TestList.Value ?? Plugin.Instance?.Configuration?.FriendsDisabledUserIds, userId);

    /// <summary>
    /// For tests, which run without a plugin instance: use this list instead
    /// of the configuration until the result is disposed. Scoped to the
    /// calling flow, so tests running in parallel do not see it.
    /// </summary>
    public static IDisposable UseListForTesting(IEnumerable<string> ids)
    {
        var previous = TestList.Value;
        TestList.Value = ids;
        return new Restore(previous);
    }

    private sealed class Restore(IEnumerable<string>? previous) : IDisposable
    {
        public void Dispose() => TestList.Value = previous;
    }

    /// <summary>
    /// Pure form of <see cref="IsRestricted(string?)"/>. Ids compare as GUIDs,
    /// so the hyphenated and the 32-digit forms Jellyfin and the client both
    /// use match each other.
    /// </summary>
    public static bool IsRestricted(IEnumerable<string>? restrictedIds, string? userId)
    {
        if (restrictedIds is null || !Guid.TryParse(userId, out var id) || id == Guid.Empty) return false;
        foreach (var entry in restrictedIds)
        {
            if (Guid.TryParse(entry, out var other) && other == id) return true;
        }

        return false;
    }

    /// <summary>
    /// What the admin page posted, as the setting stores it: valid ids only,
    /// in the 32-digit form, without duplicates, at most <see cref="MaxEntries"/>.
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? ids)
    {
        if (ids is null) return new List<string>();
        return ids
            .Select(s => Guid.TryParse(s?.Trim(), out var g) && g != Guid.Empty ? g.ToString("N") : null)
            .Where(s => s is not null)
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxEntries)
            .ToList();
    }
}
