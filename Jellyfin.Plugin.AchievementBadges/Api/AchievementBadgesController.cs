using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Jellyfin.Plugin.AchievementBadges.Helpers;
using Jellyfin.Plugin.AchievementBadges.Models;
using Jellyfin.Plugin.AchievementBadges.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Jellyfin.Plugin.AchievementBadges.Api;

[ApiController]
[Authorize]
[Route("Plugins/AchievementBadges")]
[ServiceFilter(typeof(UserOwnershipFilter))]
[ServiceFilter(typeof(AdminAuditLogFilter))]
// v1.8.59 (A+): default rate-limiting policy applies to every route in this
// controller. Routes that need stricter policies (prestige-cooldown,
// recompute-cooldown, ip-30-per-min) keep their explicit method-level
// [EnableRateLimiting] which OVERRIDES this default per ASP.NET semantics.
[EnableRateLimiting("user-60-per-min")]
// Dynamic JSON responses ship Cache-Control: no-store so
// browsers and proxies never serve stale profiles, friends or quests from
// heuristic caching. The filter writes the header before the action runs,
// so routes that set an explicit policy in their body (client-script and
// asset immutable, translations no-cache, attachments private) still win.
[ResponseCache(NoStore = true)]
public class AchievementBadgesController : ControllerBase
{
    private readonly AchievementBadgeService _badgeService;
    private readonly PlaybackCompletionService _playbackCompletionService;
    private readonly WatchHistoryBackfillService _backfillService;
    private readonly LibraryCompletionService _libraryCompletionService;
    private readonly TargetProgressService _targetProgress;
    private readonly RecapService _recapService;
    private readonly RecommendationService _recommendationService;
    private readonly QuestService _questService;
    private readonly AuditLogService _auditLog;
    private readonly IUserManager _userManager;
    private readonly IAuthorizationService _authService;
    private readonly FriendsService _friendsService;
    private readonly MessagingService _messagingService;
    // v2.0 - Power-ups + Shop + Cosmetics
    private readonly PowerUpService _powerUps;
    private readonly ShopService _shop;

    public AchievementBadgesController(
        AchievementBadgeService badgeService,
        PlaybackCompletionService playbackCompletionService,
        WatchHistoryBackfillService backfillService,
        LibraryCompletionService libraryCompletionService,
        RecapService recapService,
        RecommendationService recommendationService,
        QuestService questService,
        AuditLogService auditLog,
        IUserManager userManager,
        IAuthorizationService authService,
        FriendsService friendsService,
        MessagingService messagingService,
        PowerUpService powerUps,
        ShopService shop,
        TargetProgressService targetProgress)
    {
        _targetProgress = targetProgress;
        _badgeService = badgeService;
        _playbackCompletionService = playbackCompletionService;
        _backfillService = backfillService;
        _libraryCompletionService = libraryCompletionService;
        _recapService = recapService;
        _recommendationService = recommendationService;
        _questService = questService;
        _auditLog = auditLog;
        _userManager = userManager;
        _authService = authService;
        _friendsService = friendsService;
        _messagingService = messagingService;
        _powerUps = powerUps;
        _shop = shop;
    }

    [HttpGet("test")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    public ActionResult Test()
    {
        var debug = Plugin.Instance?.Configuration?.EnableDebugEndpoints ?? false;
        if (!debug)
        {
            // Don't leak patched path / host-filesystem diagnostics or exact
            // build version to unauthenticated callers unless debug endpoints
            // are explicitly enabled by the admin. Keeps plugin fingerprinting
            // out of anon attackers' hands.
            return Ok(new { Status = "Achievement Badges plugin working!" });
        }
        return Ok(new
        {
            Status = "Achievement Badges plugin working!",
            Version = typeof(AchievementBadgesController).Assembly.GetName().Version?.ToString() ?? "unknown",
            InjectionDiag = new
            {
                WebInjectionService.DiagWebPath,
                WebInjectionService.DiagIndexFound,
                WebInjectionService.DiagIndexPatched,
                WebInjectionService.DiagPatchedPath,
                WebInjectionService.DiagLastError
            },
            EmbeddedResources = new
            {
                EnhanceJs = ResourceReader.ReadEmbeddedText("Jellyfin.Plugin.AchievementBadges.Pages.enhance.js") != null,
                SidebarJs = ResourceReader.ReadEmbeddedText("Jellyfin.Plugin.AchievementBadges.Pages.sidebar.js") != null,
                StandaloneJs = ResourceReader.ReadEmbeddedText("Jellyfin.Plugin.AchievementBadges.Pages.standalone.js") != null,
                Spritesheet = typeof(AchievementBadgesController).Assembly.GetManifestResourceStream("Jellyfin.Plugin.AchievementBadges.Pages.spritesheet.png") != null
            }
        });
    }

    [HttpGet("client-script/{name}")]
    [AllowAnonymous]
    // v1.8.60: opt out of the class-level user-60-per-min default for static
    // asset fetches. The route serves CSS/JS/JSON/PNG/MP3/SVG that the web
    // client requests several at a time on every page load. With class-level
    // rate limiting active, multiple users behind a shared NAT (households,
    // small offices) could collectively exhaust 60/min/IP and have asset
    // requests rejected. Path traversal protection (character whitelist
    // + embedded-resource lookup) is the same; only the per-IP request-rate
    // gate is removed for this single route.
    [DisableRateLimiting]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetClientScript([FromRoute] string name)
    {
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                return NotFound();
            }
        }

        // v1.9.0: long-lived cache. Plugin updates bust caches via the
        // version query (?v=1.9.0) embedded in every script/css URL by the
        // bootstrap pages — so a fresh URL on update == fresh fetch, but
        // repeat visitors during a release window pay 0 bytes over the wire.
        // `immutable` tells caches that the body for this URL never changes
        // (since the version query identifies the body), so the browser
        // skips even conditional-GET round trips.
        Response.Headers["Cache-Control"] = "public, max-age=86400, immutable";

        // v1.9.0: serve embedded text from a static cache. Reading the
        // assembly resource stream + decoding UTF-8 used to happen on every
        // request; with rate-limiting on this route disabled in v1.8.60 the
        // path is genuinely hot, so memoise to a ConcurrentDictionary keyed
        // by resource name.
        var content = GetCachedEmbeddedText(
            "Jellyfin.Plugin.AchievementBadges.Pages." + name + ".js");

        if (content is not null)
        {
            return Content(content, "application/javascript");
        }

        // Try JSON (e.g. translation files live under Pages/translations, but
        // clients can also fetch them via the flat client-script route).
        var jsonContent = GetCachedEmbeddedText(
            "Jellyfin.Plugin.AchievementBadges.Pages." + name + ".json");
        if (jsonContent is not null)
        {
            return Content(jsonContent, "application/json");
        }

        // Try CSS (the revamp stylesheet ships as a separate file so users
        // can toggle between the v1.8.10 classic look and the new design.)
        var cssContent = GetCachedEmbeddedText(
            "Jellyfin.Plugin.AchievementBadges.Pages." + name + ".css");
        if (cssContent is not null)
        {
            return Content(cssContent, "text/css");
        }

        // Try binary assets (PNG for spritesheet, etc.) — also cached.
        string[] extensions = { ".png", ".mp3", ".svg" };
        string[] mimeTypes = { "image/png", "audio/mpeg", "image/svg+xml" };
        for (int i = 0; i < extensions.Length; i++)
        {
            var resourceName = "Jellyfin.Plugin.AchievementBadges.Pages." + name + extensions[i];
            var bytes = GetCachedEmbeddedBytes(resourceName);
            if (bytes != null)
            {
                return File(bytes, mimeTypes[i]);
            }
        }

