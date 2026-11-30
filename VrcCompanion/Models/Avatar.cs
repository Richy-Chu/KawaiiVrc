using System;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Serialization;
using VrcCompanion.Services;

namespace VrcCompanion.Models;

/// <summary>
/// Represents a VRChat avatar with metadata for avatar management.
/// </summary>
public sealed class Avatar : INotifyPropertyChanged
{
    private bool _isFavorite;
    private bool _isWearing;
    private bool _isLocalFavorite;
    private bool _isOwnedByCurrentUser;
    private string _pictureSource = string.Empty;
    private bool _isRecordPending;

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("authorId")]
    public string AuthorId { get; set; } = string.Empty;

    [JsonPropertyName("authorName")]
    public string AuthorName { get; set; } = string.Empty;

    [JsonPropertyName("imageUrl")]
    public string ImageUrl { get; set; } = string.Empty;

    [JsonPropertyName("thumbnailImageUrl")]
    public string ThumbnailImageUrl { get; set; } = string.Empty;

    /// <summary>
    /// Where the picture on this card came from - the player's own VRChat record, this
    /// account's saved avatar history, a public avatar index, the picture the row already
    /// had, or nowhere. VRChat does not report it; the app sets it when it builds the card,
    /// so a reader can tell a confirmed picture from a borrowed one at a glance. Not part of
    /// the API payload, so it is never serialized.
    /// </summary>
    [JsonIgnore]
    public string PictureSource
    {
        get => _pictureSource;
        set
        {
            if (string.Equals(_pictureSource, value, StringComparison.Ordinal))
            {
                return;
            }

            _pictureSource = value ?? string.Empty;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PictureSource)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPictureSource)));
        }
    }

    [JsonIgnore]
    public bool HasPictureSource => !string.IsNullOrWhiteSpace(PictureSource);

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    [JsonPropertyName("releaseStatus")]
    public string ReleaseStatus { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("unityPackages")]
    public List<AvatarUnityPackage> UnityPackages { get; set; } = new();

    [JsonPropertyName("favorite")]
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
            {
                return;
            }

            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAnyFavorite)));
        }
    }

    [JsonPropertyName("useCount")]
    public int UseCount { get; set; }

    [JsonPropertyName("assetUrl")]
    public string AssetUrl { get; set; } = string.Empty;

    [JsonPropertyName("assetUrlSecondary")]
    public string AssetUrlSecondary { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public List<string> Platform { get; set; } = new();

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("favorites")]
    public int FavoriteCount { get; set; }

    /// <summary>
    /// VRChat reports failed security checks on the uploaded bundle. Keep both
    /// the avatar-level alias some API responses use and the per-package value
    /// below, so a community row does not lose the state when its details merge.
    /// </summary>
    [JsonPropertyName("scanStatus")]
    public string ScanStatus { get; set; } = string.Empty;

    [JsonPropertyName("hasAvatarSecurityChecksFailed")]
    public bool HasAvatarSecurityChecksFailed { get; set; }

    [JsonPropertyName("hasSecurityChecksFailed")]
    public bool HasSecurityChecksFailedFromApi { get; set; }

    private string _bundleSaveNote = string.Empty;

    /// <summary>
    /// What the card's own save-bundle button last did. The status line lives in the page
    /// header, which is off-screen once the grid is scrolled, so the card says it too.
    /// </summary>
    [JsonIgnore]
    public string BundleSaveNote
    {
        get => _bundleSaveNote;
        set
        {
            var text = value ?? string.Empty;
            if (string.Equals(_bundleSaveNote, text, StringComparison.Ordinal))
            {
                return;
            }

            _bundleSaveNote = text;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BundleSaveNote)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBundleSaveNote)));
        }
    }

    [JsonIgnore]
    public bool HasBundleSaveNote => !string.IsNullOrWhiteSpace(BundleSaveNote);

    /// <summary>Saved by the app in its own unlimited Local slot, not by VRChat.</summary>
    [JsonIgnore]
    public bool IsLocalFavorite
    {
        get => _isLocalFavorite;
        set
        {
            if (_isLocalFavorite == value)
            {
                return;
            }

            _isLocalFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLocalFavorite)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAnyFavorite)));
        }
    }

    /// <summary>True for either a VRChat favourite or the app's Local slot.</summary>
    [JsonIgnore]
    public bool IsAnyFavorite => IsFavorite || IsLocalFavorite;

    /// <summary>
    /// Set by the view model when VRChat says the signed-in account created this
    /// avatar. Private avatars are wearable only by their owner, so this is what
    /// separates "my private avatar" from "someone else's private avatar".
    /// </summary>
    [JsonIgnore]
    public bool IsOwnedByCurrentUser
    {
        get => _isOwnedByCurrentUser;
        set
        {
            if (_isOwnedByCurrentUser == value)
            {
                return;
            }

            _isOwnedByCurrentUser = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOwnedByCurrentUser)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUse)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PrivacyHint)));
        }
    }

    /// <summary>Set by the view model from the account's current avatar id.</summary>
    [JsonIgnore]
    public bool IsWearing
    {
        get => _isWearing;
        set
        {
            if (_isWearing == value)
            {
                return;
            }

            _isWearing = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsWearing)));
        }
    }

    public string DescriptionText => string.IsNullOrWhiteSpace(Description)
        ? "No description provided."
        : Description.Trim();

    /// <summary>
    /// The card is still waiting for VRChat to answer for this avatar. It must not label the
    /// avatar private, public or unavailable while the lookup is running: the old placeholder
    /// claimed "Unavailable" for avatars that were simply not resolved yet.
    /// </summary>
    [JsonIgnore]
    public bool IsRecordPending
    {
        get => _isRecordPending;
        set
        {
            if (_isRecordPending == value)
            {
                return;
            }

            _isRecordPending = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    public string ReleaseStatusLabel => IsRecordPending
        ? "Checking VRChat…"
        : string.IsNullOrWhiteSpace(ReleaseStatus)
            ? "Unknown"
            : IsUnavailable
                ? "Unavailable"
                : ReleaseStatus.ToLowerInvariant() switch
                {
                    "public" => "Public",
                    "private" => "Private",
                    "hidden" => "Unlisted",
                    _ => char.ToUpperInvariant(ReleaseStatus[0]) + ReleaseStatus[1..]
                };

    /// <summary>One sentence naming who may find, see and wear this avatar.</summary>
    public string VisibilityText => IsRecordPending
        ? "VRChat has not answered for this avatar yet"
        : IsUnavailable
            ? "VRChat did not report this avatar's record"
            : ReleaseStatus.ToLowerInvariant() switch
            {
                "public" => "Public — anyone can find and wear it",
                "private" => IsOwnedByCurrentUser
                    ? "Private — this avatar is yours, so you can wear it"
                    : "Private — only its owner can wear it",
                "hidden" => "Unlisted — anyone with its link can wear it",
                _ => "VRChat did not report this avatar's visibility"
            };

    /// <summary>Which community index supplied this row (empty for VRChat itself).</summary>
    public string SourceName { get; set; } = string.Empty;

    public bool HasSourceName => !string.IsNullOrWhiteSpace(SourceName);

    /// <summary>Card caption naming the index the result came from.</summary>
    public string SourceLabel => HasSourceName ? $"via {SourceName}" : string.Empty;

    /// <summary>Private avatars can be viewed but only the owner can wear them.</summary>
    public bool IsPrivate => string.Equals(ReleaseStatus, "private", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// VRChat refuses to load, wear, or favourite an avatar whose server-side
    /// security checks failed. Treat that exactly like a private avatar in the
    /// UI so the action buttons are visibly disabled instead of failing later.
    /// </summary>
    public bool HasSecurityCheckFailed
        => HasAvatarSecurityChecksFailed ||
           HasSecurityChecksFailedFromApi ||
           string.Equals(ScanStatus, "failed", StringComparison.OrdinalIgnoreCase) ||
           UnityPackages.Any(package =>
               string.Equals(package.ScanStatus, "failed", StringComparison.OrdinalIgnoreCase));

    /// <summary>VRChat did not expose a record for this avatar, so its state is unverified.</summary>
    public bool IsUnavailable => string.Equals(ReleaseStatus, "unavailable", StringComparison.OrdinalIgnoreCase);

    /// <summary>Your own private avatars are usable; another user's private avatar is not.</summary>
    public bool CanUse => !IsRecordPending &&
                          (!IsPrivate || IsOwnedByCurrentUser) &&
                          !IsUnavailable &&
                          !HasSecurityCheckFailed &&
                          !string.IsNullOrWhiteSpace(Id);

    /// <summary>Explains why the wear/favourite actions are disabled.</summary>
    public string UseHint => HasSecurityCheckFailed ? SecurityCheckFailedHint : PrivacyHint;

    public string PrivacyHint => IsUnavailable
        ? "This avatar's record is unavailable — it may be private, deleted, or blocked by VRChat"
        : IsPrivate
            ? IsOwnedByCurrentUser
                ? "Private — this avatar is yours, so you can wear it"
                : "Private — only the owner can wear it"
            : string.Empty;

    public bool ShowPrivacyHint => !IsRecordPending && (IsPrivate || IsUnavailable);

    /// <summary>The picture is covered by "VIEW ONLY" only when the answer is known.</summary>
    public bool ShowViewOnly => !CanUse && !IsRecordPending;

    public string SecurityCheckFailedHint => HasSecurityCheckFailed
        ? "Security checks failed — VRChat will not load, wear, or favourite this avatar"
        : string.Empty;

    /// <summary>Short chip text shown on search cards: PUBLIC / PRIVATE / etc.</summary>
    public string ReleaseStatusBadge => IsRecordPending
        ? "CHECKING"
        : string.IsNullOrWhiteSpace(ReleaseStatus)
            ? "UNKNOWN"
            : string.Equals(ReleaseStatus, "hidden", StringComparison.OrdinalIgnoreCase)
                ? "UNLISTED"
                : ReleaseStatus.ToUpperInvariant();

    /// <summary>The card names its creator, or says VRChat did not report one.</summary>
    public bool HasAuthorName => !string.IsNullOrWhiteSpace(AuthorName);

    public string AuthorText => HasAuthorName ? $"by {AuthorName.Trim()}" : "Creator not reported";

    /// <summary>True when the card has a picture URL to draw (it may still fail to load).</summary>
    public bool HasPicture => !string.IsNullOrWhiteSpace(DisplayImageUrl);

    /// <summary>A large initial stands in for a missing picture instead of an empty box.</summary>
    public string Monogram
    {
        get
        {
            var name = DisplayName.Trim();
            if (name.Length == 0)
            {
                return "?";
            }

            // Take the first text element, not the first UTF-16 unit: avatar names often
            // start with an emoji, and half a surrogate pair draws a broken glyph.
            return System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant();
        }
    }

    /// <summary>
    /// VRChat's performance rating for every platform bundle it actually exposes, in the
    /// same PC / Quest / iOS order its own details page uses. An impostor bundle is not an
    /// upload, and a platform with no bundle is reported as not available.
    /// </summary>
    public IReadOnlyList<string> PerformanceLabels
    {
        get
        {
            var ratings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in UnityPackages.Where(package => !package.IsImpostor))
            {
                var platform = PlatformLabel(package.Platform);
                if (platform.Length > 0 && !ratings.ContainsKey(platform))
                {
                    ratings[platform] = PerformanceLabel(package.PerformanceRating);
                }
            }

            return new[] { "PC", "Quest", "iOS" }
                .Select(platform => $"{platform}: {(ratings.TryGetValue(platform, out var rating) ? rating : "Not available")}")
                .ToList();
        }
    }

    public bool HasPerformance => UnityPackages.Any(package => !package.IsImpostor);

    public string PerformanceText => HasPerformance
        ? string.Join(" · ", PerformanceLabels)
        : "Not reported";

    /// <summary>
    /// The worst rating across the platform bundles, in words a reader can act on,
    /// plus the honest note that VRChat never reports the raw counts behind it.
    /// </summary>
    public string PerformanceExplanation => AvatarPlatformLimits.Describe(WorstPerformanceRating());

    public string PerformanceLimitsNote => HasPerformance ? AvatarPlatformLimits.LimitsNote : string.Empty;

    public bool HasPerformanceExplanation => HasPerformance;

    private string WorstPerformanceRating()
    {
        var worst = string.Empty;
        var worstSeverity = int.MaxValue;
        foreach (var package in UnityPackages.Where(package => !package.IsImpostor))
        {
            var severity = AvatarPlatformLimits.Severity(package.PerformanceRating);
            if (severity == 0)
            {
                continue;
            }

            if (severity < worstSeverity)
            {
                worstSeverity = severity;
                worst = package.PerformanceRating ?? string.Empty;
            }
        }

        return worst;
    }

    private static string PerformanceLabel(string? rating)
    {
        var value = rating?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Not rated";
        }

        return string.Equals(value, "VeryPoor", StringComparison.OrdinalIgnoreCase)
            ? "Very Poor"
            : char.ToUpperInvariant(value[0]) + value[1..];
    }

    /// <summary>
    /// Stops promising a lookup that has finished without an answer, so the card can say what
    /// it actually knows instead of staying on "Looking it up…" forever.
    /// </summary>
    public void SettleRecord()
    {
        if (!IsRecordPending)
        {
            return;
        }

        IsRecordPending = false;
        if (string.IsNullOrWhiteSpace(ReleaseStatus))
        {
            // The lookup is over and nothing answered: this is now a genuinely unavailable
            // record, and the card must not offer to wear an id VRChat never confirmed.
            ReleaseStatus = "unavailable";
        }

        if (string.IsNullOrWhiteSpace(PictureSource) ||
            string.Equals(PictureSource, "Looking it up…", StringComparison.Ordinal))
        {
            PictureSource = HasPicture
                ? "This row's own picture (VRChat did not report the record)"
                : "None - VRChat did not report this avatar's picture";
        }

        Description =
            "VRChat and the public indexes did not report this avatar's record. It may be " +
            "private, deleted or unlisted, so only what the log and the player's own record " +
            "named is shown.";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private IEnumerable<string> PlatformNames
    {
        get
        {
            if (UnityPackages.Count == 0)
            {
                return Platform;
            }

            // VRChat can list impostor bundles for platforms that have no real
            // avatar upload. VRCX and VRCNext ignore these when deciding which
            // platforms an avatar actually supports.
            return UnityPackages
                .Where(package => !package.IsImpostor)
                .Select(package => package.Platform);
        }
    }

    /// <summary>
    /// Platform labels from the actual uploaded bundles. Normalising before
    /// removing duplicates keeps "pc"/"PC" and "android"/"quest" from
    /// appearing twice on cards.
    /// </summary>
    public IReadOnlyList<string> PlatformLabels
        => PlatformNames
            .Select(PlatformLabel)
            .Where(label => label.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public bool HasPlatforms => PlatformLabels.Count > 0;

    public string PlatformsText => HasPlatforms
        ? string.Join(" · ", PlatformLabels)
        : "Not specified";

    private static string PlatformLabel(string? platform)
    {
        var value = platform?.Trim().ToLowerInvariant();
        return value switch
        {
            "standalonewindows" or "standalonewindows64" or "pc" or "windows" => "PC",
            "android" or "quest" or "oculus" => "Quest",
            "ios" => "iOS",
            null or "" => string.Empty,
            _ => platform!.Trim()
        };
    }

    public string CreatedText => CreatedAt == default
        ? "Unknown"
        : CreatedAt.LocalDateTime.ToString("d MMM yyyy");

    public string UpdatedText => UpdatedAt == default
        ? "Unknown"
        : UpdatedAt.LocalDateTime.ToString("d MMM yyyy");

    /// <summary>Readable content/author tags for cards and detail text.</summary>
    public IReadOnlyList<string> TagLabels => Tags
        .Select(TagLabel)
        .Where(label => label.Length > 0)
        .Distinct(StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    public bool HasTags => TagLabels.Count > 0;

    /// <summary>
    /// Adds tags learned from a filtered list or a full avatar record. Returns
    /// true when anything changed so callers can refresh the visible cards.
    /// </summary>
    public bool MergeTags(IEnumerable<string>? tags)
    {
        if (tags is null)
        {
            return false;
        }

        var merged = Tags
            .Concat(tags)
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (merged.Count == Tags.Count &&
            merged.All(tag => Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        Tags = merged;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        return true;
    }

    public string TagsText => TagLabels.Count == 0
        ? "No tags"
        : string.Join(", ", TagLabels);

    private static string TagLabel(string? tag)
    {
        var value = tag?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var lower = value.ToLowerInvariant();
        if (lower.StartsWith("system_", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (lower.StartsWith("author_tag_", StringComparison.Ordinal))
        {
            value = value[11..];
            return value.Replace('_', ' ').Trim();
        }

        if (lower.StartsWith("content_", StringComparison.Ordinal))
        {
            return lower switch
            {
                "content_horror" => "Horror content",
                "content_gore" => "Gore content",
                "content_violence" => "Violence content",
                "content_adult" => "Adult content",
                "content_sex" => "Sexual content",
                _ => HumanizeTag(value[8..]) + " content"
            };
        }

        return value;
    }

    private static string HumanizeTag(string value)
    {
        var words = value.Replace('_', ' ').Trim();
        return words.Length == 0
            ? words
            : char.ToUpperInvariant(words[0]) + words[1..];
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    /// <summary>
    /// Full-size image for the detail panel. Community indexes that proxy
    /// VRChat files are rewritten to VRChat's own endpoint so the image loads.
    /// </summary>
    public string DisplayImageUrl
        => ImageUrlHelper.NormalizeCommunityImageUrl(
               string.IsNullOrWhiteSpace(ImageUrl) ? ThumbnailImageUrl : ImageUrl) ?? string.Empty;

    /// <summary>Resized thumbnail URL for the avatar grid, loaded through the image cache.</summary>
    public string ThumbnailUrl
        => ImageUrlHelper.ToThumbnailUrl(
               ImageUrlHelper.NormalizeCommunityImageUrl(
                   string.IsNullOrWhiteSpace(ThumbnailImageUrl) ? ImageUrl : ThumbnailImageUrl),
               256) ?? string.Empty;

    /// <summary>
    /// Completes a community index row with VRChat's authoritative avatar record.
    /// Index rows often omit creation time, platform bundles, or the full
    /// description; the API record fills those in without replacing artwork the
    /// index supplied.
    /// </summary>
    public void MergeDetailsFrom(Avatar details)
    {
        if (ReferenceEquals(this, details))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(details.Name)) Name = details.Name;
        if (!string.IsNullOrWhiteSpace(details.AuthorId)) AuthorId = details.AuthorId;
        if (!string.IsNullOrWhiteSpace(details.AuthorName)) AuthorName = details.AuthorName;
        if (!string.IsNullOrWhiteSpace(details.ImageUrl)) ImageUrl = details.ImageUrl;
        if (!string.IsNullOrWhiteSpace(details.ThumbnailImageUrl)) ThumbnailImageUrl = details.ThumbnailImageUrl;
        if (!string.IsNullOrWhiteSpace(details.ReleaseStatus)) ReleaseStatus = details.ReleaseStatus;
        if (!string.IsNullOrWhiteSpace(details.Description)) Description = details.Description;
        if (!string.IsNullOrWhiteSpace(details.AssetUrl)) AssetUrl = details.AssetUrl;
        if (!string.IsNullOrWhiteSpace(details.AssetUrlSecondary)) AssetUrlSecondary = details.AssetUrlSecondary;
        if (details.CreatedAt != default) CreatedAt = details.CreatedAt;
        if (details.UpdatedAt != default) UpdatedAt = details.UpdatedAt;
        if (details.Tags.Count > 0) Tags = details.Tags;

        // Platform data from the authoritative record replaces an index's
        // broader guess even when VRChat returns an empty bundle list. Keeping
        // the old list here was what made every platform look PC + Quest + iOS.
        UnityPackages = details.UnityPackages;
        Platform = details.Platform;

        if (details.Version > 0) Version = details.Version;
        if (details.FavoriteCount > 0) FavoriteCount = details.FavoriteCount;
        if (details.HasAvatarSecurityChecksFailed) HasAvatarSecurityChecksFailed = true;
        if (details.HasSecurityChecksFailedFromApi) HasSecurityChecksFailedFromApi = true;
        if (!string.IsNullOrWhiteSpace(details.ScanStatus)) ScanStatus = details.ScanStatus;

        // WPF treats an empty property name as "all properties changed", which
        // refreshes the name, author, description, dates, and platforms at once.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

/// <summary>One exported platform bundle of an avatar.</summary>
public sealed class AvatarUnityPackage
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    /// <summary>The uploaded bundle itself; the id and version a backup downloads it by.</summary>
    [JsonPropertyName("assetUrl")]
    public string AssetUrl { get; set; } = string.Empty;

    [JsonPropertyName("unityVersion")]
    public string UnityVersion { get; set; } = string.Empty;

    [JsonPropertyName("assetVersion")]
    public int AssetVersion { get; set; }

    [JsonPropertyName("variant")]
    public string Variant { get; set; } = string.Empty;

    /// <summary>An impostor bundle does not mean the avatar was uploaded for that platform.</summary>
    [JsonIgnore]
    public bool IsImpostor => string.Equals(Variant, "impostor", StringComparison.OrdinalIgnoreCase);

    [JsonPropertyName("performanceRating")]
    public string PerformanceRating { get; set; } = string.Empty;

    /// <summary>"failed" is VRChat's marker for a bundle that cannot be loaded.</summary>
    [JsonPropertyName("scanStatus")]
    public string ScanStatus { get; set; } = string.Empty;
}

/// <summary>
/// Filter options for avatar search.
/// </summary>
public sealed class AvatarFilter
{
    public string SearchTerm { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public string ReleaseStatus { get; set; } = string.Empty;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

/// <summary>
/// Result of an avatar search.
/// </summary>
public sealed class AvatarSearchResult
{
    public List<Avatar> Avatars { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public bool HasMore => Page * PageSize < TotalCount;
}