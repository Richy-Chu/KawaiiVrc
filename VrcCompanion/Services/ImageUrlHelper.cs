using System.Text.RegularExpressions;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>
/// Builds VRChat avatar / world thumbnail URLs the way VRCX does.
///
/// VRChat serves two kinds of image URLs:
///   * /api/1/file/file_<id>/<version>/file          -- raw file (large)
///   * /api/1/image/file_<id>/<version>/<resolution> -- resized thumbnail
///
/// The thumbnail endpoint is what should be used for small UI chips. VRCX also
/// prefers userIcon &gt; profilePicOverride &gt; currentAvatarThumbnailImageUrl.
/// </summary>
public static class ImageUrlHelper
{
    private static readonly Regex FileUrlRegex = new(
        @"^/api/1/file/(?<fileId>[^/]+)/(?<version>[^/]+)/file/?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // avtr.icu (and providers that reuse it) serve VRChat files through a
    // proxy. That proxy's backing R2 bucket has expired many older files, so
    // the same file is fetched from VRChat's own image/file endpoint instead.
    private static readonly Regex AvtrIcuProxyRegex = new(
        @"^https?://(?:www\.)?avtr\.icu/proxy/(?<fileId>file_[^/]+)/(?<version>[^/]+)/(?<size>[^/?#]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Extracts the VRChat file_… id from a full or thumbnail image URL.</summary>
    public static string? ExtractFileId(string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            return null;
        }

        var start = imageUrl.IndexOf("file_", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var end = start;
        while (end < imageUrl.Length &&
               (char.IsLetterOrDigit(imageUrl[end]) || imageUrl[end] == '_' || imageUrl[end] == '-'))
        {
            end++;
        }

        return end > start ? imageUrl[start..end] : null;
    }

    /// <summary>
    /// Picks the best avatar URL following VRCX's preference order:
    /// userIcon → profilePicOverrideThumbnail → currentAvatarThumbnailImageUrl → currentAvatarImageUrl.
    /// </summary>
    public static string? PickAvatarUrl(
        string? userIcon,
        string? profilePicOverrideThumbnail,
        string? currentAvatarThumbnailImageUrl,
        string? currentAvatarImageUrl)
    {
        if (!string.IsNullOrWhiteSpace(userIcon))
        {
            return userIcon;
        }

        if (!string.IsNullOrWhiteSpace(profilePicOverrideThumbnail))
        {
            return profilePicOverrideThumbnail;
        }

        if (!string.IsNullOrWhiteSpace(currentAvatarThumbnailImageUrl))
        {
            return currentAvatarThumbnailImageUrl;
        }

        return currentAvatarImageUrl;
    }

    /// <summary>
    /// Rewrites an avtr.icu proxy image URL to VRChat's own file/image endpoint.
    /// All other URLs are returned unchanged.
    /// </summary>
    public static string? NormalizeCommunityImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var match = AvtrIcuProxyRegex.Match(url);
        if (match.Success)
        {
            var size = match.Groups["size"].Value;
            var kind = string.Equals(size, "file", StringComparison.OrdinalIgnoreCase)
                ? "file"
                : "image";
            return $"https://api.vrchat.cloud/api/1/{kind}/{match.Groups["fileId"].Value}/{match.Groups["version"].Value}/{size}";
        }

        // Some indexes wrap VRChat's image in a proxy query, e.g.
        // https://paw-api.amelia.fun/proxy?url=https://api.vrchat.cloud/...
        // Fetch the VRChat URL directly so a stale third-party proxy cannot
        // leave the card blank.
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
            parsed.Query.Length > 0)
        {
            foreach (var part in parsed.Query.TrimStart('?').Split('&'))
            {
                if (!part.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string inner;
                try
                {
                    inner = Uri.UnescapeDataString(part[4..].Replace("+", " "));
                }
                catch (UriFormatException)
                {
                    continue;
                }

                if (inner.StartsWith("https://api.vrchat.cloud/", StringComparison.OrdinalIgnoreCase))
                {
                    return inner;
                }
            }
        }

        return url;
    }

    /// <summary>
    /// Converts a raw /api/1/file/.../file URL into a resized /api/1/image/.../<resolution> thumbnail URL.
    /// URLs that are already on the /image/ path or that aren't VRChat file URLs are returned unchanged.
    /// </summary>
    public static string? ToThumbnailUrl(string? url, int resolution = 256)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (url.Contains("/image/", StringComparison.OrdinalIgnoreCase))
        {
            // Already an image URL; just normalise the trailing resolution if present.
            return url;
        }

        var parsed = new Uri(url, UriKind.RelativeOrAbsolute);
        var match = FileUrlRegex.Match(parsed.AbsolutePath);
        if (match.Success)
        {
            var fileId = match.Groups["fileId"].Value;
            var version = match.Groups["version"].Value;
            // Keep the host. WorldBalancer lists a full /file/…/file URL, and the old
            // site-relative answer (/api/1/image/…) resolved against nothing, so every
            // one of its cards fell back to a letter instead of the picture.
            var origin = parsed.IsAbsoluteUri ? $"{parsed.Scheme}://{parsed.Authority}" : string.Empty;
            return $"{origin}/api/1/image/{fileId}/{version}/{resolution}";
        }

        return url;
    }

