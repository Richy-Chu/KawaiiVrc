using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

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
    /// VRChat's own verdict on the uploaded bundles of an avatar: <c>none</c>, <c>queued</c>,
    /// <c>complete</c> or <c>failed</c>. It is a server-side scan, and the client will not load an
    /// avatar whose bundle failed it - the avatar shows the fallback model with "Security Checks
    /// Failed". Reading it back is the only way to know an upload that returned 200 is usable.
    /// </summary>
    public static string? ScanStatus(string avatarJson)
    {
        if (string.IsNullOrWhiteSpace(avatarJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(avatarJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("unityPackages", out var packages) ||
                packages.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var package in packages.EnumerateArray())
            {
                if (package.ValueKind == JsonValueKind.Object &&
                    package.TryGetProperty("scanStatus", out var status) &&
                    status.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(status.GetString()))
                {
                    return status.GetString()!.Trim();
                }
            }
        }
        catch (JsonException)
        {
            // An unreadable answer is no verdict, not a failure.
        }

        return null;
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

    /// <summary>The file name VRChat shows for a thumbnail record.</summary>
    public static string ImageFileName(string name, string extension, string platform = PcPlatform, string unityVersion = DefaultUnityVersion)
        => $"Avatar - {name} - Image - {unityVersion}-{platform}{extension}";
}
