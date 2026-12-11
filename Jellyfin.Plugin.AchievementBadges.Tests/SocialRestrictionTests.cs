using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AchievementBadges.Api;
using Jellyfin.Plugin.AchievementBadges.Configuration;
using Jellyfin.Plugin.AchievementBadges.Helpers;
using Jellyfin.Plugin.AchievementBadges.Models;
using Jellyfin.Plugin.AchievementBadges.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AchievementBadges.Tests;

/// <summary>
/// [issue #167] An admin can take chosen accounts out of Friends and messaging,
/// for a shared family account a young child uses. Such an account cannot send
/// or receive friend requests or messages and does not show up in anyone's
/// friend search or friends list; everyone else is unaffected.
/// </summary>
public class SocialRestrictionTests : IDisposable
{
    private const string Kid = "a1a1a1a1-0000-0000-0000-000000000001";
    private const string Parent = "a1a1a1a1-0000-0000-0000-000000000002";
    private const string Sibling = "a1a1a1a1-0000-0000-0000-000000000003";
    private const string Stranger = "a1a1a1a1-0000-0000-0000-000000000004";

    private readonly string _dataDir;
    private readonly Mock<IUserManager> _users = new();
    private readonly AchievementBadgeService _badges;
    private readonly FriendsService _friends;
    private readonly MessagingService _messaging;
    private readonly IDisposable _restriction;

    public SocialRestrictionTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "absocial_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_dataDir);

        var all = new[] { Kid, Parent, Sibling, Stranger }
            .Select((id, i) => NewUser(id, "user" + i)).ToList();
        foreach (var u in all) _users.Setup(m => m.GetUserById(u.Id)).Returns(u);
#if NET10_0_OR_GREATER
        _users.Setup(m => m.GetUsers()).Returns(all);
#else
        _users.SetupGet(m => m.Users).Returns(all);
#endif

        _badges = new AchievementBadgeService(
            paths.Object, _users.Object,
            new WebhookNotifier(NullLogger<WebhookNotifier>.Instance),
            new AuditLogService(paths.Object, NullLogger<AuditLogService>.Instance),
            NullLogger<AchievementBadgeService>.Instance);
        _friends = new FriendsService(_badges, new Mock<ISessionManager>().Object, _users.Object,
            new Mock<ILibraryManager>().Object, new Mock<IUserDataManager>().Object);
        _messaging = new MessagingService(paths.Object, _friends, _badges, _users.Object, new Mock<ILibraryManager>().Object,
            NullLogger<MessagingService>.Instance);

        // Friends with everyone in the family before the admin restricted the kid.
        MakeFriends(Kid, Parent);
        MakeFriends(Kid, Sibling);
        MakeFriends(Parent, Sibling);