    /// <summary>
    /// Picks the best avatar URL and converts it to a thumbnail of the given resolution.
    /// </summary>
    public static string? PickAvatarThumbnailUrl(
        string? userIcon,
        string? profilePicOverrideThumbnail,
        string? currentAvatarThumbnailImageUrl,
        string? currentAvatarImageUrl,
        int resolution = 256)
    {
        var url = PickAvatarUrl(
            userIcon,
            profilePicOverrideThumbnail,
            currentAvatarThumbnailImageUrl,
            currentAvatarImageUrl);
        return ToThumbnailUrl(url, resolution);
    }

    /// <summary>
    /// The round picture an Activity row draws for a person: their profile icon first,
    /// then their profile picture, then the avatar they are wearing. This is the icon the
    /// Activity page shows on every row - not the avatar a switch line happens to name.
    /// </summary>
    public static string? PersonThumbnailUrl(VrcUser? user, int resolution = 128)
        => user is null
            ? null
            : PickAvatarThumbnailUrl(
                user.UserIcon,
                user.ProfilePicOverrideThumbnail ?? user.IconUrl,
                user.CurrentAvatarThumbnailImageUrl,
                user.CurrentAvatarImageUrl,
                resolution);

    /// <summary>
    /// True when two picture URLs are known to show different VRChat files. A missing file
    /// id on either side is not a contradiction, so only two different ids count.
    /// </summary>
    public static bool PicturesDiffer(string? left, string? right)
    {
        var first = ExtractFileId(left);
        var second = ExtractFileId(right);
        return !string.IsNullOrWhiteSpace(first) &&
               !string.IsNullOrWhiteSpace(second) &&
               !string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when an avatar's author does not contradict the author VRChat's log named for a
    /// switch. A different author means a different avatar that only shares the name, so a
    /// lookup must not present it as the avatar this person switched to.
    /// </summary>
    public static bool AuthorFits(string? avatarAuthor, string? loggedAuthor)
    {
        var logged = NormalizeAuthor(loggedAuthor);
        var avatar = NormalizeAuthor(avatarAuthor);
        if (logged.Length == 0 || avatar.Length == 0)
        {
            // Nothing to compare: the log named no author, or this record has none.
            return true;
        }

        // VRChat and the community indexes word one creator differently ("Jamuu" and
        // "_Jamuu"), so containment counts as the same author; a different name does not.
        return string.Equals(avatar, logged, StringComparison.OrdinalIgnoreCase) ||
               avatar.Contains(logged, StringComparison.OrdinalIgnoreCase) ||
               logged.Contains(avatar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when two names VRChat wrote are the same name. Only case, width (full-width
    /// characters) and punctuation are ignored: a different letter or digit makes it a
    /// different name, so "Summer V1" never answers for "Summer V2" or "Summer V1 (PC)".
    /// This is the comparison for a record read by an id the player's own record supplied, or
    /// for a profile naming the row's avatar - places where the avatar is already anchored and
    /// only its spelling is in doubt. <see cref="AvatarNamesLikelyMatch"/> stays for this
    /// account's own library, where a near name can only be one of its own uploads.
    /// </summary>
    public static bool SameAvatarName(string? left, string? right)
    {
        var first = NameSkeleton(left);
        return first.Length > 0 &&
               string.Equals(first, NameSkeleton(right), StringComparison.Ordinal);
    }

    /// <summary>
    /// Letters and digits only, after folding width and the punctuation lookalikes VRChat
    /// names use (the IPA click letters stand in for "!" and "|").
    /// </summary>
    private static string NameSkeleton(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string folded;
        try
        {
            folded = name.Normalize(System.Text.NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // An invalid UTF-16 sequence is not a name Normalize can fold; compare it as is.
            folded = name;
        }

        var characters = new char[folded.Length];
        var length = 0;
        foreach (var character in folded)
        {
            var plain = character switch
            {
                'ǃ' => '!', // LATIN LETTER RETROFLEX CLICK: a name's decorative "!"
                'ǀ' => '|',
                'ǁ' => '|',
                'ǂ' => '|',
                'ʼ' => '\'',
                'ʻ' => '\'',
                _ => character
            };
            if (char.IsLetterOrDigit(plain))
            {
                characters[length++] = char.ToLowerInvariant(plain);
            }
        }

        return new string(characters, 0, length);
    }

    /// <summary>
    /// True when a name VRChat's log wrote names an avatar record. VRChat does not always
    /// spell them the same way: the log for the signed-in account's own upload reads
    /// "pixal-ft_uwu" while the record itself is called "pixel-ft_uwu", and an exact
    /// comparison left that switch unresolved forever. The same happens with punctuation and
    /// width (the log's "!~Cassidy~!" is the record's "ǃ~Cassidy~ǃ"). This is only used where
    /// something else already anchors the avatar - the viewer's own library, a record read by
    /// an id the player's own record supplied, or a profile naming the row's avatar - never as
    /// the only evidence that two avatars are the same.
    /// </summary>
    public static bool AvatarNamesLikelyMatch(string? logged, string? record)
    {
        var left = NormalizeAvatarName(logged);
        var right = NormalizeAvatarName(record);
        if (left.Length == 0 || right.Length == 0)
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        // Short names are too easy to confuse; only allow the log's own spelling slips.
        if (left.Length < 4 || right.Length < 4 || Math.Abs(left.Length - right.Length) > 2)
        {
            return false;
        }

        var allowed = Math.Max(left.Length, right.Length) >= 8 ? 2 : 1;
        return EditDistanceWithin(left, right, allowed);
    }

    /// <summary>Lower case letters and digits only, so punctuation and spacing do not matter.</summary>
    private static string NormalizeAvatarName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var characters = new char[name.Length];
        var length = 0;
        foreach (var character in name)
        {
            if (char.IsLetterOrDigit(character))
            {
                characters[length++] = char.ToLowerInvariant(character);
            }
        }

        return new string(characters, 0, length);
    }

    /// <summary>Bounded Levenshtein check; gives up as soon as the limit is passed.</summary>
    private static bool EditDistanceWithin(string left, string right, int limit)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            var rowMinimum = current[0];
            for (var column = 1; column <= right.Length; column++)
            {
                var cost = left[row - 1] == right[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + cost);
                rowMinimum = Math.Min(rowMinimum, current[column]);
            }

            if (rowMinimum > limit)
            {
                return false;
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length] <= limit;
    }

    private static string NormalizeAuthor(string? author)
        => (author ?? string.Empty).Trim().TrimStart('@').Trim('_', ' ').Trim();

    /// <summary>
    /// Picks the best world thumbnail URL: thumbnailImageUrl → imageUrl, converted to thumbnail form.
    /// </summary>
    public static string? PickWorldThumbnailUrl(string? thumbnailImageUrl, string? imageUrl, int resolution = 256)
    {
        var url = !string.IsNullOrWhiteSpace(thumbnailImageUrl)
            ? thumbnailImageUrl
            : imageUrl;
        return ToThumbnailUrl(url, resolution);
    }
}
