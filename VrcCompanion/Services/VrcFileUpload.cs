using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>One part of a file version in VRChat's multipart upload.</summary>
public readonly record struct VrcFilePart(int Number, long Offset, long Length);

/// <summary>One uploaded bundle on VRChat: the file to fetch it from and the build it is.</summary>
public readonly record struct AvatarBundlePackage(string AssetUrl, string UnityVersion, string Platform);

/// <summary>
/// The shapes VRChat's file API expects. Everything here is pure so the protocol
/// can be checked without a network: an avatar bundle is published by creating a
/// file, creating a signed version of it, uploading the file and its signature as
/// parts, finishing the version, and then pointing an avatar record at the result.
/// </summary>
public static class VrcFileUpload
{
    /// <summary>S3 requires every part but the last to be at least 5 MiB.</summary>
    public const long MinimumPartBytes = 5L * 1024 * 1024;

    /// <summary>A part size VRChat's own uploaders use for bundles.</summary>
    public const long DefaultPartBytes = 25L * 1024 * 1024;

    /// <summary>VRChat refuses a PC bundle above 200 MB and a mobile one above 10 MB.</summary>
    public const long MaxPcBundleBytes = 200L * 1024 * 1024;

    /// <summary>The upload limit for the Quest build itself; the 10 MB rule is the download size.</summary>
    public const long MaxAndroidBundleBytes = 200L * 1024 * 1024;

    public const string PcPlatform = "standalonewindows";
    public const string AndroidPlatform = "android";

    /// <summary>The Unity version a bundle built for the current SDK reports.</summary>
    public const string DefaultUnityVersion = "2022.3.22f1";

    /// <summary>The UnityFS header every avatar bundle starts with.</summary>
    private static ReadOnlySpan<byte> BundleSignature => "UnityFS\0"u8;

    /// <summary>VRChat refuses an avatar name longer than this.</summary>
    public const int MaxAvatarNameLength = 60;