        return NotFound();
    }

    // v2.0.x: dedicated streaming endpoint for video/image backgrounds stored
    // under Pages/assets/. Kept separate from /client-script/ so the assets
    // subfolder isn't flattened and the route signals binary content.
    // Same character whitelist + long-lived immutable cache as client-script.
    [HttpGet("asset/{name}")]
    [AllowAnonymous]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetAsset([FromRoute] string name)
    {
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                return NotFound();
            }
        }
        Response.Headers["Cache-Control"] = "public, max-age=86400, immutable";
        // Accept supports range so HTML5 <video> can seek through long loops.
        Response.Headers["Accept-Ranges"] = "bytes";

        (string ext, string mime)[] candidates =
        {
            (".mp4",  "video/mp4"),
            (".webm", "video/webm"),
            (".gif",  "image/gif"),
            (".png",  "image/png"),
            (".webp", "image/webp"),
            (".jpg",  "image/jpeg")
        };
        foreach (var (ext, mime) in candidates)
        {
            var resourceName = "Jellyfin.Plugin.AchievementBadges.Pages.assets." + name + ext;
            var bytes = GetCachedEmbeddedBytes(resourceName);
            if (bytes != null)
            {
                // File() handles HTTP Range requests automatically when given
                // bytes — enables seeking and improves first-frame latency
                // because the browser only fetches what it needs to start.
                return File(bytes, mime, enableRangeProcessing: true);
            }
        }
        return NotFound();
    }

    // v1.9.0: in-process cache for embedded assets. Resources are immutable
    // for the lifetime of the loaded plugin DLL, so a one-time read is safe
    // and re-deploys load a fresh DLL anyway. Negative results (asset name
    // doesn't match any extension) are NOT cached — the caller's character
    // whitelist makes the unbounded-key problem moot, but we still avoid
    // adding noise.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _embeddedTextCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> _embeddedBytesCache = new();

    private static string? GetCachedEmbeddedText(string resourceName)
    {
        return _embeddedTextCache.GetOrAdd(resourceName, key => ResourceReader.ReadEmbeddedText(key));
    }

    private static bool HasEmbeddedResource(string resourceName)
    {
        return Array.IndexOf(typeof(AchievementBadgesController).Assembly.GetManifestResourceNames(), resourceName) >= 0;
    }

    /// <summary>The profile card's animated background: the looping video for
    /// an already HTML-encoded background id, and the overlay above it.</summary>
    /// <remarks>[issue #155] <paramref name="root"/> is the card's
    /// <see cref="ServerRoot.RelativeFrom"/>, so the video keeps the base URL
    /// Jellyfin runs under.</remarks>
    public static string ProfileCardBackgroundLayer(string root, string encodedBackgroundId)
    {
        return "<video class=\"bgv\" autoplay muted loop playsinline disableremoteplayback aria-hidden=\"true\" src=\"" + root + "Plugins/AchievementBadges/asset/" + encodedBackgroundId + "\"></video>" +
            "<div class=\"bgo\" aria-hidden=\"true\"></div>";
    }

    private static byte[]? GetCachedEmbeddedBytes(string resourceName)
    {
        return _embeddedBytesCache.GetOrAdd(resourceName, key =>
        {
            var assembly = typeof(AchievementBadgesController).Assembly;
            using var stream = assembly.GetManifestResourceStream(key);
            if (stream == null) return null;
            using var ms = new System.IO.MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        });
    }

    // ---------- i18n: translations -----------------------------------------
    [HttpGet("translations/{lang}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetTranslations([FromRoute] string lang)
    {
        // v2.0.x: tell the browser to revalidate every time. Without this the
        // browser served the OLD translation bundle from heuristic cache,
        // even after the DLL ships new strings — users saw raw English for
        // the new keys until they hard-refreshed.
        Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
        // Sanitize lang to prevent path traversal (only letters + dash).
        var clean = new string((lang ?? "en").ToLowerInvariant()
            .Where(c => (c >= 'a' && c <= 'z') || c == '-').ToArray());
        if (string.IsNullOrEmpty(clean)) clean = "en";

        var content = ResourceReader.ReadEmbeddedText(
            "Jellyfin.Plugin.AchievementBadges.Pages.translations." + clean + ".json");
        if (content is null && clean != "en")
        {
            // Fall back to English if the requested language isn't bundled.
            content = ResourceReader.ReadEmbeddedText(
                "Jellyfin.Plugin.AchievementBadges.Pages.translations.en.json");
        }
        if (content is null) return NotFound();
        return Content(content, "application/json");
    }

    [HttpGet("users/{userId}")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> GetBadgesForUser([FromRoute] string userId, [FromQuery] string? lang = null)
    {
        var badges = _badgeService.GetBadgesForUser(userId);
        // [v2.1.0] Localize the returned clones (CloneBadge — safe, not the
        // stored objects) when the caller passes ?lang=. The admin page's
        // badge grid + equipped showcase pass the picker language so titles/
        // descriptions match the rest of the UI instead of staying English.
        if (!string.IsNullOrWhiteSpace(lang))
        {
            foreach (var b in badges) Helpers.BadgeLocalizer.Localize(b, lang);
        }
        return Ok(badges);
    }

    [HttpGet("users/{userId}/badge/{badgeId}")]
    [ProducesResponseType(typeof(AchievementBadge), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<AchievementBadge> GetBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        var badge = _badgeService.GetBadge(userId, badgeId);

        if (badge is null)
        {
            return NotFound();
        }

        return Ok(badge);
    }

    [HttpGet("users/{userId}/newly-unlocked")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> GetNewlyUnlocked([FromRoute] string userId)
    {
        var badges = _badgeService.GetBadgesForUser(userId)
            .FindAll(b => b.Unlocked && b.UnlockedAt.HasValue);

        return Ok(badges);
    }

    [HttpGet("users/{userId}/recent-unlocks")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> GetRecentUnlocks([FromRoute] string userId, [FromQuery] int limit = 8)
    {
        limit = Math.Clamp(limit, 1, 50);

        var badges = _badgeService.GetBadgesForUser(userId)
            .Where(b => b.Unlocked && b.UnlockedAt.HasValue)
            .OrderByDescending(b => b.UnlockedAt)
            .Take(limit)
            .ToList();

        return Ok(badges);
    }

    [HttpGet("users/{userId}/next-badges")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> GetNextBadges([FromRoute] string userId, [FromQuery] int limit = 5)
    {
        limit = Math.Clamp(limit, 1, 20);

        var badges = _badgeService.GetBadgesForUser(userId)
            .Where(b => !b.Unlocked && b.TargetValue > 0)
            .OrderByDescending(b => (double)b.CurrentValue / b.TargetValue)
            .ThenBy(b => b.TargetValue - b.CurrentValue)
            .Take(limit)
            .ToList();

        return Ok(badges);
    }

    [HttpGet("users/{userId}/playback-state")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPlaybackState([FromRoute] string userId)
    {
        var state = _playbackCompletionService.GetState(userId);
        return Ok(state);
    }

    [HttpPost("users/{userId}/record-completion")]
    [Authorize(Policy = "RequiresElevation")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public ActionResult<List<AchievementBadge>> RecordCompletion(
        [FromRoute] string userId,
        [FromQuery] string? itemId = null,
        [FromQuery] double completionPercent = 100,
        [FromQuery] bool isMovie = false,
        [FromQuery] bool isEpisode = true,
        [FromQuery] bool isSeriesCompleted = false)
    {
        if (double.IsNaN(completionPercent) || double.IsInfinity(completionPercent))
        {
            return BadRequest(new { Message = "completionPercent must be a finite number." });
        }
        completionPercent = Math.Clamp(completionPercent, 0d, 100d);

        var success = _playbackCompletionService.RecordCompletion(
            userId,
            itemId,
            isMovie,
            isEpisode,
            isSeriesCompleted,
            completionPercent,
            System.DateTimeOffset.Now,
            out var message);

        if (!success)
        {
            return BadRequest(new { Message = message });
        }

        var badges = _badgeService.GetBadgesForUser(userId);
        return Ok(badges);
    }

    [HttpPost("users/{userId}/unlock/{badgeId}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(typeof(AchievementBadge), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<AchievementBadge> UnlockBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        var badge = _badgeService.UnlockBadge(userId, badgeId);

        if (badge is null)
        {
            return NotFound();
        }

        return Ok(badge);
    }

    [HttpPost("users/{userId}/progress/{badgeId}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(typeof(AchievementBadge), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<AchievementBadge> AddProgress(
        [FromRoute] string userId,
        [FromRoute] string badgeId,
        [FromQuery] int amount = 1)
    {
        var badge = _badgeService.UpdateProgress(userId, badgeId, amount);

        if (badge is null)
        {
            return NotFound();
        }

        return Ok(badge);
    }

    [HttpPost("users/{userId}/simulate-playback")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> SimulatePlayback(
        [FromRoute] string userId,
        [FromQuery] bool isMovie = false,
        [FromQuery] bool isSeriesCompleted = false)
    {
        _badgeService.RecordPlayback(
            userId,
            isMovie,
            !isMovie,
            isSeriesCompleted,
            null,
            System.DateTimeOffset.Now);

        var badges = _badgeService.GetBadgesForUser(userId);
        return Ok(badges);
    }

    [HttpPost("users/{userId}/reset")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(object), StatusCodes.Status404NotFound)]
    public ActionResult<List<AchievementBadge>> ResetBadges([FromRoute] string userId)
    {
        // [issue #97] This used to answer 200 for any string at all, including
        // "undefined" and ids of accounts that do not exist, quietly creating a
        // fresh profile under that key. A reset that cannot possibly reach a
        // real account now says so, with a body the admin page can display.
        if (!Guid.TryParse(userId, out var userGuid))
        {
            return BadRequest(new { Message = "The user id is not a valid GUID." });
        }

        bool exists;
        try { exists = _userManager.GetUserById(userGuid) is not null; }
        catch { exists = false; }
        if (!exists)
        {
            return NotFound(new { Message = "No Jellyfin account has this user id." });
        }

        var badges = _badgeService.ResetBadgesForUser(userId);
        return Ok(badges);
    }

    [HttpGet("users/{userId}/equipped")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    public ActionResult<List<AchievementBadge>> GetEquipped([FromRoute] string userId, [FromQuery] string? lang = null)
    {
        var badges = _badgeService.GetEquippedBadges(userId);
        // [v2.1.0] Localize equipped/pinned badge clones too (fixes the
        // showcase strip showing English names while the picker is set to
        // another language).
        if (!string.IsNullOrWhiteSpace(lang))
        {
            foreach (var b in badges) Helpers.BadgeLocalizer.Localize(b, lang);
        }
        return Ok(badges);
    }

    // ---------- Friends --------------------------------------------

    private bool FriendsFeatureOn => Plugin.Instance?.Configuration?.FriendsEnabled ?? true;

    // [issue #167] Friends and messaging for this account: off when the
    // admin switched the feature off for everyone, or for this account.
    private bool FriendsOnFor(string? userId) => FriendsFeatureOn && !SocialRestriction.IsRestricted(userId);

    // [issue #138] The signed-in user, for the views that depend on who is
    // looking. The same claim the activity feed and compare already read.
    private string? CallerUserId() => HttpContext?.User?.FindFirst("Jellyfin-UserId")?.Value;

    [HttpGet("users/{userId}/friends")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetFriends([FromRoute] string userId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Friends = new List<object>(), Incoming = new List<object>(), Outgoing = new List<object>() });
        return Ok(_friendsService.List(userId));
    }

    // [issue #138] The users this user may see, for the friend search and the
    // compare picker. Both read Jellyfin's own /Users before, which lists the
    // accounts hidden from the login screen to any signed-in user. {userId}
    // puts the route under the UserOwnershipFilter: the caller, or an admin
    // looking as that user.
    [HttpGet("users/{userId}/directory")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUserDirectory([FromRoute] string userId)
    {
        return Ok(_badgeService.GetUserDirectory(userId));
    }

    [HttpPost("users/{userId}/friends/{friendUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SendFriendRequest([FromRoute] string userId, [FromRoute] string friendUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Friends feature disabled by admin." });
        var (ok, message) = _friendsService.SendRequest(userId, friendUserId);
        return Ok(new { Success = ok, Message = message });
    }

    [HttpPost("users/{userId}/friends/{friendUserId}/accept")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult AcceptFriendRequest([FromRoute] string userId, [FromRoute] string friendUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Friends feature disabled by admin." });
        var (ok, message) = _friendsService.Accept(userId, friendUserId);
        return Ok(new { Success = ok, Message = message });
    }

    [HttpDelete("users/{userId}/friends/{friendUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult RemoveFriend([FromRoute] string userId, [FromRoute] string friendUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Friends feature disabled by admin." });
        var (ok, message) = _friendsService.Remove(userId, friendUserId);
        return Ok(new { Success = ok, Message = message });
    }

    // ─── Messaging ───────────────────────────────────────────────────── //
    // Xbox-style 1:1 + group chat. v1.8.2 adds conversations and image
    // attachments. Old per-pair endpoints still work (delegate to DM
    // conversation auto-created via GetOrCreateDm) so 1.8.1 clients keep
    // working during upgrade.

    [HttpGet("users/{userId}/messages/unread-count")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUnreadMessageCount([FromRoute] string userId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Count = 0 });
        return Ok(new { Count = _messagingService.GetUnreadCount(userId) });
    }

    [HttpGet("users/{userId}/messages/threads")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetMessageThreads([FromRoute] string userId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Threads = new List<object>() });
        return Ok(new { Threads = _messagingService.GetThreads(userId) });
    }

    // Legacy per-pair GET — resolves to DM conversation
    [HttpGet("users/{userId}/messages/{otherUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetMessageThread(
        [FromRoute] string userId,
        [FromRoute] string otherUserId,
        [FromQuery] int limit = 200)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Messages = new List<object>() });
        // v1.8.58 security: clamp `limit` so an authenticated user can't
        // request an unbounded message dump.
        limit = Math.Clamp(limit, 1, 500);
        var conv = _messagingService.GetOrCreateDm(userId, otherUserId);
        var msgs = _messagingService.GetConversationMessages(userId, conv.Id, limit);
        return Ok(new { Messages = msgs, ConversationId = conv.Id });
    }

    public class SendMessageRequest { public string Text { get; set; } = string.Empty; public string? AttachmentId { get; set; } public string? ItemId { get; set; } }
    public class EditMessageRequest { public string Text { get; set; } = string.Empty; }
    public class CreateGroupRequest { public string? Title { get; set; } public List<string> ParticipantIds { get; set; } = new(); }
    public class RenameGroupRequest { public string? Title { get; set; } }

    // Legacy per-pair POST (1:1 DM)
    [HttpPost("users/{userId}/messages/{otherUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SendMessage(
        [FromRoute] string userId,
        [FromRoute] string otherUserId,
        [FromBody] SendMessageRequest body)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled by admin." });
        var fromName = User.FindFirst("Jellyfin-User")?.Value
                       ?? User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
                       ?? User.Identity?.Name
                       ?? string.Empty;
        var conv = _messagingService.GetOrCreateDm(userId, otherUserId);
        var (ok, err, msg) = _messagingService.SendToConversation(userId, fromName, conv.Id, body?.Text ?? string.Empty, body?.AttachmentId, body?.ItemId);
        return Ok(new { Success = ok, Message = err, Sent = msg, ConversationId = conv.Id });
    }

    [HttpPatch("users/{userId}/messages/{messageId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult EditMessage(
        [FromRoute] string userId,
        [FromRoute] string messageId,
        [FromBody] EditMessageRequest body)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err, msg) = _messagingService.EditMessage(userId, messageId, body?.Text ?? string.Empty);
        return Ok(new { Success = ok, Message = err, Updated = msg });
    }

    [HttpDelete("users/{userId}/messages/by-id/{messageId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult DeleteMessage([FromRoute] string userId, [FromRoute] string messageId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.DeleteMessage(userId, messageId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpDelete("users/{userId}/messages/{otherUserId}/clear")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ClearDmByOther([FromRoute] string userId, [FromRoute] string otherUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, deleted) = _messagingService.ClearDmByOtherUser(userId, otherUserId);
        return Ok(new { Success = ok, Deleted = deleted });
    }

    // ─── Conversations (new in v1.8.2) ──────────────────────────────── //

    [HttpGet("users/{userId}/conversations/{convId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetConversation([FromRoute] string userId, [FromRoute] string convId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false });
        var c = _messagingService.GetConversation(userId, convId);
        if (c == null) return Ok(new { Success = false, Message = "Not found or not a participant." });
        return Ok(new { Success = true, Conversation = c });
    }

    [HttpGet("users/{userId}/conversations/{convId}/messages")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetConvMessages([FromRoute] string userId, [FromRoute] string convId, [FromQuery] int limit = 200)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Messages = new List<object>() });
        // v1.8.58 security: clamp `limit` (matches GetMessageThread).
        limit = Math.Clamp(limit, 1, 500);
        return Ok(new { Messages = _messagingService.GetConversationMessages(userId, convId, limit) });
    }

    [HttpPost("users/{userId}/conversations/{convId}/messages")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SendConvMessage(
        [FromRoute] string userId,
        [FromRoute] string convId,
        [FromBody] SendMessageRequest body)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var fromName = User.FindFirst("Jellyfin-User")?.Value
                       ?? User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
                       ?? User.Identity?.Name
                       ?? string.Empty;
        var (ok, err, msg) = _messagingService.SendToConversation(userId, fromName, convId, body?.Text ?? string.Empty, body?.AttachmentId, body?.ItemId);
        return Ok(new { Success = ok, Message = err, Sent = msg });
    }

    [HttpPost("users/{userId}/conversations")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult CreateGroup([FromRoute] string userId, [FromBody] CreateGroupRequest body)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err, c) = _messagingService.CreateGroup(userId, body?.Title, body?.ParticipantIds ?? new List<string>());
        return Ok(new { Success = ok, Message = err, Conversation = c });
    }

    [HttpPost("users/{userId}/conversations/{convId}/rename")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult RenameGroup([FromRoute] string userId, [FromRoute] string convId, [FromBody] RenameGroupRequest body)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.RenameGroup(userId, convId, body?.Title);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpPost("users/{userId}/conversations/{convId}/members/{newUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult AddGroupMember([FromRoute] string userId, [FromRoute] string convId, [FromRoute] string newUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.AddGroupMember(userId, convId, newUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpDelete("users/{userId}/conversations/{convId}/members/{targetUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult LeaveOrRemoveGroup([FromRoute] string userId, [FromRoute] string convId, [FromRoute] string targetUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.LeaveOrRemoveGroup(userId, convId, targetUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpPost("users/{userId}/conversations/{convId}/admins/{targetUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult PromoteAdmin([FromRoute] string userId, [FromRoute] string convId, [FromRoute] string targetUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.PromoteToAdmin(userId, convId, targetUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpDelete("users/{userId}/conversations/{convId}/admins/{targetUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult DemoteAdmin([FromRoute] string userId, [FromRoute] string convId, [FromRoute] string targetUserId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, err) = _messagingService.DemoteFromAdmin(userId, convId, targetUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpDelete("users/{userId}/conversations/{convId}/clear")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ClearConv([FromRoute] string userId, [FromRoute] string convId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        var (ok, deleted) = _messagingService.ClearConversation(userId, convId);
        return Ok(new { Success = ok, Deleted = deleted });
    }

    // ─── Attachments ────────────────────────────────────────────────── //

    [HttpPost("users/{userId}/attachments")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> UploadAttachment([FromRoute] string userId)
    {
        if (!FriendsOnFor(userId)) return Ok(new { Success = false, Message = "Messaging disabled." });
        // Read from Request.Form directly to avoid model-binding quirks
        // (`[FromForm] IFormFile` occasionally fails on top of our other
        // content filters). This route only accepts multipart/form-data.
        if (!Request.HasFormContentType)
            return Ok(new { Success = false, Message = "Upload must be multipart/form-data." });
        var form = await Request.ReadFormAsync().ConfigureAwait(false);
        var file = form.Files.Count > 0 ? form.Files[0] : null;
        if (file == null || file.Length == 0)
            return Ok(new { Success = false, Message = "No file uploaded." });
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms).ConfigureAwait(false);
        var (ok, err, att) = _messagingService.SaveAttachment(userId, file.FileName, file.ContentType, ms.ToArray(), null, null);
        return Ok(new { Success = ok, Message = err, Attachment = att });
    }

    [HttpGet("attachments/{attachmentId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetAttachment([FromRoute] string attachmentId)
    {
        if (!FriendsOnFor(CallerUserId())) return NotFound();
        var callerId = User.FindFirst("Jellyfin-UserId")?.Value
                       ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(callerId)) return Unauthorized();

        var adminAuth = await _authService.AuthorizeAsync(User, null, "RequiresElevation").ConfigureAwait(false);
        var res = _messagingService.LoadAttachmentForUser(callerId, attachmentId, adminAuth.Succeeded);
        if (res == null) return NotFound();
        var (att, bytes) = res.Value;
        Response.Headers["Cache-Control"] = "private, max-age=86400";
        return File(bytes, att.MimeType, att.FileName);
    }

    // Block / unblock / list
    [HttpPost("users/{userId}/block/{otherUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BlockUser([FromRoute] string userId, [FromRoute] string otherUserId)
    {
        var (ok, err) = _messagingService.BlockUser(userId, otherUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpDelete("users/{userId}/block/{otherUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult UnblockUser([FromRoute] string userId, [FromRoute] string otherUserId)
    {
        var (ok, err) = _messagingService.UnblockUser(userId, otherUserId);
        return Ok(new { Success = ok, Message = err });
    }

    [HttpGet("users/{userId}/blocked")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetBlockedUsers([FromRoute] string userId)
    {
        return Ok(new { Blocked = _messagingService.GetBlockedUsers(userId) });
    }

    // Public read of another user's equipped badges. The route deliberately
    // uses {targetUserId} so the UserOwnershipFilter ignores it (the filter
    // only guards endpoints with a {userId} param). Still requires an
    // authenticated Jellyfin session. Returns a minimal Icon/Title/Rarity
    // projection so private fields never leak. Respects the target's privacy
    // prefs and the admin-level force-privacy / force-hide toggles.
    [HttpGet("profiles/{targetUserId}/equipped")]
    [EnableRateLimiting("ip-30-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPublicEquipped([FromRoute] string targetUserId)
    {
        // Reject malformed / oversized ids before any service work — stops
        // the service-layer dictionary lookup acting as a timing side-channel
        // for userId probing.
        if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 64 || !Guid.TryParse(targetUserId, out _))
            return Ok(new List<object>());
        return Ok(_badgeService.GetPublicEquippedPreview(targetUserId, CallerUserId()));
    }

    // [issue #42] Summary card for another user, shown on hover / click in the
    // friends drawer. Same shape of guard as the equipped preview above:
    // {targetUserId} so the UserOwnershipFilter ignores it, still requires an
    // authenticated session, and a malformed id is rejected before any service
    // work so the lookup cannot act as a timing side-channel for id probing.
    //
    // The projection is deliberately the leaderboard's, field for field, and
    // the service gates on the same ForcePrivacyMode + HideFromLeaderboard
    // pair, so this reveals nothing that was not already public. A user who
    // opted out and a user who does not exist both answer 404, so the two
    // cannot be told apart.
    [HttpGet("profiles/{targetUserId}/summary")]
    [EnableRateLimiting("ip-30-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetPublicProfileSummary([FromRoute] string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 64 || !Guid.TryParse(targetUserId, out _))
            return NotFound();

        var summary = _badgeService.GetPublicProfileSummary(targetUserId, CallerUserId());
        return summary is null ? NotFound() : Ok(summary);
    }

    [HttpPost("users/{userId}/equipped/{badgeId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public ActionResult<List<AchievementBadge>> EquipBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        var success = _badgeService.EquipBadge(userId, badgeId, out var message);

        if (!success)
        {
            return BadRequest(new { Message = message });
        }

        var badges = _badgeService.GetEquippedBadges(userId);
        return Ok(badges);
    }

    [HttpDelete("users/{userId}/equipped/{badgeId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(typeof(List<AchievementBadge>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public ActionResult<List<AchievementBadge>> UnequipBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        var success = _badgeService.UnequipBadge(userId, badgeId, out var message);

        if (!success)
        {
            return BadRequest(new { Message = message });
        }

        var badges = _badgeService.GetEquippedBadges(userId);
        return Ok(badges);
    }

    [HttpGet("users/{userId}/summary")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetSummary([FromRoute] string userId)
    {
        var summary = _badgeService.GetSummary(userId);
        return Ok(summary);
    }

    [HttpGet("leaderboard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetLeaderboard([FromQuery] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 200);
        var leaderboard = _badgeService.GetLeaderboard(limit, CallerUserId());
        return Ok(leaderboard);
    }

    [HttpGet("badges/rarity-stats")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetBadgeRarityStats()
    {
        // Cached 5 minutes by the service so this is cheap to call on
        // every achievements-page load.
        return Ok(_badgeService.GetBadgeRarityPercentages());
    }

    [HttpGet("server/stats")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetServerStats()
    {
        var stats = _badgeService.GetServerStats();
        return Ok(stats);
    }

    [HttpPost("users/{userId}/backfill")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BackfillUser([FromRoute] string userId)
    {
        var result = _backfillService.BackfillUser(userId);
        return Ok(result);
    }

    // [issue #45 button] Credits Tracearr plays without the reset and replay a
    // full scan does. Idempotent by ledger: pressing it again credits nothing.
    [HttpPost("users/{userId}/tracearr-sync")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SyncTracearr([FromRoute] string userId)
    {
        return Ok(_backfillService.SyncTracearrForUser(userId));
    }

    [HttpPost("backfill-all")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BackfillAll()
    {
        var result = _backfillService.BackfillAllUsers();
        return Ok(result);
    }

    // Deleting a Jellyfin account leaves its achievement profile behind; the
    // read-time filters already hide those, this drops them from disk.
    [HttpPost("admin/prune-deleted-users")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult PruneDeletedUsers()
    {
        var pruned = _badgeService.PruneDeletedUsers();
        return Ok(new { Success = true, Pruned = pruned });
    }

    [HttpGet("admin/badge-catalog")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetBadgeCatalog([FromQuery] string? lang = null)
    {
        var config = Plugin.Instance?.Configuration;
        var disabled = new HashSet<string>(
            config?.DisabledBadgeIds ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);

        // Admin user's language — projected into the badge title/description
        // so the "Enable / disable badges" grid doesn't stay English for a
        // French admin. Client passes it via ?lang=fr (from the admin page's
        // localStorage 'achievementBadgesLang' key set by the standalone
        // language picker).
        var catalog = AchievementDefinitions.All
            .GroupBy(d => d.Category)
            .Select(g => new
            {
                Category = g.Key,
                Badges = g.Select(d =>
                {
                    var (localTitle, localDesc) = Helpers.BadgeLocalizer.Lookup(d.Id, lang);
                    return new
                    {
                        d.Id,
                        Title = localTitle ?? d.Title,
                        Description = localDesc ?? d.Description,
                        d.Icon,
                        d.Rarity,
                        d.TargetValue,
                        Disabled = disabled.Contains(d.Id)
                    };
                }).ToList()
            })
            .ToList();

        return Ok(new
        {
            Catalog = catalog,
            DisabledBadgeIds = disabled.ToList()
        });
    }

    public class BadgeToggleRequest
    {
        public string? BadgeId { get; set; }
        public bool Disabled { get; set; }
    }

    public class BadgeBulkToggleRequest
    {
        public List<string>? DisabledBadgeIds { get; set; }
    }

    [HttpPost("admin/badge-catalog/toggle")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult ToggleBadge([FromBody] BadgeToggleRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.BadgeId))
        {
            return BadRequest(new { Message = "BadgeId is required." });
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return BadRequest(new { Message = "Plugin instance not available." });
        }

        var config = plugin.Configuration;
        config.DisabledBadgeIds ??= new List<string>();

        var exists = config.DisabledBadgeIds
            .Any(id => id.Equals(request.BadgeId, StringComparison.OrdinalIgnoreCase));

        if (request.Disabled && !exists)
        {
            config.DisabledBadgeIds.Add(request.BadgeId);
        }
        else if (!request.Disabled && exists)
        {
            config.DisabledBadgeIds.RemoveAll(id =>
                id.Equals(request.BadgeId, StringComparison.OrdinalIgnoreCase));
        }

        plugin.UpdateConfiguration(config);
        return Ok(new { Success = true, DisabledBadgeIds = config.DisabledBadgeIds });
    }

    [HttpPost("admin/badge-catalog/bulk")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BulkSetDisabled([FromBody] BadgeBulkToggleRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return BadRequest(new { Message = "Plugin instance not available." });
        }

        var config = plugin.Configuration;
        config.DisabledBadgeIds = (request?.DisabledBadgeIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        plugin.UpdateConfiguration(config);
        return Ok(new { Success = true, DisabledBadgeIds = config.DisabledBadgeIds });
    }

    // ---------- Rank -------------------------------------------------

    [HttpGet("users/{userId}/rank")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetRank([FromRoute] string userId)
    {
        var summary = _badgeService.GetSummary(userId);
        var score = (int)(summary.GetType().GetProperty("Score")?.GetValue(summary) ?? 0);
        var tier = RankHelper.GetTier(score);
        var next = RankHelper.GetNextTier(score);
        var prevMin = tier.MinScore;
        var nextMin = next?.MinScore ?? tier.MinScore;
        var progress = next is null ? 100 : (int)Math.Round(100.0 * (score - prevMin) / Math.Max(1, nextMin - prevMin));

        return Ok(new
        {
            Score = score,
            Tier = new { tier.Name, tier.MinScore, tier.Color, tier.Icon },
            NextTier = next is null ? null : (object)new { next.Name, next.MinScore, next.Color, next.Icon },
            ProgressToNext = progress,
            Tiers = RankHelper.Tiers.Select(t => new { t.Name, t.MinScore, t.Color, t.Icon })
        });
    }

    [HttpGet("ranks")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetAllRanks()
    {
        return Ok(RankHelper.Tiers.Select(t => new { t.Name, t.MinScore, t.Color, t.Icon }));
    }

    // ---------- Library completion ----------------------------------

    [HttpPost("users/{userId}/library-completion/recompute")]
    [EnableRateLimiting("recompute-cooldown")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult RecomputeLibraryCompletion([FromRoute] string userId)
    {
        if (!Guid.TryParse(userId, out var guid))
        {
            return BadRequest(new { Message = "Invalid user id." });
        }
        var result = _libraryCompletionService.RecomputeForUser(guid);
        // [issue #24 follow-up] Recompute the discography percentages too.
        // Before this, the full artist recompute was reachable only through
        // the watch history scan, so a broken or undesired scan left no way
        // to refresh them at all.
        var artists = _libraryCompletionService.RecomputeArtistsForUser(guid);
        // [issue #107] Same escape hatch for targeted badges.
        var targets = _targetProgress.RecomputeForUser(guid);
        return Ok(new
        {
            LibraryCompletionPercents = result,
            ArtistCompletionPercents = artists,
            ContainerCompletionPercents = targets.ContainerPercents,
            ItemPlayCounts = targets.PlayCounts,
        });
    }

    [HttpGet("users/{userId}/library-completion")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetLibraryCompletion([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        return Ok(new { LibraryCompletionPercents = profile?.Counters.LibraryCompletionPercents ?? new Dictionary<string, int>() });
    }

    // ---------- v1.5.6 features --------------------------------------

    [HttpGet("compare/{userIdA}/{userIdB}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async System.Threading.Tasks.Task<ActionResult> CompareUsers([FromRoute] string userIdA, [FromRoute] string userIdB)
    {
        // UserOwnershipFilter guards only on {userId} route tokens, so this
        // endpoint would otherwise accept any two attacker-controlled GUIDs.
        // Enforce here that the caller is either userIdA or userIdB (or admin)
        // before recording compare-history — otherwise an attacker can
        // pollute any other user's on-disk compare-history.
        var caller = User.FindFirst("Jellyfin-UserId")?.Value;
        bool callerMatchesA = false, callerMatchesB = false;
        if (!string.IsNullOrEmpty(caller) && Guid.TryParse(caller, out var callerGuid))
        {
            if (Guid.TryParse(userIdA, out var agA)) callerMatchesA = agA == callerGuid;
            if (Guid.TryParse(userIdB, out var agB)) callerMatchesB = agB == callerGuid;
        }

        var isAdmin = false;
        if (!callerMatchesA && !callerMatchesB)
        {
            var adminAuth = await _authService.AuthorizeAsync(User, null, "RequiresElevation");
            isAdmin = adminAuth.Succeeded;
        }

        if (!isAdmin && !callerMatchesA && !callerMatchesB)
        {
            return Forbid();
        }

        // Only record history for the caller's side — never touch the other
        // user's profile so a malicious call can't be used to flush / inject
        // entries into a victim's CompareHistory.
        // [issue #138] And only for an account the caller may see: the compare
        // below answers "not found" for any other, and the history would keep
        // listing it.
        if (callerMatchesA && _badgeService.CanSee(caller, userIdB))
        {
            _badgeService.RecordCompareHistory(userIdA, userIdB);
        }
        else if (callerMatchesB && _badgeService.CanSee(caller, userIdA))
        {
            _badgeService.RecordCompareHistory(userIdB, userIdA);
        }
        return Ok(_badgeService.CompareUsers(userIdA, userIdB, caller));
    }

    [HttpGet("users/{userId}/compare-history")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCompareHistory([FromRoute] string userId)
    {
        return Ok(_badgeService.GetCompareHistory(userId));
    }

    [HttpGet("users/{userId}/smart-goals")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetSmartGoals([FromRoute] string userId, [FromQuery] int limit = 5)
    {
        limit = Math.Clamp(limit, 1, 50);
        return Ok(_badgeService.GetSmartGoals(userId, limit));
    }

    [HttpGet("users/{userId}/preferences")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUserPreferences([FromRoute] string userId)
    {
        return Ok(_badgeService.GetUserPreferences(userId));
    }

    [HttpPost("users/{userId}/preferences")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveUserPreferences([FromRoute] string userId, [FromBody] UserNotificationPreferences prefs)
    {
        if (prefs is null) return BadRequest(new { Message = "Preferences payload required." });

        // Normalise and bound any free-form string / int fields so a crafted
        // payload can't bloat the on-disk profile with megabytes of attacker-
        // supplied data. (The ASP.NET request body limit still caps total
        // size, but these are the fields we actually round-trip into JSON.)
        var allowedLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "default", "en", "fr", "es", "de", "it", "nl", "pt", "zh", "ja" };
        prefs.Language = string.IsNullOrWhiteSpace(prefs.Language) || !allowedLangs.Contains(prefs.Language)
            ? "default" : prefs.Language.ToLowerInvariant();

        var allowedThemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "default", "dark", "light" };
        prefs.AchievementPageTheme = string.IsNullOrWhiteSpace(prefs.AchievementPageTheme) || !allowedThemes.Contains(prefs.AchievementPageTheme)
            ? "default" : prefs.AchievementPageTheme.ToLowerInvariant();

        var allowedRarities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "all", "rare", "epic", "legendary" };
        prefs.MinimumToastRarity = string.IsNullOrWhiteSpace(prefs.MinimumToastRarity) || !allowedRarities.Contains(prefs.MinimumToastRarity)
            ? "all" : prefs.MinimumToastRarity.ToLowerInvariant();

        // [#136] One of the six placements, or empty to follow the admin's
        // DefaultToastPosition. This used to be stored as sent, so any string
        // reached the profile and the client had to guess.
        prefs.ToastPosition = ToastPlacement.NormalizeUserChoice(prefs.ToastPosition);

        prefs.UnlockToastGrouping = UnlockNotificationPolicy.NormalizeGrouping(prefs.UnlockToastGrouping);
        prefs.UnlockToastDeviceScope = UnlockNotificationPolicy.NormalizeDeviceScope(prefs.UnlockToastDeviceScope);

        prefs.EquippedBadgeSlots = Math.Clamp(prefs.EquippedBadgeSlots, 1, 10);

        // FriendsButtonCorner allowlist — bottom-left is the default.
        var allowedCorners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bottom-left", "bottom-right", "top-left", "top-right" };
        prefs.FriendsButtonCorner = string.IsNullOrWhiteSpace(prefs.FriendsButtonCorner) || !allowedCorners.Contains(prefs.FriendsButtonCorner)
            ? "bottom-left" : prefs.FriendsButtonCorner.ToLowerInvariant();

        _badgeService.SaveUserPreferences(userId, prefs);
        return Ok(new { Success = true });
    }

    [HttpGet("activity-feed")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetActivityFeed([FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? userId = null)
    {
        // v1.8.58 security: clamp inputs. Without bounds an authenticated user
        // could pass pageSize=999999 and force a huge in-memory list allocation
        // (DoS via memory pressure on the badge service's activity feed).
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var requestingUserId = User.FindFirst("Jellyfin-UserId")?.Value;
        return Ok(_badgeService.GetActivityFeed(page, pageSize, userId, requestingUserId));
    }

    [HttpGet("users/{userId}/check-milestones")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult CheckMilestones([FromRoute] string userId)
    {
        return Ok(_badgeService.CheckMilestones(userId));
    }

    [HttpGet("users/{userId}/streak-calendar")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetStreakCalendar([FromRoute] string userId, [FromQuery] int weeks = 53)
    {
        // Bound 'weeks' — callers request a rolling week window; allowing
        // arbitrarily large values invites quadratic calendar-build work.
        weeks = Math.Clamp(weeks, 1, 520);
        return Ok(_badgeService.GetStreakCalendar(userId, weeks));
    }

    [HttpGet("users/{userId}/badge-eta")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetBadgeEtas([FromRoute] string userId, [FromQuery] int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 500);
        return Ok(_badgeService.GetBadgeEtas(userId, limit));
    }

    [HttpGet("users/{userId}/wrapped")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetYearlyWrapped([FromRoute] string userId, [FromQuery] int? year = null)
    {
        var requestedYear = Math.Clamp(year ?? DateTime.Today.Year, 1900, DateTime.Today.Year + 1);
        return Ok(_badgeService.GetYearlyWrapped(userId, requestedYear));
    }

    [HttpGet("users/{userId}/records")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPersonalRecords([FromRoute] string userId)
    {
        return Ok(_badgeService.GetPersonalRecords(userId));
    }

    [HttpGet("users/{userId}/category-progress")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCategoryProgress([FromRoute] string userId)
    {
        return Ok(_badgeService.GetCategoryProgress(userId));
    }

    [HttpGet("leaderboard-prestige")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPrestigeLeaderboard([FromQuery] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 200);
        return Ok(_badgeService.GetPrestigeLeaderboard(limit, CallerUserId()));
    }

    [HttpGet("users/{userId}/recent-unlocks-v2")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetRecentUnlocksV2([FromRoute] string userId, [FromQuery] int limit = 20)
    {
        limit = Math.Clamp(limit, 1, 100);
        return Ok(_badgeService.GetRecentUnlocks(userId, limit));
    }

    [HttpGet("users/{userId}/watch-clock")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetWatchClock([FromRoute] string userId)
    {
        return Ok(_badgeService.GetWatchHourClock(userId));
    }

    public class PinBadgeRequest { public bool Pinned { get; set; } }

    [HttpPost("users/{userId}/pin/{badgeId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult PinBadge([FromRoute] string userId, [FromRoute] string badgeId, [FromBody] PinBadgeRequest? body)
    {
        return Ok(_badgeService.PinBadge(userId, badgeId, body?.Pinned ?? true));
    }

    public class EquipTitleRequest { public string? BadgeId { get; set; } }

    [HttpPost("users/{userId}/title")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult EquipTitle([FromRoute] string userId, [FromBody] EquipTitleRequest? body)
    {
        return Ok(_badgeService.EquipTitle(userId, body?.BadgeId));
    }

    [HttpGet("users/{userId}/title")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetEquippedTitle([FromRoute] string userId)
    {
        return Ok(_badgeService.GetEquippedTitle(userId));
    }

    // ---------- Watch calendar (for heatmap) ------------------------

    [HttpGet("users/{userId}/watch-calendar")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetWatchCalendar([FromRoute] string userId, [FromQuery] int days = 90)
    {
        days = Math.Clamp(days, 1, 3650);
        return Ok(new { Days = days, Counts = _badgeService.GetWatchCalendar(userId, days) });
    }

    // ---------- Recap ------------------------------------------------

    [HttpGet("users/{userId}/recap")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetRecap([FromRoute] string userId, [FromQuery] string period = "week")
    {
        return Ok(_recapService.GetRecap(userId, period));
    }

    // ---------- Login ping -------------------------------------------

    [HttpPost("users/{userId}/login-ping")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult LoginPing([FromRoute] string userId)
    {
        _badgeService.RegisterLogin(userId);
        return Ok(new { Success = true });
    }

    // ---------- Newly unlocked since timestamp ----------------------

    [HttpGet("users/{userId}/unlocks-since")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUnlocksSince(
        [FromRoute] string userId,
        [FromQuery] string? since = null,
        [FromQuery] string? deviceId = null)
    {
        var cutoff = DateTimeOffset.MinValue;
        if (!string.IsNullOrWhiteSpace(since) && DateTimeOffset.TryParse(since, out var parsed))
        {
            cutoff = parsed;
        }

        if (deviceId?.Length > 256)
        {
            deviceId = deviceId[..256];
        }

        var preferences = _badgeService.GetUserPreferences(userId);
        var badges = _badgeService.GetBadgesForUser(userId)
            .Where(b => b.Unlocked && b.UnlockedAt.HasValue && b.UnlockedAt.Value > cutoff)
            .Where(b => UnlockNotificationPolicy.ShouldDeliver(
                b,
                preferences.UnlockToastDeviceScope,
                deviceId))
            .OrderByDescending(b => b.UnlockedAt)
            .ToList();

        return Ok(new { Now = DateTimeOffset.UtcNow, Badges = badges });
    }

    // ---------- Profile card (HTML) ---------------------------------

    [HttpGet("users/{userId}/profile-card")]
    [AllowAnonymous]
    [EnableRateLimiting("ip-30-per-min")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetProfileCard([FromRoute] string userId, [FromQuery] string? style = null)
    {
        // v1.8.59 (A+): security headers on the only anonymous HTML endpoint.
        // CSP locks the page to its own origin (no remote scripts), nosniff
        // prevents content-type confusion, X-Frame-Options restricts framing
        // to same-origin (Jellyfin embeds the card in /web/), Referrer-Policy
        // strips outbound referrers from any external links the user adds.
        // v1.9.7 security: dropped 'unsafe-inline' from script-src. The
        // profile-card template has no inline <script> blocks, so the
        // allowance was pure defense-in-depth weakening. style-src still
        // keeps 'unsafe-inline' because the embedded <style> block uses
        // per-render template variables ({{tierColor}}) and migrating to a
        // nonce-based allowlist is a deferred follow-up.
        // [issue #157] Without 'unsafe-inline', script-src also blocks
        // inline event handlers (onclick="..."). The back button's onclick
        // had been dead since v1.9.7, so the templates carry none and the
        // button follows its href.
        Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; " +
            "script-src 'self'; " +
            "style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: https:; " +
            "font-src 'self' data:; " +
            "connect-src 'self'; " +
            "frame-ancestors 'self'; " +
            "base-uri 'self'; " +
            "form-action 'self'";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        Response.Headers["Referrer-Policy"] = "same-origin";
        Response.Headers["Permissions-Policy"] = "interest-cohort=()";

        // Unified "unavailable" response for all failure modes so the caller
        // can't use 200 vs 404 to enumerate which Jellyfin user GUIDs exist
        // on the server. Respond with a generic HTML page for every failure.
        ContentResult Unavailable() => Content(
            "<html><body style='background:#111;color:#fff;font-family:sans-serif;padding:2em;'>" +
            "<h1>Profile card unavailable</h1><p>This profile could not be rendered right now.</p></body></html>",
            "text/html");

        if (!Guid.TryParse(userId, out var userGuid))
        {
            return Unavailable();
        }
        string cardUserName;
        try
        {
            var userExists = _userManager.GetUserById(userGuid);
            if (userExists is null)
            {
                return Unavailable();
            }
            cardUserName = userExists.Username ?? string.Empty;
        }
        catch
        {
            return Unavailable();
        }

        // Card skin. Default is the clean "console" card. Two extra flavours:
        // "metro" (flat 2011 Xbox 360 tile dashboard) and the "blades" slug,
        // now the "Aurora" skin (a tier-coloured spine card; "aurora" aliases
        // it). "xbox360"/"360" alias to metro. Every template uses the same
        // {{token}} set, so the substitution is shared.
        var normalizedStyle = (style ?? string.Empty).Trim().ToLowerInvariant();
        // No explicit ?style= → use the card owner's saved preference, so the
        // card others open looks the way the owner picked in their settings.
        if (normalizedStyle.Length == 0)
        {
            try { normalizedStyle = (_badgeService.GetUserPreferences(userId)?.ProfileCardStyle ?? string.Empty).Trim().ToLowerInvariant(); }
            catch { normalizedStyle = string.Empty; }
        }
        var templateResource = normalizedStyle switch
        {
            "blades" or "aurora" or "aurora-spine" or "auroraspine" or "360blades" or "xbox360blades" => "Jellyfin.Plugin.AchievementBadges.Pages.profile-card-blades.html",
            "metro" or "360metro" or "xbox360" or "360" or "xbox" => "Jellyfin.Plugin.AchievementBadges.Pages.profile-card-metro.html",
            _ => "Jellyfin.Plugin.AchievementBadges.Pages.profile-card.html",
        };

        var content = ResourceReader.ReadEmbeddedText(templateResource)
            ?? "<html><body>Profile card template missing.</body></html>";

        // [issue #155] What the card loads from the server (the avatar, the
        // background video, the back button's target) starts at {{root}},
        // relative to the card itself, so it keeps the base URL Jellyfin runs
        // under. A root-relative /Users/... left it out.
        var root = ServerRoot.RelativeFrom(Request.Path.Value);

        // Pre-fetch all the data server-side so the rendered HTML works without
        // needing the client to make authenticated fetches (which fail because
        // the tab has no X-Emby-Token).
        try
        {
            var summary = _badgeService.GetSummary(userId);
            var summaryType = summary.GetType();
            int score = (int)(summaryType.GetProperty("Score")?.GetValue(summary) ?? 0);
            int unlocked = (int)(summaryType.GetProperty("Unlocked")?.GetValue(summary) ?? 0);
            int total = (int)(summaryType.GetProperty("Total")?.GetValue(summary) ?? 0);
            double percentage = (double)(summaryType.GetProperty("Percentage")?.GetValue(summary) ?? 0.0);
            int bestStreak = (int)(summaryType.GetProperty("BestWatchStreak")?.GetValue(summary) ?? 0);

            var tier = RankHelper.GetTier(score);
            var next = RankHelper.GetNextTier(score);
            var progress = next is null ? 100 : (int)Math.Round(100.0 * (score - tier.MinScore) / Math.Max(1, next.MinScore - tier.MinScore));

            var equipped = _badgeService.GetEquippedBadges(userId);
            var equippedHtml = string.Concat(equipped.Select(b =>
                $"<span class=\"badge-chip\">{System.Net.WebUtility.HtmlEncode(b.Title)}</span>"));
            if (string.IsNullOrWhiteSpace(equippedHtml))
            {
                equippedHtml = "<span class=\"tier\">No badges equipped.</span>";
            }

            // [issue #42] Shop bling the owner equipped: custom title and badge
            // frame. Resolved against the catalog and privacy gated by the
            // service, so both are either a known catalog value or empty, and
            // the templates collapse the empty case with CSS.
            var cosmetics = _badgeService.GetPublicCosmetics(userId);
            var customTitle = System.Net.WebUtility.HtmlEncode(cosmetics.CustomTitle ?? string.Empty);
            var frameClass = System.Net.WebUtility.HtmlEncode(cosmetics.BadgeFrameId ?? string.Empty);
            // [issue #42 follow-up] The owner's profile theme paints the card.
            // The class is a catalog id (never the user's string) and the
            // stylesheet is inlined from an embedded resource, so the card
            // stays a single self-contained response under its CSP.
            var themeClass = System.Net.WebUtility.HtmlEncode(cosmetics.ProfileThemeId ?? string.Empty);
            var themeCss = themeClass.Length == 0
                ? string.Empty
                : (GetCachedEmbeddedText("Jellyfin.Plugin.AchievementBadges.Pages.profile-card-themes.css") ?? string.Empty);

            // Border, animated background and avatar: the last three kinds
            // the shop sells. All catalog ids; the classes and the asset name
            // can only be values that exist in the catalog.
            var borderClass = System.Net.WebUtility.HtmlEncode(cosmetics.ProfileBorderId ?? string.Empty);
            var bgClass = System.Net.WebUtility.HtmlEncode(cosmetics.BackgroundId ?? string.Empty);
            var avatarGlyph = System.Net.WebUtility.HtmlEncode(cosmetics.AvatarGlyph ?? string.Empty);
            var bodyClass = string.Join(" ", new[] { themeClass, borderClass, bgClass }.Where(c => c.Length > 0));
            var effectsCss = borderClass.Length == 0 && bgClass.Length == 0 && avatarGlyph.Length == 0
                ? string.Empty
                : (GetCachedEmbeddedText("Jellyfin.Plugin.AchievementBadges.Pages.profile-card-effects.css") ?? string.Empty);
            // Eight of the nine backgrounds are video loops embedded under
            // Pages/assets; Starfield is CSS only. A <video> with autoplay,
            // muted and loop plays without script, which the card's CSP
            // forbids. Same asset route the achievements page uses.
            var bgLayerHtml = string.Empty;
            if (bgClass.Length > 0 && HasEmbeddedResource("Jellyfin.Plugin.AchievementBadges.Pages.assets." + bgClass + ".mp4"))
            {
                bgLayerHtml = ProfileCardBackgroundLayer(root, bgClass);
            }

            var recap = _recapService.GetRecap(userId, "month");
            var recapType = recap.GetType();
            int recapMovies = (int)(recapType.GetProperty("MoviesWatched")?.GetValue(recap) ?? 0);
            int recapEpisodes = (int)(recapType.GetProperty("EpisodesWatched")?.GetValue(recap) ?? 0);
            int recapUnlocks = (int)(recapType.GetProperty("BadgesUnlocked")?.GetValue(recap) ?? 0);

            var streakData = _badgeService.GetStreakCalendar(userId, 53);
            int currentStreak = (int)(streakData.GetType().GetProperty("CurrentStreak")?.GetValue(streakData) ?? 0);

            // {{root}} goes first, before any value that came from a user
            // can carry the token into the page.
            content = content
                .Replace("{{root}}", root)
                .Replace("{{userId}}", System.Net.WebUtility.HtmlEncode(userId))
                .Replace("{{userName}}", System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(cardUserName) ? "Jellyfin user" : cardUserName))
                .Replace("{{userInitial}}", System.Net.WebUtility.HtmlEncode(
                    (string.IsNullOrWhiteSpace(cardUserName) ? "?" : char.ToUpperInvariant(cardUserName.Trim()[0]).ToString())))
                .Replace("{{score}}", score.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture))
                .Replace("{{unlocked}}", unlocked.ToString())
                .Replace("{{total}}", total.ToString())
                .Replace("{{percentage}}", percentage.ToString("0.#"))
                .Replace("{{bestStreak}}", bestStreak.ToString())
                .Replace("{{currentStreak}}", currentStreak.ToString())
                .Replace("{{tierName}}", System.Net.WebUtility.HtmlEncode(tier.Name))
                .Replace("{{tierColor}}", System.Net.WebUtility.HtmlEncode(tier.Color))
                .Replace("{{progressToNext}}", progress.ToString())
                .Replace("{{nextTierLabel}}", System.Net.WebUtility.HtmlEncode(next is null ? "Max rank" : $"{next.MinScore - score} to {next.Name}"))
                .Replace("{{recapMovies}}", recapMovies.ToString())
                .Replace("{{recapEpisodes}}", recapEpisodes.ToString())
                .Replace("{{recapUnlocks}}", recapUnlocks.ToString())
                .Replace("{{equippedHtml}}", equippedHtml)
                .Replace("{{customTitle}}", customTitle)
                .Replace("{{frameClass}}", frameClass)
                .Replace("{{themeClass}}", themeClass)
                .Replace("{{themeCss}}", themeCss)
                .Replace("{{bodyClass}}", bodyClass)
                .Replace("{{effectsCss}}", effectsCss)
                .Replace("{{bgLayerHtml}}", bgLayerHtml)
                .Replace("{{avatarGlyph}}", avatarGlyph);
        }
        catch
        {
            // Don't leak internal exception messages to anonymous callers —
            // a malformed profile, missing dependency, or any other server-
            // side error becomes a generic "try again later" page.
            return Content(
                "<html><body style='background:#111;color:#fff;font-family:sans-serif;padding:2em;'>" +
                "<h1>Profile card unavailable</h1><p>This profile could not be rendered right now.</p></body></html>",
                "text/html");
        }

        return Content(content, "text/html");
    }

    // ---------- Leaderboard categories ------------------------------

    [HttpGet("leaderboard/{category}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCategoryLeaderboard([FromRoute] string category, [FromQuery] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 200);
        return Ok(_badgeService.GetLeaderboardByCategory(category, limit, CallerUserId()));
    }

    // ---------- Custom badges (admin) -------------------------------

    [HttpGet("admin/custom-badges")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCustomBadges()
    {
        return Ok(Plugin.Instance?.Configuration?.CustomBadges ?? new List<AchievementDefinition>());
    }

    [HttpPost("admin/custom-badges")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveCustomBadges([FromBody] List<AchievementDefinition> badges)
    {
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();
        var config = plugin.Configuration;
        config.CustomBadges = (badges ?? new())
            .Where(b => !string.IsNullOrWhiteSpace(b.Id))
            .Select(AchievementDefinitionSanitizer.Sanitize)
            .ToList();
        foreach (var b in config.CustomBadges) { b.IsCustom = true; }
        plugin.UpdateConfiguration(config);
        return Ok(new { Count = config.CustomBadges.Count });
    }

    // ---------- Quests (admin) --------------------------------------

    public class AdminQuestsPayload
    {
        public List<QuestDefinition> CustomDailyQuests { get; set; } = new();
        public List<QuestDefinition> CustomWeeklyQuests { get; set; } = new();
        public List<string> DisabledQuestIds { get; set; } = new();
    }

    [HttpGet("admin/quests")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetAdminQuests()
    {
        var cfg = Plugin.Instance?.Configuration;
        // Ship both the raw admin config AND the built-in pool so the admin
        // UI can render both lists side-by-side with a single fetch.
        return Ok(new
        {
            BuiltInDaily = QuestService.DailyTemplates.Select(t => new
            {
                t.Id, t.Title, t.Description, Metric = t.Metric.ToString(), t.Target, t.Reward, t.Icon
            }).ToList(),
            BuiltInWeekly = QuestService.WeeklyTemplates.Select(t => new
            {
                t.Id, t.Title, t.Description, Metric = t.Metric.ToString(), t.Target, t.Reward, t.Icon
            }).ToList(),
            CustomDailyQuests = cfg?.CustomDailyQuests ?? new List<QuestDefinition>(),
            CustomWeeklyQuests = cfg?.CustomWeeklyQuests ?? new List<QuestDefinition>(),
            DisabledQuestIds = cfg?.DisabledQuestIds ?? new List<string>()
        });
    }

    [HttpPost("admin/quests")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveAdminQuests([FromBody] AdminQuestsPayload payload)
    {
        if (payload == null) return BadRequest(new { Message = "Payload required." });
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();

        static QuestDefinition SanitiseQuest(QuestDefinition q)
        {
            // Bound all free-form fields so a malicious admin payload can't
            // bloat the on-disk config with megabytes of data.
            q.Id = (q.Id ?? string.Empty).Trim();
            if (q.Id.Length > 128) q.Id = q.Id.Substring(0, 128);
            q.Title = (q.Title ?? string.Empty).Trim();
            if (q.Title.Length > 200) q.Title = q.Title.Substring(0, 200);
            q.Description = (q.Description ?? string.Empty).Trim();
            if (q.Description.Length > 1000) q.Description = q.Description.Substring(0, 1000);
            q.Icon = string.IsNullOrWhiteSpace(q.Icon) ? "play_circle" : q.Icon.Trim();
            if (q.Icon.Length > 64) q.Icon = q.Icon.Substring(0, 64);
            q.Target = Math.Clamp(q.Target, 1, 1_000_000);
            q.Reward = Math.Clamp(q.Reward, 0, 100_000);
            return q;
        }

        var config = plugin.Configuration;
        // Cap list sizes to keep the config JSON from being weaponised.
        config.CustomDailyQuests = (payload.CustomDailyQuests ?? new())
            .Where(q => q != null && !string.IsNullOrWhiteSpace(q.Id) && !string.IsNullOrWhiteSpace(q.Title))
            .Select(SanitiseQuest)
            .Take(100)
            .ToList();
        config.CustomWeeklyQuests = (payload.CustomWeeklyQuests ?? new())
            .Where(q => q != null && !string.IsNullOrWhiteSpace(q.Id) && !string.IsNullOrWhiteSpace(q.Title))
            .Select(SanitiseQuest)
            .Take(100)
            .ToList();
        config.DisabledQuestIds = (payload.DisabledQuestIds ?? new())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Where(s => s.Length <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();

        plugin.UpdateConfiguration(config);
        return Ok(new
        {
            Success = true,
            CustomDaily = config.CustomDailyQuests.Count,
            CustomWeekly = config.CustomWeeklyQuests.Count,
            Disabled = config.DisabledQuestIds.Count
        });
    }

    // ---------- Challenges (admin) ----------------------------------

    [HttpGet("admin/challenges")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetChallenges()
    {
        return Ok(Plugin.Instance?.Configuration?.Challenges ?? new List<AchievementDefinition>());
    }

    [HttpPost("admin/challenges")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveChallenges([FromBody] List<AchievementDefinition> challenges)
    {
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();
        var config = plugin.Configuration;
        config.Challenges = (challenges ?? new())
            .Where(b => !string.IsNullOrWhiteSpace(b.Id))
            .Select(AchievementDefinitionSanitizer.Sanitize)
            .ToList();
        foreach (var c in config.Challenges) { c.IsChallenge = true; }
        plugin.UpdateConfiguration(config);
        return Ok(new { Count = config.Challenges.Count });
    }

    // ---------- Webhook config (admin) ------------------------------

    public class WebhookConfigRequest
    {
        public string? WebhookUrl { get; set; }
        public bool WebhookEnabled { get; set; }
        public string? WebhookMessageTemplate { get; set; }
        public string? WebhookHeaders { get; set; }
    }

    [HttpGet("admin/webhook")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetWebhookConfig()
    {
        var c = Plugin.Instance?.Configuration;
        return Ok(new
        {
            WebhookUrl = c?.WebhookUrl,
            WebhookEnabled = c?.WebhookEnabled ?? false,
            WebhookMessageTemplate = c?.WebhookMessageTemplate,
            WebhookHeaders = c?.WebhookHeaders
        });
    }

    [HttpPost("admin/webhook")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveWebhookConfig([FromBody] WebhookConfigRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();

        if (request?.WebhookEnabled == true && !WebhookUrlValidator.TryValidate(request.WebhookUrl, out var error))
        {
            return BadRequest(new { Message = error });
        }

        var config = plugin.Configuration;
        config.WebhookUrl = request?.WebhookUrl;
        config.WebhookEnabled = request?.WebhookEnabled ?? false;
        if (!string.IsNullOrWhiteSpace(request?.WebhookMessageTemplate))
        {
            config.WebhookMessageTemplate = request.WebhookMessageTemplate!;
        }

        // Assigned unconditionally, unlike the template above: clearing the
        // box has to be able to remove the headers again.
        config.WebhookHeaders = request?.WebhookHeaders ?? string.Empty;
        plugin.UpdateConfiguration(config);
        return Ok(new { Success = true });
    }

    // ---------- UI config (admin) -----------------------------------

    public class UiFeatureFlagsRequest
    {
        public bool EnableUnlockToasts { get; set; } = true;
        public bool EnableHomeWidget { get; set; } = true;
        public bool EnableItemDetailRibbon { get; set; } = false;
    }

    [HttpGet("admin/ui-features")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUiFeatures()
    {
        var c = Plugin.Instance?.Configuration;
        return Ok(new
        {
            EnableUnlockToasts = c?.EnableUnlockToasts ?? true,
            EnableHomeWidget = c?.EnableHomeWidget ?? true,
            EnableItemDetailRibbon = c?.EnableItemDetailRibbon ?? true
        });
    }

    [HttpPost("admin/ui-features")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveUiFeatures([FromBody] UiFeatureFlagsRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();
        var config = plugin.Configuration;
        config.EnableUnlockToasts = request?.EnableUnlockToasts ?? true;
        config.EnableHomeWidget = request?.EnableHomeWidget ?? true;
        config.EnableItemDetailRibbon = request?.EnableItemDetailRibbon ?? true;
        plugin.UpdateConfiguration(config);
        return Ok(new { Success = true });
    }

    // ---------- Prestige + score bank --------------------------------

    [HttpPost("users/{userId}/prestige")]
    [EnableRateLimiting("prestige-cooldown")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Prestige([FromRoute] string userId)
    {
        return Ok(_badgeService.PrestigeReset(userId));
    }

    [HttpGet("users/{userId}/bank")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetBank([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        return Ok(new
        {
            ScoreBank = profile?.ScoreBank ?? 0,
            LifetimeScore = profile?.LifetimeScore ?? 0,
            PrestigeLevel = profile?.PrestigeLevel ?? 0,
            BoughtBadgeIds = profile?.BoughtBadgeIds ?? new List<string>(),
            ComboCount = profile?.ComboCount ?? 0,
            BestComboCount = profile?.BestComboCount ?? 0,
            PinnedBadgeIds = profile?.PinnedBadgeIds ?? new List<string>(),
            EquippedTitleBadgeId = profile?.EquippedTitleBadgeId
        });
    }

    [HttpPost("users/{userId}/buy-badge/{badgeId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BuyBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        var result = _badgeService.SpendScoreForBadge(userId, badgeId);
        return Ok(result);
    }

    [HttpPost("users/{userId}/gift/{toUserId}")]
    [EnableRateLimiting("user-60-per-min")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GiftScore([FromRoute] string userId, [FromRoute] string toUserId, [FromQuery] int amount = 0)
    {
        // Validate the recipient before handing off — the service would
        // otherwise lazy-create a brand new on-disk profile for any arbitrary
        // string, letting a caller bloat the profiles JSON with garbage ids.
        if (!Guid.TryParse(toUserId, out var toGuid))
            return BadRequest(new { Message = "Invalid recipient id." });
        try
        {
            if (_userManager.GetUserById(toGuid) is null)
                return BadRequest(new { Message = "Recipient not found." });
        }
        catch
        {
            return BadRequest(new { Message = "Recipient not found." });
        }

        amount = Math.Clamp(amount, 1, 10_000);

        var result = _badgeService.GiftScore(userId, toUserId, amount);
        _auditLog?.Log(userId, User.Identity?.Name ?? string.Empty, "gift-score", "to " + toUserId + " amount=" + amount);
        return Ok(result);
    }

    // ---------- Daily quest ------------------------------------------

    [HttpGet("users/{userId}/daily-quest")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetDailyQuest([FromRoute] string userId)
    {
        return Ok(_questService.GetOrCreateDaily(userId));
    }

    [HttpGet("users/{userId}/weekly-quest")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetWeeklyQuest([FromRoute] string userId)
    {
        return Ok(_questService.GetOrCreateWeekly(userId));
    }

    [HttpGet("users/{userId}/quests")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetAllQuests([FromRoute] string userId)
    {
        // v2.0: also surface daily-reroll state so the UI can render the
        // reroll button as a disabled "Rerolled today" pill once the user has
        // used their single daily reroll instead of letting the click flop
        // into a red error.
        var quests = _questService.GetOrCreate(userId);
        var profile = _badgeService.PeekProfile(userId);
        var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var nowUtc = DateTime.UtcNow;
        var isoWeek = System.Globalization.ISOWeek.GetWeekOfYear(nowUtc);
        var isoYear = System.Globalization.ISOWeek.GetYear(nowUtc);
        var weekKey = isoYear + "-W" + isoWeek.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        var dailyUsed = (profile is not null && profile.DailyQuestRerollDate == todayUtc) ? profile.DailyQuestRerollsUsed : 0;
        var weeklyUsed = (profile is not null && profile.WeeklyQuestRerollWeek == weekKey) ? profile.WeeklyQuestRerollsUsed : 0;
        var anonObj = new
        {
            Daily = ((dynamic)quests).Daily,
            Weekly = ((dynamic)quests).Weekly,
            DailyRerollsRemaining = Math.Max(0, 1 - dailyUsed),
            DailyRerollsUsedToday = dailyUsed,
            WeeklyRerollsRemaining = Math.Max(0, 1 - weeklyUsed),
            WeeklyRerollsUsedThisWeek = weeklyUsed
        };
        return Ok(anonObj);
    }

    // ---------- Recommendations --------------------------------------

    [HttpGet("users/{userId}/chase/{badgeId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ChaseBadge([FromRoute] string userId, [FromRoute] string badgeId, [FromQuery] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 50);
        return Ok(_recommendationService.ChaseBadge(userId, badgeId, limit));
    }

    [HttpGet("users/{userId}/recommendations")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetRecommendations([FromRoute] string userId, [FromQuery] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 50);
        return Ok(_recommendationService.GetRecommendations(userId, limit));
    }

    // ---------- Export / import / per-badge reset --------------------

    [HttpGet("users/{userId}/export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ExportProfile([FromRoute] string userId)
    {
        return Ok(_badgeService.ExportProfile(userId));
    }

    [HttpPost("users/{userId}/import")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ImportProfile([FromRoute] string userId, [FromBody] UserAchievementProfile profile)
    {
        if (profile is null) return BadRequest(new { Message = "Profile payload required." });

        if (profile.Badges != null)
        {
            profile.Badges = profile.Badges
                .Where(b => b != null && !string.IsNullOrWhiteSpace(b.Id))
                .Select(AchievementDefinitionSanitizer.Sanitize)
                .ToList();
        }
        _badgeService.ImportProfile(userId, profile);
        return Ok(new { Success = true });
    }

    [HttpPost("users/{userId}/reset-badge/{badgeId}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult ResetBadge([FromRoute] string userId, [FromRoute] string badgeId)
    {
        _badgeService.ResetBadge(userId, badgeId);
        return Ok(new { Success = true });
    }

    public class InjectCountersRequest
    {
        public Dictionary<string, long>? Counters { get; set; }
    }

    [HttpPost("admin/users/{userId}/inject-counters")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult InjectCounters([FromRoute] string userId, [FromBody] InjectCountersRequest request)
    {
        _badgeService.InjectCounters(userId, request?.Counters ?? new());
        return Ok(new { Success = true });
    }

    // v2.0: Admin grant endpoints — give a user score, power-ups, or cosmetics
    // for end-to-end testing without having to actually rack up watch time.
    // All endpoints elevation-gated + audit-logged.

    public class GrantScoreRequest { public int Amount { get; set; } }
    public class GrantPowerUpRequest { public int Count { get; set; } = 1; }
    public class GrantCosmeticRequest { public string CosmeticId { get; set; } = string.Empty; }

    [HttpPost("admin/users/{userId}/grant-score")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GrantScore([FromRoute] string userId, [FromBody] GrantScoreRequest request)
    {
        var amount = request?.Amount ?? 0;
        if (amount == 0) return BadRequest(new { Message = "Amount cannot be zero." });
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        profile.ScoreBank += amount;
        profile.LifetimeScore += Math.Max(0, amount);
        _shop?.CheckMilestones(profile, profile.LifetimeScore);
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "admin_grant_score",
            $"Admin granted {amount} score. New bank={profile.ScoreBank}, lifetime={profile.LifetimeScore}.");
        return Ok(new { Success = true, ScoreBank = profile.ScoreBank, LifetimeScore = profile.LifetimeScore });
    }

    [HttpPost("admin/users/{userId}/grant-powerup/{type}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult GrantPowerUp([FromRoute] string userId, [FromRoute] string type, [FromBody] GrantPowerUpRequest request)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        if (!Models.PowerUpDefinitions.TryParse(type, out var puType))
        {
            return BadRequest(new { Message = "Unknown power-up type. Expected XpBoost / DoubleCredit / StreakFreeze." });
        }
        var count = Math.Max(1, request?.Count ?? 1);
        _powerUps.Grant(profile, puType, count);
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "admin_grant_powerup",
            $"Admin granted {count}x {puType}.");
        return Ok(new
        {
            Success = true,
            Inventory = _powerUps.GetInventoryView(profile, DateTimeOffset.UtcNow)
        });
    }

    [HttpPost("admin/users/{userId}/grant-cosmetic")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult GrantCosmetic([FromRoute] string userId, [FromBody] GrantCosmeticRequest request)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var id = request?.CosmeticId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(id)) return BadRequest(new { Message = "CosmeticId required." });
        if (profile.OwnedCosmetics.Contains(id))
        {
            return Ok(new { Success = true, AlreadyOwned = true, Owned = profile.OwnedCosmetics });
        }
        profile.OwnedCosmetics.Add(id);
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "admin_grant_cosmetic",
            $"Admin granted cosmetic {id}.");
        return Ok(new { Success = true, Owned = profile.OwnedCosmetics });
    }

    [HttpPost("admin/backfill-milestones")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult BackfillMilestones()
    {
        var profiles = _badgeService.EnumerateAllProfiles();
        var changed = 0;
        foreach (var p in profiles)
        {
            var before = p.OwnedCosmetics.Count;
            _shop?.CheckMilestones(p, p.LifetimeScore);
            if (p.OwnedCosmetics.Count != before)
            {
                _badgeService.SaveProfileDirect(p);
                changed++;
            }
        }
        _auditLog.Log(string.Empty, string.Empty, "admin_backfill_milestones",
            $"Backfilled shop milestones across {profiles.Count} profile(s); {changed} updated.");
        return Ok(new { Success = true, Scanned = profiles.Count, Changed = changed });
    }

    // ---------- v2.0: Power-ups + Shop + Cosmetics + Quest reroll ---------

    public class PowerUpUseRequest { public string Type { get; set; } = string.Empty; }
    public class CosmeticEquipRequest { public string CosmeticId { get; set; } = string.Empty; }

    [HttpGet("users/{userId}/powerups")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPowerUps([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        return Ok(new
        {
            Inventory = _powerUps.GetInventoryView(profile, DateTimeOffset.UtcNow),
            ScoreBank = profile.ScoreBank,
            ActiveXpBoostUntil = profile.ActiveXpBoostUntil,
            DoubleCreditPending = profile.DoubleCreditPending,
            StreakFreezesBanked = profile.StreakFreezesBanked
        });
    }

    [HttpPost("users/{userId}/powerups/use/{type}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult UsePowerUp([FromRoute] string userId, [FromRoute] string type)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        if (!Models.PowerUpDefinitions.TryParse(type, out var puType))
        {
            return BadRequest(new { Message = "Unknown power-up type. Expected XpBoost / DoubleCredit / StreakFreeze." });
        }
        var (ok, message) = _powerUps.Use(profile, puType, DateTimeOffset.UtcNow);
        if (!ok)
        {
            return BadRequest(new { Message = message });
        }
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "powerup_used", $"Used {puType}.");
        return Ok(new
        {
            Message = message,
            Inventory = _powerUps.GetInventoryView(profile, DateTimeOffset.UtcNow),
            ActiveXpBoostUntil = profile.ActiveXpBoostUntil,
            DoubleCreditPending = profile.DoubleCreditPending
        });
    }

    [HttpGet("shop/catalog")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetShopCatalog()
    {
        return Ok(_shop.GetCatalog());
    }

    [HttpPost("users/{userId}/shop/purchase")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult Purchase([FromRoute] string userId, [FromBody] Models.ShopPurchaseRequest request)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var result = _shop.TryPurchase(profile, request?.ItemId ?? string.Empty);
        if (!result.Success)
        {
            return BadRequest(new { Message = result.Message });
        }
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "shop_purchase",
            $"Bought {request?.ItemId}; bank={result.ScoreBalanceAfter}.");
        return Ok(result);
    }

    [HttpGet("users/{userId}/cosmetics")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCosmetics([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var before = profile.OwnedCosmetics.Count;
        _shop?.EnsureDefaultsOwned(profile);
        if (profile.OwnedCosmetics.Count != before)
        {
            _badgeService.SaveProfileDirect(profile);
        }
        return Ok(new
        {
            Owned = profile.OwnedCosmetics,
            EquippedThemeId = profile.EquippedThemeId,
            EquippedBadgeFrameId = profile.EquippedBadgeFrameId,
            EquippedCustomTitleId = profile.EquippedCustomTitleId,
            EquippedAvatarId = profile.EquippedAvatarId,
            EquippedBackgroundId = profile.EquippedBackgroundId,
            EquippedProfileBorderId = profile.EquippedProfileBorderId,
            LifetimeScoreSpent = profile.LifetimeScoreSpent,
            // v2.0: expose LifetimeScore so the Shop UI can render the
            // milestone progress bar (current / target) on auto-unlock cards.
            LifetimeScore = profile.LifetimeScore,
            ScoreBank = profile.ScoreBank
        });
    }

    [HttpPost("users/{userId}/cosmetics/equip")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult EquipCosmetic([FromRoute] string userId, [FromBody] CosmeticEquipRequest request)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var (ok, message) = _shop.Equip(profile, request?.CosmeticId);
        if (!ok) return BadRequest(new { Message = message });
        _badgeService.SaveProfileDirect(profile);
        return Ok(new
        {
            Message = message,
            EquippedThemeId = profile.EquippedThemeId,
            EquippedBadgeFrameId = profile.EquippedBadgeFrameId,
            EquippedCustomTitleId = profile.EquippedCustomTitleId,
            EquippedAvatarId = profile.EquippedAvatarId,
            EquippedBackgroundId = profile.EquippedBackgroundId,
            EquippedProfileBorderId = profile.EquippedProfileBorderId
        });
    }

    [HttpPost("users/{userId}/cosmetics/unequip")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult UnequipCosmetic([FromRoute] string userId, [FromQuery] string kind)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        if (!Enum.TryParse<Models.CosmeticKind>(kind, ignoreCase: true, out var k))
        {
            return BadRequest(new { Message = "Unknown kind. Expected ProfileTheme / BadgeFrame / RankTitle." });
        }
        var (ok, message) = _shop.Unequip(profile, k);
        if (!ok) return BadRequest(new { Message = message });
        _badgeService.SaveProfileDirect(profile);
        return Ok(new { Message = message });
    }

    [HttpPost("users/{userId}/quests/daily/reroll")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public ActionResult RerollDaily([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var todayKey = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        // Reset the per-day reroll counter if a new UTC day rolled over.
        if (profile.DailyQuestRerollDate != todayKey)
        {
            profile.DailyQuestRerollDate = todayKey;
            profile.DailyQuestRerollsUsed = 0;
        }
        if (profile.DailyQuestRerollsUsed >= 1)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { Message = "Daily quest reroll already used today. Comes back at UTC midnight." });
        }
        var (ok, message, list) = _questService.RerollDaily(userId);
        if (!ok) return BadRequest(new { Message = message });
        profile.DailyQuestRerollsUsed++;
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "daily_quest_reroll",
            $"Used daily reroll {profile.DailyQuestRerollsUsed}/1 for {todayKey}.");
        return Ok(new
        {
            Message = message,
            Quests = list,
            RerollsUsed = profile.DailyQuestRerollsUsed,
            RerollsRemaining = 1 - profile.DailyQuestRerollsUsed
        });
    }

    [HttpPost("users/{userId}/quests/weekly/reroll")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public ActionResult RerollWeekly([FromRoute] string userId)
    {
        var profile = _badgeService.PeekProfile(userId);
        if (profile is null) return NotFound();
        var now = DateTime.UtcNow;
        var isoWeek = System.Globalization.ISOWeek.GetWeekOfYear(now);
        var isoYear = System.Globalization.ISOWeek.GetYear(now);
        var weekKey = isoYear + "-W" + isoWeek.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        if (profile.WeeklyQuestRerollWeek != weekKey)
        {
            profile.WeeklyQuestRerollWeek = weekKey;
            profile.WeeklyQuestRerollsUsed = 0;
        }
        if (profile.WeeklyQuestRerollsUsed >= 1)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { Message = "Weekly quest reroll already used this week. Resets Monday UTC." });
        }
        var (ok, message, list) = _questService.RerollWeekly(userId);
        if (!ok) return BadRequest(new { Message = message });
        profile.WeeklyQuestRerollsUsed++;
        _badgeService.SaveProfileDirect(profile);
        _auditLog.Log(userId, string.Empty, "weekly_quest_reroll",
            $"Used weekly reroll {profile.WeeklyQuestRerollsUsed}/1 for {weekKey}.");
        return Ok(new
        {
            Message = message,
            Quests = list,
            RerollsUsed = profile.WeeklyQuestRerollsUsed,
            RerollsRemaining = 1 - profile.WeeklyQuestRerollsUsed
        });
    }

    // ---------- v1.9.8: Admin testing tools -------------------------------
    // Exercise the integrity gates (DailyCreditCap + SuspiciousRatePerHour
    // from PluginConfiguration) end-to-end so admins can verify the
    // anti-abuse plumbing actually fires. Each fake event goes through the
    // real PlaybackCompletionService.RecordCompletion path with
    // completionPercent=100, so the 80% check is satisfied — only the cap
    // and the rolling-hour rate flag decide whether the credit lands.
    // Resulting audit-log entries appear with type "rate_cap_blocked" and
    // "suspicious_rate" so admins can see what the live behavior looks like.
    [HttpPost("admin/users/{userId}/test/inject-playbacks")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult AdminTestInjectPlaybacks(
        [FromRoute] string userId,
        [FromQuery] int count = 50,
        [FromQuery] bool isMovie = false)
    {
        count = Math.Clamp(count, 1, 500);
        int credited = 0;
        int blocked = 0;
        string lastMessage = string.Empty;
        for (int i = 0; i < count; i++)
        {
            // Unique synthetic item id per inject so the dedup window
            // (RecentlyCompletedItemIds 6h check) doesn't bounce them.
            var fakeItemId = $"admintest-{Guid.NewGuid():N}";
            var success = _playbackCompletionService.RecordCompletion(
                userId, fakeItemId, isMovie, !isMovie, false,
                100d, DateTimeOffset.Now, out var msg);
            if (success)
            {
                credited++;
            }
            else
            {
                blocked++;
                lastMessage = msg;
            }
        }
        _auditLog.Log(userId, string.Empty, "admin_test_inject",
            $"Admin injected {count} fake playbacks; credited={credited} blocked={blocked}.");
        return Ok(new
        {
            Requested = count,
            Credited = credited,
            Blocked = blocked,
            LastBlockMessage = lastMessage
        });
    }

    // v1.9.8 — Manual badge revoke. Use case: admin notices a user gamed
    // a badge before the v1.9.8 integrity fixes shipped (or in a future
    // unforeseen exploit) and wants to un-award that specific badge. Audit
    // log captures the action so the revocation is traceable.
    [HttpDelete("admin/users/{userId}/badges/{badgeId}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(typeof(AchievementBadge), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<AchievementBadge> AdminRevokeBadge(
        [FromRoute] string userId,
        [FromRoute] string badgeId)
    {
        var badge = _badgeService.RevokeBadge(userId, badgeId);
        if (badge is null)
        {
            return NotFound(new { Error = "Badge not found for user." });
        }
        _auditLog.Log(userId, string.Empty, "admin_revoke_badge",
            $"Admin revoked badge {badgeId}.");
        return Ok(badge);
    }

    // ---------- v1.9.8: Anti-abuse / integrity config --------------------
    // Separate from feature-config because the integrity knobs answer a
    // different operational question ("how strict do we want to be against
    // playback-credit abuse?") and admins reasoning about them shouldn't
    // have to scroll past UI feature toggles.
    [HttpGet("admin/integrity-config")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetIntegrityConfig()
    {
        var c = Plugin.Instance?.Configuration;
        return Ok(new
        {
            EnableDailyCreditCap = c?.EnableDailyCreditCap ?? true,
            DailyCreditCap = c?.DailyCreditCap ?? 200,
            EnableSuspiciousActivityFlag = c?.EnableSuspiciousActivityFlag ?? true,
            SuspiciousRatePerHour = c?.SuspiciousRatePerHour ?? 30
        });
    }

    public class IntegrityConfigRequest
    {
        public bool EnableDailyCreditCap { get; set; } = true;
        public int DailyCreditCap { get; set; } = 200;
        public bool EnableSuspiciousActivityFlag { get; set; } = true;
        public int SuspiciousRatePerHour { get; set; } = 30;
    }

    [HttpPost("admin/integrity-config")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SetIntegrityConfig([FromBody] IntegrityConfigRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin?.Configuration == null) return BadRequest();
        var cfg = plugin.Configuration;
        cfg.EnableDailyCreditCap = request.EnableDailyCreditCap;
        // Clamp to sane bounds — 0 = disabled, but the toggle expresses
        // that more clearly, so floor positive values at 1.
        cfg.DailyCreditCap = Math.Clamp(request.DailyCreditCap, 1, 10000);
        cfg.EnableSuspiciousActivityFlag = request.EnableSuspiciousActivityFlag;
        cfg.SuspiciousRatePerHour = Math.Clamp(request.SuspiciousRatePerHour, 1, 1000);
        plugin.SaveConfiguration();
        _auditLog.Log(string.Empty, string.Empty, "admin_integrity_config",
            $"Cap={cfg.DailyCreditCap}/day (enabled={cfg.EnableDailyCreditCap}), suspicious-rate={cfg.SuspiciousRatePerHour}/h (enabled={cfg.EnableSuspiciousActivityFlag}).");
        return Ok(new { Success = true });
    }

    // ---------- Audit log --------------------------------------------

    [HttpGet("admin/audit-log")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetAuditLog([FromQuery] int limit = 200)
    {
        // v1.9.7: clamp at the controller. AuditLogService.GetRecent already
        // caps at MaxEntries (5000) internally, but admins can pass
        // int.MaxValue and force the larger O(N) response. Bound at 1000 for
        // consistency with the other paginated endpoints in this file.
        limit = Math.Clamp(limit, 1, 1000);
        return Ok(_auditLog.GetRecent(limit));
    }

    // ---------- Admin: Reset user progress ------------------------------

    [HttpDelete("admin/users/{userId}/reset")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult ResetUserProgress([FromRoute] string userId)
    {
        var removed = _badgeService.ResetUserProgress(userId);
        if (!removed)
        {
            return NotFound(new { Error = "User profile not found." });
        }

        return Ok(new { Success = true });
    }

    // ---------- Public: feature flags (non-sensitive, for the standalone page) ---

    [HttpGet("public-config")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPublicConfig()
    {
        var c = Plugin.Instance?.Configuration;
        return Ok(new
        {
            WelcomeMessage = c?.WelcomeMessage ?? "",
            LeaderboardEnabled = c?.LeaderboardEnabled ?? true,
            CompareEnabled = c?.CompareEnabled ?? true,
            ActivityFeedEnabled = c?.ActivityFeedEnabled ?? true,
            PrestigeEnabled = c?.PrestigeEnabled ?? true,
            QuestsEnabled = c?.QuestsEnabled ?? true,
            ForcePrivacyMode = c?.ForcePrivacyMode ?? false,
            ForceSpoilerMode = c?.ForceSpoilerMode ?? false,
            ForceExtremeSpoilerMode = c?.ForceExtremeSpoilerMode ?? false,
            DefaultLanguage = c?.DefaultLanguage ?? "en",
            CustomXboxLogoSvg = c?.CustomXboxLogoSvg ?? "",
            ForceHideEquippedShowcase = c?.ForceHideEquippedShowcase ?? false,
            FriendsEnabled = c?.FriendsEnabled ?? true,
            FriendsSimpleMode = c?.FriendsSimpleMode ?? false,
            // [issue #167] Only ever about the caller; false when anonymous.
            FriendsDisabledForMe = SocialRestriction.IsRestricted(CallerUserId()),
            EnableCustomTabsIntegration = c?.EnableCustomTabsIntegration ?? false,
            EnablePluginPagesIntegration = c?.EnablePluginPagesIntegration ?? false,
            EnableUserMenuShortcut = c?.EnableUserMenuShortcut ?? false,
            DefaultUiStyle = UiStyle.Normalize(c?.DefaultUiStyle),
            ForceDefaultUiStyle = c?.ForceDefaultUiStyle ?? false,
            // [#136] Where toasts go for a user whose own ToastPosition is empty.
            DefaultToastPosition = ToastPlacement.NormalizeDefault(c?.DefaultToastPosition)
        });
    }

    // Shared, authenticated fragment consumed by the optional Plugin Pages
    // host. standalone.js detects this marker and mounts the same UI used by
    // the stock page; no duplicate page implementation is maintained.
    [HttpGet("embedded-page")]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ContentResult GetEmbeddedPage()
    {
        Response.Headers.CacheControl = "no-store";
        return Content("<div data-achievement-badges-host=\"plugin-pages\"></div>", "text/html");
    }

    // ---------- Admin: Feature config -----------------------------------

    [HttpGet("admin/feature-config")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetFeatureConfig()
    {
        var c = Plugin.Instance?.Configuration;
        return Ok(new
        {
            LeaderboardEnabled = c?.LeaderboardEnabled ?? true,
            CompareEnabled = c?.CompareEnabled ?? true,
            ActivityFeedEnabled = c?.ActivityFeedEnabled ?? true,
            PrestigeEnabled = c?.PrestigeEnabled ?? true,
            QuestsEnabled = c?.QuestsEnabled ?? true,
            ForcePrivacyMode = c?.ForcePrivacyMode ?? false,
            ForceSpoilerMode = c?.ForceSpoilerMode ?? false,
            ForceExtremeSpoilerMode = c?.ForceExtremeSpoilerMode ?? false,
            HideUsersHiddenFromLogin = c?.HideUsersHiddenFromLogin ?? false,
            MaxEquippedBadges = c?.MaxEquippedBadges ?? 5,
            WatchCarryRetentionDays = c?.WatchCarryRetentionDays ?? 7,
            RestrictBadgeVisibility = c?.RestrictBadgeVisibility ?? false,
            DisabledBadgeCategories = c?.DisabledBadgeCategories ?? new List<string>(),
            WelcomeMessage = c?.WelcomeMessage ?? "",
            DefaultLanguage = c?.DefaultLanguage ?? "en",
            TracearrUrl = c?.TracearrUrl ?? "",
            TracearrApiToken = c?.TracearrApiToken ?? "",
            CustomXboxLogoSvg = c?.CustomXboxLogoSvg ?? "",
            RedactUsernamesInAuditLog = c?.RedactUsernamesInAuditLog ?? false,
            ForceHideEquippedShowcase = c?.ForceHideEquippedShowcase ?? false,
            FriendsEnabled = c?.FriendsEnabled ?? true,
            FriendsSimpleMode = c?.FriendsSimpleMode ?? false,
            FriendsDisabledUserIds = c?.FriendsDisabledUserIds ?? new List<string>(),
            EnableCustomTabsIntegration = c?.EnableCustomTabsIntegration ?? false,
            EnablePluginPagesIntegration = c?.EnablePluginPagesIntegration ?? false,
            EnableUserMenuShortcut = c?.EnableUserMenuShortcut ?? false,
            // [issue #43] The admin page loads its default style controls from
            // here; without these two it always showed Classic, unforced.
            DefaultUiStyle = UiStyle.Normalize(c?.DefaultUiStyle),
            ForceDefaultUiStyle = c?.ForceDefaultUiStyle ?? false,
            DefaultToastPosition = ToastPlacement.NormalizeDefault(c?.DefaultToastPosition),
            // [v2.1.0] Audiobook counting policy (BooksOnly default / MusicOnly / Both).
            AudiobookCounting = (c?.AudiobookCounting ?? Configuration.AudiobookCounting.BooksOnly).ToString()
        });
    }

    public class FeatureConfigRequest
    {
        public bool LeaderboardEnabled { get; set; } = true;
        public bool CompareEnabled { get; set; } = true;
        public bool ActivityFeedEnabled { get; set; } = true;
        public bool PrestigeEnabled { get; set; } = true;
        public bool QuestsEnabled { get; set; } = true;
        public bool ForcePrivacyMode { get; set; } = false;
        public bool ForceSpoilerMode { get; set; } = false;
        public bool ForceExtremeSpoilerMode { get; set; } = false;

        /// <summary>
        /// [issue #138] Nullable for the same reason as the retention below:
        /// a body without the field must not switch the option off.
        /// </summary>
        public bool? HideUsersHiddenFromLogin { get; set; }

        public int MaxEquippedBadges { get; set; } = 5;

        /// <summary>
        /// Nullable on purpose. A non-nullable default would let any caller
        /// that omits the field reset a configured retention back to 7 days,
        /// silently discarding partial viewings the admin meant to keep.
        /// </summary>
        public int? WatchCarryRetentionDays { get; set; }

        public bool RestrictBadgeVisibility { get; set; } = false;
        public List<string> DisabledBadgeCategories { get; set; } = new();
        public string WelcomeMessage { get; set; } = "";
        public string DefaultLanguage { get; set; } = "en";

        // [issue #45] Empty either field disables the Tracearr pass.
        public string TracearrUrl { get; set; } = "";
        public string TracearrApiToken { get; set; } = "";
        public string CustomXboxLogoSvg { get; set; } = "";
        public bool RedactUsernamesInAuditLog { get; set; } = false;
        public bool ForceHideEquippedShowcase { get; set; } = false;
        public bool FriendsEnabled { get; set; } = true;
        public bool FriendsSimpleMode { get; set; } = false;
        // [issue #167] Nullable like the integrations below: an admin page
        // that predates the list must not clear it by saving.
        public List<string>? FriendsDisabledUserIds { get; set; }
        // Nullable for the same reason as WatchCarryRetentionDays: omitted means
        // "keep what is stored". The admin page has two saves that post here.
        // The page integrations section reads the whole config and posts it
        // back, but the main feature-config save builds its body field by field
        // and never sent these three, so as plain bools every main save reset
        // them to false: enabling the Custom Tabs host and then editing the
        // welcome message turned the host back off without a word.
        public bool? EnableCustomTabsIntegration { get; set; }
        public bool? EnablePluginPagesIntegration { get; set; }
        public bool? EnableUserMenuShortcut { get; set; }
        public string AudiobookCounting { get; set; } = "BooksOnly";

        // [issue #43] The admin page has always posted these two, but nothing
        // here bound them, so the default UI style could be picked and saved
        // and was never stored. Nullable so the page integrations save, which
        // posts back what GET returned, cannot clear them either.
        public string? DefaultUiStyle { get; set; }
        public bool? ForceDefaultUiStyle { get; set; }

        // [issue #136] Nullable like the pair above, for the same reason.
        public string? DefaultToastPosition { get; set; }
    }

    [HttpPost("admin/feature-config")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveFeatureConfig([FromBody] FeatureConfigRequest request)
    {
        var plugin = Plugin.Instance;
        if (plugin is null) return BadRequest();
        var config = plugin.Configuration;
        config.LeaderboardEnabled = request.LeaderboardEnabled;
        config.CompareEnabled = request.CompareEnabled;
        config.ActivityFeedEnabled = request.ActivityFeedEnabled;
        config.PrestigeEnabled = request.PrestigeEnabled;
        config.QuestsEnabled = request.QuestsEnabled;
        config.ForcePrivacyMode = request.ForcePrivacyMode;
        config.ForceSpoilerMode = request.ForceSpoilerMode;
        config.ForceExtremeSpoilerMode = request.ForceExtremeSpoilerMode;
        // [issue #138] Omitted leaves it alone, so an admin page that predates
        // the option cannot switch it off by saving.
        if (request.HideUsersHiddenFromLogin is bool hideUsersHiddenFromLogin)
        {
            config.HideUsersHiddenFromLogin = hideUsersHiddenFromLogin;
        }
        config.MaxEquippedBadges = Math.Clamp(request.MaxEquippedBadges, 1, 10);

        // Omitted means "leave it alone", so a partial body cannot quietly
        // shorten the window and throw away viewings already part-watched.
        // Zero is a real choice: it turns carrying off.
        if (request.WatchCarryRetentionDays is int carryDays)
        {
            config.WatchCarryRetentionDays = Math.Clamp(carryDays, 0, 365);
        }

        config.RestrictBadgeVisibility = request.RestrictBadgeVisibility;
        config.DisabledBadgeCategories = request.DisabledBadgeCategories ?? new();
        config.WelcomeMessage = request.WelcomeMessage ?? "";
        // Only accept known language codes; default to "en".
        var lang = (request.DefaultLanguage ?? "en").ToLowerInvariant();
        var allowedLangs = new HashSet<string> { "en", "fr", "es", "de", "it", "nl", "pt", "zh", "ja" };
        if (!allowedLangs.Contains(lang)) lang = "en";
        config.DefaultLanguage = lang;
        config.TracearrUrl = (request.TracearrUrl ?? "").Trim();
        config.TracearrApiToken = (request.TracearrApiToken ?? "").Trim();

        // [v2.1.0] Audiobook counting policy. Invalid/missing falls back to
        // the current value (no silent reset to default).
        if (Enum.TryParse<Configuration.AudiobookCounting>(request.AudiobookCounting, ignoreCase: true, out var abc))
        {
            config.AudiobookCounting = abc;
        }

        // Custom Xbox logo SVG — sanitize before storing. We accept either a
        // raw SVG string or a base64-encoded one; store base64 so the frontend
        // can stuff it into an <img src="data:image/svg+xml;base64,..."> tag.
        var (encodedSvg, svgError) = SanitizeAndEncodeSvgWithReason(request.CustomXboxLogoSvg ?? "");
        config.CustomXboxLogoSvg = encodedSvg;

        config.RedactUsernamesInAuditLog = request.RedactUsernamesInAuditLog;
        config.ForceHideEquippedShowcase = request.ForceHideEquippedShowcase;
        config.FriendsEnabled = request.FriendsEnabled;
        config.FriendsSimpleMode = request.FriendsSimpleMode;
        if (request.FriendsDisabledUserIds is not null) config.FriendsDisabledUserIds = SocialRestriction.Normalize(request.FriendsDisabledUserIds);
        if (request.EnableCustomTabsIntegration is bool customTabs) config.EnableCustomTabsIntegration = customTabs;
        if (request.EnablePluginPagesIntegration is bool pluginPages) config.EnablePluginPagesIntegration = pluginPages;
        if (request.EnableUserMenuShortcut is bool userMenu) config.EnableUserMenuShortcut = userMenu;
        if (request.DefaultUiStyle is not null) config.DefaultUiStyle = UiStyle.Normalize(request.DefaultUiStyle);
        if (request.ForceDefaultUiStyle is bool forceStyle) config.ForceDefaultUiStyle = forceStyle;
        if (request.DefaultToastPosition is not null) config.DefaultToastPosition = ToastPlacement.NormalizeDefault(request.DefaultToastPosition);

        // Surface the specific sanitizer error so the admin knows what to
        // fix instead of seeing a generic "rejected" message.
        var rawSvg = request.CustomXboxLogoSvg ?? "";
        var svgWarning = "";
        if (!string.IsNullOrWhiteSpace(rawSvg) && string.IsNullOrEmpty(encodedSvg))
        {
            svgWarning = string.IsNullOrWhiteSpace(svgError)
                ? "The uploaded Xbox logo SVG was rejected. The default logo is still being used."
                : "SVG rejected: " + svgError + " The default logo is still being used.";
        }

        plugin.UpdateConfiguration(config);
        return Ok(new { Success = true, SvgWarning = svgWarning });
    }

    private static string SanitizeAndEncodeSvg(string input)
    {
        var (encoded, _) = SanitizeAndEncodeSvgWithReason(input);
        return encoded;
    }

    private static (string encoded, string? error) SanitizeAndEncodeSvgWithReason(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return ("", null);
        var trimmed = input.Trim();
        // Cap the length to prevent config-file blow-up.
        if (trimmed.Length > 131072) trimmed = trimmed.Substring(0, 131072);

        string svg;
        // If the input contains an '<' character it is almost certainly raw
        // SVG/XML markup (base64 never contains '<'). Short-circuit the base64
        // branch so we don't accidentally get partial decodes of SVGs that
        // happen to start with base64-legal chars.
        if (trimmed.Contains('<'))
        {
            svg = trimmed;
        }
        else
        {
            // Try base64 decode — if it's already base64, we still want to
            // sanitize the decoded SVG, then re-encode.
            try
            {
                var decoded = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(trimmed));
                if (decoded.Contains("<svg", System.StringComparison.OrdinalIgnoreCase))
                {
                    svg = decoded;
                }
                else
                {
                    svg = trimmed;
                }
            }
            catch
            {
                svg = trimmed;
            }
        }

        // Validate via the XML-parsing sanitizer (more robust than regex).
        if (!Helpers.SvgSanitizer.TryValidate(svg, out var svgErr))
        {
            return ("", svgErr);
        }

        return (System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg)), null);
    }

    // ---------- Challenge templates -----------------------------------

    [HttpGet("admin/challenge-templates")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetChallengeTemplates()
    {
        var now = DateTimeOffset.Now;
        var monthEnd = new DateTimeOffset(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month), 23, 59, 59, now.Offset);
        return Ok(new[]
        {
            new AchievementDefinition
            {
                Id = "challenge-monthly-10-movies", Title = "Monthly Movie Marathon", Description = "Watch 10 movies this month.",
                Icon = "movie", Category = "Challenge", Rarity = "Epic", Metric = AchievementMetric.MoviesWatched, TargetValue = 10,
                ChallengeStart = now, ChallengeEnd = monthEnd
            },
            new AchievementDefinition
            {
                Id = "challenge-october-horror", Title = "October Horror Month", Description = "Watch 15 items during October.",
                Icon = "whatshot", Category = "Challenge", Rarity = "Legendary", Metric = AchievementMetric.TotalItemsWatched, TargetValue = 15,
                ChallengeStart = new DateTimeOffset(now.Year, 10, 1, 0, 0, 0, now.Offset),
                ChallengeEnd = new DateTimeOffset(now.Year, 10, 31, 23, 59, 59, now.Offset)
            },
            new AchievementDefinition
            {
                Id = "challenge-new-year", Title = "New Year's Resolution", Description = "Watch 20 items in January.",
                Icon = "cake", Category = "Challenge", Rarity = "Rare", Metric = AchievementMetric.TotalItemsWatched, TargetValue = 20,
                ChallengeStart = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, now.Offset),
                ChallengeEnd = new DateTimeOffset(now.Year, 1, 31, 23, 59, 59, now.Offset)
            },
            new AchievementDefinition
            {
                Id = "challenge-summer-blockbuster", Title = "Summer Blockbuster Season", Description = "Watch 10 movies between June and August.",
                Icon = "wb_sunny", Category = "Challenge", Rarity = "Epic", Metric = AchievementMetric.MoviesWatched, TargetValue = 10,
                ChallengeStart = new DateTimeOffset(now.Year, 6, 1, 0, 0, 0, now.Offset),
                ChallengeEnd = new DateTimeOffset(now.Year, 8, 31, 23, 59, 59, now.Offset)
            }
        });
    }
}
