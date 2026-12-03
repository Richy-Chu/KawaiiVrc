using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>One key VRChat issued for one platform's bundle of an avatar, and the file it opens.</summary>
public sealed record BundleKeyCandidate(string Platform, string FileId, int Version, byte[] Key);

/// <summary>
/// The keys VRChat's own client is handed for an avatar's cached bundles.
///
/// A bundle's key is not in the file and cannot be derived from an avatar id: VRChat issues it
/// per file version to a signed-in client, from that file version's analysis record. This asks for
/// the same record through the account's own session, so an avatar id is enough and no key has to
/// be pasted. A world is different: its id derives its own key
/// (<see cref="CacheBundleDecryptor.WorldKey"/>), so no request is needed for it.
/// </summary>
public static class CacheBundleKeys
{
    /// <summary>How many platform packages of one avatar are asked about; a real avatar has two.</summary>
    public const int MaxPackages = 4;

    /// <summary>The keys VRChat issues for an avatar's bundles, one per platform that reports one.</summary>
    public static async Task<IReadOnlyList<BundleKeyCandidate>> ForAvatarAsync(
        VrcApiClient api, string avatarId, CancellationToken cancellationToken = default)
    {
        var keys = new List<BundleKeyCandidate>();
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return keys;
        }

        // The record is read fresh: a community index row carries no bundles, and a cached record
        // can predate the version whose file is the one in the cache.
        var avatar = await api.GetAvatarAsync(avatarId, cancellationToken, refresh: true)
            .ConfigureAwait(false);
        if (avatar is null)
        {
            return keys;
        }

        foreach (var package in PackageFileRefs(avatar))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = await api.GetFileEncryptionKeyAsync(package.FileId, package.Version, cancellationToken)
                .ConfigureAwait(false);
            if (key is { Length: 16 or 24 or 32 })
            {
                keys.Add(new BundleKeyCandidate(package.Platform, package.FileId, package.Version, key));
            }
        }

        return keys;
    }

    /// <summary>
    /// The file id and version of each bundle an avatar record names, with its platform. Impostor
    /// packages are left out: they are VRChat's stand-ins, not the avatar's own upload.
    ///
    /// A record can name a scanned copy of the upload as its "security" variant beside the real
    /// "standard" one, and it does not promise which comes first. The standard bundle is the one
    /// the avatar was published as, so it is asked about first; the scan stays behind it, because
    /// the copy in the cache can be the scanned one VRChat downloaded to analyse.
    /// </summary>
    public static IReadOnlyList<(string Platform, string FileId, int Version)> PackageFileRefs(Avatar avatar)
    {
        var refs = new List<(string Platform, string FileId, int Version)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // OrderBy is stable, so packages of equal rank keep the record's own order.
        foreach (var package in avatar.UnityPackages
                     .Where(package => !package.IsImpostor)
                     .OrderBy(package => VariantRank(package.Variant)))
        {
            if (!VrcFileUpload.TryParseFileUrl(package.AssetUrl, out var fileId, out var version))
            {
                continue;
            }

            if (seen.Add($"{fileId}/{version}"))
            {
                refs.Add((VrcFileUpload.PlatformLabel(package.Platform), fileId, version));
            }
        }

        // An older record keeps one bundle at the avatar level. When the package list already
        // named a file this adds nothing; it is only the fallback for a record without packages.
        foreach (var url in new[] { avatar.AssetUrl, avatar.AssetUrlSecondary })
        {
            if (refs.Count > 0)
            {
                break;
            }

            if (VrcFileUpload.TryParseFileUrl(url, out var fileId, out var version) &&
                seen.Add($"{fileId}/{version}"))
            {
                refs.Add((string.Empty, fileId, version));
            }
        }

        return refs.Take(MaxPackages).ToList();
    }

    /// <summary>Which of an avatar's file variants is asked about first; 0 is the real upload.</summary>
    private static int VariantRank(string? variant) => variant?.Trim().ToLowerInvariant() switch
    {
        "standard" => 0,
        null or "" => 1,
        "security" => 2,
        _ => 3
    };
}