        _restriction = SocialRestriction.UseListForTesting(new[] { Kid });
    }

    public void Dispose()
    {
        _restriction.Dispose();
        _messaging.Dispose();
        try { Directory.Delete(_dataDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------ the rule

    [Theory]
    [InlineData("a1a1a1a1-0000-0000-0000-000000000001", true)]
    [InlineData("a1a1a1a1000000000000000000000001", true)]
    [InlineData("A1A1A1A1-0000-0000-0000-000000000001", true)]
    [InlineData("a1a1a1a1-0000-0000-0000-000000000002", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not-a-guid", false)]
    public void IdsMatchInEitherForm(string? id, bool expected)
    {
        Assert.Equal(expected, SocialRestriction.IsRestricted(new[] { "a1a1a1a1000000000000000000000001" }, id));
    }

    [Fact]
    public void TheListIsEmptyByDefault()
    {
        Assert.Empty(new PluginConfiguration().FriendsDisabledUserIds);
    }

    [Fact]
    public void SavingKeepsOnlyValidIdsOnce()
    {
        var stored = SocialRestriction.Normalize(new[] { Kid, Kid.ToUpperInvariant(), "junk", "", Guid.Empty.ToString(), Parent.Replace("-", "") });
        Assert.Equal(new[] { N(Kid), N(Parent) }, stored);
        Assert.True(SocialRestriction.Normalize(Enumerable.Range(0, 900).Select(_ => Guid.NewGuid().ToString())).Count <= SocialRestriction.MaxEntries);
    }

    // ------------------------------------------------------------- friends

    [Fact]
    public void NobodyCanSendTheRestrictedAccountAFriendRequest()
    {
        var (ok, _) = _friends.SendRequest(Stranger, Kid);
        Assert.False(ok);
        Assert.DoesNotContain(N(Stranger), _badges.GetOrCreateProfileDirect(Kid).FriendRequestsReceived ?? new List<string>());
    }

    [Fact]
    public void ARequestTheRestrictedAccountSentBeforeCannotBeAccepted()
    {
        var kid = _badges.GetOrCreateProfileDirect(Kid);
        kid.FriendRequestsSent.Add(N(Stranger));
        _badges.SaveProfileDirect(kid);
        var stranger = _badges.GetOrCreateProfileDirect(Stranger);
        stranger.FriendRequestsReceived.Add(N(Kid));
        _badges.SaveProfileDirect(stranger);

        Assert.False(_friends.Accept(Stranger, Kid).ok);
        Assert.DoesNotContain(N(Kid), _badges.GetOrCreateProfileDirect(Stranger).Friends);
    }

    [Fact]
    public void OthersNoLongerSeeTheRestrictedAccountInTheirFriendsList()
    {
        var ids = FriendIds(_friends.List(Parent));
        Assert.Contains(N(Sibling), ids);
        Assert.DoesNotContain(N(Kid), ids);
    }

    [Fact]
    public void FriendSearchLeavesTheRestrictedAccountOut()
    {
        var ids = _badges.GetUserDirectory(Stranger).Select(o => (string)o.GetType().GetProperty("Id")!.GetValue(o)!).ToList();
        Assert.Contains(N(Parent), ids);
        Assert.DoesNotContain(N(Kid), ids);
    }

    [Fact]
    public void EverythingComesBackWhenTheAdminLiftsIt()
    {
        using (SocialRestriction.UseListForTesting(Array.Empty<string>()))
        {
            Assert.Contains(N(Kid), FriendIds(_friends.List(Parent)));
            Assert.True(_messaging.SendToConversation(Parent, "parent", _messaging.GetOrCreateDm(Parent, Kid).Id, "hi", null).ok);
        }
    }

    // ----------------------------------------------------------- messaging

    [Fact]
    public void AnExistingFriendCannotMessageTheRestrictedAccount()
    {
        var dm = _messaging.GetOrCreateDm(Parent, Kid);
        var (ok, _, msg) = _messaging.SendToConversation(Parent, "parent", dm.Id, "hello", null);
        Assert.False(ok);
        Assert.Null(msg);
        Assert.True(_messaging.SendToConversation(Parent, "parent", _messaging.GetOrCreateDm(Parent, Sibling).Id, "hello", null).ok);
    }

    [Fact]
    public void TheRestrictedAccountCannotBeAddedToAGroup()
    {
        Assert.False(_messaging.CreateGroup(Parent, "family", new List<string> { Kid, Sibling }).ok);

        MakeFriends(Parent, Stranger);
        var (ok, _, group) = _messaging.CreateGroup(Parent, "grown-ups", new List<string> { Sibling, Stranger });
        Assert.True(ok);
        Assert.False(_messaging.AddGroupMember(Parent, group!.Id, Kid).ok);
    }

    // ------------------------------------------------------------- routes

    /// <summary>
    /// The routes answer for the account in their {userId}, so each one that
    /// reads or writes Friends or messaging has to ask about that account and
    /// not only about the global switch, or a restricted account could still
    /// use it through the API.
    /// </summary>
    [Fact]
    public void EverySocialRouteIsGatedOnItsOwnAccount()
    {
        var social = typeof(AchievementBadgesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => (Method: m, Template: m.GetCustomAttributes().OfType<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().FirstOrDefault()?.Template))
            .Where(x => x.Template is not null
                && Regex.IsMatch(x.Template!, @"^users/\{userId\}/(friends|messages|conversations|attachments)"))
            .Select(x => x.Method.Name)
            .Distinct()
            .ToList();
        Assert.True(social.Count >= 20, "found only " + social.Count + " social routes");

        var source = File.ReadAllText(Path.Combine(RepoRoot(), "Jellyfin.Plugin.AchievementBadges", "Api", "AchievementBadgesController.cs"));
        var ungated = social.Where(name =>
        {
            var at = Regex.Match(source, @"public (?:async )?(?:Task<)?ActionResult(?:<[^>]+>)?>? " + name + @"\(");
            Assert.True(at.Success, name);
            // Up to the method's own closing brace, so the next method's gate
            // cannot stand in for a missing one.
            var close = source.IndexOf("\n    }", at.Index, StringComparison.Ordinal);
            var body = source.Substring(at.Index, (close < 0 ? source.Length : close) - at.Index);
            return !body.Contains("FriendsOnFor(userId)", StringComparison.Ordinal);
        }).ToList();
        Assert.Empty(ungated);
    }

    [Fact]
    public void TheAdminSaveLeavesTheListAloneWhenItIsNotSent()
    {
        // Nullable, so a body without the field (an older admin page, the
        // page integrations save) is told apart from an emptied list.
        Assert.Null(new AchievementBadgesController.FeatureConfigRequest().FriendsDisabledUserIds);
    }

    // ------------------------------------------------------------- helpers

    private static string N(string id) => Guid.Parse(id).ToString("N");

    private static User NewUser(string id, string name)
    {
        return new User(name, "prov", "reset") { Id = Guid.Parse(id) };
    }

    private void MakeFriends(string a, string b)
    {
        var pa = _badges.GetOrCreateProfileDirect(a);
        if (!pa.Friends.Contains(N(b))) pa.Friends.Add(N(b));
        _badges.SaveProfileDirect(pa);
        var pb = _badges.GetOrCreateProfileDirect(b);
        if (!pb.Friends.Contains(N(a))) pb.Friends.Add(N(a));
        _badges.SaveProfileDirect(pb);
    }

    private static List<string> FriendIds(object list)
    {
        var rows = (IEnumerable)list.GetType().GetProperty("Friends")!.GetValue(list)!;
        return rows.Cast<object>().Select(r => N((string)r.GetType().GetProperty("UserId")!.GetValue(r)!)).ToList();
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".github"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
