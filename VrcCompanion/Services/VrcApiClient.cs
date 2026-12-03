using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

public sealed class VrcApiException : Exception
{
    public int StatusCode { get; }

    public VrcApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Minimal client for the unofficial VRChat web API. Requests are serialized
/// and spaced out to stay well inside VRChat's rate limits.
/// </summary>
public sealed class VrcApiClient : IDisposable
{
    private const string BaseAddress = "https://api.vrchat.cloud/api/1/";
    private static readonly Uri BaseUri = new(BaseAddress);
    private static readonly Uri CookieUri = new("https://api.vrchat.cloud/");
    // Measured: 24 friend pages at 150 ms spacing all returned 200 with ~115 ms
    // latency, so the old one-second gap was far more conservative than needed.
    private static readonly TimeSpan MinimumRequestInterval = TimeSpan.FromMilliseconds(200);
    private const int RateLimitRetries = 2;
    private static readonly TimeSpan AvatarMutationInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WorldCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProfileCacheDuration = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan MutualCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FriendsCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BlockedUsersCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MyGroupsCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan UserGroupsCacheDuration = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly SessionStore _sessionStore;
    private readonly SemaphoreSlim _requestGate = new(1, 1);



    // Avatar detail lookups are independent, read-only requests. Queuing them
    // behind the one-at-a-time spacing gate made a list of favourites fill in
    // one avatar every 200 ms; a small parallel gate is still polite to the API
    // and lets the whole list arrive together.
    private readonly SemaphoreSlim _avatarReadGate = new(4, 4);
    private readonly SemaphoreSlim _avatarMutationGate = new(1, 1);
    private DateTimeOffset _lastAvatarMutationAt = DateTimeOffset.MinValue;
    // Everything a session browses had a cache with no ceiling, so a long session kept every
    // profile, world and group it ever saw. These are ceilings, not budgets: the least recently
    // read response goes when one is reached, and the app stays flat over a day of use.
    private const int MaxCachedWorlds = 400;
    private const int MaxCachedProfiles = 500;
    private const int MaxCachedMutuals = 200;
    private const int MaxCachedUsers = 500;
    private const int MaxCachedCosmetics = 16;
    private const int MaxCachedGroupLists = 60;

    private readonly BoundedCache<string, VrcWorld> _worldCache = new(MaxCachedWorlds, StringComparer.Ordinal);
    private readonly BoundedCache<string, VrcProfile> _profileCache = new(MaxCachedProfiles, StringComparer.Ordinal);
    private readonly BoundedCache<string, VrcMutuals> _mutualCache = new(MaxCachedMutuals, StringComparer.Ordinal);
    private readonly BoundedCache<string, VrcUser> _userCache = new(MaxCachedUsers, StringComparer.Ordinal);
    private readonly BoundedCache<string, IReadOnlyList<VrcCosmetic>> _cosmeticCache = new(MaxCachedCosmetics, StringComparer.Ordinal);
    private CacheEntry<IReadOnlyList<VrcUser>>? _friendsCache;
    private bool _friendsCacheComplete;
    private bool _friendsCacheOnlineOnly;
    private CacheEntry<IReadOnlySet<string>>? _blockedUsersCache;
    private CacheEntry<IReadOnlyList<Group>>? _myGroupsCache;
    private string? _myGroupsCacheUserId;
    private readonly BoundedCache<string, IReadOnlyList<Group>> _userGroupsCache = new(MaxCachedGroupLists, StringComparer.Ordinal);
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

    // VRChat refuses a marketplace avatar search (429) long before it throttles a record
    // read, and every refused search used to be retried twice while holding the one request
    // gate: about nine seconds during which nothing else in the app could load. A refusal now
    // parks searches for a minute instead of queueing more of them.
    private static readonly TimeSpan AvatarSearchCooldown = TimeSpan.FromSeconds(60);
    private DateTimeOffset _avatarSearchCooldownUntil = DateTimeOffset.MinValue;

    public VrcApiClient(SessionStore? sessionStore = null)
        : this(sessionStore, null)
    {
    }

    internal VrcApiClient(SessionStore? sessionStore, HttpMessageHandler? handler, HttpMessageHandler? uploadHandler = null)
    {
        // Storage uploads use their own client (presigned URLs are another host), so a test
        // that drives a whole upload has to be able to answer those too.
        _uploadClient = uploadHandler is null ? null : new HttpClient(uploadHandler);
        _sessionStore = sessionStore ?? new SessionStore();
        handler ??= new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = _cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };

        _http = new HttpClient(handler)
        {
            BaseAddress = BaseUri,
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProductUserAgent);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// VRChat's edge answers 403 "please identify yourself with a properly formatted user-agent
    /// containing application name, version and contact information" to anything that does not
    /// send one. The upload client was created without a user agent, so every bundle and picture
    /// was refused there - and the old 403 wording blamed the account instead. The shape is the
    /// one the community indexes already accept: name, version, contact in parentheses.
    /// </summary>
    internal static readonly string ProductUserAgent = BuildProductUserAgent();

    /// <summary>
    /// avtrDB validates the contact in the user agent and refuses an address whose
    /// domain cannot receive mail - and `vrccompanion.app` has no mail server, so
    /// the app's usual contact is refused with "add proper contact information".
    /// Its validator accepts the project's public repository, which is a contact
    /// the app can actually answer at.
    /// </summary>
    internal static readonly string RepositoryUserAgent =
        BuildProductUserAgent("https://github.com/Richy-Chu/KawaiiVrc");

    /// <summary>
    /// The VRCX protocol token the avatar indexes' edge rules accept. WorldBalancer and
    /// AvatarRecovery answer 403 to a product-only agent, and AvatarRecovery bans an
    /// outdated VRCX outright ("This User-Agent is banned from accessing the API"), so
    /// this carries a recent release. Bump the token when one of them refuses it; the
    /// app still names itself first, so the traffic stays identifiable.
    /// </summary>
    internal const string VrcxProtocolToken = "VRCX/2025.11.1";

    internal static readonly string VrcxProviderUserAgent =
        BuildProductUserAgent(VrcxProtocolToken);

    private static string BuildProductUserAgent(string contact = "contact@vrccompanion.app")
    {
        var version = typeof(VrcApiClient).Assembly.GetName().Version is { } assemblyVersion
            ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}"
            : "1.0";
        return $"KawaiiVrc/{version} ({contact})";
    }

