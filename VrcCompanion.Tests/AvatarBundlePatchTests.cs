using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A restored avatar is a new avatar, and VRChat refuses a bundle whose baked-in id still
/// names the avatar it was copied from. The reference uploader rewrites that id before it
/// uploads; these tests hold this rewrite to the same rule: the decoded bundle changes in
/// the id and nowhere else.
/// </summary>
public sealed class AvatarBundlePatchTests
{
    private const string OldLzmaId = "avtr_11111111-2222-3333-4444-555555555555";
    private const string OldLz4Id = "avtr_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string NewId = "avtr_01234567-89ab-cdef-0123-456789abcdef";

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string TempBundle() =>
        Path.Combine(Path.GetTempPath(), "kawaiivrc-test-" + Guid.NewGuid().ToString("N") + ".vrca");

    [Fact]
    public void AnLzmaBundleIsRewrittenToNameTheNewAvatarAndNothingElseChanges()
    {
        var source = Fixture("avatar-bundle-lzma.vrca");
        var target = TempBundle();
        try
        {
            var before = AvatarBundlePatcher.DecodeAllBlocks(source);
            Assert.NotNull(before);

            Assert.True(
                AvatarBundlePatcher.TryRewrite(source, target, NewId, out var rewrite, out var message),
                message);
            Assert.NotNull(rewrite);
            Assert.Equal(NewId, rewrite!.AvatarId);
            Assert.True(rewrite.IdsReplaced >= 1);

            Assert.Equal(NewId, AvatarBundleReader.Read(target).AvatarId);
            Assert.Equal("2019.4.31f1", AvatarBundleReader.Read(target).UnityVersion);

            var after = AvatarBundlePatcher.DecodeAllBlocks(target);
            Assert.NotNull(after);
            Assert.Equal(Replace(before!, OldLzmaId, NewId), after);
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void AnLz4BundleIsRewrittenToo()
    {
        var source = Fixture("avatar-bundle-lz4.vrca");
        var target = TempBundle();
        try
        {
            Assert.True(
                AvatarBundlePatcher.TryRewrite(source, target, NewId, out var rewrite, out var message),
                message);
            Assert.NotNull(rewrite);
            Assert.Equal(NewId, AvatarBundleReader.Read(target).AvatarId);

            var before = AvatarBundlePatcher.DecodeAllBlocks(source);
            var after = AvatarBundlePatcher.DecodeAllBlocks(target);
            Assert.NotNull(before);
            Assert.NotNull(after);
            Assert.Equal(Replace(before!, OldLz4Id, NewId), after);
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void ARewrittenBundleCanBeRewrittenAgainForAnotherAccount()
    {
        var first = TempBundle();
        var second = TempBundle();
        try
        {
            Assert.True(AvatarBundlePatcher.TryRewrite(
                Fixture("avatar-bundle-lzma.vrca"), first, NewId, out _, out var message), message);
            Assert.True(AvatarBundlePatcher.TryRewrite(first, second, OldLzmaId, out _, out message), message);

            Assert.Equal(OldLzmaId, AvatarBundleReader.Read(second).AvatarId);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }

    [Fact]
    public void AFileThatIsNotABundleIsRefusedWithAReason()
    {
        var source = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kawaiivrc-not-a-bundle-" + Guid.NewGuid().ToString("N"));
        var target = TempBundle();
        File.WriteAllText(source, OldLzmaId);
        try
        {
            Assert.False(AvatarBundlePatcher.TryRewrite(source, target, NewId, out var rewrite, out var message));
            Assert.Null(rewrite);
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.False(File.Exists(target));
        }
        finally
        {
            File.Delete(source);
            File.Delete(target);
        }
    }

    [Fact]
    public void TheCompressorWritesBlocksThisReaderCanDecode()
    {
        var samples = new List<byte[]>();
        var random = new Random(20261130);
        var noise = new byte[64 * 1024];
        random.NextBytes(noise);
        samples.Add(noise);
        samples.Add(new byte[100_000]);
        samples.Add(Encoding.ASCII.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("avatar bundle data ", 8000))));
        var mixed = new byte[200_000];
        for (var index = 0; index < mixed.Length; index++)
        {
            mixed[index] = (byte)(index % 251);
        }

        samples.Add(mixed);

        foreach (var sample in samples)
        {
            var compressed = Lz4Block.Compress(sample);
            var decoded = new byte[sample.Length];
            Assert.True(Lz4Block.Decompress(compressed, decoded), $"decompress failed for {sample.Length} bytes");
            Assert.Equal(sample, decoded);
        }
    }

    [Theory]
    [InlineData("avtr_01234567-89ab-cdef-0123-456789abcdef", true)]
    [InlineData("avtr_0123456789abcdef0123456789abcdef0123", false)]
    [InlineData("avtr_01234567-89ab-cdef-0123-456789abcde", false)]
    [InlineData("avatar_01234567-89ab-cdef-0123-456789abcde", false)]
    [InlineData("", false)]
    public void OnlyAWellFormedAvatarIdIsAccepted(string value, bool expected) =>
        Assert.Equal(expected, AvatarBundlePatcher.IsAvatarId(value));

    /// <summary>The decoded data with the old id swapped for the new one.</summary>
    private static byte[] Replace(byte[] data, string oldId, string newId)
    {
        var copy = (byte[])data.Clone();
        var from = Encoding.ASCII.GetBytes(oldId);
        var to = Encoding.ASCII.GetBytes(newId);
        var replaced = new List<byte>(copy.Length);
        for (var index = 0; index < copy.Length;)
        {
            if (index + from.Length <= copy.Length && copy.AsSpan(index, from.Length).SequenceEqual(from))
            {
                replaced.AddRange(to);
                index += from.Length;
                continue;
            }

            replaced.Add(copy[index]);
            index++;
        }

        return replaced.ToArray();
    }
}