    /// <summary>
    /// A name as it can be sent to VRChat: a saved title is whatever the avatar was called,
    /// and an upload fails on a name that is too long or carries control, zero-width or
    /// unpaired characters. Wording is kept as written - only those characters go, spaces
    /// collapse, and the cap never cuts an emoji in half.
    /// </summary>
    public static string SanitizeAvatarName(string? name, string fallback = "Restored avatar")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var builder = new StringBuilder(name.Length);
        var lastWasSpace = false;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            // Control and format characters cover zero-width spaces and bidi marks, which
            // are invisible in the app but make VRChat answer 400.
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator)
            {
                continue;
            }

            builder.Append(rune.ToString());
            lastWasSpace = false;
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length == 0)
        {
            return fallback;
        }

        if (cleaned.Length > MaxAvatarNameLength)
        {
            var length = MaxAvatarNameLength;
            if (char.IsHighSurrogate(cleaned[length - 1]))
            {
                // The cap would split a surrogate pair and leave an unpaired half.
                length--;
            }

            cleaned = cleaned[..length].TrimEnd();
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary>Whether a platform string names the PC build VRChat calls standalonewindows.</summary>
    public static bool IsPcPlatform(string? platform) => platform?.Trim().ToLowerInvariant() switch
    {
        "standalonewindows" or "standalonewindows64" or "windows" or "pc" => true,
        _ => false
    };

    /// <summary>Whether a platform string names the Quest build VRChat calls android.</summary>
    public static bool IsAndroidPlatform(string? platform) => platform?.Trim().ToLowerInvariant() switch
    {
        "android" or "quest" or "oculus" or "mobile" => true,
        _ => false
    };

    /// <summary>"PC" or "Quest", the words the interface uses for a platform.</summary>
    public static string PlatformLabel(string? platform) => IsAndroidPlatform(platform) ? "Quest" : "PC";

    /// <summary>
    /// Which of an avatar's files a save should take when a platform has more than one: 0 is the
    /// standard bundle the avatar was published as, and behind it a record with no variant and
    /// then the "security" copy VRChat downloaded to scan. The scan is a modified file, so a copy
    /// of it uploads as a different avatar than the one it came from.
    /// </summary>
    public static int VariantRank(string? variant) => variant?.Trim().ToLowerInvariant() switch
    {
        "standard" => 0,
        null or "" => 1,
        "security" => 2,
        _ => 3
    };

    /// <summary>
    /// The bundles a save may download: a real PC or Quest upload that VRChat reported a file for,
    /// standard before a "security" scan, with impostors and failed scans left out. One selector
    /// serves the card save and the backup, so both take the same file for a platform.
    /// </summary>
    public static IEnumerable<AvatarUnityPackage> DownloadableBundles(Avatar avatar) =>
        avatar.UnityPackages
            .Where(package =>
                !package.IsImpostor &&
                !string.Equals(package.ScanStatus, "failed", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(package.AssetUrl) &&
                (IsPcPlatform(package.Platform) || IsAndroidPlatform(package.Platform)))
            .OrderBy(package => VariantRank(package.Variant));

    public static string MimeTypeFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".vrca" => "application/x-avatar",
        ".vrcw" => "application/x-world",
        ".vrcp" => "application/x-prop",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpg",
        ".webp" => "image/webp",
        ".unitypackage" or ".gz" => "application/gzip",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// Splits a file into the parts a multipart upload sends. An empty file has no
    /// parts; anything else is cut at <paramref name="partSize"/> with a short last part.
    /// </summary>
    public static IReadOnlyList<VrcFilePart> PlanParts(long length, long partSize = DefaultPartBytes)
    {
        if (length <= 0)
        {
            return Array.Empty<VrcFilePart>();
        }

        if (partSize < MinimumPartBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(partSize));
        }

        var parts = new List<VrcFilePart>();
        long offset = 0;
        var number = 1;
        while (offset < length)
        {
            var size = Math.Min(partSize, length - offset);
            parts.Add(new VrcFilePart(number, offset, size));
            offset += size;
            number++;
        }

        return parts;
    }

    /// <summary>The body of <c>POST file/{fileId}</c>: the md5 of the file and of its signature.</summary>
    public static Dictionary<string, object> VersionPayload(
        string fileMd5,
        long fileSizeInBytes,
        string signatureMd5,
        long signatureSizeInBytes) => new(StringComparer.Ordinal)
    {
        ["fileMd5"] = fileMd5,
        ["fileSizeInBytes"] = fileSizeInBytes,
        ["signatureMd5"] = signatureMd5,
        ["signatureSizeInBytes"] = signatureSizeInBytes
    };

    /// <summary>
    /// The body of the finish call. A signature upload must not send ETags at all,
    /// which is why they are left out rather than sent empty. VRChat still wants the
    /// two deprecated fields, always "0".
    /// </summary>
    public static Dictionary<string, object> FinishPayload(IReadOnlyList<string>? etags)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["maxParts"] = "0",
            ["nextPartNumber"] = "0"
        };

        if (etags is not null)
        {
            payload["etags"] = etags.ToArray();
        }

        return payload;
    }

    /// <summary>
    /// The body of one PUT to a presigned upload URL. S3 answers 501 "a header you provided
    /// implies functionality that is not implemented" (Header: Transfer-Encoding) to a chunked
    /// upload, and a sliced stream cannot report its own size, so the length is always declared
    /// here. Every upload body goes through this; the multipart path passes no checksum or type
    /// because only its bytes are signed.
    /// </summary>
    public static HttpContent CreateUploadContent(
        Stream stream,
        long length,
        string? md5Base64 = null,
        string? contentType = null)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentLength = length;
        if (!string.IsNullOrWhiteSpace(md5Base64))
        {
            content.Headers.ContentMD5 = Convert.FromBase64String(md5Base64);
        }

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        return content;
    }

    /// <summary>
    /// The version an upload has to target out of a create-version answer. VRChat answers
    /// with the whole file, whose version 0 is the record's own creation entry; only the
    /// highest version can be uploaded to, and starting anywhere else answers 400
    /// "Cannot start an upload against anything but the latest version of this file".
    /// A bare version object (no <c>versions</c> array) is read as it stands.
    /// </summary>
    public static (int Version, string FileCategory, string SignatureCategory) LatestVersion(JsonElement answer)
    {
        var root = answer;
        if (answer.ValueKind == JsonValueKind.Object &&
            answer.TryGetProperty("versions", out var versions) &&
            versions.ValueKind == JsonValueKind.Array)
        {
            var latest = -1;
            foreach (var entry in versions.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var number = entry.TryGetProperty("version", out var value) && value.TryGetInt32(out var parsed)
                    ? parsed
                    : -1;
                if (number > latest)
                {
                    latest = number;
                    root = entry;
                }
            }
        }

        var version = root.ValueKind == JsonValueKind.Object &&
                      root.TryGetProperty("version", out var versionElement) &&
                      versionElement.TryGetInt32(out var versionNumber)
            ? versionNumber
            : 1;

        // Version 0 only ever holds the file's creation entry; the data lives at 1 and up.
        if (version < 1)
        {
            version = 1;
        }

        static string Category(JsonElement element, string name)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out var part) &&
                part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("category", out var category) &&
                category.ValueKind == JsonValueKind.String)
            {
                return category.GetString() ?? "simple";
            }

            return "simple";
        }

        return (version, Category(root, "file"), Category(root, "signature"));
    }

    /// <summary>
    /// Reads the Unity build out of the bundle's own header. A UnityFS file starts with
    /// <c>UnityFS\0</c>, a big-endian format number, then the editor version as text, so
    /// the version a restore sends can be the one the file was really built with instead
    /// of a guess. Anything that is not a UnityFS header reads as no answer.
    /// </summary>
    public static bool TryReadBundleUnityVersion(Stream stream, out string unityVersion)
    {
        unityVersion = string.Empty;
        if (stream is null || !stream.CanRead)
        {
            return false;
        }

        // A stream may hand back fewer bytes than asked for; a header has to be complete.
        static bool Fill(Stream source, Span<byte> buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var got = source.Read(buffer[read..]);
                if (got <= 0)
                {
                    return false;
                }

                read += got;
            }

            return true;
        }

        Span<byte> signature = stackalloc byte[8];
        if (!Fill(stream, signature) || !signature.SequenceEqual(BundleSignature))
        {
            return false;
        }

        Span<byte> format = stackalloc byte[4];
        if (!Fill(stream, format) ||
            BinaryPrimitives.ReadInt32BigEndian(format) is < 5 or > 9)
        {
            return false;
        }

        // The version string is short and NUL-terminated; a missing terminator means the
        // file is not what it claims, so it is not guessed at.
        var text = new StringBuilder(24);
        for (var index = 0; index < 64; index++)
        {
            var next = stream.ReadByte();
            if (next < 0)
            {
                return false;
            }

            if (next == 0)
            {
                break;
            }

            if (next is < 32 or > 126)
            {
                return false;
            }

            text.Append((char)next);
        }

        var candidate = text.ToString();
        if (!LooksLikeUnityVersion(candidate))
        {
            return false;
        }

        unityVersion = candidate;
        return true;
    }

    /// <summary>The bundle's own Unity build, or null when the file cannot be read as one.</summary>
    public static string? ReadBundleUnityVersion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryReadBundleUnityVersion(stream, out var version) ? version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The version to send for a bundle: what its own header says, else what VRChat
    /// recorded for it, and only then the SDK default. A hard-coded default is how an
    /// avatar ends up described as a build it never was.
    /// </summary>
    public static string UnityVersionFor(string? bundlePath, string? recorded)
    {
        var fromBundle = ReadBundleUnityVersion(bundlePath);
        if (!string.IsNullOrWhiteSpace(fromBundle))
        {
            return fromBundle;
        }

        return LooksLikeUnityVersion(recorded) ? recorded!.Trim() : DefaultUnityVersion;
    }

    /// <summary>
    /// The platform a single bundle belongs to, said by its file name. A backup names its
    /// files "(PC)" and "(Quest)", and VRChat's own bundle names carry the platform too, so
    /// a chosen .vrca is uploaded as what it is instead of always as a PC build.
    /// </summary>
    public static string PlatformForBundleFile(string? path, string fallback = PcPlatform)
    {
        var name = (path ?? string.Empty).ToLowerInvariant();
        if (name.Contains("(quest)", StringComparison.Ordinal) ||
            name.Contains("android", StringComparison.Ordinal) ||
            name.Contains("oculus", StringComparison.Ordinal))
        {
            return AndroidPlatform;
        }

        if (name.Contains("(pc)", StringComparison.Ordinal) ||
            name.Contains("standalonewindows", StringComparison.Ordinal) ||
            name.Contains("windows", StringComparison.Ordinal))
        {
            return PcPlatform;
        }

        return IsPcPlatform(fallback) || IsAndroidPlatform(fallback) ? fallback : PcPlatform;
    }

    /// <summary>
    /// The files one upload sends and the platform its record is created as. A save writes the
    /// PC and Quest builds side by side ("Name (PC) - Author.vrca" / "Name (Quest) - ..."), so
    /// choosing either one is choosing that avatar: the pair goes up as one avatar on both
    /// platforms, with the PC file primary because it is the record's main asset. Two uploads
    /// would leave two half-platform copies with the same name.
    /// </summary>
    public static (string Bundle, string? QuestBundle, string Platform) PairBundlePlatforms(
        string bundle,
        string? questBundle,
        string platform,
        string fallbackPlatform = PcPlatform)
    {
        var primary = IsPcPlatform(platform) || IsAndroidPlatform(platform)
            ? platform
            : PlatformForBundleFile(bundle, fallbackPlatform);

        // A Quest primary cannot also carry a second Quest bundle, and a file is never its own
        // companion.
        if (IsAndroidPlatform(primary) ||
            string.IsNullOrWhiteSpace(questBundle) ||
            string.Equals(questBundle, bundle, StringComparison.OrdinalIgnoreCase))
        {
            questBundle = null;
        }

        if (questBundle is null)
        {
            var companion = AvatarBundleExport.CompanionBundlePath(bundle);
            if (companion is not null &&
                File.Exists(companion) &&
                new FileInfo(companion).Length > 0)
            {
                if (IsAndroidPlatform(primary))
                {
                    questBundle = bundle;
                    bundle = companion;
                    primary = PcPlatform;
                }
                else
                {
                    questBundle = companion;
                }
            }
        }

        return (bundle, questBundle, primary);
    }

    /// <summary>
    /// What a refused upload says, in one place: a restore and a publish both print this, so
    /// one status is not explained two different ways. VRChat's own text is kept for a 403,
    /// because the same status also means a storage signature refusal and an account refusal;
    /// a guess about the account would hide the real answer.
    /// </summary>
    public static string UploadFailureText(Exception exception)
    {
        return exception switch
        {
            VrcApiException { StatusCode: 401 } =>
                "The session expired. Sign in again as the account that should get this avatar.",
            VrcApiException { StatusCode: 403 } refused =>
                $"VRChat refused this upload (403): {refused.Message}",
            VrcApiException { StatusCode: 429 } =>
                "VRChat is throttling uploads. Wait a minute and try again.",
            VrcApiException refused => $"Upload failed ({refused.StatusCode}): {refused.Message}",
            _ => "Upload failed: " + exception.Message
        };
    }

    /// <summary>Whether text has the shape of a Unity editor version, e.g. 2019.4.31f1.</summary>
    private static bool LooksLikeUnityVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.Length is < 8 or > 32)
        {
            return false;
        }

        var first = value.IndexOf('.');
        var second = first < 0 ? -1 : value.IndexOf('.', first + 1);
        if (first < 4 || second <= first + 1)
        {
            return false;
        }

        if (!int.TryParse(value[..first], out var year) || year is < 5 or > 2100)
        {
            return false;
        }

        var rest = value[(second + 1)..];
        var release = rest.IndexOfAny(new[] { 'a', 'b', 'f', 'p', 'c' });
        if (release <= 0 || release == rest.Length - 1)
        {
            return false;
        }

        return rest[..release].All(char.IsDigit) && rest[(release + 1)..].All(char.IsDigit);
    }

    /// <summary>The body of <c>POST avatars</c> for a bundle that is already uploaded.</summary>
    public static Dictionary<string, object> CreateAvatarPayload(
        string name,
        string assetUrl,
        string imageUrl,
        string releaseStatus,
        string platform = PcPlatform,
        string unityVersion = DefaultUnityVersion,
        string? description = null)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["assetUrl"] = assetUrl,
            ["assetVersion"] = 1,
            ["imageUrl"] = imageUrl,
            ["releaseStatus"] = releaseStatus,
            ["platform"] = platform,
            ["unityVersion"] = unityVersion,
            ["tags"] = Array.Empty<string>()
        };

        if (!string.IsNullOrWhiteSpace(description))
        {
            payload["description"] = description;
        }

        return payload;
    }

    /// <summary>
    /// The body that attaches one more platform's bundle to an avatar that already exists.
    /// This is how the SDK puts an Android build on the same blueprint as the PC one: a PUT
    /// that names only that bundle, and VRChat keeps a unity package per platform.
    /// </summary>
    public static Dictionary<string, object> CreatePlatformPackagePayload(AvatarBundlePackage package)
        => new(StringComparer.Ordinal)
        {
            ["assetUrl"] = package.AssetUrl,
            ["assetVersion"] = 1,
            ["platform"] = package.Platform,
            ["unityVersion"] = package.UnityVersion
        };

    /// <summary>
    /// The body of <c>POST avatars</c> for an avatar that exists on more than one
    /// platform. VRChat keeps one avatar with one bundle per platform, so a restore of
    /// a PC + Quest avatar is a single avatar record listing both, not two avatars.
    /// </summary>
    public static Dictionary<string, object> CreateAvatarPayload(
        string name,
        string imageUrl,
        string releaseStatus,
        IReadOnlyList<AvatarBundlePackage> packages,
        string? description = null)
    {
        if (packages.Count == 0)
        {
            throw new ArgumentException("An avatar needs at least one bundle.", nameof(packages));
        }

        if (packages.Count == 1)
        {
            var only = packages[0];
            return CreateAvatarPayload(
                name,
                only.AssetUrl,
                imageUrl,
                releaseStatus,
                only.Platform,
                only.UnityVersion,
                description);
        }

        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["imageUrl"] = imageUrl,
            ["releaseStatus"] = releaseStatus,
            ["assetVersion"] = 1,
            ["tags"] = Array.Empty<string>(),
            ["unityPackages"] = packages
                .Select(package => (object)new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["assetUrl"] = package.AssetUrl,
                    ["assetVersion"] = 1,
                    ["platform"] = package.Platform,
                    ["unityVersion"] = package.UnityVersion
                })
                .ToArray()
        };

        if (!string.IsNullOrWhiteSpace(description))
        {
            payload["description"] = description;
        }

        return payload;
    }

    /// <summary>
    /// A read-only window over a file, so one multipart upload can send part 3
    /// without sending the first two parts again. Disposing it closes the file.
    /// </summary>
    public static Stream Slice(Stream inner, long offset, long length)
    {
        if (inner is null)
        {
            throw new ArgumentNullException(nameof(inner));
        }

        if (offset < 0 || length < 0 || offset + length > inner.Length)
        {
            inner.Dispose();
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        inner.Seek(offset, SeekOrigin.Begin);
        return new SliceStream(inner, length);
    }

    private sealed class SliceStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public SliceStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken)
                .ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Reads the file id and version out of an avatar's asset URL, which VRChat writes
    /// as <c>.../api/1/file/file_…/1/file</c>. A backup downloads the bundle through
    /// those two values.
    /// </summary>
    public static bool TryParseFileUrl(string? assetUrl, out string fileId, out int version)
    {
        fileId = string.Empty;
        version = 0;
        if (string.IsNullOrWhiteSpace(assetUrl))
        {
            return false;
        }

        var marker = assetUrl.IndexOf("/file/", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return false;
        }

        var rest = assetUrl[(marker + "/file/".Length)..];
        var query = rest.IndexOfAny(new[] { '?', '#' });
        if (query >= 0)
        {
            rest = rest[..query];
        }

        var pieces = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length < 2 || !pieces[0].StartsWith("file_", StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(pieces[1], out var parsed) || parsed < 1)
        {
            return false;
        }

        fileId = pieces[0];
        version = parsed;
        return true;
    }

    /// <summary>The file name VRChat shows for a bundle record.</summary>
    public static string BundleFileName(string name, string platform = PcPlatform, string unityVersion = DefaultUnityVersion)
        => $"Avatar - {name} - Asset bundle - {unityVersion}-{platform}.vrca";

    /// <summary>
    /// Why a rewritten bundle cannot be uploaded, or null when it can. A rewrite re-stores
    /// one block as LZ4 instead of LZMA, so it is larger than the file the reader saved; a
    /// bundle already near the limit crosses it. The message names both sizes and the limit
    /// instead of letting the upload answer with a bare size error.
    /// </summary>
    public static string? RewrittenBundleTooLargeMessage(
        long originalBytes,
        long rewrittenBytes,
        long maxBytes,
        string platform = PcPlatform)
    {
        if (rewrittenBytes <= maxBytes)
        {
            return null;
        }

        const long mb = 1024 * 1024;
        var grew = originalBytes > 0 && rewrittenBytes > originalBytes
            ? $" from {originalBytes / mb} MB to {rewrittenBytes / mb} MB"
            : $" to {rewrittenBytes / mb} MB";
        return $"Rewriting this 3D file so it carries the new avatar's id grew it{grew}, " +
               $"over VRChat's {maxBytes / mb} MB limit for a {PlatformLabel(platform)} avatar bundle. " +
               "This avatar cannot be restored from this file until its bundle is smaller.";
    }

    /// <summary>The file name VRChat shows for a thumbnail record.</summary>
    public static string ImageFileName(string name, string extension, string platform = PcPlatform, string unityVersion = DefaultUnityVersion)
        => $"Avatar - {name} - Image - {unityVersion}-{platform}{extension}";
}