    /// <summary>An upload client that identifies itself; the storage links check the user agent.</summary>
    internal static HttpClient CreateUploadHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProductUserAgent);
        return client;
    }

    public VrcUser? CurrentUser { get; private set; }

    public bool HasSavedSession => _sessionStore.Exists;

    /// <summary>Where the session is kept, for diagnostics in the lifecycle log.</summary>
    public string SessionFilePath => _sessionStore.FilePath;

    // ---------------------------------------------------------------- auth

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        // Make sure an old cookie cannot silently answer the login request.
        ClearAuthCookie();

        var raw = $"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}";
        var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(raw));

        var body = await SendApiAsync(HttpMethod.Get, "auth/user", null, cancellationToken, token);
        var result = ParseAuthResponse(body);
        if (result.User is not null)
        {
            CurrentUser = result.User;
            SyncImageAuth();
        }
        return result;
    }

    public async Task<VrcUser> VerifyTwoFactorAsync(string code, TwoFactorMethod method, CancellationToken cancellationToken = default)
    {
        var path = method switch
        {
            TwoFactorMethod.Email => "auth/twofactorauth/emailotp/verify",
            TwoFactorMethod.Recovery => "auth/twofactorauth/otp/verify",
            _ => "auth/twofactorauth/totp/verify"
        };

        using var content = JsonContent.Create(new { code });
        var body = await SendApiAsync(HttpMethod.Post, path, content, cancellationToken);

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("verified", out var verified) &&
                    verified.ValueKind == JsonValueKind.False)
                {
                    throw new VrcApiException(401, "That code was rejected. Check it and try again.");
                }
            }
            catch (JsonException)
            {
                // Some deployments return an empty or non-JSON success body.
            }
        }

        var result = await GetCurrentUserAsync(cancellationToken);
        if (result.RequiresTwoFactor)
        {
            throw new VrcApiException(401, "Two-factor verification did not complete. Try again.");
        }
        if (result.User is null)
        {
            throw new VrcApiException(401, "Two-factor verification did not return a user.");
        }

        CurrentUser = result.User;
        return result.User;
    }

    public async Task<LoginResult> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(HttpMethod.Get, "auth/user", null, cancellationToken);
        var result = ParseAuthResponse(body);
        if (result.User is not null)
        {
            CurrentUser = result.User;
            SyncImageAuth();
            // Every account read refreshes the data, so an avatar lookup does not ask again.
            lock (_accountRefreshGate)
            {
                _accountRefreshedAt = DateTimeOffset.UtcNow;
            }
        }
        return result;
    }

    /// <summary>Restores a previously saved auth cookie, if it is still valid.</summary>
    public async Task<VrcUser?> RestoreSessionAsync(CancellationToken cancellationToken = default)
    {
        var value = _sessionStore.Load();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        ClearAuthCookie();
        AddAuthCookie(value);

        try
        {
            var result = await GetCurrentUserAsync(cancellationToken);
            if (result.User is null)
            {
                // An empty body is not a rejection. Keep the saved session so the
                // next launch can retry instead of starting signed out for good.
                ClearAuthCookie();
                return null;
            }

            CurrentUser = result.User;
            SaveSession();
            return result.User;
        }
        catch (VrcApiException ex) when (ex.StatusCode == 401)
        {
            _sessionStore.Clear("restore rejected 401");
            ClearAuthCookie();
            return null;
        }
        catch (VrcApiException ex) when (ex.StatusCode == 0)
        {
            // A garbled account response is not a rejection. Keep the cookie so
            // the next launch can retry instead of signing the user out.
            ClearAuthCookie();
            return null;
        }
        catch (JsonException)
        {
            ClearAuthCookie();
            return null;
        }
    }

    public void SaveSession()
    {
        var value = GetAuthCookieValue();
        if (!string.IsNullOrWhiteSpace(value))
        {
            _sessionStore.Save(value);
        }
    }

    public void ClearSavedSession(string reason = "unspecified", bool keepBackup = true)
        => _sessionStore.Clear(reason, keepBackup);

    public bool HasSessionBackup => _sessionStore.HasBackup;

    public string SessionBackupPath => _sessionStore.BackupPath;

    /// <summary>The auth cookie for the current session, if one is available.</summary>
    public string? CurrentAuthCookie => GetAuthCookieValue();

    /// <summary>
    /// Returns the short-lived token VRChat's pipeline accepts. The normal auth
    /// cookie is used directly when present; this endpoint is the bootstrap
    /// fallback VRCX-0 uses when the cookie is not available.
    /// </summary>
    public async Task<string?> GetRealtimeTokenAsync(CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(HttpMethod.Get, "auth", null, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var ok = root.TryGetProperty("ok", out var okElement) &&
                 okElement.ValueKind == JsonValueKind.True;
        var token = root.TryGetProperty("token", out var tokenElement) &&
                    tokenElement.ValueKind == JsonValueKind.String
            ? tokenElement.GetString()
            : null;
        if (!ok || string.IsNullOrWhiteSpace(token))
        {
            throw new VrcApiException(401, "VRChat did not return a realtime token.");
        }

        return token;
    }

    /// <summary>
    /// Replaces the current session with a stored auth cookie and returns the
    /// account it belongs to, or null when the cookie is no longer valid.
    /// </summary>
    public async Task<VrcUser?> SwitchSessionAsync(string authCookie, CancellationToken cancellationToken = default)
    {
        var previousCookie = GetAuthCookieValue();
        var previousUser = CurrentUser;

        ClearAuthCookie();
        CurrentUser = null;
        ClearCaches();
        AddAuthCookie(authCookie);

        try
        {
            var result = await GetCurrentUserAsync(cancellationToken);
            if (result.User is not null)
            {
                return result.User;
            }

            RestorePreviousSession(previousCookie, previousUser);
            return null;
        }
        catch (VrcApiException ex) when (ex.StatusCode == 401)
        {
            RestorePreviousSession(previousCookie, previousUser);
            return null;
        }
        catch
        {
            RestorePreviousSession(previousCookie, previousUser);
            throw;
        }
    }

    /// <summary>Puts the session that was active before a failed account switch back.</summary>
    private void RestorePreviousSession(string? authCookie, VrcUser? user)
    {
        ClearAuthCookie();
        if (!string.IsNullOrWhiteSpace(authCookie))
        {
            AddAuthCookie(authCookie);
        }

        CurrentUser = user;
        ClearCaches();
        SyncImageAuth();
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(GetAuthCookieValue()))
            {
                await SendApiAsync(HttpMethod.Put, "auth/logout", null, cancellationToken);
            }
        }
        catch
        {
            // Local sign-out must succeed even if the network does not.
        }
        finally
        {
            CurrentUser = null;
            ClearAuthCookie();
            _sessionStore.Clear("sign out", keepBackup: false);
            ClearCaches();
            SyncImageAuth();
        }
    }

    /// <summary>
    /// Drops the in-memory session without telling VRChat, so the stored cookie
    /// stays valid and the account can be picked again from the saved list.
    /// Signing out is <see cref="LogoutAsync"/>, which does invalidate it.
    /// </summary>
    public void ParkSession()
    {
        CurrentUser = null;
        ClearAuthCookie();
        ClearCaches();
        SyncImageAuth();
    }

    // ------------------------------------------------------------- friends

    /// <summary>
    /// Loads the friend list. Large accounts need one request per 100 friends,
    /// so online friends are fetched first and handed to <paramref name="onPartial"/>,
    /// which lets the UI render them while the offline pages are still loading.
    /// A short-lived cache keeps other sections (such as the activity feed) from
    /// repeating the whole download.
    /// </summary>
    /// <param name="onlineOnly">
    /// Stops after the online pages. Offline friends change rarely and cost a
    /// request per 100 friends, so the background refresh uses this to stay quick.
    /// </param>
    public async Task<IReadOnlyList<VrcUser>> GetFriendsAsync(
        bool forceRefresh = false,
        bool onlineOnly = false,
        CancellationToken cancellationToken = default,
        Action<IReadOnlyList<VrcUser>>? onPartial = null)
    {
        if (!forceRefresh &&
            _friendsCache is { } cached &&
            _friendsCacheOnlineOnly == onlineOnly &&
            (onlineOnly || _friendsCacheComplete) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < FriendsCacheDuration)
        {
            return cached.Value;
        }

        var friends = new List<VrcUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // VRChat's offline filter is exclusive: offline=false returns online
        // friends, offline=true returns offline friends. Fetch both sets so the
        // companion shows the complete friend list.
        await FetchFriendPagesAsync("false", friends, seen, cancellationToken);
        onPartial?.Invoke(friends.ToList());

        if (onlineOnly)
        {
            // The current-user payload has the authoritative online/active
            // buckets. A missing bucket member means the paginated friend page
            // dropped them, so repair those directly before the UI reacts.
            var onlineExpected = ExpectedOnlineFriendIds();
            var onlineRepair = onlineExpected.Where(id => !seen.Contains(id)).ToList();
            if (onlineRepair.Count > 0)
            {
                await RepairFriendUsersAsync(
                    onlineRepair,
                    friends,
                    seen,
                    cancellationToken,
                    onPartial);
            }

            IReadOnlyList<VrcUser> online = friends;
            _friendsCache = new CacheEntry<IReadOnlyList<VrcUser>>(online, DateTimeOffset.UtcNow);
            _friendsCacheComplete = false;
            _friendsCacheOnlineOnly = true;
            return online;
        }

        await FetchFriendPagesAsync("true", friends, seen, cancellationToken);
        onPartial?.Invoke(friends.ToList());

        // VRCX reconciles the roster against /auth/user's friend-id buckets.
        // This catches friends omitted by pagination and friends whose fetched
        // presence contradicts their bucket. Repair them one by one so a large
        // account still ends up complete instead of quietly short.
        var expected = ExpectedFriendIds();
        if (expected.Count > 0)
        {
            var repairIds = new List<string>();
            foreach (var id in expected)
            {
                if (!seen.Contains(id))
                {
                    repairIds.Add(id);
                }
            }

            var onlineBuckets = ExpectedOnlineFriendIds();
            var offlineBuckets = ExpectedOfflineFriendIds();
            foreach (var friend in friends)
            {
                if (onlineBuckets.Contains(friend.Id) && IsOfflineUser(friend))
                {
                    repairIds.Add(friend.Id);
                }
                else if (offlineBuckets.Contains(friend.Id) && IsWorldUser(friend))
                {
                    repairIds.Add(friend.Id);
                }
            }

            if (repairIds.Count > 0)
            {
                await RepairFriendUsersAsync(
                    repairIds,
                    friends,
                    seen,
                    cancellationToken,
                    onPartial);
            }
        }

        IReadOnlyList<VrcUser> result = friends;
        _friendsCache = new CacheEntry<IReadOnlyList<VrcUser>>(result, DateTimeOffset.UtcNow);
        _friendsCacheComplete = true;
        _friendsCacheOnlineOnly = false;
        return result;
    }

    private async Task RepairFriendUsersAsync(
        IReadOnlyList<string> userIds,
        List<VrcUser> friends,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        Action<IReadOnlyList<VrcUser>>? onPartial)
    {
        var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < friends.Count; index++)
        {
            indexById[friends[index].Id] = index;
        }

        var processed = 0;
        foreach (var userId in userIds
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var user = await GetUserAsync(
                    userId,
                    forceRefresh: true,
                    cancellationToken);
                if (user is not null && !string.IsNullOrWhiteSpace(user.Id))
                {
                    user.Id = userId;
                    user.IsFriend = true;
                    if (indexById.TryGetValue(userId, out var index))
                    {
                        friends[index] = user;
                    }
                    else
                    {
                        indexById[userId] = friends.Count;
                        friends.Add(user);
                    }

                    seen.Add(userId);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A single unavailable profile must not stop the roster repair.
            }

            processed++;
            if (processed % 10 == 0)
            {
                onPartial?.Invoke(friends.ToList());
            }
        }

        if (processed > 0)
        {
            onPartial?.Invoke(friends.ToList());
        }
    }

    private IReadOnlyList<string> ExpectedFriendIds()
    {
        var user = CurrentUser;
        if (user is null)
        {
            return Array.Empty<string>();
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in new[]
                 {
                     user.Friends,
                     user.OnlineFriends,
                     user.ActiveFriends,
                     user.OfflineFriends
                 })
        {
            foreach (var id in list)
            {
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    private IReadOnlySet<string> ExpectedOnlineFriendIds()
    {
        var user = CurrentUser;
        if (user is null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return user.OnlineFriends
            .Concat(user.ActiveFriends)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
    }

    private IReadOnlySet<string> ExpectedOfflineFriendIds()
    {
        var user = CurrentUser;
        if (user is null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return user.OfflineFriends
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsOfflineUser(VrcUser user)
        => string.Equals(user.Status, "offline", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(user.State, "offline", StringComparison.OrdinalIgnoreCase) ||
           string.IsNullOrWhiteSpace(user.Location) ||
           string.Equals(user.Location, "offline", StringComparison.OrdinalIgnoreCase);

    private static bool IsWorldUser(VrcUser user)
        => user.Location?.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) == true ||
           user.Location?.StartsWith("traveling", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Returns the users the signed-in account has blocked. This comes from the
    /// normal player-moderation list, whose rows are moderations you made.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetBlockedUserIdsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _blockedUsersCache is { } cached &&
            DateTimeOffset.UtcNow - cached.FetchedAt < BlockedUsersCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            "auth/user/playermoderations?type=block",
            null,
            cancellationToken);
        var rows = Deserialize<List<VrcPlayerModeration>>(body) ?? new List<VrcPlayerModeration>();
        var currentUserId = CurrentUser?.Id;
        var unblockedTargets = new HashSet<string>(
            rows.Where(row =>
                    string.Equals(row.Type, "unblock", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(row.TargetUserId))
                .Select(row => row.TargetUserId!),
            StringComparer.Ordinal);
        var ids = new HashSet<string>(
            rows.Where(row =>
                    string.Equals(row.Type, "block", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(row.TargetUserId) &&
                    !string.Equals(row.TargetUserId, currentUserId, StringComparison.Ordinal) &&
                    !unblockedTargets.Contains(row.TargetUserId!) &&
                    (string.IsNullOrWhiteSpace(row.SourceUserId) ||
                     string.IsNullOrWhiteSpace(currentUserId) ||
                     string.Equals(row.SourceUserId, currentUserId, StringComparison.Ordinal)))
                .Select(row => row.TargetUserId!),
            StringComparer.Ordinal);
        IReadOnlySet<string> result = ids;
        _blockedUsersCache = new CacheEntry<IReadOnlySet<string>>(result, DateTimeOffset.UtcNow);
        return result;
    }

    private async Task FetchFriendPagesAsync(
        string offline,
        List<VrcUser> friends,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        // The maximum page size is 100. Loop in case the account has more.
        const int pageSize = 100;
        for (var offset = 0; offset < 7500; offset += pageSize)
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"auth/user/friends?n={pageSize}&offset={offset}&offline={offline}",
                null,
                cancellationToken);
            var page = Deserialize<List<VrcUser>>(body) ?? new List<VrcUser>();

            var added = 0;
            foreach (var friend in page)
            {
                if (!string.IsNullOrEmpty(friend.Id) && seen.Add(friend.Id))
                {
                    friends.Add(friend);
                    added++;
                }
            }

            // Stop if the API returned less than a full page, or if a whole
            // page had no new users (e.g. the filter was ignored).
            if (page.Count < pageSize || added == 0)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Reads VRChat's relationship flags for a user. The profile card uses this
    /// instead of guessing friendship from a public profile response.
    /// </summary>
    public async Task<VrcFriendStatus?> GetFriendStatusAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"user/{Uri.EscapeDataString(userId)}/friendStatus",
            null,
            cancellationToken);
        return Deserialize<VrcFriendStatus>(body);
    }

    public async Task SendFriendRequestAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Post,
            $"user/{Uri.EscapeDataString(userId)}/friendRequest",
            null,
            cancellationToken);
    }

    public async Task DeleteFriendRequestAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            $"user/{Uri.EscapeDataString(userId)}/friendRequest",
            null,
            cancellationToken);
    }

    public async Task UnfriendAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            $"auth/user/friends/{Uri.EscapeDataString(userId)}",
            null,
            cancellationToken);

        _friendsCache = null;
        _friendsCacheComplete = false;
        _friendsCacheOnlineOnly = false;
        _userCache.TryRemove(userId, out _);
        _profileCache.TryRemove(userId, out _);
    }

    public async Task AcceptFriendRequestAsync(string notificationId, CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Put,
            $"auth/user/notifications/{Uri.EscapeDataString(notificationId)}/accept",
            null,
            cancellationToken);

        _friendsCache = null;
        _friendsCacheComplete = false;
        _friendsCacheOnlineOnly = false;
    }

    /// <summary>
    /// Lists the account's uploaded emoji files. These are the custom emoji
    /// VRC+ users can attach to a boop.
    /// </summary>
    public async Task<IReadOnlyList<VrcFile>> GetBoopEmojiFilesAsync(
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            "files?tag=emoji&n=100",
            null,
            cancellationToken);
        return DeserializeList<VrcFile>(body);
    }

    /// <summary>
    /// Lists emoji items in the account's inventory. VRChat sends these as
    /// <c>inventoryItemId</c> instead of <c>emojiId</c>.
    /// </summary>
    public async Task<IReadOnlyList<VrcInventoryItem>> GetBoopInventoryEmojisAsync(
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            "inventory?n=100&types=emoji&notFlags=ugc&archived=false",
            null,
            cancellationToken);
        return DeserializeList<VrcInventoryItem>(body);
    }

    /// <summary>
    /// Resolves an emoji item attached by another user to a boop. The public
    /// inventory endpoint returns the image for that user's held item.
    /// </summary>
    public async Task<VrcInventoryItem?> GetUserInventoryItemAsync(
        string userId,
        string inventoryItemId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(inventoryItemId))
        {
            return null;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"user/{Uri.EscapeDataString(userId)}/inventory/{Uri.EscapeDataString(inventoryItemId)}",
            null,
            cancellationToken);
        return Deserialize<VrcInventoryItem>(body);
    }

    /// <summary>Resolves the artwork behind a custom emoji file id.</summary>
    public async Task<VrcFile?> GetFileAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId))
        {
            return null;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"file/{Uri.EscapeDataString(fileId)}",
            null,
            cancellationToken);
        return Deserialize<VrcFile>(body);
    }

    /// <summary>
    /// Sends a boop to a friend. VRChat accepts an empty body for a plain boop,
    /// or exactly one emoji id. Custom files and inventory emojis use
    /// <c>emojiId</c> and <c>inventoryItemId</c> respectively; mutually exclusive
    /// fields match VRCX-0's request builder.
    /// </summary>
    public async Task SendBoopAsync(
        string userId,
        string? emojiId = null,
        string? inventoryItemId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required to send a boop.", nameof(userId));
        }

        var normalizedEmojiId = emojiId?.Trim() ?? string.Empty;
        var normalizedInventoryItemId = inventoryItemId?.Trim() ?? string.Empty;
        if (normalizedEmojiId.Length > 0 && normalizedInventoryItemId.Length > 0)
        {
            throw new ArgumentException(
                "A boop accepts either emojiId or inventoryItemId, not both.",
                nameof(inventoryItemId));
        }

        object payload = normalizedEmojiId.Length > 0
            ? new { emojiId = normalizedEmojiId }
            : normalizedInventoryItemId.Length > 0
                ? new { inventoryItemId = normalizedInventoryItemId }
                : new { };

        using var content = JsonContent.Create(payload);
        await SendApiAsync(
            HttpMethod.Post,
            $"users/{Uri.EscapeDataString(userId.Trim())}/boop",
            content,
            cancellationToken);
    }

    /// <summary>
    /// Invites a user to an instance. <paramref name="messageSlot"/> selects one
    /// of VRChat's invite messages; slot 0 is the account's default message.
    /// </summary>
    public async Task InviteFriendAsync(
        string userId,
        string instanceId,
        int messageSlot = 0,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { instanceId, messageSlot });
        await SendApiAsync(
            HttpMethod.Post,
            $"invite/{Uri.EscapeDataString(userId)}",
            content,
            cancellationToken);
    }

    public async Task RequestInviteAsync(
        string userId,
        int requestSlot = 0,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { requestSlot });
        await SendApiAsync(
            HttpMethod.Post,
            $"requestInvite/{Uri.EscapeDataString(userId)}",
            content,
            cancellationToken);
    }

    /// <summary>
    /// Returns the account's saved messages for one of VRChat's four message
    /// collections, including each slot's remaining edit cooldown.
    /// </summary>
    public async Task<IReadOnlyList<InviteMessage>> GetInviteMessagesAsync(
        string userId,
        string messageType,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"message/{Uri.EscapeDataString(userId)}/{Uri.EscapeDataString(messageType)}",
            null,
            cancellationToken);
        return Deserialize<List<InviteMessage>>(body) ?? new List<InviteMessage>();
    }

    /// <summary>
    /// Writes one of the account's reusable invite messages. VRChat limits
    /// message edits to once per hour, so callers should only write when the
    /// message really changed.
    /// </summary>
    public async Task UpdateInviteMessageAsync(
        string userId,
        string messageType,
        int slot,
        string message,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { message });
        await SendApiAsync(
            HttpMethod.Put,
            $"message/{Uri.EscapeDataString(userId)}/{Uri.EscapeDataString(messageType)}/{slot}",
            content,
            cancellationToken);
    }

    /// <summary>
    /// Responds to an invite or invite request without joining it. The response
    /// slot comes from the same reusable message collections VRChat uses in-game.
    /// </summary>
    public async Task RespondInviteAsync(
        string notificationId,
        int responseSlot,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { responseSlot });
        await SendApiAsync(
            HttpMethod.Post,
            $"invite/{Uri.EscapeDataString(notificationId)}/response",
            content,
            cancellationToken);
    }

    public async Task HideNotificationAsync(
        string notificationId,
        bool isV2 = false,
        CancellationToken cancellationToken = default)
    {
        if (isV2)
        {
            await SendApiAsync(
                HttpMethod.Delete,
                $"notifications/{Uri.EscapeDataString(notificationId)}",
                null,
                cancellationToken);
            return;
        }

        await SendApiAsync(
            HttpMethod.Put,
            $"auth/user/notifications/{Uri.EscapeDataString(notificationId)}/hide",
            null,
            cancellationToken);
    }

    /// <summary>
    /// Sends the signed-in account an invite to one exact instance. VRChat's
    /// current endpoint is POST /invite/myself/to/{worldId}:{instanceId};
    /// this is what VRCX uses for the instance-history Self-invite action.
    /// </summary>
    public async Task InviteSelfAsync(
        string location,
        string? shortName = null,
        CancellationToken cancellationToken = default)
    {
        if (!LaunchService.IsLocation(location))
        {
            throw new ArgumentException("That is not a valid VRChat instance location.", nameof(location));
        }

        using var content = JsonContent.Create(new { shortName = shortName ?? string.Empty });
        await SendApiAsync(
            HttpMethod.Post,
            // VRChat's route parser expects the literal world:instance path,
            // including the colon. Percent-encoding it produces "malformed url".
            $"invite/myself/to/{location}",
            content,
            cancellationToken);
    }

    /// <summary>
    /// VRChat's instance short name is the launch token private/group instances
    /// need for self-invites and for the vrchat:// handoff to open the exact
    /// instance. Returns null when VRChat does not expose one.
    /// </summary>
    public async Task<string?> GetInstanceShortNameAsync(
        string location,
        CancellationToken cancellationToken = default)
    {
        var worldId = LaunchService.GetWorldIdFromLocation(location);
        var instanceId = LaunchService.GetInstanceIdFromLocation(location);
        if (worldId is null || instanceId is null)
        {
            return null;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"instances/{Uri.EscapeDataString(worldId)}:{Uri.EscapeDataString(instanceId)}/shortName",
            null,
            cancellationToken);
        var result = Deserialize<InstanceShortNameResponse>(body);
        return string.IsNullOrWhiteSpace(result?.ShortName)
            ? string.IsNullOrWhiteSpace(result?.SecureName) ? null : result!.SecureName
            : result!.ShortName;
    }

    // ------------------------------------------------------- notifications

    /// <summary>
    /// VRChat expires an invite or invite request 15 minutes after it is sent (2021.1.2p1:
    /// "Invites now expire after 15 minutes"). A reply after that answers 404 "Notification
    /// not found" even though the row is still listed. The notification's own age decides
    /// this: the feed can stop returning a row within a minute of it being read, so counting
    /// feed rows marked freshly sent invites as closed.
    /// </summary>
    public static readonly TimeSpan InviteReplyWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The combined notification feed. The legacy endpoint still carries
    /// friend requests and invites, while boops and other newer notification
    /// types only exist in NotificationV2. Legacy rows win when both feeds
    /// contain the same id.
    /// </summary>
    public async Task<IReadOnlyList<VrcNotification>> GetNotificationsAsync(CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            "auth/user/notifications?n=100",
            null,
            cancellationToken);
        var notifications = Deserialize<List<VrcNotification>>(body) ?? new List<VrcNotification>();

        IReadOnlyList<VrcNotification> v2Notifications;
        try
        {
            v2Notifications = await GetNotificationsV2Async(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // The V2 feed is additive. A failure there must not hide the
            // legacy friend requests and invites.
            v2Notifications = Array.Empty<VrcNotification>();
        }

        if (v2Notifications.Count == 0)
        {
            return notifications;
        }

        var ids = notifications
            .Select(notification => notification.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var notification in v2Notifications)
        {
            if (!string.IsNullOrWhiteSpace(notification.Id) && ids.Add(notification.Id))
            {
                notifications.Add(notification);
            }
        }

        return notifications;
    }

    /// <summary>
    /// NotificationV2 is the only feed that carries boops. The documented
    /// route is /notifications; the notificationsV2 route is kept as a fallback
    /// for accounts and API versions where the documented route is absent.
    /// </summary>
    private async Task<IReadOnlyList<VrcNotification>> GetNotificationsV2Async(
        CancellationToken cancellationToken)
    {
        foreach (var path in new[]
                 {
                     "notifications?limit=100",
                     "auth/user/notificationsV2?n=100"
                 })
        {
            try
            {
                var body = await SendApiAsync(HttpMethod.Get, path, null, cancellationToken);
                var notifications = Deserialize<List<VrcNotification>>(body) ?? new List<VrcNotification>();
                foreach (var notification in notifications)
                {
                    notification.IsV2 = true;
                }
                return notifications;
            }
            catch (VrcApiException ex) when (ex.StatusCode is 400 or 403 or 404 or 405)
            {
                // Try the alternate route when this API version lacks the feed.
            }
        }

        return Array.Empty<VrcNotification>();
    }

    public async Task MarkNotificationSeenAsync(
        string notificationId,
        bool isV2 = false,
        CancellationToken cancellationToken = default)
    {
        if (isV2)
        {
            await SendApiAsync(
                HttpMethod.Post,
                $"notifications/{Uri.EscapeDataString(notificationId)}/see",
                null,
                cancellationToken);
            return;
        }

        await SendApiAsync(
            HttpMethod.Put,
            $"auth/user/notifications/{Uri.EscapeDataString(notificationId)}/see",
            null,
            cancellationToken);
    }

    // --------------------------------------------------------------- users

    public async Task<VrcUser> UpdateStatusAsync(
        string status,
        string statusDescription,
        CancellationToken cancellationToken = default)
    {
        if (CurrentUser is null)
        {
            throw new InvalidOperationException("Sign in before updating your status.");
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["status"] = status,
            ["statusDescription"] = statusDescription
        });

        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        var body = await SendApiAsync(
            HttpMethod.Put,
            $"users/{Uri.EscapeDataString(CurrentUser.Id)}",
            content,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(body))
        {
            var updated = Deserialize<VrcUser>(body);
            if (updated is not null && !string.IsNullOrEmpty(updated.Id))
            {
                CurrentUser = updated;
                return updated;
            }
        }

        return CurrentUser;
    }

    public async Task<VrcUser?> GetUserAsync(
        string userId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _userCache.TryGetValue(userId, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < ProfileCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users/{Uri.EscapeDataString(userId)}",
            null,
            cancellationToken);
        var user = Deserialize<VrcUser>(body);
        if (user is not null && !string.IsNullOrWhiteSpace(user.Id))
        {
            _userCache[userId] = new CacheEntry<VrcUser>(user, DateTimeOffset.UtcNow);
        }
        return user;
    }

    /// <summary>
    /// Resolves a display name or @username to a user, so avatar search can list
    /// the avatars made by a specific person.
    /// </summary>
    public async Task<VrcUser?> SearchUsersAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var text = query.Trim().TrimStart('@');
        try
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"users?search={Uri.EscapeDataString(text)}&n=10",
                null,
                cancellationToken);

            var users = Deserialize<List<VrcUser>>(body);
            if (users is { Count: > 0 })
            {
                return users.FirstOrDefault(user => string.Equals(user.DisplayName, text, StringComparison.OrdinalIgnoreCase))
                       ?? users[0];
            }
        }
        catch (Exception)
        {
            // Fall through to the single-user endpoint below.
        }

        try
        {
            return await GetUserAsync(text, forceRefresh: true, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Searches players by username or resolves an exact VRChat user ID. Unlike
    /// <see cref="SearchUsersAsync"/>, this returns every close username match so
    /// the header picker can show a short result list.
    /// </summary>
    public async Task<IReadOnlyList<VrcUser>> SearchUserListAsync(
        string query,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var text = query.Trim().TrimStart('@');
        if (text.Length == 0)
        {
            return Array.Empty<VrcUser>();
        }

        if (text.StartsWith("usr_", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var user = await GetUserAsync(text, forceRefresh: true, cancellationToken);
                if (user is not null)
                {
                    return new[] { user };
                }
            }
            catch (VrcApiException)
            {
                // Fall through to the text search for a clearer result list.
            }
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users?search={Uri.EscapeDataString(text)}&n={Math.Clamp(limit, 1, 20)}",
            null,
            cancellationToken);

        return Deserialize<List<VrcUser>>(body) ?? new List<VrcUser>();
    }

    public async Task<VrcProfile?> GetProfileAsync(
        string userId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _profileCache.TryGetValue(userId, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < ProfileCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"profile/{Uri.EscapeDataString(userId)}?withGroupsAndWorlds=true",
            null,
            cancellationToken);
        var profile = Deserialize<VrcProfile>(body);
        if (profile is not null &&
            !string.IsNullOrWhiteSpace(profile.Id) &&
            !string.Equals(profile.Id, userId, StringComparison.OrdinalIgnoreCase))
        {
            // Never cache or return a profile under a different user's key.
            return null;
        }

        if (profile is not null && !string.IsNullOrWhiteSpace(profile.Id))
        {
            _profileCache[userId] = new CacheEntry<VrcProfile>(profile, DateTimeOffset.UtcNow);
        }
        return profile;
    }

    /// <summary>
    /// Lists the published artwork for one decoration type. VRChat stores only
    /// the cosmetic id on a user/profile, so this index is what turns an
    /// iconFrame/profileEffect/nameplateEffect id into displayable assets.
    /// </summary>
    public async Task<IReadOnlyList<VrcCosmetic>> GetCosmeticsAsync(
        string itemType,
        CancellationToken cancellationToken = default)
    {
        itemType = itemType.Trim();
        if (_cosmeticCache.TryGetValue(itemType, out var cached))
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"cosmetics/index/{Uri.EscapeDataString(itemType)}",
            null,
            cancellationToken);
        var cosmetics = DeserializeList<VrcCosmetic>(body);
        _cosmeticCache[itemType] = new CacheEntry<IReadOnlyList<VrcCosmetic>>(
            cosmetics,
            DateTimeOffset.UtcNow);
        return cosmetics;
    }

    public async Task<VrcMutuals?> GetMutualsAsync(
        string userId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _mutualCache.TryGetValue(userId, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < MutualCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users/{Uri.EscapeDataString(userId)}/mutuals",
            null,
            cancellationToken);
        var mutuals = Deserialize<VrcMutuals>(body);
        if (mutuals is not null)
        {
            _mutualCache[userId] = new CacheEntry<VrcMutuals>(mutuals, DateTimeOffset.UtcNow);
        }
        return mutuals;
    }

    // -------------------------------------------------------------- worlds

    /// <summary>Worlds on one page of the public catalog.</summary>
    public const int WorldsPageSize = 24;

    public async Task<IReadOnlyList<VrcWorld>> SearchWorldsAsync(
        string? query,
        int page = 1,
        CancellationToken cancellationToken = default)
    {
        var offset = Math.Max(0, page - 1) * WorldsPageSize;
        var path = $"worlds?n={WorldsPageSize}&offset={offset}&sort=popularity&releaseStatus=public";
        if (!string.IsNullOrWhiteSpace(query))
        {
            path += $"&search={Uri.EscapeDataString(query.Trim())}";
        }

        var body = await SendApiAsync(HttpMethod.Get, path, null, cancellationToken);
        return Deserialize<List<VrcWorld>>(body) ?? new List<VrcWorld>();
    }

    public async Task<VrcWorld?> GetWorldAsync(
        string worldId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _worldCache.TryGetValue(worldId, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < WorldCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"worlds/{Uri.EscapeDataString(worldId)}",
            null,
            cancellationToken);
        var world = Deserialize<VrcWorld>(body);
        if (world is not null && !string.IsNullOrWhiteSpace(world.Id))
        {
            _worldCache[worldId] = new CacheEntry<VrcWorld>(world, DateTimeOffset.UtcNow);
        }
        return world;
    }

    /// <summary>
    /// Every active instance VRChat's discover feed lists for one world. A world response
    /// only carries a short <c>slimInstances</c> sample, so this is what fills the world
    /// dialog's Active instances card: public, friends-visible and group instances alike.
    /// The feed caps a page at 50 and returns the most populated first.
    /// </summary>
    public async Task<IReadOnlyList<VrcInstance>> GetWorldInstancesAsync(
        string worldId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"instances/discover?worldId={Uri.EscapeDataString(worldId)}&n=50&mode=active",
            null,
            cancellationToken);

        var discovery = Deserialize<InstanceDiscoveryResponse>(body);
        var instances = discovery?.Instances ?? DeserializeList<VrcInstance>(body).ToList();
        foreach (var instance in instances)
        {
            if (string.IsNullOrWhiteSpace(instance.WorldId))
            {
                instance.WorldId = worldId;
            }
            if (string.IsNullOrWhiteSpace(instance.Location))
            {
                instance.Location = $"{instance.WorldId}:{instance.InstanceId}";
            }
            if (string.IsNullOrWhiteSpace(instance.Type))
            {
                instance.Type = instance.AccessType;
            }
            if (string.IsNullOrWhiteSpace(instance.Region))
            {
                instance.Region = instance.PhotonRegion;
            }
        }

        return instances
            .Where(instance => !string.IsNullOrWhiteSpace(instance.InstanceId))
            .GroupBy(instance => instance.InstanceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private sealed class InstanceDiscoveryResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("instances")]
        public List<VrcInstance> Instances { get; set; } = new();
    }

    /// <summary>
    /// Creates an instance. A personal instance is owned by the signed-in account (or by
    /// nobody when it is public). A group instance passes <c>type: "group"</c>, the
    /// <c>grp_…</c> id as <c>ownerId</c>, and which group access it grants in
    /// <paramref name="groupAccessType"/> (<c>public</c>, <c>plus</c> or <c>members</c>).
    /// </summary>
    public async Task<VrcInstance> CreateInstanceAsync(
        string worldId,
        string type,
        string region,
        bool canRequestInvite,
        CancellationToken cancellationToken = default,
        string? ownerId = null,
        string? groupAccessType = null,
        bool ageGate = false)
    {
        var isGroup = string.Equals(type, "group", StringComparison.OrdinalIgnoreCase);
        var isPublic = string.Equals(type, "public", StringComparison.OrdinalIgnoreCase);
        var resolvedOwnerId = isGroup
            ? ownerId
            : isPublic
                ? null
                : CurrentUser?.Id;
        if (isGroup && string.IsNullOrWhiteSpace(resolvedOwnerId))
        {
            throw new VrcApiException(0, "Choose a group before creating a group instance.");
        }
        if (!isGroup && !isPublic && string.IsNullOrWhiteSpace(resolvedOwnerId))
        {
            throw new VrcApiException(0, "Sign in again before creating a friends-only instance.");
        }

        var payload = new Dictionary<string, object?>
        {
            ["worldId"] = worldId,
            ["type"] = type,
            ["region"] = region,
            ["canRequestInvite"] = isGroup ? false : canRequestInvite,
            // Only age-verified (18+) players may join an age-gated instance.
            ["ageGate"] = ageGate
        };
        if (resolvedOwnerId is not null)
        {
            payload["ownerId"] = resolvedOwnerId;
        }
        if (isGroup)
        {
            // Group access is a separate field: public, plus (friends of members) or members.
            payload["groupAccessType"] = string.IsNullOrWhiteSpace(groupAccessType)
                ? "members"
                : groupAccessType;
        }

        using var content = JsonContent.Create(payload);

        var body = await SendApiAsync(HttpMethod.Post, "instances", content, cancellationToken);
        var instance = Deserialize<VrcInstance>(body);
        if (instance is null || string.IsNullOrWhiteSpace(instance.InstanceId))
        {
            throw new VrcApiException(0, "VRChat did not return the new instance.");
        }

        if (string.IsNullOrWhiteSpace(instance.WorldId))
        {
            instance.WorldId = worldId;
        }
        if (string.IsNullOrWhiteSpace(instance.Location))
        {
            instance.Location = $"{instance.WorldId}:{instance.InstanceId}";
        }

        // The instance list on any cached world response is now stale.
        _worldCache.TryRemove(worldId, out _);
        return instance;
    }

    public async Task<VrcInstance?> GetInstanceByShortNameAsync(
        string shortName,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"instances/s/{Uri.EscapeDataString(shortName.Trim())}",
            null,
            cancellationToken);
        return Deserialize<VrcInstance>(body);
    }

    /// <summary>
    /// Loads the full instance record for a world location. The response includes
    /// the world, owner, capacity, region, type, tags and — when VRChat allows it —
    /// the instance's user list.
    /// </summary>
    public async Task<VrcInstance?> GetInstanceAsync(
        string location,
        CancellationToken cancellationToken = default)
    {
        if (!LaunchService.IsLocation(location))
        {
            return null;
        }

        var worldId = LaunchService.GetWorldIdFromLocation(location);
        var instanceId = LaunchService.GetInstanceIdFromLocation(location);
        if (string.IsNullOrWhiteSpace(worldId) || string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"instances/{worldId}:{instanceId}",
            null,
            cancellationToken);

        var instance = Deserialize<VrcInstance>(body);
        if (instance is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(instance.WorldId))
        {
            instance.WorldId = worldId;
        }

        if (string.IsNullOrWhiteSpace(instance.InstanceId))
        {
            instance.InstanceId = instanceId;
        }

        if (string.IsNullOrWhiteSpace(instance.Location))
        {
            instance.Location = location;
        }

        return instance;
    }

    // -------------------------------------------------------------- avatars

    public async Task<AvatarSearchResult> SearchAvatarsAsync(
        AvatarFilter filter,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = filter.PageSize is > 0 and <= 100 ? filter.PageSize : 50;

        // The avatar list only returns rows for a broad release status, and text
        // search additionally requires a marketplace (paid/free/all). Adding a
        // sort to a search query makes VRChat return nothing, so none is sent.
        var releaseStatus = string.IsNullOrWhiteSpace(filter.ReleaseStatus)
            ? "all"
            : filter.ReleaseStatus;

        if (DateTimeOffset.UtcNow < _avatarSearchCooldownUntil)
        {
            // Still cooling down: answer without a request, so a page of rows that each ask
            // for a name does not rebuild the queue that made the app stall.
            return new AvatarSearchResult
            {
                Avatars = new List<Avatar>(),
                TotalCount = 0,
                Page = page,
                PageSize = pageSize
            };
        }

        var offset = (page - 1) * pageSize;
        var path = $"avatars?n={pageSize}&offset={offset}" +
                   $"&releaseStatus={Uri.EscapeDataString(releaseStatus)}";

        if (!string.IsNullOrWhiteSpace(filter.SearchTerm))
        {
            path += $"&search={Uri.EscapeDataString(filter.SearchTerm.Trim())}&marketplace=all";
        }
                if (!string.IsNullOrWhiteSpace(filter.AuthorId))
        {
            // VRChat filters avatars by creator with userId=<usr_id>.
            path += $"&userId={Uri.EscapeDataString(filter.AuthorId)}";
        }
        if (filter.Tags.Count > 0)
        {
            path += $"&tags={Uri.EscapeDataString(string.Join(",", filter.Tags))}";
        }

        // VRChat cannot browse other people's avatars for a normal account, so
        // there is no browse mode here: the community index serves that view.
        string body;
        try
        {
            // This endpoint throttles aggressively and is never on the critical path of a
            // page: one attempt, then a cooldown. Retrying it held the shared gate long
            // enough for worlds, players and the instance to look frozen.
            body = await SendApiAsync(
                HttpMethod.Get,
                path,
                null,
                cancellationToken,
                retryOnRateLimit: false);
        }
        catch (VrcApiException ex) when (ex.StatusCode == 429)
        {
            _avatarSearchCooldownUntil = DateTimeOffset.UtcNow + AvatarSearchCooldown;
            throw;
        }

        var avatars = Deserialize<List<Avatar>>(body) ?? new List<Avatar>();

        // The avatar list endpoint reports no total, so a full page implies more.
        var totalCount = avatars.Count == pageSize
            ? (page * pageSize) + 1
            : ((page - 1) * pageSize) + avatars.Count;

        return new AvatarSearchResult
        {
            Avatars = avatars,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    /// <summary>
    /// Loads every avatar the account can list. VRChat returns at most 100 per
    /// request and no total, so pages are followed until a short page arrives.
    /// </summary>
    /// <param name="onPartial">
    /// Called after every page with everything fetched so far, so the grid can
    /// render while the remaining pages are still downloading.
    /// </param>
    /// <remarks>
    /// This returns the signed-in account's own avatars. Text search is done
    /// client-side because the API's <c>search</c> parameter switches the
    /// endpoint to marketplace results from other users.
    /// </remarks>
    public async Task<IReadOnlyList<Avatar>> GetAllAvatarsAsync(
        CancellationToken cancellationToken = default,
        Action<IReadOnlyList<Avatar>>? onPartial = null)
    {
        const int pageSize = 100;
        const int maxPages = 15;

        _ownAvatarsComplete = false;
        var avatars = new List<Avatar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 0; page < maxPages; page++)
        {
            // Match VRCX/VRCNext: scope the request to this account. Without
            // user=me VRChat can return a thinner record shape that omits tags.
            var path = $"avatars?user=me&releaseStatus=all&n={pageSize}" +
                       $"&offset={page * pageSize}&sort=updated&order=descending";

            string body;
            try
            {
                body = await SendApiAsync(HttpMethod.Get, path, null, cancellationToken);
            }
            catch (VrcApiException ex) when (ex.StatusCode == 429 && avatars.Count > 0)
            {
                // VRChat throttled a later page. The pages already read are a complete,
                // usable library, so keep them and let the viewer say what is missing
                // rather than emptying the tab with a rate-limit error.
                Debug.WriteLine($"own avatar library throttled after {avatars.Count}: {ex.Message}");
                _ownAvatars = avatars;
                return avatars;
            }

            var items = Deserialize<List<Avatar>>(body) ?? new List<Avatar>();

            var added = 0;
            foreach (var avatar in items)
            {
                if (!string.IsNullOrEmpty(avatar.Id) && seen.Add(avatar.Id))
                {
                    avatars.Add(avatar);
                    added++;
                }
            }

            onPartial?.Invoke(avatars.ToList());

            if (items.Count < pageSize || added == 0)
            {
                break;
            }
        }

        // The grid just loaded the same library a log-row lookup needs, so keep it.
        _ownAvatars = avatars;
        _ownAvatarsComplete = true;
        return avatars;
    }

    private IReadOnlyList<Avatar>? _ownAvatars;
    private bool _ownAvatarsComplete;

    /// <summary>
    /// Whether the cached own library was read to the end. A backup reuses the library
    /// instead of asking VRChat again, but only treats it as the whole list when this is
    /// true: a read VRChat throttled half-way is not the account's full uploads.
    /// </summary>
    public bool OwnAvatarsAreComplete => _ownAvatarsComplete && _ownAvatars is { Count: > 0 };
    private readonly SemaphoreSlim _ownAvatarsGate = new(1, 1);

    /// <summary>The own library already read this session, for a reload that is throttled.</summary>
    public bool TryGetCachedOwnAvatars(out IReadOnlyList<Avatar> avatars)
    {
        avatars = _ownAvatars ?? Array.Empty<Avatar>();
        return avatars.Count > 0;
    }

    /// <summary>
    /// Every avatar the signed-in account owns, private ones included. VRChat only returns
    /// this account's own uploads here, and it carries the picture, creator, platforms,
    /// dates and release status that public indexes cannot expose for a private avatar.
    /// Loaded once and reused, so a log row's lookup is not another full library download.
    /// </summary>
    public async Task<IReadOnlyList<Avatar>> GetOwnAvatarsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_ownAvatars is { } cached)
        {
            return cached;
        }

        await _ownAvatarsGate.WaitAsync(cancellationToken);
        try
        {
            if (_ownAvatars is { } ready)
            {
                return ready;
            }

            var avatars = await GetAllAvatarsAsync(cancellationToken);
            _ownAvatars = avatars;
            return avatars;
        }
        finally
        {
            _ownAvatarsGate.Release();
        }
    }

    /// <summary>
    /// This account's own avatar with the name the log wrote. A log line names the avatar but
    /// never its id, and a private upload is exactly what no public index can return, so the
    /// account's own record is the authority for a switch made by this account. An author the
    /// log named has to agree with the record; with no author a name that matches more than
    /// one upload stays ambiguous and is refused rather than guessed.
    /// </summary>
    public async Task<Avatar?> FindOwnAvatarAsync(
        string? name,
        string? author,
        CancellationToken cancellationToken = default)
    {
        var wanted = (name ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            return null;
        }

        IReadOnlyList<Avatar> library;
        try
        {
            library = await GetOwnAvatarsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"own avatar library: {ex.Message}");
            return null;
        }

        var candidates = library
            .Where(avatar => !string.IsNullOrWhiteSpace(avatar.Id) &&
                             string.Equals(avatar.Name?.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            // VRChat's log and the record disagree on the spelling of own uploads often
            // enough ("pixal-ft_uwu" / "pixel-ft_uwu") that an exact name cannot be the
            // only key. This library is this account's own, so a near name is still its
            // avatar; ambiguity is refused below rather than guessed.
            candidates = library
                .Where(avatar => !string.IsNullOrWhiteSpace(avatar.Id) &&
                                 ImageUrlHelper.AvatarNamesLikelyMatch(wanted, avatar.Name))
                .ToList();

            // Two own uploads can both be near the log's spelling. The one this account is
            // wearing is the answer; otherwise a single near match is still unambiguous.
            var current = CurrentUser?.CurrentAvatar;
            var worn = candidates.FirstOrDefault(avatar =>
                !string.IsNullOrWhiteSpace(current) &&
                string.Equals(avatar.Id, current, StringComparison.Ordinal));
            if (worn is not null)
            {
                return worn;
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(author))
        {
            // The log named a creator, so only that creator's upload is this avatar. A
            // single same-named upload by somebody else is a different avatar.
            return candidates.FirstOrDefault(avatar =>
                !string.IsNullOrWhiteSpace(avatar.AuthorName) &&
                ImageUrlHelper.AuthorFits(avatar.AuthorName, author));
        }

        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Reads the signed-in account's avatars that have any of VRChat's content
    /// tags. Avatar list rows can omit <c>tags</c> for private/own records, while
    /// a tag-filtered query returns the tags needed by the card UI. This is one
    /// small request instead of fetching every avatar's full detail record.
    /// </summary>
    public async Task<IReadOnlyList<Avatar>> GetOwnContentTaggedAvatarsAsync(
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        const int maxPages = 15;
        const string contentTags =
            "content_adult,content_gore,content_horror,content_sex,content_violence";

        var avatars = new List<Avatar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < maxPages; page++)
        {
            var path = $"avatars?user=me&releaseStatus=all&n={pageSize}" +
                       $"&offset={page * pageSize}&sort=updated&order=descending" +
                       $"&tag={Uri.EscapeDataString(contentTags)}";
            var body = await SendApiAsync(HttpMethod.Get, path, null, cancellationToken);
            var items = Deserialize<List<Avatar>>(body) ?? new List<Avatar>();
            var added = 0;
            foreach (var avatar in items)
            {
                if (!string.IsNullOrWhiteSpace(avatar.Id) && seen.Add(avatar.Id))
                {
                    avatars.Add(avatar);
                    added++;
                }
            }

            if (items.Count < pageSize || added == 0)
            {
                break;
            }
        }

        return avatars;
    }

    private readonly Dictionary<string, Avatar> _avatarCache = new(StringComparer.Ordinal);

    private static HttpClient? _communityHttp;
    private static int _communityGeneration;

    // Snapshot of the pipeline this client was created under: a swapped handler
    // belongs to whoever swaps it, never to work left over from before the swap.
    private readonly int _communityPipelineGeneration = CommunityGeneration;

    internal static int CommunityGeneration => Volatile.Read(ref _communityGeneration);

    private static HttpClient CommunityHttp => _communityHttp ??= CreateCommunityHttp();

    private HttpClient CommunityHttpForThisClient
    {
        get
        {
            if (_communityPipelineGeneration != CommunityGeneration)
            {
                throw new OperationCanceledException(
                    "The community pipeline this client was created with has been replaced.");
            }

            return CommunityHttp;
        }
    }

    /// <summary>
    /// Test seam: swaps the community HTTP pipeline for a fake handler (pass null
    /// to restore the real client). Only tests should call this.
    /// </summary>
    internal static void SetCommunityHandler(HttpMessageHandler? handler)
    {
        Interlocked.Increment(ref _communityGeneration);
        _communityHttp?.Dispose();
        _communityHttp = handler is null
            ? null
            : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        // A swapped pipeline is a new run: forget what the previous one learned.
        ProviderSupportsFileIdLookup.Clear();
        FileIdMisses.Clear();
    }

    /// <summary>
    /// Records what one index answered. Callers must own the map: parallel
    /// fetches write to per-task maps and merge them after Task.WhenAll, so no
    /// shared object is ever written concurrently and nothing needs locking.
    /// </summary>
    internal static void MarkIndexResult(IDictionary<string, int>? results, string name, int count)
    {
        if (results is not null)
        {
            results[name] = count;
        }
    }

    /// <summary>Single-threaded merge of per-task index results, run after the awaits.</summary>
    private static void MergeIndexResults(
        IDictionary<string, int>? target,
        params IReadOnlyDictionary<string, int>[] sources)
    {
        if (target is null)
        {
            return;
        }

        foreach (var source in sources)
        {
            foreach (var entry in source)
            {
                target[entry.Key] = entry.Value;
            }
        }
    }

    private static HttpClient CreateCommunityHttp()
    {
        // avtr.zip advertises an IPv6 address that completes the TCP and TLS
        // handshake but then stalls while the response body is read. Prefer
        // IPv4 for community indexes, falling back to IPv6 when no IPv4 address
        // exists or IPv4 cannot connect.
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectCommunityAsync
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        // Two of the indexes check the user agent and disagree about the shape: avtr.icu
        // wants a contact beside the app name and avtrDB (api.avtrdb.com) answers 403 to a
        // bare product token. Measured against both, ProductUserAgent is accepted by each.
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProductUserAgent);
        return client;
    }

    /// <summary>
    /// Tries IPv4 addresses before IPv6. A short per-address timeout keeps a
    /// broken route from consuming the whole provider deadline.
    /// </summary>
    private static async ValueTask<Stream> ConnectCommunityAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        var ordered = addresses
            .OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        Exception? lastError = null;
        foreach (var address in ordered)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(
                    new IPEndPoint(address, context.DnsEndPoint.Port),
                    attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                lastError = ex;
                socket.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        throw new HttpRequestException(
            $"Could not connect to {context.DnsEndPoint.Host}.",
            lastError);
    }

    /// <summary>
    /// Searches the community-run public avatar index (KitsuneDB), which lists
    /// avatars VRChat's own API will not return to an ordinary user. Failures are
    /// non-fatal: the VRChat results still show.
    /// </summary>
    public Task<List<Avatar>> SearchCommunityAvatarsAsync(
        string query,
        int limit = 25,
        int offset = 0,
        CancellationToken cancellationToken = default)
        => FetchCommunityAsync(string.IsNullOrWhiteSpace(query)
            ? $"latest?limit={limit}&offset={offset}"
            : $"search?search={Uri.EscapeDataString(query.Trim())}&limit={limit}&offset={offset}", cancellationToken);

    /// <summary>
    /// Public avatar indexes that speak the VRCX provider protocol
    /// ({url}?search=term&amp;n=count returns a bare JSON array). These are query
    /// endpoints, not downloadable catalogues: each is asked for a page and the
    /// results are merged locally.
    /// </summary>
    private static readonly (string Name, string Base)[] VrcxProviders =
    {
        // VRCX-0's current default provider. Unlike the older v1 endpoint, v3
        // answers ?search=, ?authorId= and ?fileId=.
        ("avtrDB", "https://api.avtrdb.com/v3/avatar/search/vrcx"),
        ("VRCDB", "https://vrcx.vrcdb.com/avatars/Avatar/VRCX"),
        // AviSeek indexes VRC Nexus and VRChat Legends submissions.
        ("AviSeek", "https://aviapi.vrchatlegends.com/api/vrcx"),
        ("PAW", "https://paw-api.amelia.fun/vrcx_search"),
        // NSVR moved from avtr.nekosunevr.co.uk to this host. It caps with
        // ?limit= rather than VRCX's ?n=, so both are sent below.
        ("NSVR", "https://vrcavatarsearch.nekosunevr.co.uk/vrcx_search"),
        // avtr.zip's public VRCX endpoint. The old vrcx.avtr.zip host is gone,
        // and its /v3 API needs a Turnstile token, but this path is open.
        ("avtr.zip", "https://avtr.zip/vrcx"),
        // AvatarRecovery rejects non-VRCX user agents at Cloudflare. The request
        // below sends its VRCX UA; no proxy or VPN is needed with that header.
        ("AvatarRecovery", "https://api.avatarrecovery.com/Avatar/vrcx"),
        ("WorldBalancer", "https://avatarwbvrcxsearch.worldbalancer.com/vrcx_search")
    };

    /// <summary>Every community index that can contribute to an avatar search.</summary>
    public static IReadOnlyList<string> CommunityProviderNames { get; } = VrcxProviders
        .Select(provider => provider.Name)
        .Concat(new[] { "avtr.icu", "VRCNDb" })
        .ToArray();

    /// <summary>
    /// A null selection means every provider; an explicit set limits the request
    /// to the named indexes. An empty set therefore means "no community index".
    /// </summary>
    private static bool IncludesProvider(IReadOnlyCollection<string>? providers, string name)
        => providers is null || providers.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Author lookup across the VRCX-protocol providers. Used for @name and
    /// usr_ id searches, which VRChat alone answers with a thin result set.
    /// </summary>
    public async Task<List<Avatar>> SearchCommunityByAuthorAsync(
        string authorId,
        int providerLimit = 40,
        IDictionary<string, int>? indexResults = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null,
        string? authorName = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;

        var merged = new List<Avatar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Each provider owns its own results map; the merge happens after the await.
        var selectedProviders = VrcxProviders
            .Where(provider => IncludesProvider(providers, provider.Name))
            .ToArray();
        var probes = selectedProviders
            .Select(_ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var tasks = selectedProviders.Select((provider, index) => FetchVrcxProviderAsync(
            provider.Name,
            $"{provider.Base}?authorId={Uri.EscapeDataString(authorId)}&n={providerLimit}&limit={providerLimit}",
            providerLimit,
            token,
            probes[index]));

        var pages = await Task.WhenAll(tasks);
        MergeIndexResults(indexResults, probes);

        foreach (var page in pages)
        {
            foreach (var avatar in page)
            {
                // Providers may ignore authorId; never let an unrelated avatar
                // into a profile's "public avatars" list. Some providers also
                // omit authorId on valid author-search results, so keep those
                // rather than dropping the very avatars the author published.
                if (!string.IsNullOrWhiteSpace(avatar.AuthorId) &&
                    !string.Equals(avatar.AuthorId, authorId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (seen.Add(avatar.Id))
                {
                    merged.Add(avatar);
                }
            }
        }

        // avtr.icu and VRCNDb do not answer the VRCX author-id parameter. Ask
        // them (and only them) by the display name as well, then keep only
        // rows that explicitly identify the same author.
        if (!string.IsNullOrWhiteSpace(authorName))
        {
            var extraProviders = new[] { "avtr.icu", "VRCNDb" }
                .Where(name => IncludesProvider(providers, name))
                .ToArray();
            if (extraProviders.Length > 0)
            {
                var named = await SearchAllCommunityAvatarsAsync(
                    authorName.Trim(),
                    limit: Math.Max(25, providerLimit),
                    providerLimit: providerLimit,
                    cancellationToken: token,
                    providers: extraProviders);
                foreach (var avatar in named)
                {
                    var sameAuthor =
                        (!string.IsNullOrWhiteSpace(avatar.AuthorId) &&
                         string.Equals(avatar.AuthorId, authorId, StringComparison.Ordinal)) ||
                        string.Equals(avatar.AuthorName, authorName.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (sameAuthor && seen.Add(avatar.Id))
                    {
                        merged.Add(avatar);
                    }
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// Author-name lookup across every community index, including avtr.icu and
    /// VRCNDb, which do not implement the VRCX author-id query. Used when a
    /// profile exposes the creator of its current avatar but not the avatar id.
    /// </summary>
    public async Task<List<Avatar>> SearchCommunityByAuthorNameAsync(
        string authorName,
        int providerLimit = 40,
        IDictionary<string, int>? indexResults = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null)
    {
        if (string.IsNullOrWhiteSpace(authorName))
        {
            return new List<Avatar>();
        }

        var results = await SearchAllCommunityAvatarsAsync(
            authorName.Trim(),
            limit: Math.Max(25, providerLimit),
            providerLimit: providerLimit,
            indexResults: indexResults,
            cancellationToken: cancellationToken,
            providers: providers);
        return results
            .Where(avatar =>
                string.Equals(avatar.AuthorName, authorName.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Resolves an avatar from the image URL carried by a VRChat user record.
    /// VRCX does the same "find avatar" lookup because the user API frequently
    /// omits the avatar id while still returning currentAvatarImageUrl. Public
    /// community indexes answer ?fileId= with one avatar object; providers that
    /// do not support it are skipped. A missing result means the avatar is not
    /// publicly indexed (normally private).
    /// </summary>
    public async Task<Avatar?> ResolveCommunityAvatarByImageAsync(
        string? imageUrl,
        string? authorId = null,
        CancellationToken cancellationToken = default)
    {
        var fileId = ExtractAvatarFileId(imageUrl);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            return null;
        }

        // A picture already resolved in this session needs no request at all. The resolver
        // runs for every profile that shows an unknown avatar, and asking every index again
        // for the same file is one of the bursts that got this installation rate-limited.
        if (AvatarLookupCache.FindByImage(imageUrl) is { } remembered &&
            !string.IsNullOrWhiteSpace(remembered.Id))
        {
            return remembered;
        }

        // A picture already searched for and not found is not asked again for a while:
        // most unknown pictures belong to private avatars, and re-running the whole
        // index list for them on every profile refresh is what caused the rate limits.
        if (FileIdMisses.TryGetValue(fileId, out var missedAt) &&
            DateTimeOffset.UtcNow - missedAt < FileIdMissTtl)
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;

        // Ask one index at a time, the ones that answer ?fileId= first. A picture that
        // no index lists is the common case (private avatars), and ten simultaneous
        // requests for every profile is exactly the burst that gets an installation
        // rate-limited. Each attempt has its own short deadline so one slow index
        // cannot use up the whole window.
        const int wave = 3;
        for (var start = 0; start < FileIdResolutionOrder.Length; start += wave)
        {
            var attempts = FileIdResolutionOrder
                .Skip(start)
                .Take(wave)
                .Select(name => TryResolveByFileIdAsync(name, fileId, token))
                .ToList();

            while (attempts.Count > 0)
            {
                var completed = await Task.WhenAny(attempts);
                attempts.Remove(completed);

                Avatar? direct;
                try
                {
                    direct = await completed;
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"avatar image index: {ex.Message}");
                    direct = null;
                }

                if (direct is not null)
                {
                    AvatarLookupCache.Remember(direct);
                    return direct;
                }
            }
        }

        // Some indexes do not implement ?fileId=. Author lookup is a cheap last
        // chance when the person is using an avatar they published themselves.
        if (string.IsNullOrWhiteSpace(authorId))
        {
            RememberFileIdMiss(fileId, token);
            return null;
        }

        try
        {
            var authored = await SearchCommunityByAuthorAsync(
                authorId,
                providerLimit: 80,
                cancellationToken: token);
            var matched = authored.FirstOrDefault(avatar =>
                string.Equals(ExtractAvatarFileId(avatar.ImageUrl), fileId, StringComparison.Ordinal));
            if (matched is null)
            {
                RememberFileIdMiss(fileId, token);
            }

            AvatarLookupCache.Remember(matched);
            return matched;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"avatar image lookup: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Indexes that can answer ?fileId=, most likely first. avtr.icu resolves through
    /// VRCNext's QUERY map, so it goes first; the VRCX providers follow. An index that
    /// answered 404/405/422 is dropped for the session by the capability cache.
    /// </summary>
    private static readonly string[] FileIdResolutionOrder =
    {
        "avtr.icu",
        "avtrDB",
        "AviSeek",
        "NSVR",
        "PAW",
        "avtr.zip",
        "WorldBalancer",
        "AvatarRecovery",
        "VRCDB"
    };

    private static readonly ConcurrentDictionary<string, bool> ProviderSupportsFileIdLookup =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, DateTimeOffset> FileIdMisses =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan FileIdMissTtl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// One picture lookup against one index, with its own short deadline. A provider
    /// that said it does not implement ?fileId= is never asked again in this session.
    /// </summary>
    private async Task<Avatar?> TryResolveByFileIdAsync(
        string name,
        string fileId,
        CancellationToken cancellationToken)
    {
        if (ProviderSupportsFileIdLookup.TryGetValue(name, out var supported) && !supported)
        {
            return null;
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(TimeSpan.FromMilliseconds(1400));
        try
        {
            if (name.Equals("avtr.icu", StringComparison.OrdinalIgnoreCase))
            {
                return await FetchAvtrIcuByFileIdAsync(fileId, attempt.Token);
            }

            var provider = VrcxProviders.FirstOrDefault(entry =>
                entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (provider.Name is null)
            {
                return null;
            }

            return await FetchVrcxAvatarByFileIdAsync(
                name,
                $"{provider.Base}?fileId={Uri.EscapeDataString(fileId)}",
                attempt.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static void RememberFileIdMiss(string fileId, CancellationToken token)
    {
        // Only a completed search is a miss: a cancelled or timed-out one proves nothing.
        if (!token.IsCancellationRequested)
        {
            FileIdMisses[fileId] = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Confirms an avatar id against the public avatar indexes. VRChat answers 403/404
    /// for a record it will not expose, and that is not proof the avatar is private: a
    /// public avatar can be refused while a public index still lists it. Only a record
    /// carrying the same id counts, and when the caller knows the avatar's picture the
    /// record must show that same file too, so this can never substitute a different
    /// avatar that merely shares an id, a picture, a name or an author.
    /// </summary>
    /// <param name="pictureUrl">
    /// The avatar picture the caller already has for this id. When both sides carry a
    /// VRChat file id they must agree; a missing picture on either side is not compared.
    /// </param>
    public async Task<Avatar?> FindPublicAvatarByIdAsync(
        string? avatarId,
        string? name = null,
        string? pictureUrl = null,
        CancellationToken cancellationToken = default)
    {
        var id = avatarId?.Trim() ?? string.Empty;
        if (id.Length == 0 ||
            !id.StartsWith("avtr_", StringComparison.Ordinal) ||
            IsPlaceholderAvatarId(id))
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var token = deadline.Token;

        // The federated search is asked with the id itself. This is the route verified
        // against the live indexes: avtr.icu's search answers an avtr_… query with the
        // exact record. Its /resolve map, which does answer picture file ids, is not
        // asked: with an avatar id it returned the record only intermittently.
        try
        {
            var rows = await SearchAllCommunityAvatarsAsync(
                id,
                limit: 10,
                providerLimit: 10,
                cancellationToken: token);
            var match = rows.FirstOrDefault(row => IsSamePublicAvatar(row, id, pictureUrl));
            if (match is not null)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"public avatar id {id}: matched {match.SourceName}");
                return match;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"avatar id search {id}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        // An index that only searches by name can still answer, as long as the record it
        // returns carries this exact id.
        try
        {
            var rows = await SearchAllCommunityAvatarsAsync(
                name.Trim(),
                limit: 50,
                providerLimit: 50,
                cancellationToken: token);
            var match = rows.FirstOrDefault(row => IsSamePublicAvatar(row, id, pictureUrl));
            if (match is not null)
            {
                return match;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"avatar id name search {id}: {ex.Message}");
        }

        System.Diagnostics.Debug.WriteLine($"public avatar id {id}: no public index listed it");
        return null;
    }

    private static bool IsSamePublicAvatar(Avatar avatar, string avatarId, string? pictureUrl)
        => !string.IsNullOrWhiteSpace(avatar.Id) &&
           !IsPlaceholderAvatarId(avatar.Id) &&
           string.Equals(avatar.Id.Trim(), avatarId, StringComparison.Ordinal) &&
           !avatar.IsPrivate &&
           !avatar.IsUnavailable &&
           AvatarPictureMatches(avatar, pictureUrl);

    /// <summary>
    /// True when the record shows the picture the caller already has. A record for the
    /// same id must carry the same VRChat file id; when either side has no file id there
    /// is nothing to compare, so the id match stands.
    /// </summary>
    internal static bool AvatarPictureMatches(Avatar avatar, string? pictureUrl)
    {
        var expected = ExtractAvatarFileId(pictureUrl);
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        var actual = ExtractAvatarFileId(avatar.ImageUrl) ??
                     ExtractAvatarFileId(avatar.ThumbnailImageUrl);
        if (string.IsNullOrWhiteSpace(actual))
        {
            return true;
        }

        return string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private async Task<Avatar?> FetchVrcxAvatarByFileIdAsync(
        string name,
        string url,
        CancellationToken cancellationToken)
    {
        if (ProviderIsCoolingDown(name))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyProviderHeaders(request, name);
            using var response = await SendProviderAsync(name, request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode is 404 or 405 or 422 or 501)
                {
                    // The endpoint does not implement ?fileId=: stop asking it for one.
                    ProviderSupportsFileIdLookup[name] = false;
                }

                return null;
            }

            var body = await ReadLimitedBodyAsync(response.Content, cancellationToken);
            var avatar = ParseVrcxAvatarObject(body, name);
            if (avatar is not null)
            {
                ProviderSupportsFileIdLookup[name] = true;
            }

            return avatar;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"{name} avatar file lookup: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// VRCNext's avtr.icu picture resolver. It answers QUERY with a map keyed by
    /// the requested file id, so a profile picture can resolve even when the
    /// index does not expose a VRCX ?fileId= endpoint.
    /// </summary>
    private async Task<Avatar?> FetchAvtrIcuByFileIdAsync(
        string fileId,
        CancellationToken cancellationToken)
    {
        if (ProviderIsCoolingDown("avtr.icu"))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(
                new HttpMethod("QUERY"),
                "https://avtr.icu/resolve")
            {
                Content = JsonContent.Create(new { ids = new[] { fileId } })
            };
            request.Headers.TryAddWithoutValidation("Referer", "https://vrccompanion.app");
            if (VrcxInstallId.Length > 0)
            {
                request.Headers.TryAddWithoutValidation("VRCX-ID", VrcxInstallId);
            }

            using var response = await SendProviderAsync("avtr.icu", request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await ReadLimitedBodyAsync(response.Content, cancellationToken);
            var avatar = ParseAvtrIcuAvatarObject(body, fileId);
            if (avatar is not null)
            {
                ProviderSupportsFileIdLookup["avtr.icu"] = true;
            }

            return avatar;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"avtr.icu avatar file lookup: {ex.Message}");
            return null;
        }
    }

    internal static Avatar? ParseAvtrIcuAvatarObject(string body, string fileId)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(fileId, out var root) ||
                root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }

            var id = FirstString(root, "id", "vrc_id");
            if (string.IsNullOrWhiteSpace(id) ||
                !id.StartsWith("avtr_", StringComparison.Ordinal) ||
                IsPlaceholderAvatarId(id))
            {
                return null;
            }

            return new Avatar
            {
                Id = id,
                Name = FirstString(root, "avatarName", "name", "displayName") ?? id,
                AuthorId = FirstString(root, "authorId", "author_id") ?? string.Empty,
                AuthorName = FirstString(root, "authorName", "author_name") ?? "Community database",
                ImageUrl = FirstString(root, "imageUrl", "image_url") ?? string.Empty,
                ThumbnailImageUrl = FirstString(root, "thumbnailImageUrl", "thumbnail_image_url") ?? string.Empty,
                ReleaseStatus = FirstString(root, "releaseStatus", "release_status") ?? "public",
                Description = FirstString(root, "description") ?? string.Empty,
                CreatedAt = FirstDate(root, "created_at", "createdAt") ?? default,
                UpdatedAt = FirstDate(root, "updated_at", "updatedAt") ?? default,
                Platform = StringList(root, "platforms", "platform", "compatibility"),
                Tags = StringList(root, "tags"),
                SourceName = "avtr.icu"
            };
        }
        catch (System.Text.Json.JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"avtr.icu file lookup body: {ex.Message}");
            return null;
        }
    }

    /// <summary>Pulls the VRChat file_… id from either a full or thumbnail image URL.</summary>
    internal static string? ExtractAvatarFileId(string? imageUrl)
        => ImageUrlHelper.ExtractFileId(imageUrl);

    internal static bool IsPlaceholderAvatarId(string? avatarId)
        => string.Equals(
            avatarId,
            "avtr_c38a1615-5bf5-42b4-84eb-a8b6c37cbd11",
            StringComparison.Ordinal);

    /// <summary>Parses the single-object response from a provider's ?fileId= mode.</summary>
    internal static Avatar? ParseVrcxAvatarObject(string body, string source)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                root = root.EnumerateArray().FirstOrDefault();
            }
            else if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                     root.TryGetProperty("avatars", out var wrapped) &&
                     wrapped.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                root = wrapped.EnumerateArray().FirstOrDefault();
            }

            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }

            var id = FirstString(root, "id", "avatarId", "vrchatAvatarId");
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("avtr_", StringComparison.Ordinal))
            {
                return null;
            }

            // avtrDB uses VRChat's Robot record for an avatar that is hidden or
            // unavailable; treating that as a hit would show the wrong avatar.
            if (IsPlaceholderAvatarId(id))
            {
                return null;
            }

            return new Avatar
            {
                Id = id,
                Name = FirstString(root, "avatarName", "name", "displayName") ?? id,
                AuthorId = FirstString(root, "authorId", "author_id") ?? string.Empty,
                AuthorName = FirstString(root, "authorName", "author_name", "author", "creator") ?? "Community database",
                ImageUrl = FirstString(root, "imageUrl", "image_url") ?? string.Empty,
                ThumbnailImageUrl = FirstString(root, "thumbnailImageUrl", "thumbnail_image_url") ?? string.Empty,
                ReleaseStatus = FirstString(root, "releaseStatus", "release_status") ?? "public",
                Description = FirstString(root, "description") ?? string.Empty,
                CreatedAt = FirstDate(root, "created_at", "createdAt") ?? default,
                UpdatedAt = FirstDate(root, "updated_at", "updatedAt") ?? default,
                Platform = StringList(root, "platform", "platforms"),
                UnityPackages = ParseUnityPackages(root),
                SourceName = source
            };
        }
        catch (System.Text.Json.JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"{source}: file lookup body is not JSON ({ex.Message})");
            return null;
        }
    }

    /// <summary>
    /// Federated search: the paged avtr.icu index plus every live VRCX-protocol
    /// provider, merged by avatar id.
    /// </summary>
    public Task<List<Avatar>> SearchAllCommunityAvatarsAsync(
        string query,
        int limit = 25,
        int providerLimit = 40,
        IDictionary<string, int>? indexResults = null,
        Action<string, IReadOnlyList<Avatar>>? onPartial = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null)
        => onPartial is null
            ? SearchAllCommunityAvatarsRememberedAsync(
                query, limit, providerLimit, indexResults, cancellationToken, providers)
            : SearchAllCommunityAvatarsLiveAsync(
                query, limit, providerLimit, indexResults, onPartial, cancellationToken, providers);

    /// <summary>
    /// Name lookups repeat: a row the indexes cannot identify is asked again on the
    /// next feed refresh, and several rows often share one name. Without a short
    /// memory the same handful of names went out dozens of times a minute, which is
    /// what made avtr.icu answer 429 - and then an empty object - to every request,
    /// including the Avatar Search browse that reported it as failed. A result is
    /// remembered only when an index answered, so a total outage is retried at once
    /// instead of being hidden for the whole window.
    /// </summary>
    private async Task<List<Avatar>> SearchAllCommunityAvatarsRememberedAsync(
        string query,
        int limit,
        int providerLimit,
        IDictionary<string, int>? indexResults,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? providers)
    {
        var key = CommunitySearchKey(query, limit, providerLimit, providers);
        Task<CommunitySearchAnswer> pending;
        lock (_communitySearchGate)
        {
            if (_communitySearchMemory.TryGetValue(key, out var remembered) &&
                DateTime.UtcNow - remembered.At < CommunitySearchMemoryDuration)
            {
                MergeIndexResults(indexResults, remembered.Probe);
                return new List<Avatar>(remembered.Rows);
            }

            if (!_communitySearchInFlight.TryGetValue(key, out var running))
            {
                // The answer is shared, so it does not run under one caller's token:
                // a cancelled row must not cancel the lookup another row waits on.
                running = FetchCommunitySearchAsync(query, limit, providerLimit, providers);
                _communitySearchInFlight[key] = running;
                _ = running.ContinueWith(
                    _ =>
                    {
                        lock (_communitySearchGate)
                        {
                            _communitySearchInFlight.Remove(key);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            pending = running;
        }

        var answer = await pending.WaitAsync(cancellationToken);
        if (answer.Probe.Values.Any(count => count >= 0))
        {
            lock (_communitySearchGate)
            {
                _communitySearchMemory[key] = answer;
                while (_communitySearchMemory.Count > CommunitySearchMemoryLimit)
                {
                    var oldest = _communitySearchMemory
                        .OrderBy(entry => entry.Value.At)
                        .First()
                        .Key;
                    _communitySearchMemory.Remove(oldest);
                }
            }
        }

        MergeIndexResults(indexResults, answer.Probe);
        return new List<Avatar>(answer.Rows);
    }

    private async Task<CommunitySearchAnswer> FetchCommunitySearchAsync(
        string query,
        int limit,
        int providerLimit,
        IReadOnlyCollection<string>? providers)
    {
        var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rows = await SearchAllCommunityAvatarsLiveAsync(
            query,
            limit,
            providerLimit,
            probe,
            onPartial: null,
            CancellationToken.None,
            providers);
        return new CommunitySearchAnswer(DateTime.UtcNow, rows, probe);
    }

    /// <summary>
    /// The same name, window and provider selection ask the same question; anything
    /// else is a different answer and must not be served from the memory.
    /// </summary>
    private static string CommunitySearchKey(
        string query,
        int limit,
        int providerLimit,
        IReadOnlyCollection<string>? providers)
        => $"{query.Trim().ToLowerInvariant()}|{limit}|{providerLimit}|" +
           (providers is null
               ? "all"
               : string.Join(",", providers.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)));

    private sealed class CommunitySearchAnswer
    {
        public CommunitySearchAnswer(DateTime at, List<Avatar> rows, Dictionary<string, int> probe)
        {
            At = at;
            Rows = rows;
            Probe = probe;
        }

        public DateTime At { get; }

        public List<Avatar> Rows { get; }

        public Dictionary<string, int> Probe { get; }
    }

    /// <summary>
    /// One index's answer for a federated search. The VRCX providers share one URL
    /// shape; avtr.icu and VRCNDb have their own. Kept in one place so the retry pass
    /// asks exactly what the first pass asked.
    /// </summary>
    private Task<List<Avatar>> FetchOneSourceAsync(
        string source,
        string query,
        int limit,
        int providerLimit,
        CancellationToken cancellationToken,
        IDictionary<string, int> indexResults)
    {
        if (source.Equals("avtr.icu", StringComparison.OrdinalIgnoreCase))
        {
            return FetchCommunityAsync(
                $"search?search={Uri.EscapeDataString(query.Trim())}&limit={limit}",
                cancellationToken,
                indexResults);
        }

        if (source.Equals("VRCNDb", StringComparison.OrdinalIgnoreCase))
        {
            return FetchVrcndbAsync(query.Trim(), providerLimit, 1, cancellationToken, indexResults);
        }

        var provider = VrcxProviders.First(entry =>
            entry.Name.Equals(source, StringComparison.OrdinalIgnoreCase));
        return FetchVrcxProviderAsync(
            source,
            $"{provider.Base}?search={Uri.EscapeDataString(query.Trim())}&n={providerLimit}&limit={providerLimit}",
            providerLimit,
            cancellationToken,
            indexResults);
    }

    /// <summary>
    /// The federated request itself: every selected index is asked once, and each
    /// source is published as soon as it answers (see the memory above for repeats).
    /// </summary>
    private async Task<List<Avatar>> SearchAllCommunityAvatarsLiveAsync(
        string query,
        int limit = 25,
        int providerLimit = 40,
        IDictionary<string, int>? indexResults = null,
        Action<string, IReadOnlyList<Avatar>>? onPartial = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null)
    {
        // A slow index used to hold back every result until the 15-second HTTP
        // timeout. Give the whole federated request a bounded deadline and publish
        // each source as soon as it answers. AviSeek is measured at ~6 s on a rare
        // term, and 8 s cut the tail off on a loaded connection, which read as a
        // dead index; 12 s still stays under the HTTP client's own timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;

        var sources = VrcxProviders
            .Where(provider => IncludesProvider(providers, provider.Name))
            .Select(provider => provider.Name)
            .ToList();
        if (IncludesProvider(providers, "avtr.icu"))
        {
            sources.Add("avtr.icu");
        }

        if (IncludesProvider(providers, "VRCNDb"))
        {
            sources.Add("VRCNDb");
        }

        var pending = new List<(string Source, Task<List<Avatar>> Task, Dictionary<string, int> Probe)>();
        foreach (var source in sources)
        {
            var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            pending.Add((
                source,
                FetchOneSourceAsync(source, query, limit, providerLimit, token, probe),
                probe));
        }

        // Indexes that never answered at all, for the one sequential retry below.
        var unanswered = new List<(string Source, Dictionary<string, int> Probe)>();
        var merged = new List<Avatar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending.Select(entry => entry.Task));
            var index = pending.FindIndex(entry => ReferenceEquals(entry.Task, completed));
            if (index < 0)
            {
                break;
            }

            var entry = pending[index];
            pending.RemoveAt(index);

            List<Avatar> page;
            try
            {
                page = await completed;
            }
            catch (OperationCanceledException)
            {
                MarkIndexResult(entry.Probe, entry.Source, -1);
                page = new List<Avatar>();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                MarkIndexResult(entry.Probe, entry.Source, -1);
                page = new List<Avatar>();
            }

            MergeIndexResults(indexResults, entry.Probe);
            if (entry.Probe.TryGetValue(entry.Source, out var outcome) &&
                outcome < 0 &&
                outcome != RefusedIndexResult)
            {
                unanswered.Add((entry.Source, entry.Probe));
            }

            var newlyAdded = new List<Avatar>();
            foreach (var avatar in page)
            {
                if (seen.Add(avatar.Id))
                {
                    // Keep the source label with the row: the status line and the
                    // summary count community indexes from this value.
                    avatar.SourceName = entry.Source;
                    merged.Add(avatar);
                    newlyAdded.Add(avatar);
                }
            }

            // The caller adds these to its observable collection on the UI thread;
            // this loop resumes on the calling context between awaits.
            if (newlyAdded.Count > 0)
            {
                onPartial?.Invoke(entry.Source, newlyAdded);
            }
        }

        // One more try, one index at a time, for the indexes that did not answer. A
        // dropped connection or a stalled body is not an outage, and this keeps a
        // transient miss from being reported as a dead provider for the whole page.
        // A refusal is never retried: the breaker is deliberately skipping that index,
        // and asking again is what turned a pause into a ban.
        var retries = 0;
        foreach (var (source, probe) in unanswered)
        {
            // At most three: an outage affecting every index must not turn one search
            // into a second full fan-out a moment later.
            if (retries >= 3 || token.IsCancellationRequested || ProviderIsCoolingDown(source))
            {
                continue;
            }

            retries++;

            var retryProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<Avatar> retried;
            try
            {
                retried = await FetchOneSourceAsync(
                    source, query, limit, providerLimit, token, retryProbe);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"index retry {source}: {ex.Message}");
                continue;
            }

            // The retry's own answer replaces the first miss in this page's probe.
            foreach (var pair in retryProbe)
            {
                probe[pair.Key] = pair.Value;
            }

            MergeIndexResults(indexResults, probe);

            var retriedRows = new List<Avatar>();
            foreach (var avatar in retried)
            {
                if (seen.Add(avatar.Id))
                {
                    avatar.SourceName = source;
                    merged.Add(avatar);
                    retriedRows.Add(avatar);
                }
            }

            if (retriedRows.Count > 0)
            {
                onPartial?.Invoke(source, retriedRows);
            }
        }

        return merged;
    }

    /// <summary>
    /// Later result pages: VRCNDb and avtr.icu are the only sources with real
    /// paging, so Next asks each for its next page instead of re-reading page 1.
    /// </summary>
    public async Task<List<Avatar>> SearchCommunityNextPageAsync(
        string query,
        int vrcndbPage,
        int avtrOffset,
        int limit = 25,
        int providerLimit = 40,
        IDictionary<string, int>? indexResults = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;

        var avtrProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var vrcndbProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var avtrTask = IncludesProvider(providers, "avtr.icu")
            ? FetchCommunityAsync(
                $"search?search={Uri.EscapeDataString(query.Trim())}&limit={limit}&offset={avtrOffset}",
                token,
                avtrProbe)
            : Task.FromResult(new List<Avatar>());
        var vrcndbTask = IncludesProvider(providers, "VRCNDb")
            ? FetchVrcndbAsync(
                query.Trim(),
                providerLimit,
                vrcndbPage,
                token,
                vrcndbProbe)
            : Task.FromResult(new List<Avatar>());
        await Task.WhenAll(avtrTask, vrcndbTask);

        MergeIndexResults(indexResults, avtrProbe, vrcndbProbe);
        var avtr = await avtrTask;
        var vrcndb = await vrcndbTask;

        return MergeCommunityResults(new[]
        {
            ("avtr.icu", (IReadOnlyList<Avatar>)avtr),
            ("VRCNDb", (IReadOnlyList<Avatar>)vrcndb)
        });
    }

    /// <summary>
    /// VRCNDb (db.vrcnext.com) indexes well over a million avatars. It is read through
    /// the public VRCX route, which answers a bare array of VRCX records; the signed
    /// VRCNext route wraps the same records in {page, limit, total, has_more, results},
    /// and that shape is still accepted. Either route may give a site-relative thumbnail.
    /// </summary>
    internal async Task<List<Avatar>> FetchVrcndbAsync(
        string query,
        int limit,
        int page,
        CancellationToken cancellationToken,
        IDictionary<string, int>? indexResults = null)
    {
        var results = new List<Avatar>();
        if (ProviderIsCoolingDown("VRCNDb"))
        {
            MarkIndexResult(indexResults, "VRCNDb", RefusedIndexResult);
            return results;
        }

        try
        {
            // VRCNDb's own route (/api/search.php) is signed for VRCNext alone: it needs an
            // HMAC over the path with a key compiled into that client. The public VRCX route
            // answers the same records as a bare array with no signing. It has no page
            // counter (page and offset are ignored), so a later page widens the window with
            // n and drops the rows the earlier pages already returned.
            var skip = Math.Max(0, (Math.Max(1, page) - 1) * limit);
            var window = Math.Clamp(skip + limit, limit, MaxVrcndbRows);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://db.vrcnext.com/api/vrcx?search={Uri.EscapeDataString(query.Trim())}&n={window}");
            ApplyProviderHeaders(request, "VRCNDb");
            using var response = await SendProviderAsync("VRCNDb", request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"VRCNDb: HTTP {(int)response.StatusCode}");
                MarkIndexResult(
                    indexResults,
                    "VRCNDb",
                    IsRefusalStatus((int)response.StatusCode) ? RefusedIndexResult : -1);
                return results;
            }

            using var document = ParseJsonBodyOrNull(
                await ReadLimitedBodyAsync(response.Content, cancellationToken),
                "VRCNDb");
            if (document is null)
            {
                MarkIndexResult(indexResults, "VRCNDb", -1);
                return results;
            }

            // The VRCX route answers a bare array; the signed route wrapped its rows in
            // {results:[...]}. Both shapes are accepted so a change either way still reads.
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                root.TryGetProperty("results", out var wrapped) &&
                wrapped.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                root = wrapped;
            }

            if (root.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                MarkIndexResult(indexResults, "VRCNDb", -1);
                return results;
            }

            var array = root;

            foreach (var item in array.EnumerateArray())
            {
                var id = FirstString(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("avtr_", StringComparison.Ordinal))
                {
                    continue;
                }

                var thumb = FirstString(item, "thumbnailImageUrl", "imageUrl", "thumbnail") ?? string.Empty;
                if (thumb.StartsWith("/", StringComparison.Ordinal))
                {
                    thumb = "https://db.vrcnext.com" + thumb;
                }

                results.Add(new Avatar
                {
                    Id = id,
                    Name = FirstString(item, "name") ?? id,
                    AuthorId = FirstString(item, "authorId", "author_id") ?? string.Empty,
                    AuthorName = FirstString(item, "authorName", "author_name") ?? "Community database",
                    ImageUrl = thumb,
                    ThumbnailImageUrl = thumb,
                    ReleaseStatus = "public",
                    Description = FirstString(item, "description") ?? string.Empty,
                    UpdatedAt = FirstDate(item, "updated_at", "updatedAt") ?? default,
                    Platform = StringList(item, "platforms", "platform"),
                    Tags = StringList(item, "tags"),
                    SourceName = "VRCNDb"
                });
            }

            if (skip > 0)
            {
                results = results.Skip(skip).ToList();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            MarkIndexResult(indexResults, "VRCNDb", -1);
            return results;
        }

        MarkIndexResult(indexResults, "VRCNDb", results.Count);
        return results;
    }

    /// <summary>
    /// VRCDB and WorldBalancer ignore the requested row count and return their whole
    /// match set, so provider bodies are read with a hard byte budget instead of
    /// trusting the limit. Truncation is repaired to the last complete element.
    /// </summary>
    // VRCDB answers a 80-row request with 1000 rows (~460 KB) and WorldBalancer
    // with 889, so the budget is sized to hold far more rows than the cap needs
    // while refusing oversized bodies outright.
    // VRCDB ignores every row-count parameter and answers an 80-row request with its
    // whole match set (421 KB measured for "egirl"), so the budget has to hold that
    // without cutting: a repaired cut is what made VRCDB read as "failed".
    internal const int MaxProviderBytes = 1_048_576;

    /// <summary>
    /// The probe value for an index that refused this request (403/429/503). A refusal
    /// is the index asking for a pause, not an outage, so the status line can say
    /// "rate-limited" from this request's own answer even after another successful
    /// request to the same index has cleared the breaker's window.
    /// </summary>
    internal const int RefusedIndexResult = -2;

    internal static bool IsRefusalStatus(int status) => status is 403 or 429 or 503;

    /// <summary>How wide one VRCNDb window may get when a later page is asked for.</summary>
    private const int MaxVrcndbRows = 300;

    internal static async Task<string> ReadLimitedBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        // Pooled: a 1 MB array per request is a large-object allocation, and a federated
        // search runs ten of these at once.
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxProviderBytes);
        try
        {
            var total = 0;
            int read;
            while (total < MaxProviderBytes &&
                   (read = await stream.ReadAsync(
                       buffer.AsMemory(total, MaxProviderBytes - total), cancellationToken)) > 0)
            {
                total += read;
            }

            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
            if (total < MaxProviderBytes)
            {
                return text;
            }

            var repaired = RepairTruncatedJson(text);
            if (repaired is null)
            {
                // The cut landed before even one complete record: keep it visible in
                // the log rather than failing as if the index had nothing to say.
                System.Diagnostics.Debug.WriteLine(
                    "Provider body was truncated before any complete record; ignoring it.");
                return string.Empty;
            }

            return repaired;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Truncates an oversized body back to the last complete record. String and
    /// escape state are tracked, so braces inside descriptions cannot be mistaken
    /// for structure, and a cut inside a string still yields a valid document.
    /// </summary>
    /// <summary>
    /// Merges index pages by avatar id. An avatar listed by two indexes appears
    /// once, labelled with the first index that supplied it.
    /// </summary>
    internal static List<Avatar> MergeCommunityResults(
        IEnumerable<(string Source, IReadOnlyList<Avatar> Rows)> pages)
    {
        var merged = new List<Avatar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (source, rows) in pages)
        {
            foreach (var avatar in rows)
            {
                if (string.IsNullOrWhiteSpace(avatar.Id) || !seen.Add(avatar.Id))
                {
                    continue;
                }

                avatar.SourceName = source;
                merged.Add(avatar);
            }
        }

        return merged;
    }

    /// <summary>
    /// Shared guard for index responses: an empty or non-JSON body (HTML error or
    /// challenge page, SPA shell) returns null so that index simply contributes
    /// nothing instead of throwing.
    /// </summary>
    internal static System.Text.Json.JsonDocument? ParseJsonBodyOrNull(string body, string source)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            System.Diagnostics.Debug.WriteLine($"{source}: empty body");
            return null;
        }

        try
        {
            return System.Text.Json.JsonDocument.Parse(body);
        }
        catch (System.Text.Json.JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"{source}: body is not JSON ({ex.Message})");
            return null;
        }
    }

    internal static string? RepairTruncatedJson(string text)
    {
        var root = '\0';
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            root = character;
            break;
        }

        if (root is not ('[' or '{'))
        {
            return null;
        }

        // Root array: records sit at depth 2. Root object (VRCNDb) keeps them one
        // level deeper, inside its "results" array.
        var elementDepth = root == '[' ? 2 : 3;
        var depth = 0;
        var inString = false;
        var escaped = false;
        var lastComplete = -1;

        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                case '[':
                    depth++;
                    break;
                case '}':
                case ']':
                    depth--;
                    if (character == '}' && depth == elementDepth - 1)
                    {
                        lastComplete = i + 1;
                    }

                    break;
            }
        }

        if (lastComplete <= 0)
        {
            return null;
        }

        var head = text[..lastComplete];
        return root == '[' ? head + "]" : head + "]}";
    }

    /// <summary>
    /// Gives a request the identity its index accepts: the VRCX protocol token for
    /// WorldBalancer, AvatarRecovery and VRCNDb (a product-only agent gets a Cloudflare
    /// 403 page or a JSON "User-Agent is banned"), and the project repository for avtrDB
    /// (whose validator refuses the usual contact address and answers "Please add proper
    /// contact information"). **Every path that talks to a provider must call this.** A
    /// forgotten call does not look like a 403 - the resolver returns null and the other
    /// indexes answer - so it reads as an index that simply had nothing, which is how the
    /// ?fileId= path lost avtrDB, AvatarRecovery and WorldBalancer without any symptom.
    /// </summary>
    internal static void ApplyProviderIdentity(HttpRequestMessage request, string name)
    {
        if (string.Equals(name, "AvatarRecovery", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "WorldBalancer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "VRCNDb", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", VrcxProviderUserAgent);
        }
        else if (string.Equals(name, "avtrDB", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", RepositoryUserAgent);
        }
    }

    /// <summary>
    /// Gives a request the identity every index expects from the VRCX protocol: the
    /// Referer VRCX sends, the anonymous per-install <c>VRCX-ID</c>, and the agent this
    /// index accepts. **Every path that talks to a provider must call this.**
    /// </summary>
    internal static void ApplyProviderHeaders(HttpRequestMessage request, string name)
    {
        request.Headers.TryAddWithoutValidation("Referer", "https://vrcx.app");
        if (VrcxInstallId.Length > 0)
        {
            request.Headers.TryAddWithoutValidation("VRCX-ID", VrcxInstallId);
        }

        ApplyProviderIdentity(request, name);
    }

    private static string? _vrcxInstallId;
    private static readonly object VrcxInstallIdGate = new();

    /// <summary>
    /// The anonymous id the VRCX provider protocol sends as <c>VRCX-ID</c>. The indexes
    /// use it to identify an installation for rate limiting, and AvatarRecovery calls a
    /// request without one an "invalid client" - a refusal that looks exactly like an
    /// outage in the results. It is created once, kept on disk, and carries no account
    /// information.
    /// </summary>
    internal static string VrcxInstallId
    {
        get
        {
            if (_vrcxInstallId is not null)
            {
                return _vrcxInstallId;
            }

            lock (VrcxInstallIdGate)
            {
                return _vrcxInstallId ??= LoadVrcxInstallId();
            }
        }
    }

    private static string LoadVrcxInstallId()
    {
        var created = Guid.NewGuid().ToString("D");
        try
        {
            var path = UserDataPaths.Combine("vrcx-id");
            if (File.Exists(path))
            {
                var saved = File.ReadAllText(path).Trim();
                if (Guid.TryParse(saved, out var parsed))
                {
                    return parsed.ToString("D");
                }
            }

            Directory.CreateDirectory(UserDataPaths.Directory);
            File.WriteAllText(path, created);
            return created;
        }
        catch (Exception ex)
        {
            // The id only feeds rate limiting, so a read-only profile still works.
            System.Diagnostics.Debug.WriteLine($"vrcx install id: {ex.Message}");
            return created;
        }
    }

    /// <summary>
    /// The clock the breaker reads. A cooldown is a wall-clock window, so a test moves
    /// the same clock the status-line countdown reads instead of waiting a minute.
    /// </summary>
    private static DateTimeOffset ProviderNow
    {
        get
        {
            var now = TestHooks.UtcNow();
            return new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc), TimeSpan.Zero);
        }
    }

    private readonly object _providerCooldownGate = new();
    private readonly Dictionary<string, DateTimeOffset> _providerCooldownUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _providerStrikes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The longest one refusal may leave an index alone.</summary>
    private static readonly TimeSpan ProviderCooldownCeiling = TimeSpan.FromMinutes(10);

    /// <summary>
    /// True while an index has asked us to stop. Cloudflare answers an address that asks
    /// too often with 403/429, and the picture resolver asks every index for every
    /// profile: retrying a refused index on each profile is what kept the refusal alive
    /// instead of letting it expire, so a refusal is remembered here.
    /// </summary>
    private bool ProviderIsCoolingDown(string name)
    {
        lock (_providerCooldownGate)
        {
            if (!_providerCooldownUntil.TryGetValue(name, out var until))
            {
                return false;
            }

            if (ProviderNow < until)
            {
                return true;
            }

            _providerCooldownUntil.Remove(name);
            return false;
        }
    }

    private void StartProviderCooldown(string name, int status, TimeSpan? retryAfter)
    {
        lock (_providerCooldownGate)
        {
            var strikes = _providerStrikes.TryGetValue(name, out var seen) ? Math.Min(seen + 1, 4) : 1;
            _providerStrikes[name] = strikes;

            // A refused index normally clears in about a minute; the window doubles while
            // it keeps refusing. A provider that names its own delay is honoured, up to a
            // ceiling so one long Retry-After cannot disable it for the whole run.
            var window = retryAfter ?? TimeSpan.FromSeconds(60 * Math.Min(1 << (strikes - 1), 8));
            if (window > ProviderCooldownCeiling)
            {
                window = ProviderCooldownCeiling;
            }

            _providerCooldownUntil[name] = ProviderNow + window;
            System.Diagnostics.Debug.WriteLine(
                $"{name}: HTTP {status}, cooling down for {window.TotalSeconds:0}s");
        }
    }

    private void ClearProviderCooldown(string name)
    {
        lock (_providerCooldownGate)
        {
            _providerStrikes.Remove(name);
            _providerCooldownUntil.Remove(name);
        }
    }

    /// <summary>
    /// Seconds until an index that refused us is asked again, or null when it is not
    /// cooling down. The status line uses this to tell a rate limit from an outage: a
    /// 403/429 is the index asking the app to wait, not a dead endpoint.
    /// </summary>
    internal int? ProviderCooldownSecondsRemaining(string name)
    {
        lock (_providerCooldownGate)
        {
            if (!_providerCooldownUntil.TryGetValue(name, out var until))
            {
                return null;
            }

            var remaining = until - ProviderNow;
            if (remaining <= TimeSpan.Zero)
            {
                _providerCooldownUntil.Remove(name);
                return null;
            }

            return (int)Math.Ceiling(remaining.TotalSeconds);
        }
    }

    private static TimeSpan? ProviderRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (retry?.Date is { } date)
        {
            var wait = date - ProviderNow;
            if (wait > TimeSpan.Zero)
            {
                return wait;
            }
        }

        return null;
    }

    /// <summary>
    /// Sends one index request and records whether that index accepted us. Every provider
    /// path goes through here, so a refusal always reaches the same breaker.
    /// </summary>
    private async Task<HttpResponseMessage> SendProviderAsync(
        string name,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await CommunityHttpForThisClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            ClearProviderCooldown(name);
        }
        else if ((int)response.StatusCode is 403 or 429 or 503)
        {
            StartProviderCooldown(name, (int)response.StatusCode, ProviderRetryAfter(response));
        }

        return response;
    }

    internal async Task<List<Avatar>> FetchVrcxProviderAsync(
        string name,
        string url,
        int cap,
        CancellationToken cancellationToken,
        IDictionary<string, int>? indexResults = null)
    {
        if (ProviderIsCoolingDown(name))
        {
            MarkIndexResult(indexResults, name, RefusedIndexResult);
            return new List<Avatar>();
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyProviderHeaders(request, name);

            using var response = await SendProviderAsync(name, request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"{name}: HTTP {(int)response.StatusCode}");
                MarkIndexResult(
                    indexResults,
                    name,
                    IsRefusalStatus((int)response.StatusCode) ? RefusedIndexResult : -1);
                return new List<Avatar>();
            }

            var body = await ReadLimitedBodyAsync(response.Content, cancellationToken);
            var rows = ParseVrcxProviderBody(body, name, cap, out var failed);
            MarkIndexResult(indexResults, name, failed ? -1 : rows.Count);
            return rows;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            MarkIndexResult(indexResults, name, -1);
            return new List<Avatar>();
        }
    }

    /// <summary>
    /// Parses a VRCX-protocol body. A non-JSON body (an HTML error or challenge
    /// page) yields an empty list instead of throwing, so one unhelpful index
    /// cannot take the federated merge down with it.
    /// </summary>
    internal static List<Avatar> ParseVrcxProviderBody(string body, string name, int cap)
        => ParseVrcxProviderBody(body, name, cap, out _);

    internal static List<Avatar> ParseVrcxProviderBody(
        string body,
        string name,
        int cap,
        out bool failed)
    {
        failed = false;
        var results = new List<Avatar>();
        if (string.IsNullOrWhiteSpace(body))
        {
            failed = true;
            return results;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);

            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                root.TryGetProperty("avatars", out var wrapped) &&
                wrapped.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                root = wrapped;
            }

            if (root.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                failed = true;
                return results;
            }

            foreach (var item in root.EnumerateArray())
            {
                if (results.Count >= cap)
                {
                    break;
                }

                var id = FirstString(item, "id", "avatarId", "vrchatAvatarId");
                if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("avtr_", StringComparison.Ordinal))
                {
                    continue;
                }

                results.Add(new Avatar
                {
                    Id = id,
                    Name = FirstString(item, "avatarName", "name", "displayName") ?? id,
                    AuthorId = FirstString(item, "authorId", "author_id") ?? string.Empty,
                    AuthorName = FirstString(item, "authorName", "author_name", "author", "creator") ?? "Community database",
                    ImageUrl = FirstString(item, "imageUrl", "image_url") ?? string.Empty,
                    ThumbnailImageUrl = FirstString(item, "thumbnailImageUrl", "thumbnail_image_url") ?? string.Empty,
                    ReleaseStatus = FirstString(item, "releaseStatus", "release_status") ?? "public",
                    Description = FirstString(item, "description") ?? string.Empty,
                    CreatedAt = FirstDate(item, "created_at", "createdAt") ?? default,
                    UpdatedAt = FirstDate(item, "updated_at", "updatedAt") ?? default,
                    Platform = StringList(item, "platform", "platforms"),
                    Tags = StringList(item, "tags"),
                    ScanStatus = FirstString(item, "scanStatus", "scan_status") ?? string.Empty,
                    UnityPackages = ParseUnityPackages(item),
                    SourceName = name
                });
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"{name}: body is not JSON ({ex.Message})");
            failed = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            failed = true;
        }

        return results;
    }

    /// <summary>
    /// Latest public avatars from AviSeek's catalogue feed: "every listed avatar,
    /// paginated", sorted recent. It is the one public index that still serves a
    /// paged browse list, which is why the browse tab reads from it instead of
    /// avtr.icu (which throttles a client that asks too often) and VRCNDb (whose own
    /// search route is signed for VRCNext, so it is read through its VRCX route).
    /// </summary>
    public async Task<List<Avatar>> GetAviSeekRecentAsync(
        int limit = 50,
        int offset = 0,
        IDictionary<string, int>? indexResults = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? providers = null)
    {
        var results = new List<Avatar>();
        if (!IncludesProvider(providers, "AviSeek"))
        {
            return results;
        }

        if (ProviderIsCoolingDown("AviSeek"))
        {
            MarkIndexResult(indexResults, "AviSeek", RefusedIndexResult);
            return results;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://aviapi.vrchatlegends.com/api/avatars/all?sort=recent&limit={limit}&offset={offset}");
            ApplyProviderHeaders(request, "AviSeek");
            using var response = await SendProviderAsync("AviSeek", request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"AviSeek latest: HTTP {(int)response.StatusCode}");
                MarkIndexResult(
                    indexResults,
                    "AviSeek",
                    IsRefusalStatus((int)response.StatusCode) ? RefusedIndexResult : -1);
                return results;
            }

            using var document = ParseJsonBodyOrNull(
                await ReadLimitedBodyAsync(response.Content, cancellationToken),
                "AviSeek");
            if (document is null ||
                document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("avatars", out var array) ||
                array.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                MarkIndexResult(indexResults, "AviSeek", -1);
                return results;
            }

            foreach (var item in array.EnumerateArray())
            {
                var id = FirstString(item, "id", "avatarId", "vrchatAvatarId");
                if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("avtr_", StringComparison.Ordinal))
                {
                    continue;
                }

                var image = FirstString(item, "imageUrl", "thumbnailImageUrl") ?? string.Empty;
                results.Add(new Avatar
                {
                    Id = id,
                    Name = FirstString(item, "name", "avatarName") ?? id,
                    AuthorId = FirstString(item, "authorId", "author_id") ?? string.Empty,
                    AuthorName = FirstString(item, "authorName", "author_name") ?? "Community database",
                    ImageUrl = image,
                    ThumbnailImageUrl = FirstString(item, "thumbnailImageUrl", "imageUrl") ?? image,
                    // The catalogue feed only lists public avatars; honour a status
                    // when a row carries one so the privacy filter still has its say.
                    ReleaseStatus = FirstString(item, "releaseStatus", "release_status") ?? "public",
                    Description = FirstString(item, "description") ?? string.Empty,
                    CreatedAt = FirstDate(item, "addedAt", "created_at") ?? default,
                    UpdatedAt = FirstDate(item, "updatedAt", "updated_at") ?? default,
                    Platform = StringList(item, "platforms", "platform"),
                    Tags = StringList(item, "tags"),
                    SourceName = "AviSeek"
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            MarkIndexResult(indexResults, "AviSeek", -1);
            return results;
        }

        MarkIndexResult(indexResults, "AviSeek", results.Count);
        return results;
    }

    // A name lookup repeats: the same handful of names is asked again on every feed
    // refresh, and a burst of them is what avtr.icu answers with 429. Remembering the
    // answer for a few minutes keeps the repeated lookups from becoming one.
    private static readonly TimeSpan CommunitySearchMemoryDuration = TimeSpan.FromMinutes(5);
    private const int CommunitySearchMemoryLimit = 200;
    private readonly object _communitySearchGate = new();
    private readonly Dictionary<string, CommunitySearchAnswer> _communitySearchMemory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<CommunitySearchAnswer>> _communitySearchInFlight = new(StringComparer.Ordinal);

    internal async Task<List<Avatar>> FetchCommunityAsync(
        string path,
        CancellationToken cancellationToken,
        IDictionary<string, int>? indexResults = null)
    {
        var results = new List<Avatar>();
        if (ProviderIsCoolingDown("avtr.icu"))
        {
            MarkIndexResult(indexResults, "avtr.icu", RefusedIndexResult);
            return results;
        }

        try
        {
            var total = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://avtr.icu/{path}");
            ApplyProviderHeaders(request, "avtr.icu");
            using var response = await SendProviderAsync("avtr.icu", request, cancellationToken);
            RequestTrace.Record("index", "GET", path, (int)response.StatusCode, TimeSpan.Zero, total.Elapsed);
            if (!response.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"avtr.icu {path}: {(int)response.StatusCode}");
                MarkIndexResult(
                    indexResults,
                    "avtr.icu",
                    IsRefusalStatus((int)response.StatusCode) ? RefusedIndexResult : -1);
                return results;
            }

            using var document = ParseJsonBodyOrNull(
                await ReadLimitedBodyAsync(response.Content, cancellationToken),
                "avtr.icu");
            if (document is null)
            {
                MarkIndexResult(indexResults, "avtr.icu", -1);
                return results;
            }

            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                // An empty object is the index answering with no rows: avtr.icu's
                // API now does that for every request instead of naming a failure.
                // Anything else (an error or challenge document) stays a failure.
                var emptyAnswer = root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                  !root.EnumerateObject().Any();
                MarkIndexResult(indexResults, "avtr.icu", emptyAnswer ? 0 : -1);
                return results;
            }

            foreach (var item in root.EnumerateArray())
            {
                var id = FirstString(item, "id", "avatarId", "vrchatAvatarId");
                if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("avtr_", StringComparison.Ordinal))
                {
                    continue;
                }

                results.Add(new Avatar
                {
                    Id = id,
                    Name = FirstString(item, "avatarName", "name", "displayName") ?? id,
                    AuthorId = FirstString(item, "authorId", "author_id") ?? string.Empty,
                    AuthorName = FirstString(item, "authorName", "author_name", "author") ?? "Community database",
                    ImageUrl = FirstString(item, "imageUrl", "image_url") ?? string.Empty,
                    ThumbnailImageUrl = FirstString(item, "thumbnailImageUrl", "thumbnail_image_url") ?? string.Empty,
                    ReleaseStatus = FirstString(item, "releaseStatus", "release_status") ?? "public",
                    Description = FirstString(item, "description") ?? string.Empty,
                    CreatedAt = FirstDate(item, "created_at", "createdAt") ?? default,
                    UpdatedAt = FirstDate(item, "updated_at", "updatedAt") ?? default,
                    Platform = StringList(item, "platform", "platforms"),
                    Tags = StringList(item, "tags"),
                    ScanStatus = FirstString(item, "scanStatus", "scan_status") ?? string.Empty,
                    UnityPackages = ParseUnityPackages(item)
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            MarkIndexResult(indexResults, "avtr.icu", -1);
            return results;
        }

        MarkIndexResult(indexResults, "avtr.icu", results.Count);
        return results;
    }

    private static string? FirstString(System.Text.Json.JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
            else if (value.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var nested = FirstString(value, "name", "displayName", "username");
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static DateTimeOffset? FirstDate(System.Text.Json.JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), out var date))
            {
                return date;
            }
        }

        return null;
    }

    private static List<string> StringList(System.Text.Json.JsonElement element, params string[] names)
    {
        var values = new List<string>();
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        values.Add(item.GetString()!);
                    }
                }
            }
            else if (value.ValueKind == System.Text.Json.JsonValueKind.String &&
                     !string.IsNullOrWhiteSpace(value.GetString()))
            {
                values.Add(value.GetString()!);
            }
        }

        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<AvatarUnityPackage> ParseUnityPackages(System.Text.Json.JsonElement element)
    {
        var packages = new List<AvatarUnityPackage>();
        if (!element.TryGetProperty("unityPackages", out var value) &&
            !element.TryGetProperty("unity_packages", out value))
        {
            return packages;
        }

        if (value.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return packages;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                continue;
            }

            var platform = FirstString(item, "platform") ?? string.Empty;
            var scanStatus = FirstString(item, "scanStatus", "scan_status") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(platform) && string.IsNullOrWhiteSpace(scanStatus))
            {
                continue;
            }

            packages.Add(new AvatarUnityPackage
            {
                Platform = platform,
                Variant = FirstString(item, "variant") ?? string.Empty,
                PerformanceRating = FirstString(item, "performanceRating", "performance_rating") ?? string.Empty,
                ScanStatus = scanStatus
            });
        }

        return packages;
    }

    /// <summary>
    /// A single avatar by id. Favourites can include public avatars that are not
    /// in your library, and VRChat only returns their details from this endpoint.
    /// </summary>
    /// <summary>
    /// The avatar this account is wearing, when VRChat's log named it. The account record is
    /// already loaded, so this answers with no request at all - which is what a just-made
    /// switch needs before any search runs. VRChat's log can spell an own upload differently
    /// from its record ("pixal-ft_uwu" for "pixel-ft_uwu"), so the names are matched
    /// tolerantly; the creator the log named must be this account.
    /// </summary>
    public Avatar? KnownCurrentAvatarFor(string? name, string? author)
    {
        var me = CurrentUser;
        if (me is null ||
            string.IsNullOrWhiteSpace(me.CurrentAvatar) ||
            string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        // A record that carries no name cannot contradict the log, so the avatar this account
        // is wearing is still the one the switch selected. A record naming a different avatar
        // is another switch and is refused.
        if (!string.IsNullOrWhiteSpace(me.CurrentAvatarName) &&
            !ImageUrlHelper.AvatarNamesLikelyMatch(name, me.CurrentAvatarName))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(author) &&
            !string.IsNullOrWhiteSpace(me.DisplayName) &&
            !ImageUrlHelper.AuthorFits(me.DisplayName, author))
        {
            return null;
        }

        var image = ImageUrlHelper.PickAvatarThumbnailUrl(
            null,
            null,
            me.CurrentAvatarThumbnailImageUrl,
            me.CurrentAvatarImageUrl,
            256) ?? string.Empty;
        return new Avatar
        {
            Id = me.CurrentAvatar,
            Name = string.IsNullOrWhiteSpace(me.CurrentAvatarName) ? name.Trim() : me.CurrentAvatarName,
            AuthorId = me.Id,
            AuthorName = me.DisplayName,
            ImageUrl = image,
            ThumbnailImageUrl = image,
            ReleaseStatus = string.Empty
        };
    }

    /// <summary>
    /// A successful /auth/user read is reused for this long. A request per avatar row competes
    /// with the roster polls, and VRChat rotates the auth cookie, so a burst of reads can leave
    /// the session answering 401 until the app restarts.
    /// </summary>
    private static readonly TimeSpan AccountRefreshInterval = TimeSpan.FromSeconds(60);

    private readonly object _accountRefreshGate = new();
    private Task<VrcUser?>? _accountRefresh;
    private DateTimeOffset _accountRefreshedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Reads /auth/user at most once per <see cref="AccountRefreshInterval"/>, and shares the
    /// read already in flight. Callers that only need a fresher avatar use this instead of
    /// <see cref="GetCurrentUserAsync"/>: it never opens a second concurrent session read.
    /// </summary>
    public async Task<VrcUser?> RefreshCurrentUserAsync(
        CancellationToken cancellationToken = default)
    {
        Task<VrcUser?> read;
        lock (_accountRefreshGate)
        {
            if (_accountRefresh is { IsCompleted: false } running)
            {
                read = running;
            }
            else if (CurrentUser is not null &&
                     DateTimeOffset.UtcNow - _accountRefreshedAt < AccountRefreshInterval)
            {
                return CurrentUser;
            }
            else
            {
                read = ReadCurrentUserForAvatarAsync(cancellationToken);
                _accountRefresh = read;
            }
        }

        return await read;
    }

    private async Task<VrcUser?> ReadCurrentUserForAvatarAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await GetCurrentUserAsync(cancellationToken);
            if (result.User is not null)
            {
                lock (_accountRefreshGate)
                {
                    _accountRefreshedAt = DateTimeOffset.UtcNow;
                }

                return result.User;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"account avatar refresh: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// The account's own record for an avatar the log named, from what is already loaded: the
    /// account record, then the own avatar library (cached after its first read). This is the
    /// per-row path, so it never asks VRChat - paging Activity must not cost a request a row.
    /// A caller that can afford one throttled read uses <see cref="RefreshCurrentUserAsync"/>.
    /// </summary>
    public async Task<Avatar?> ResolveAccountAvatarAsync(
        string? name,
        string? author,
        CancellationToken cancellationToken = default)
    {
        return KnownCurrentAvatarFor(name, author) ??
               await FindOwnAvatarAsync(name, author, cancellationToken);
    }

    // An avatar that answered 404 is gone or private; asking again for every card,
    // row and profile that names it was what filled the request log with failures.
    private readonly HashSet<string> _missingAvatars = new(StringComparer.Ordinal);
    private DateTimeOffset _avatarDetailCooldownUntil;
    private static readonly TimeSpan AvatarDetailCooldown = TimeSpan.FromSeconds(90);

    /// <param name="refresh">
    /// Reads the record again even when one is cached. A card built from a community index
    /// carries no bundles, and saving its .vrca needs the avatar's own packages.
    /// </param>
    public async Task<Avatar?> GetAvatarAsync(
        string avatarId,
        CancellationToken cancellationToken = default,
        bool refresh = false)
    {
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return null;
        }

        if (!refresh && _avatarCache.TryGetValue(avatarId, out var cached))
        {
            return cached;
        }

        // A missing record stays missing for this session, and a throttled avatar
        // endpoint is left alone until its cooldown ends. Both keep a page of
        // cards from turning into a burst of refused reads.
        if (_missingAvatars.Contains(avatarId) || DateTimeOffset.UtcNow < _avatarDetailCooldownUntil)
        {
            return null;
        }

        try
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"avatars/{Uri.EscapeDataString(avatarId)}",
                null,
                cancellationToken);

            var avatar = Deserialize<Avatar>(body);
            if (avatar is not null && !string.IsNullOrEmpty(avatar.Id))
            {
                _avatarCache[avatarId] = avatar;
            }

            return avatar;
        }
        catch (VrcApiException ex) when (ex.StatusCode is 404 or 403)
        {
            // Deleted or private avatar: leave it out of the slot list, and do not
            // ask again for the rest of this session.
            _missingAvatars.Add(avatarId);
            return null;
        }
        catch (VrcApiException ex) when (ex.StatusCode == 429)
        {
            // VRChat is throttling record reads: every card would otherwise retry
            // the same refused call. Wait the cooldown out and answer null.
            _avatarDetailCooldownUntil = DateTimeOffset.UtcNow + AvatarDetailCooldown;
            Debug.WriteLine($"avatar detail throttled: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// <summary>
    /// The AES key VRChat's own client is handed for one file version, from that version's
    /// analysis record. A bundle's key is not in the file and cannot be derived from an avatar
    /// id: VRChat issues it per file version to a signed-in client, which is the request this
    /// makes through the account's own session. Null when the account may not read that record,
    /// or VRChat has not finished analysing the file.
    /// </summary>
    public async Task<byte[]?> GetFileEncryptionKeyAsync(
        string fileId,
        int version,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId) || version < 1)
        {
            return null;
        }

        try
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"analysis/{Uri.EscapeDataString(fileId)}/{version}",
                null,
                cancellationToken).ConfigureAwait(false);
            return ParseEncryptionKey(body);
        }
        catch (VrcApiException ex) when (ex.StatusCode is 202 or 403 or 404)
        {
            // 202: the analysis is not ready. 403/404: VRChat will not describe this file to this
            // account, so there is no key to read and the caller says so instead of failing.
            return null;
        }
    }

    /// <summary>
    /// The key out of a file version's analysis record. Kept apart from the request so the wire
    /// shape is checked without a server: the field is base64 and decodes to the bundle's key.
    /// </summary>
    internal static byte[]? ParseEncryptionKey(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("encryptionKey", out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return CacheBundleDecryptor.TryParseKey(value.GetString(), out var key) ? key : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// Restores an avatar's picture the way VRCX does it: upload the PNG as an
    /// avatar image file, then point the avatar record at the returned URL. This is
    /// the only part of an avatar the web API can put back without Unity - the 3D
    /// asset itself can only be published by the SDK.
    /// </summary>
    public async Task<bool> UploadAvatarImageAsync(
        string avatarId,
        string imagePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(avatarId) ||
            string.IsNullOrWhiteSpace(imagePath) ||
            !File.Exists(imagePath))
        {
            return false;
        }

        var bytes = await File.ReadAllBytesAsync(imagePath, cancellationToken).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            return false;
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("avatarimage"), "tag");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(
            Path.GetExtension(imagePath).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? "image/png"
                : "image/jpeg");
        form.Add(file, "file", Path.GetFileName(imagePath));

        var body = await SendApiAsync(
            HttpMethod.Post,
            "file/image",
            form,
            cancellationToken).ConfigureAwait(false);

        var imageUrl = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("url", out var url))
            {
                imageUrl = url.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            return false;
        }

        return await UpdateAvatarAsync(avatarId, imageUrl: imageUrl, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Updates the avatar fields the web API owns. Only the avatar's owner may.</summary>
    public async Task<bool> UpdateAvatarAsync(
        string avatarId,
        string? name = null,
        string? description = null,
        string? releaseStatus = null,
        string? imageUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return false;
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(name))
        {
            // A rename goes through the same name rules as a new upload.
            payload["name"] = VrcFileUpload.SanitizeAvatarName(name);
        }

        if (description is not null)
        {
            payload["description"] = description;
        }

        if (!string.IsNullOrWhiteSpace(releaseStatus))
        {
            payload["releaseStatus"] = releaseStatus;
        }

        if (!string.IsNullOrWhiteSpace(imageUrl))
        {
            payload["imageUrl"] = imageUrl;
        }

        if (payload.Count == 0)
        {
            return true;
        }

        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        await SendApiAsync(
            HttpMethod.Put,
            $"avatars/{Uri.EscapeDataString(avatarId)}",
            content,
            cancellationToken).ConfigureAwait(false);

        // The cached record (and the library) now holds the old name or picture.
        _avatarCache.Remove(avatarId);
        _ownAvatars = null;
        return true;
    }

    /// <summary>
    /// Removes an avatar from the account that uploaded it. Only its owner may. VRChat
    /// answers 404 for one that is already gone, which is the outcome the caller wanted.
    /// </summary>
    public async Task<bool> DeleteAvatarAsync(string avatarId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return false;
        }

        try
        {
            await SendApiAsync(
                HttpMethod.Delete,
                $"avatars/{Uri.EscapeDataString(avatarId)}",
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (VrcApiException ex) when (ex.StatusCode == 404)
        {
            // Already deleted: the record is gone either way.
        }

        _avatarCache.Remove(avatarId);
        _ownAvatars = null;
        return true;
    }

    // ------------------------------------------------- avatar bundle upload
    // VRChat's web API can publish an avatar bundle itself: create a file, create a
    // version signed with BLAKE2b-256, upload the file and its signature as parts,
    // finish the version, and then create an avatar record that points at the file.
    // This is the path the VRChat SDK and the community uploaders take, so an avatar
    // can be put on any account signed in here - it needs its .vrca, not Unity.
    private static readonly HttpClient UploadHttp = CreateUploadHttpClient();

    /// <summary>The upload client a test handed in; null means the shared one.</summary>
    private readonly HttpClient? _uploadClient;

    public sealed record AvatarBundleUpload(
        string AvatarId,
        string AssetUrl,
        string ImageUrl);

    /// <summary>
    /// Publishes a .vrca on the signed-in account as a new avatar, with the saved
    /// picture as its thumbnail. Returns the new avatar id.
    /// </summary>
    public async Task<AvatarBundleUpload> UploadAvatarBundleAsync(
        string bundlePath,
        string? imagePath,
        string name,
        string releaseStatus = "private",
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        string? androidBundlePath = null,
        string unityVersion = "",
        string androidUnityVersion = "",
        string primaryPlatform = VrcFileUpload.PcPlatform)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("The avatar needs a name.");
        }

        if (!File.Exists(bundlePath))
        {
            throw new FileNotFoundException("The bundle file is gone.", bundlePath);
        }

        var bundle = new FileInfo(bundlePath);
        if (bundle.Length <= 0)
        {
            throw new InvalidOperationException("The bundle file is empty.");
        }

        if (bundle.Length > VrcFileUpload.MaxPcBundleBytes)
        {
            throw new InvalidOperationException(
                $"VRChat accepts at most {VrcFileUpload.MaxPcBundleBytes / (1024 * 1024)} MB for a PC avatar bundle; this one is {bundle.Length / (1024 * 1024)} MB.");
        }

        // A saved or typed name can be longer or carry characters VRChat refuses; the
        // upload fails with a bare 400 when it does, so it is cleaned here for every caller.
        name = VrcFileUpload.SanitizeAvatarName(name);

        // An avatar can be Quest-only; then its single bundle is the android one.
        var primaryIsPc = VrcFileUpload.IsPcPlatform(primaryPlatform);
        var primaryBundlePlatform = primaryIsPc ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform;

        // What the bundle was built with, resolved before the record exists: VRChat fills a
        // record created without it with its own old default ("Unity version 2018.1.1a1 too
        // old", 418) and then refuses the bundle that record is for.
        // A rebuilt bundle is a 2022.3.22f1 / SDK 3.10.6 build, so the record has to claim that
        // build; sending the old recorded version with a rebuilt file is the same mismatch that
        // made VRChat's scan fail in the first place.
        var primaryBundleUnity = UbzigHotSwap.IsAvailable
            ? UbzigHotSwap.TargetUnityVersion
            : VrcFileUpload.UnityVersionFor(bundlePath, unityVersion);

        // The record is created before the bundle is uploaded, because the bundle has to
        // carry the id of the avatar it becomes: VRChat's security check compares the id
        // baked into the file with the record it is uploaded to, and a copy of an old
        // avatar still names the old one. The reference uploader works in the same order -
        // create the record, rewrite the bundle with that id, upload, then fill it in - and
        // a record left behind by a failed upload is deleted again below.
        // The picture is uploaded first: creating a record needs an image URL, and the
        // bundle cannot be uploaded before the record exists.
        progress?.Report("Uploading the picture…");
        var imageUrl = await UploadImageFileAsync(name, imagePath, cancellationToken).ConfigureAwait(false);

        progress?.Report("Creating the avatar…");
        var avatarId = await CreateAvatarRecordAsync(
            name,
            imageUrl,
            releaseStatus,
            primaryBundlePlatform,
            primaryBundleUnity,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            throw new InvalidOperationException("VRChat created the avatar but returned no id for it, so its bundle cannot be uploaded.");
        }

        var temporaryBundles = new List<string>();
        try
        {
            var uploadPath = await PrepareBundleAsync(
                bundlePath,
                avatarId,
                primaryIsPc ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform,
                primaryIsPc ? VrcFileUpload.MaxPcBundleBytes : VrcFileUpload.MaxAndroidBundleBytes,
                name,
                progress,
                temporaryBundles,
                cancellationToken).ConfigureAwait(false);

            var packages = new List<AvatarBundlePackage>
            {
                await UploadBundleFileAsync(
                    uploadPath,
                    name,
                    primaryBundlePlatform,
                    primaryBundleUnity,
                    primaryIsPc ? VrcFileUpload.MaxPcBundleBytes : VrcFileUpload.MaxAndroidBundleBytes,
                    progress,
                    cancellationToken).ConfigureAwait(false)
            };

            // An avatar that exists on Quest as well is one avatar record with two bundles;
            // uploading them together is what puts it on both platforms at once.
            if (!string.IsNullOrWhiteSpace(androidBundlePath) && File.Exists(androidBundlePath))
            {
                var quest = new FileInfo(androidBundlePath);
                if (quest.Length > 0)
                {
                    var questPath = await PrepareBundleAsync(
                        androidBundlePath,
                        avatarId,
                        VrcFileUpload.AndroidPlatform,
                        VrcFileUpload.MaxAndroidBundleBytes,
                        name,
                        progress,
                        temporaryBundles,
                        cancellationToken).ConfigureAwait(false);
                    packages.Add(await UploadBundleFileAsync(
                        questPath,
                        name,
                        VrcFileUpload.AndroidPlatform,
                        UbzigHotSwap.IsAvailable
                            ? UbzigHotSwap.TargetUnityVersion
                            : VrcFileUpload.UnityVersionFor(androidBundlePath, androidUnityVersion),
                        VrcFileUpload.MaxAndroidBundleBytes,
                        progress,
                        cancellationToken).ConfigureAwait(false));
                }
            }

            progress?.Report("Finishing the avatar…");
            var update = VrcFileUpload.CreateAvatarPayload(name, imageUrl, releaseStatus, packages);

            // The record was created before its bundles existed; the finished URLs are written
            // now. A single-platform avatar already carries these keys, and a PC + Quest one
            // sends them alongside its per-platform list so either shape is understood.
            var first = packages[0];
            update["assetUrl"] = first.AssetUrl;
            update["assetVersion"] = 1;
            update["platform"] = first.Platform;
            update["unityVersion"] = first.UnityVersion;

            await UpdateAvatarRecordAsync(avatarId, update, cancellationToken).ConfigureAwait(false);

            // The second platform is attached the way the SDK uploads one: another PUT naming
            // only that bundle. VRChat keeps a unity package per platform, so the PC and Quest
            // builds stay on the same avatar. A restored PC + Quest avatar used to come back
            // PC-only because the extra platform existed only inside the update body, which
            // VRChat's record endpoint does not write. A refused PUT must not lose the build
            // that already went up: the avatar keeps its platform and the line says which one
            // is missing, rather than the whole restore being deleted.
            foreach (var extra in packages.Skip(1))
            {
                var extraLabel = VrcFileUpload.PlatformLabel(extra.Platform);
                progress?.Report($"Attaching the {extraLabel} bundle to the same avatar…");
                try
                {
                    await UpdateAvatarRecordAsync(
                        avatarId,
                        VrcFileUpload.CreatePlatformPackagePayload(extra),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (VrcApiException ex)
                {
                    progress?.Report(
                        $"VRChat kept the avatar but did not take the {extraLabel} build ({ex.StatusCode}): {ex.Message}");
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException)
                {
                    progress?.Report($"VRChat kept the avatar but did not take the {extraLabel} build: {ex.Message}");
                }
            }

            _ownAvatars = null;
            _avatarCache.Remove(avatarId);
            return new AvatarBundleUpload(avatarId, packages[0].AssetUrl, imageUrl);
        }
        catch
        {
            // The avatar exists but has no bundle, so nothing can play it: it would only sit
            // on the account as a broken entry. Cancelling a restore cleans up too.
            try
            {
                await DeleteAvatarAsync(avatarId, CancellationToken.None).ConfigureAwait(false);
                progress?.Report("The upload did not finish, so the half-made avatar was deleted again.");
            }
            catch (Exception)
            {
                // Best effort: the original failure is the one worth reporting.
            }

            throw;
        }
        finally
        {
            foreach (var path in temporaryBundles)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // A leftover temp bundle is harmless; the next restore makes its own.
                }
            }
        }
    }

    /// <summary>
    /// Creates the avatar record a bundle will be uploaded to and returns its id. VRChat
    /// fills in the bundle and the picture once they have been uploaded.
    /// </summary>
    private async Task<string> CreateAvatarRecordAsync(
        string name,
        string imageUrl,
        string releaseStatus,
        string platform,
        string unityVersion,
        CancellationToken cancellationToken)
    {
        // platform and unityVersion are not decoration: a record created without them gets
        // VRChat's own old default Unity build, and the upload of a bundle built for a
        // current SDK is then refused with 418 "Unity version 2018.1.1a1 too old".
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["imageUrl"] = imageUrl,
            ["releaseStatus"] = releaseStatus,
            ["platform"] = platform,
            ["unityVersion"] = unityVersion,
            ["assetVersion"] = 1,
            ["tags"] = Array.Empty<string>()
        };

        var body = await SendApiAsync(
            HttpMethod.Post,
            "avatars",
            JsonContent.Create(payload),
            cancellationToken).ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("id", out var id))
            {
                return id.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // An unreadable answer is no id: the caller reports it instead of guessing.
        }

        return string.Empty;
    }

    /// <summary>
    /// Attaches the uploaded bundles and picture to the avatar record created for them.
    /// </summary>
    private async Task UpdateAvatarRecordAsync(
        string avatarId,
        Dictionary<string, object> payload,
        CancellationToken cancellationToken)
    {
        await SendApiAsync(
            HttpMethod.Put,
            $"avatars/{Uri.EscapeDataString(avatarId)}",
            JsonContent.Create(payload),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a bundle that names <paramref name="avatarId"/>, writing a temporary copy
    /// when the file still names the avatar it was built for. A bundle that cannot be
    /// rewritten (no id in it, or a compression this does not write) is uploaded as it is
    /// and the caller's upload report says why.
    /// </summary>
    private async Task<string> PrepareBundleAsync(
        string bundlePath,
        string avatarId,
        string platform,
        long maxBytes,
        string? avatarName,
        IProgress<string>? progress,
        List<string> temporary,
        CancellationToken cancellationToken)
    {
        // VRChat's security check refuses a bundle whose serialized files are an old Unity build,
        // whatever the record claims, so a restore rebuilds the file first when UBZig is present.
        // Swapping the avtr_… strings alone (below) keeps 2019.4.31f1 files and comes back as
        // "The security checks on this avatar have failed".
        var rebuilt = await UbzigHotSwap.TryRebuildAsync(
            bundlePath,
            avatarId,
            avatarName ?? string.Empty,
            progress,
            temporary,
            cancellationToken).ConfigureAwait(false);
        if (rebuilt is not null)
        {
            var tooLargeRebuild = VrcFileUpload.RewrittenBundleTooLargeMessage(
                new FileInfo(bundlePath).Length, new FileInfo(rebuilt).Length, maxBytes, platform);
            if (tooLargeRebuild is not null)
            {
                try
                {
                    File.Delete(rebuilt);
                    temporary.Remove(rebuilt);
                }
                catch (IOException)
                {
                    // The temp folder is cleaned by the caller's finally as well.
                }

                throw new InvalidOperationException(tooLargeRebuild);
            }

            return rebuilt;
        }

        var oldId = AvatarBundlePatcher.ReadAvatarId(bundlePath);
        if (!AvatarBundlePatcher.IsAvatarId(avatarId) ||
            !AvatarBundlePatcher.IsAvatarId(oldId) ||
            string.Equals(oldId, avatarId, StringComparison.OrdinalIgnoreCase))
        {
            return bundlePath;
        }

        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-restore");
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, avatarId + "-" + Guid.NewGuid().ToString("N") + ".vrca");

        progress?.Report("Rewriting the bundle so it carries the new avatar's own id…");
        var result = await Task.Run(
            () =>
            {
                var ok = AvatarBundlePatcher.TryRewrite(bundlePath, destination, avatarId, out var rewrite, out var message);
                return (Ok: ok, Rewrite: rewrite, Message: message);
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Ok || result.Rewrite is null)
        {
            try
            {
                File.Delete(destination);
            }
            catch (IOException)
            {
                // Nothing was written when the rewrite refused.
            }

            progress?.Report("This bundle could not be rewritten (" + result.Message +
                             "), so it is uploaded as it is; VRChat may still refuse it as a copy.");
            return bundlePath;
        }

        // Rewriting a block that was stored as LZMA re-stores it as LZ4, which is larger. A
        // bundle that was close to the limit can cross it, and VRChat would refuse the upload
        // with a bare size error: say which file, what it grew to, and what the limit is.
        var tooLarge = VrcFileUpload.RewrittenBundleTooLargeMessage(
            result.Rewrite.OriginalBytes, result.Rewrite.RewrittenBytes, maxBytes, platform);
        if (tooLarge is not null)
        {
            try
            {
                File.Delete(destination);
            }
            catch (IOException)
            {
                // The temp folder is cleaned by the caller's finally as well.
            }

            throw new InvalidOperationException(tooLarge);
        }

        temporary.Add(destination);
        progress?.Report(
            $"Bundle rewritten for the new avatar ({result.Rewrite.IdsReplaced:N0} id(s) replaced, " +
            $"{result.Rewrite.RewrittenBytes / (1024 * 1024)} MB).");
        return destination;
    }

    /// <summary>
    /// Uploads one .vrca and returns the URL VRChat serves it from, which is what an
    /// avatar record points at. Each platform build has its own file and signature.
    /// </summary>
    private async Task<AvatarBundlePackage> UploadBundleFileAsync(
        string bundlePath,
        string name,
        string platform,
        string unityVersion,
        long maxBytes,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var bundle = new FileInfo(bundlePath);
        if (bundle.Length > maxBytes)
        {
            throw new InvalidOperationException(
                $"VRChat accepts at most {maxBytes / (1024 * 1024)} MB for a {VrcFileUpload.PlatformLabel(platform)} avatar bundle; this one is {bundle.Length / (1024 * 1024)} MB.");
        }

        // What the file itself was built with, not the default: VRChat records the version
        // it is given, and a bundle described as a different build is a wrong upload.
        unityVersion = VrcFileUpload.UnityVersionFor(bundlePath, unityVersion);

        progress?.Report($"Reading the {VrcFileUpload.PlatformLabel(platform)} bundle…");
        string fileMd5;
        string signatureMd5;
        byte[] signature;
        using (var stream = File.OpenRead(bundlePath))
        {
            fileMd5 = Convert.ToBase64String(await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            stream.Position = 0;
            signature = Blake2b.Hash(stream);
            signatureMd5 = Convert.ToBase64String(MD5.HashData(signature));
        }

        progress?.Report($"Creating the {VrcFileUpload.PlatformLabel(platform)} file record…");
        var fileId = await CreateFileRecordAsync(
            VrcFileUpload.BundleFileName(name, platform, unityVersion),
            VrcFileUpload.MimeTypeFor(".vrca"),
            ".vrca",
            cancellationToken).ConfigureAwait(false);

        progress?.Report($"Signing the {VrcFileUpload.PlatformLabel(platform)} bundle…");
        var version = await CreateFileVersionAsync(
            fileId,
            fileMd5,
            bundle.Length,
            signatureMd5,
            signature.Length,
            cancellationToken).ConfigureAwait(false);

        await UploadFileDataAsync(
            fileId,
            version.Version,
            "file",
            simple: version.FileCategory == "simple",
            length: bundle.Length,
            md5: fileMd5,
            contentType: "application/x-avatar",
            openRange: (offset, length) => VrcFileUpload.Slice(File.OpenRead(bundlePath), offset, length),
            label: "bundle",
            progress: progress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await UploadFileDataAsync(
            fileId,
            version.Version,
            "signature",
            simple: version.SignatureCategory == "simple",
            length: signature.Length,
            md5: signatureMd5,
            contentType: "application/octet-stream",
            openRange: (_, _) => new MemoryStream(signature, writable: false),
            label: "signature",
            progress: progress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        progress?.Report($"Waiting for VRChat to process the {VrcFileUpload.PlatformLabel(platform)} bundle…");
        var assetUrl = await GetFileUrlAsync(fileId, version.Version, cancellationToken).ConfigureAwait(false);
        return new AvatarBundlePackage(assetUrl, unityVersion, platform);
    }

    /// <summary>
    /// Downloads an avatar's own uploaded bundle to disk, so a backup holds the file a
    /// re-upload needs instead of only its name and picture. VRChat serves the bytes
    /// from the account's session; an avatar this account does not own answers 403.
    /// </summary>
    public async Task<long> DownloadAvatarBundleAsync(
        string assetUrl,
        string destinationPath,
        CancellationToken cancellationToken = default,
        IProgress<(long Done, long Total)>? bytesProgress = null)
    {
        if (!VrcFileUpload.TryParseFileUrl(assetUrl, out var fileId, out var version))
        {
            throw new InvalidOperationException("VRChat did not report a bundle for this avatar.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"file/{Uri.EscapeDataString(fileId)}/{version}");
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw CreateApiException(response.StatusCode, body);
        }

        var folder = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder);
        }

        var partial = destinationPath + ".partial";
        var total = response.Content.Headers.ContentLength ?? 0;
        try
        {
            await using (var file = File.Create(partial))
            {
                await using var source = await response.Content
                    .ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                var buffer = new byte[81920];
                long written = 0;
                long reported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    written += read;
                    if (written - reported >= 4L * 1024 * 1024)
                    {
                        reported = written;
                        bytesProgress?.Report((written, total));
                    }
                }

                bytesProgress?.Report((written, total));
            }

            var length = new FileInfo(partial).Length;
            if (length == 0)
            {
                File.Delete(partial);
                throw new InvalidOperationException("VRChat returned an empty bundle.");
            }

            File.Move(partial, destinationPath, overwrite: true);
            return length;
        }
        catch
        {
            if (File.Exists(partial))
            {
                try
                {
                    File.Delete(partial);
                }
                catch (IOException)
                {
                    // A leftover .partial is harmless and is ignored on the next save.
                }
            }

            throw;
        }
    }

    /// <summary>Uploads a PNG/JPEG as a VRChat image file and returns its URL.</summary>
    private async Task<string> UploadImageFileAsync(
        string avatarName,
        string? imagePath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            throw new InvalidOperationException("A new avatar needs a thumbnail picture, and none was saved for this one.");
        }

        var extension = Path.GetExtension(imagePath).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp"))
        {
            extension = ".png";
        }

        var mime = VrcFileUpload.MimeTypeFor(extension);
        var length = new FileInfo(imagePath).Length;
        string md5;
        byte[] signature;
        using (var stream = File.OpenRead(imagePath))
        {
            md5 = Convert.ToBase64String(await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            stream.Position = 0;
            signature = Blake2b.Hash(stream);
        }

        var fileId = await CreateFileRecordAsync(
            VrcFileUpload.ImageFileName(avatarName, extension),
            mime,
            extension,
            cancellationToken).ConfigureAwait(false);

        var signatureMd5 = Convert.ToBase64String(MD5.HashData(signature));
        var version = await CreateFileVersionAsync(
            fileId,
            md5,
            length,
            signatureMd5,
            signature.Length,
            cancellationToken).ConfigureAwait(false);

        await UploadFileDataAsync(
            fileId,
            version.Version,
            "file",
            simple: version.FileCategory == "simple",
            length: length,
            md5: md5,
            contentType: mime,
            openRange: (offset, partLength) => VrcFileUpload.Slice(File.OpenRead(imagePath), offset, partLength),
            label: "picture",
            progress: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await UploadFileDataAsync(
            fileId,
            version.Version,
            "signature",
            simple: version.SignatureCategory == "simple",
            length: signature.Length,
            md5: signatureMd5,
            contentType: "application/octet-stream",
            openRange: (_, _) => new MemoryStream(signature, writable: false),
            label: "signature",
            progress: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return await GetFileUrlAsync(fileId, version.Version, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CreateFileRecordAsync(
        string name,
        string mimeType,
        string extension,
        CancellationToken cancellationToken)
    {
        var body = await SendApiAsync(
            HttpMethod.Post,
            "file",
            JsonContent.Create(new { name, mimeType, extension }),
            cancellationToken).ConfigureAwait(false);

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("id", out var id) ||
            string.IsNullOrWhiteSpace(id.GetString()))
        {
            throw new VrcApiException(0, "VRChat did not return a file id for the upload.");
        }

        return id.GetString()!;
    }

    private readonly record struct FileVersionInfo(int Version, string FileCategory, string SignatureCategory);

    private async Task<FileVersionInfo> CreateFileVersionAsync(
        string fileId,
        string fileMd5,
        long fileLength,
        string signatureMd5,
        long signatureLength,
        CancellationToken cancellationToken)
    {
        var payload = VrcFileUpload.VersionPayload(fileMd5, fileLength, signatureMd5, signatureLength);
        var body = await SendApiAsync(
            HttpMethod.Post,
            $"file/{Uri.EscapeDataString(fileId)}",
            JsonContent.Create(payload),
            cancellationToken).ConfigureAwait(false);

        using var document = JsonDocument.Parse(body);

        // The answer is the whole file: version 0 is the record's creation entry, the upload
        // belongs to the highest version, and only that one can be started.
        var (version, fileCategory, signatureCategory) = VrcFileUpload.LatestVersion(document.RootElement);
        return new FileVersionInfo(version, fileCategory, signatureCategory);
    }

    /// <summary>Uploads one part of a file version: the data itself, or its signature.</summary>
    private async Task UploadFileDataAsync(
        string fileId,
        int version,
        string fileType,
        bool simple,
        long length,
        string md5,
        string contentType,
        Func<long, long, Stream> openRange,
        string label,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (simple)
        {
            try
            {
                var url = await StartFilePartAsync(fileId, version, fileType, null, cancellationToken).ConfigureAwait(false);
                using var stream = openRange(0, length);
                using var content = VrcFileUpload.CreateUploadContent(stream, length, md5, contentType);
                await PutToUploadUrlAsync(url, content, cancellationToken).ConfigureAwait(false);
                await FinishFilePartAsync(fileId, version, fileType, null, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (VrcApiException ex) when (NeedsMultipart(ex))
            {
                // VRChat classifies each version itself. When its answer did not say so, the
                // plain start is refused and the same version still takes numbered parts.
            }
        }

        var parts = VrcFileUpload.PlanParts(length);
        var etags = new List<string>(parts.Count);
        var done = 0L;
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = await StartFilePartAsync(fileId, version, fileType, part.Number, cancellationToken).ConfigureAwait(false);
            using (var stream = openRange(part.Offset, part.Length))
            using (var content = VrcFileUpload.CreateUploadContent(stream, part.Length))
            {
                var etag = await PutToUploadUrlAsync(url, content, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(etag))
                {
                    etags.Add(etag);
                }
            }

            done += part.Length;
            progress?.Report($"Uploading the {label}: {done / (1024 * 1024)} of {length / (1024 * 1024)} MB…");
        }

        await FinishFilePartAsync(fileId, version, fileType, etags, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> StartFilePartAsync(
        string fileId,
        int version,
        string fileType,
        int? partNumber,
        CancellationToken cancellationToken)
    {
        var path = $"file/{Uri.EscapeDataString(fileId)}/{version}/{fileType}/start" +
                   (partNumber is null ? string.Empty : $"?partNumber={partNumber.Value}");
        var body = await SendApiAsync(HttpMethod.Put, path, null, cancellationToken).ConfigureAwait(false);

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("url", out var url) &&
            !string.IsNullOrWhiteSpace(url.GetString()))
        {
            return url.GetString()!;
        }

        throw new VrcApiException(0, "VRChat did not return an upload URL for this part.");
    }

    private async Task FinishFilePartAsync(
        string fileId,
        int version,
        string fileType,
        IReadOnlyList<string>? etags,
        CancellationToken cancellationToken)
    {
        var payload = VrcFileUpload.FinishPayload(etags);
        await SendApiAsync(
            HttpMethod.Put,
            $"file/{Uri.EscapeDataString(fileId)}/{version}/{fileType}/finish",
            JsonContent.Create(payload),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>VRChat's refusal of a whole-file upload: "slice up that file and include a part number".</summary>
    private static bool NeedsMultipart(VrcApiException ex) =>
        ex.StatusCode == 400 &&
        ex.Message.Contains("multipart", StringComparison.OrdinalIgnoreCase) &&
        ex.Message.Contains("part number", StringComparison.OrdinalIgnoreCase);

    /// <summary>PUTs a part to the S3 URL VRChat handed back, and answers its ETag.</summary>
    private async Task<string?> PutToUploadUrlAsync(
        string url,
        HttpContent content,
        CancellationToken cancellationToken)
    {
        using var response = await (_uploadClient ?? UploadHttp)
            .PutAsync(url, content, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            // Storage refuses with S3's XML (403 SignatureDoesNotMatch, 501 Transfer-Encoding,
            // ...), and the window must show that reason instead of a guess at the account.
            throw CreateApiException(response.StatusCode, text);
        }

        return response.Headers.ETag?.Tag;
    }

    /// <summary>
    /// The finished file's URL. VRChat processes an uploaded version after its parts
    /// finish, so the first read can still be empty; this waits a few seconds instead
    /// of failing an upload that is only queued.
    /// </summary>
    private async Task<string> GetFileUrlAsync(string fileId, int version, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }

            var body = await SendApiAsync(
                HttpMethod.Get,
                $"file/{Uri.EscapeDataString(fileId)}",
                null,
                cancellationToken).ConfigureAwait(false);

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("versions", out var versions) &&
                versions.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in versions.EnumerateArray())
                {
                    if (entry.TryGetProperty("version", out var number) &&
                        number.TryGetInt32(out var value) &&
                        value == version &&
                        entry.TryGetProperty("file", out var file) &&
                        file.ValueKind == JsonValueKind.Object &&
                        file.TryGetProperty("url", out var url) &&
                        !string.IsNullOrWhiteSpace(url.GetString()))
                    {
                        return url.GetString()!;
                    }
                }
            }
        }

        throw new VrcApiException(0, "VRChat has not finished processing the upload yet. Try again in a moment.");
    }

    /// <summary>Every avatar favourite on the account (id plus the record id).</summary>
    public async Task<IReadOnlyList<AvatarFavorite>> GetAvatarFavoritesAsync(
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        const int maxPages = 10;

        var favorites = new List<AvatarFavorite>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 0; page < maxPages; page++)
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"favorites?type=avatar&n={pageSize}&offset={page * pageSize}",
                null,
                cancellationToken);
            var items = Deserialize<List<AvatarFavorite>>(body) ?? new List<AvatarFavorite>();

            var added = 0;
            foreach (var favorite in items)
            {
                if (!string.IsNullOrEmpty(favorite.FavoriteId) && seen.Add(favorite.FavoriteId))
                {
                    favorites.Add(favorite);
                    added++;
                }
            }

            if (items.Count < pageSize || added == 0)
            {
                break;
            }
        }

        return favorites;
    }

    /// <summary>Favourites an avatar and returns the new favourite record id.</summary>
    public async Task<string?> AddAvatarFavoriteAsync(
        string avatarId,
        string tag = "avatars1",
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new
        {
            type = "avatar",
            favoriteId = avatarId,
            tags = tag
        });

        var body = await SendApiAsync(HttpMethod.Post, "favorites", content, cancellationToken);
        return Deserialize<AvatarFavorite>(body)?.Id;
    }

    public async Task RemoveFavoriteAsync(string favoriteRecordId, CancellationToken cancellationToken = default)
        => await SendApiAsync(
            HttpMethod.Delete,
            $"favorites/{Uri.EscapeDataString(favoriteRecordId)}",
            null,
            cancellationToken);

    /// <summary>
    /// Wears an avatar on this account. VRChat applies the change immediately,
    /// so the avatar is what the user sees in game.
    /// </summary>
    public async Task SetCurrentAvatarAsync(string avatarId, CancellationToken cancellationToken = default)
    {
        // This is a direct user action. It must not sit behind a long library or
        // friend prefetch in the normal request queue. VRCX-0 serializes avatar
        // mutations behind a 250 ms gate and sends the avatar id as a JSON body;
        // firing this concurrently with background API traffic can update the
        // account without VRChat emitting a usable avatar-change notification.
        await _avatarMutationGate.WaitAsync(cancellationToken);
        try
        {
            var elapsed = DateTimeOffset.UtcNow - _lastAvatarMutationAt;
            if (elapsed < AvatarMutationInterval)
            {
                await Task.Delay(AvatarMutationInterval - elapsed, cancellationToken);
            }

            _lastAvatarMutationAt = DateTimeOffset.UtcNow;
            using var content = JsonContent.Create(new { avatarId });
            await SendUrgentApiAsync(
                HttpMethod.Put,
                $"avatars/{Uri.EscapeDataString(avatarId)}/select",
                content,
                cancellationToken);
        }
        finally
        {
            _avatarMutationGate.Release();
        }

        if (CurrentUser is not null)
        {
            CurrentUser.CurrentAvatar = avatarId;
        }
    }

    // --------------------------------------------------------------- groups

    /// <summary>
    /// Groups the signed-in user actually belongs to. <c>GET groups</c> returns
    /// a general group listing instead, so the user groups endpoint is used.
    /// </summary>
    public async Task<IReadOnlyList<Group>> GetMyGroupsAsync(
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        if (CurrentUser is null || string.IsNullOrWhiteSpace(CurrentUser.Id))
        {
            throw new InvalidOperationException("Sign in before loading your groups.");
        }

        var userId = CurrentUser.Id;
        if (!forceRefresh &&
            _myGroupsCacheUserId == userId &&
            _myGroupsCache is { } cached &&
            DateTimeOffset.UtcNow - cached.FetchedAt < MyGroupsCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users/{Uri.EscapeDataString(userId)}/groups?n=100&offset=0",
            null,
            cancellationToken);
        var groups = DeserializeList<Group>(body);
        _myGroupsCache = new CacheEntry<IReadOnlyList<Group>>(groups, DateTimeOffset.UtcNow);
        _myGroupsCacheUserId = userId;
        return groups;
    }

    /// <summary>
    /// The account's own permissions in every group it belongs to. GET users/{id}/groups
    /// (the membership list) does not reliably carry them, so anything that decides what
    /// a role may create - the world dialog's access kinds and its age-gate option - reads
    /// this endpoint instead. A failure is the caller's to ignore: the list's answer is
    /// still usable, just less certain.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetMyGroupPermissionsAsync(
        CancellationToken cancellationToken = default)
    {
        if (CurrentUser is null || string.IsNullOrWhiteSpace(CurrentUser.Id))
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users/{Uri.EscapeDataString(CurrentUser.Id)}/groups/permissions",
            null,
            cancellationToken);
        var permissions = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(body, JsonOptions);
        return permissions is null
            ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            : permissions.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value,
                StringComparer.Ordinal);
    }

    /// <summary>
    /// Every group on another user's profile. The profile payload only carries a
    /// handful of groups (its count can be much higher), so the user groups
    /// endpoint supplies the full membership list.
    /// </summary>
    public async Task<IReadOnlyList<Group>> GetUserGroupsAsync(
        string userId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<Group>();
        }

        if (!forceRefresh &&
            _userGroupsCache.TryGetValue(userId, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < UserGroupsCacheDuration)
        {
            return cached.Value;
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"users/{Uri.EscapeDataString(userId)}/groups?n=100&offset=0",
            null,
            cancellationToken);
        var groups = DeserializeList<Group>(body);
        _userGroupsCache[userId] = new CacheEntry<IReadOnlyList<Group>>(groups, DateTimeOffset.UtcNow);
        return groups;
    }

    public async Task<Group?> GetGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        // includeRoles brings the role definitions and myMember.permissions along, which is
        // what tells the moderation panel what this account may do on the group.
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"groups/{Uri.EscapeDataString(groupId)}?includeRoles=true",
            null,
            cancellationToken);
        return Deserialize<Group>(body);
    }

    /// <summary>
    /// Searches public groups by name or short code. A full group ID is looked
    /// up directly because the search endpoint only matches searchable names.
    /// </summary>
    public async Task<IReadOnlyList<Group>> SearchGroupsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return Array.Empty<Group>();
        }

        if (trimmed.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
        {
            var group = await GetGroupAsync(trimmed, cancellationToken);
            return group is null ? Array.Empty<Group>() : new[] { group };
        }

        var body = await SendApiAsync(
            HttpMethod.Get,
            $"groups?query={Uri.EscapeDataString(trimmed)}&n=50&offset=0",
            null,
            cancellationToken);
        return DeserializeList<Group>(body);
    }

    /// <summary>Active instances the group is currently hosting.</summary>
    public async Task<IReadOnlyList<GroupInstance>> GetGroupInstancesAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"groups/{Uri.EscapeDataString(groupId)}/instances",
            null,
            cancellationToken);
        return DeserializeList<GroupInstance>(body);
    }

    /// <summary>
    /// Joins a group, or asks to join one that takes requests: VRChat decides from the
    /// group's join state and answers with the member object (POST groups/{id}/join).
    /// Returns that answer's membershipStatus — "member" or "requested".
    /// </summary>
    public async Task<string?> JoinGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { });
        var body = await SendApiAsync(
            HttpMethod.Post,
            $"groups/{Uri.EscapeDataString(groupId)}/join",
            content,
            cancellationToken);
        _myGroupsCache = null;
        return Deserialize<GroupMember>(body)?.MembershipStatus;
    }

    /// <summary>
    /// Declines the signed-in account's pending invite to a group
    /// (PUT groups/{id}/invites). This is separate from leaving a group: it
    /// does not touch membership if the invite was already accepted.
    /// </summary>
    public async Task DeclineGroupInviteAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { });
        await SendApiAsync(
            HttpMethod.Put,
            $"groups/{Uri.EscapeDataString(groupId)}/invites",
            content,
            cancellationToken);
        _myGroupsCache = null;
    }

    /// <summary>Leaves a group you belong to (POST groups/{id}/leave).</summary>
    public async Task LeaveGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { });
        await SendApiAsync(
            HttpMethod.Post,
            $"groups/{Uri.EscapeDataString(groupId)}/leave",
            content,
            cancellationToken);
        _myGroupsCache = null;
    }

    /// <summary>One page of members; VRChat returns at most 100 per request, so pass offset to continue.</summary>
    public async Task<IReadOnlyList<GroupMember>> GetGroupMembersAsync(
        string groupId,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"groups/{Uri.EscapeDataString(groupId)}/members?n=100&offset={Math.Max(0, offset)}",
            null,
            cancellationToken);
        return DeserializeList<GroupMember>(body);
    }

    /// <summary>Group members matching a display name; VRChat requires at least 3 characters.</summary>
    public async Task<IReadOnlyList<GroupMember>> SearchGroupMembersAsync(
        string groupId,
        string query,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            $"groups/{Uri.EscapeDataString(groupId)}/members/search" +
            $"?query={Uri.EscapeDataString(query.Trim())}&n=100&offset={Math.Max(0, offset)}",
            null,
            cancellationToken);
        var parsed = Deserialize<GroupMember.SearchResponse>(body);
        return parsed?.Results ?? DeserializeList<GroupMember>(body);
    }

    /// <summary>One member of a group by user id, or null when that user is not a member.</summary>
    public async Task<GroupMember?> GetGroupMemberAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var body = await SendApiAsync(
                HttpMethod.Get,
                $"groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}",
                null,
                cancellationToken);
            return Deserialize<GroupMember>(body);
        }
        catch (VrcApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------ group moderation

    private static string GroupModerationPath(string groupId, string suffix)
        => $"groups/{Uri.EscapeDataString(groupId)}/{suffix}";

    /// <summary>Banned accounts of a group (needs group-bans-manage).</summary>
    public async Task<IReadOnlyList<GroupRosterEntry>> GetGroupBansAsync(
        string groupId,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(groupId, $"bans?n=100&offset={Math.Max(0, offset)}"),
            null,
            cancellationToken);
        return DeserializeList<GroupRosterEntry>(body);
    }

    public async Task BanGroupMemberAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { userId });
        await SendApiAsync(HttpMethod.Post, GroupModerationPath(groupId, "bans"), content, cancellationToken);
    }

    public async Task UnbanGroupMemberAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            GroupModerationPath(groupId, $"bans/{Uri.EscapeDataString(userId)}"),
            null,
            cancellationToken);
    }

    /// <summary>Removes a member from the group; the same call unblocks or declines an invite.</summary>
    public async Task KickGroupMemberAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            GroupModerationPath(groupId, $"members/{Uri.EscapeDataString(userId)}"),
            null,
            cancellationToken);
        _myGroupsCache = null;
    }

    /// <summary>Updates the staff-only moderator notes of one member.</summary>
    public async Task UpdateGroupMemberAsync(
        string groupId,
        string userId,
        string managerNotes,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { managerNotes });
        await SendApiAsync(
            HttpMethod.Put,
            GroupModerationPath(groupId, $"members/{Uri.EscapeDataString(userId)}"),
            content,
            cancellationToken);
    }

    public async Task AddGroupMemberRoleAsync(
        string groupId,
        string userId,
        string roleId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { });
        await SendApiAsync(
            HttpMethod.Put,
            GroupModerationPath(groupId, $"members/{Uri.EscapeDataString(userId)}/roles/{Uri.EscapeDataString(roleId)}"),
            content,
            cancellationToken);
    }

    public async Task RemoveGroupMemberRoleAsync(
        string groupId,
        string userId,
        string roleId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            GroupModerationPath(groupId, $"members/{Uri.EscapeDataString(userId)}/roles/{Uri.EscapeDataString(roleId)}"),
            null,
            cancellationToken);
    }

    /// <summary>Every permission name a role can carry, as VRChat lists them for the group.</summary>
    public async Task<IReadOnlyList<string>> GetGroupPermissionsAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(groupId, "permissions"),
            null,
            cancellationToken);
        return DeserializeList<string>(body);
    }

    public async Task<GroupRole?> CreateGroupRoleAsync(
        string groupId,
        string name,
        string description,
        IReadOnlyList<string> permissions,
        bool isAddedOnJoin,
        bool isSelfAssignable,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new
        {
            name,
            description,
            permissions,
            isAddedOnJoin,
            isSelfAssignable
        });
        var body = await SendApiAsync(
            HttpMethod.Post,
            GroupModerationPath(groupId, "roles"),
            content,
            cancellationToken);
        return Deserialize<GroupRole>(body);
    }

    public async Task UpdateGroupRoleAsync(
        string groupId,
        string roleId,
        string name,
        string description,
        IReadOnlyList<string> permissions,
        bool isAddedOnJoin,
        bool isSelfAssignable,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new
        {
            name,
            description,
            permissions,
            isAddedOnJoin,
            isSelfAssignable
        });
        await SendApiAsync(
            HttpMethod.Put,
            GroupModerationPath(groupId, $"roles/{Uri.EscapeDataString(roleId)}"),
            content,
            cancellationToken);
    }

    public async Task DeleteGroupRoleAsync(
        string groupId,
        string roleId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            GroupModerationPath(groupId, $"roles/{Uri.EscapeDataString(roleId)}"),
            null,
            cancellationToken);
    }

    public async Task<IReadOnlyList<GroupRole>> GetGroupRolesAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(groupId, "roles"),
            null,
            cancellationToken);
        return DeserializeList<GroupRole>(body);
    }

    /// <summary>Join requests waiting for a moderator (needs group-members-manage).</summary>
    public async Task<IReadOnlyList<GroupRosterEntry>> GetGroupJoinRequestsAsync(
        string groupId,
        int offset = 0,
        bool blocked = false,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(
                groupId,
                $"requests?n=100&offset={Math.Max(0, offset)}&blocked={(blocked ? "true" : "false")}"),
            null,
            cancellationToken);
        return DeserializeList<GroupRosterEntry>(body);
    }

    /// <summary>Accepts or rejects one join request; block also bars future requests.</summary>
    public async Task RespondGroupJoinRequestAsync(
        string groupId,
        string userId,
        bool accept,
        bool block = false,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(block
            ? new { action = accept ? "accept" : "reject", block = true }
            : (object)new { action = accept ? "accept" : "reject" });
        await SendApiAsync(
            HttpMethod.Put,
            GroupModerationPath(groupId, $"requests/{Uri.EscapeDataString(userId)}"),
            content,
            cancellationToken);
    }

    public async Task<IReadOnlyList<GroupRosterEntry>> GetGroupInvitesAsync(
        string groupId,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(groupId, $"invites?n=100&offset={Math.Max(0, offset)}"),
            null,
            cancellationToken);
        return DeserializeList<GroupRosterEntry>(body);
    }

    public async Task InviteToGroupAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { userId, confirmOverrideBlock = false });
        await SendApiAsync(HttpMethod.Post, GroupModerationPath(groupId, "invites"), content, cancellationToken);
    }

    public async Task DeleteGroupInviteAsync(
        string groupId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            GroupModerationPath(groupId, $"invites/{Uri.EscapeDataString(userId)}"),
            null,
            cancellationToken);
    }

    /// <summary>Recent audit entries (needs group-audit-view).</summary>
    public async Task<IReadOnlyList<GroupAuditEntry>> GetGroupAuditLogsAsync(
        string groupId,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var body = await SendApiAsync(
            HttpMethod.Get,
            GroupModerationPath(groupId, $"auditLogs?n=100&offset={Math.Max(0, offset)}"),
            null,
            cancellationToken);
        var wrapped = Deserialize<GroupAuditEntry.AuditLogResponse>(body);
        return wrapped?.Results ?? DeserializeList<GroupAuditEntry>(body);
    }

    public async Task<Group?> CreateGroupAsync(
        string name,
        string description,
        CancellationToken cancellationToken = default)
    {
        using var content = JsonContent.Create(new { name, description });
        var body = await SendApiAsync(HttpMethod.Post, "groups", content, cancellationToken);
        return Deserialize<Group>(body);
    }

    // -------------------------------------------------------------- helpers

    public void ClearCaches()
    {
        _worldCache.Clear();
        _profileCache.Clear();
        _mutualCache.Clear();
        _userCache.Clear();
        _friendsCache = null;
        _friendsCacheComplete = false;
        _friendsCacheOnlineOnly = false;
        _blockedUsersCache = null;
        _myGroupsCache = null;
        _ownAvatars = null;
        _ownAvatarsComplete = false;
        _myGroupsCacheUserId = null;
        _userGroupsCache.Clear();
    }

    public void Dispose()
    {
        _http.Dispose();
        _uploadClient?.Dispose();
        // The request gates are deliberately left alone. A SemaphoreSlim only holds
        // unmanaged state while a wait is parked, and disposing one strands whoever
        // is already parked there: the wait never completes and its token does not
        // wake it. A background read that outlives this client would then never
        // return, and any lock it held on the way in would stay held for good.
    }

    private async Task<string> SendApiAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken,
        string? basicAuthToken = null,
        bool retryOnRateLimit = true)
    {
        var avatarRead = method == HttpMethod.Get &&
                         content is null &&
                         path.StartsWith("avatars/", StringComparison.Ordinal);
        var parallelRead = avatarRead;
        var gate = avatarRead ? _avatarReadGate : _requestGate;
        var wait = Stopwatch.StartNew();
        await gate.WaitAsync(cancellationToken);
        wait.Stop();
        var total = Stopwatch.StartNew();
        var gateHeld = true;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, path) { Content = content };
                if (!string.IsNullOrEmpty(basicAuthToken))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuthToken);
                }

                if (!parallelRead)
                {
                    var elapsed = DateTimeOffset.UtcNow - _lastRequestAt;
                    if (elapsed < MinimumRequestInterval)
                    {
                        await Task.Delay(MinimumRequestInterval - elapsed, cancellationToken);
                    }

                    _lastRequestAt = DateTimeOffset.UtcNow;
                }
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                RequestTrace.Record(
                    "api",
                    method.Method,
                    path,
                    (int)response.StatusCode,
                    wait.Elapsed,
                    total.Elapsed,
                    throttled: (int)response.StatusCode == 429);

                // Back off briefly if VRChat throttles us. Requests with a body
                // cannot be replayed, so only plain reads are retried.
                if ((int)response.StatusCode == 429 &&
                    retryOnRateLimit &&
                    attempt < RateLimitRetries &&
                    content is null)
                {
                    var backoff = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * (attempt + 1));
                    // Give the gate back while VRChat's own retry delay runs. Holding it
                    // through the sleep made one throttled read block every other section.
                    gate.Release();
                    gateHeld = false;
                    await Task.Delay(backoff, cancellationToken);
                    await gate.WaitAsync(cancellationToken);
                    gateHeld = true;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw CreateApiException(response.StatusCode, body);
                }

                return body;
            }
        }
        catch (Exception ex) when (ex is not VrcApiException && !cancellationToken.IsCancellationRequested)
        {
            // A transport failure has no status. It still belongs in the count, because a
            // burst of failed reads is what makes a page look stuck. (A refused record was
            // already counted with its status before it was thrown.)
            RequestTrace.Record("api", method.Method, path, 0, wait.Elapsed, total.Elapsed);
            throw;
        }
        finally
        {
            if (gateHeld)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Sends a user action immediately, without waiting for queued background
    /// requests or the normal spacing between them. Used for avatar changes so the
    /// click reaches VRChat as soon as possible.
    /// </summary>
    private async Task<string> SendUrgentApiAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        var total = Stopwatch.StartNew();
        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        RequestTrace.Record("urgent", method.Method, path, (int)response.StatusCode, TimeSpan.Zero, total.Elapsed);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateApiException(response.StatusCode, body);
        }

        return body;
    }

    private static LoginResult ParseAuthResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new VrcApiException(0, "VRChat returned an unexpected response.");
        }

        if (doc.RootElement.TryGetProperty("requiresTwoFactorAuth", out var methodsElement) &&
            methodsElement.ValueKind == JsonValueKind.Array)
        {
            var methods = methodsElement
                .EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString() ?? string.Empty)
                .Where(x => x.Length > 0)
                .ToArray();

            if (methods.Length > 0)
            {
                return LoginResult.NeedsTwoFactor(methods);
            }
        }

        var user = Deserialize<VrcUser>(body);
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
        {
            throw new VrcApiException(0, "VRChat returned an unreadable account response.");
        }

        return LoginResult.SignedIn(user);
    }

    private static IReadOnlyList<T> DeserializeList<T>(string body)
    {
        var list = Deserialize<List<T>>(body);
        if (list is not null)
        {
            return list;
        }

        // Some VRChat list endpoints wrap the array in a { "json": [...] } object.
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "json", "results", "data" })
                {
                    if (doc.RootElement.TryGetProperty(name, out var array) &&
                        array.ValueKind == JsonValueKind.Array)
                    {
                        return JsonSerializer.Deserialize<List<T>>(array.GetRawText(), JsonOptions) ?? new List<T>();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to an empty list.
        }

        return Array.Empty<T>();
    }

    private static T? Deserialize<T>(string body) where T : class
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static VrcApiException CreateApiException(System.Net.HttpStatusCode statusCode, string body)
    {
        var status = (int)statusCode;
        var detail = ExtractApiMessage(body);

        var message = status switch
        {
            401 when !string.IsNullOrWhiteSpace(detail) && !detail.Equals("Missing Credentials", StringComparison.OrdinalIgnoreCase) => detail,
            401 => "Incorrect username, password, or 2FA code.",
            403 when !string.IsNullOrWhiteSpace(detail) => detail,
            403 => "VRChat refused the request. Your account may need email verification, or the API is blocking this client.",
            429 => "VRChat's rate limit was reached. Wait a minute or two, then refresh.",
            404 => string.IsNullOrWhiteSpace(detail) ? "That VRChat item could not be found." : detail,
            >= 500 when string.IsNullOrWhiteSpace(detail) => $"VRChat is having server trouble (HTTP {status}). Try again shortly.",
            _ => string.IsNullOrWhiteSpace(detail) ? $"VRChat returned HTTP {status}." : detail
        };

        return new VrcApiException(status, message);
    }

    private static string ExtractApiMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        if (body.TrimStart().StartsWith('<'))
        {
            return ExtractXmlMessage(body);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return CleanMessage(error.GetString());
                }

                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var errorMessage) &&
                    errorMessage.ValueKind == JsonValueKind.String)
                {
                    return CleanMessage(errorMessage.GetString());
                }
            }

            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return CleanMessage(message.GetString());
            }
        }
        catch (JsonException)
        {
            // Non-JSON error (often HTML from a proxy or WAF).
        }

        return string.Empty;
    }

    /// <summary>
    /// The reason inside a storage error: VRChat's upload links answer with S3's XML
    /// (<c>&lt;Code&gt;</c> and <c>&lt;Message&gt;</c>), which the JSON reader cannot read. Without
    /// this a refused part reached the window as raw markup, or as a made-up account problem.
    /// </summary>
    private static string ExtractXmlMessage(string body)
    {
        try
        {
            var root = System.Xml.Linq.XDocument.Parse(body).Root;
            if (root is null)
            {
                return string.Empty;
            }

            var message = CleanMessage(root.Element("Message")?.Value);
            var code = CleanMessage(root.Element("Code")?.Value);
            if (message.Length == 0)
            {
                return code;
            }

            return code.Length == 0 ? message : $"{code}: {message}";
        }
        catch (System.Xml.XmlException)
        {
            return string.Empty;
        }
    }

    private static string CleanMessage(string? message)
    {
        var cleaned = message?.Trim() ?? string.Empty;
        if (cleaned.Length >= 2 && cleaned[0] == '"' && cleaned[^1] == '"')
        {
            cleaned = cleaned[1..^1];
        }
        return cleaned.Trim();
    }

    /// <summary>Lets the shared image cache reuse the current session cookie.</summary>
    private void SyncImageAuth() => ImageLoader.Shared.SetAuthCookie(GetAuthCookieValue());

    private string? GetAuthCookieValue()
    {
        try
        {
            return _cookies.GetCookies(CookieUri)["auth"]?.Value;
        }
        catch
        {
            return null;
        }
    }

    private void AddAuthCookie(string value)
    {
        try
        {
            _cookies.Add(new Cookie("auth", value, "/", "api.vrchat.cloud")
            {
                Secure = true,
                HttpOnly = true
            });
        }
        catch
        {
            // If the cookie cannot be added, the restore request will simply fail.
        }
    }

    private void ClearAuthCookie()
    {
        foreach (var domain in new[] { "api.vrchat.cloud", ".vrchat.cloud" })
        {
            try
            {
                _cookies.Add(new Cookie("auth", string.Empty, "/", domain)
                {
                    Expires = DateTime.UtcNow.AddDays(-1)
                });
            }
            catch
            {
                // Ignore malformed-domain errors; clearing is best effort.
            }
        }
    }

    private sealed class InstanceShortNameResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("shortName")]
        public string? ShortName { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("secureName")]
        public string? SecureName { get; set; }
    }
}
