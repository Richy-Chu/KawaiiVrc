using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace VrcCompanion.Services;

/// <summary>
/// BLAKE2b (RFC 7693), unkeyed.
///
/// VRChat signs every uploaded file with BLAKE2b-256 over its bytes, and that
/// signature is a required part of a file version: an avatar bundle cannot be
/// published without it. .NET ships no BLAKE2 implementation, and only the plain
/// unkeyed hash is needed here, so it is implemented once, with test vectors.
/// </summary>
public static class Blake2b
{
    private static readonly ulong[] Iv =
    {
        0x6a09e667f3bcc908UL, 0xbb67ae8584caa73bUL, 0x3c6ef372fe94f82bUL, 0xa54ff53a5f1d36f1UL,
        0x510e527fade682d1UL, 0x9b05688c2b3e6c1fUL, 0x1f83d9abfb41bd6bUL, 0x5be0cd19137e2179UL
    };

    private static readonly byte[][] Sigma =
    {
        new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        new byte[] { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
        new byte[] { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
        new byte[] { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
        new byte[] { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
        new byte[] { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
        new byte[] { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
        new byte[] { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
        new byte[] { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
        new byte[] { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
        new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        new byte[] { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 }
    };

    /// <summary>VRChat's file signature: BLAKE2b-256 of the file's bytes.</summary>
    public const int SignatureBytes = 32;

    public static byte[] Hash(ReadOnlySpan<byte> data, int digestBytes = SignatureBytes)
    {
        if (digestBytes is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(digestBytes));
        }

        var state = new ulong[8];
        Iv.CopyTo(state, 0);
        state[0] ^= 0x01010000UL ^ (uint)digestBytes;

        ulong low = 0;
        while (data.Length > 128)
        {
            low += 128;
            Compress(state, data[..128], low, 0, false);
            data = data[128..];
        }

        Span<byte> last = stackalloc byte[128];
        last.Clear();
        data.CopyTo(last);
        low += (ulong)data.Length;
        Compress(state, last, low, 0, true);

        return Finish(state, digestBytes);
    }

    public static byte[] Hash(Stream stream, int digestBytes = SignatureBytes)
    {
        if (digestBytes is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(digestBytes));
        }

        var state = new ulong[8];
        Iv.CopyTo(state, 0);
        state[0] ^= 0x01010000UL ^ (uint)digestBytes;

        var block = new byte[128];
        ulong low = 0;
        var filled = 0;
        var pending = -1;

        while (true)
        {
            if (pending >= 0)
            {
                block[0] = (byte)pending;
                filled = 1;
                pending = -1;
            }

            while (filled < 128)
            {
                var read = stream.Read(block, filled, 128 - filled);
                if (read <= 0)
                {
                    break;
                }

                filled += read;
            }

            if (filled < 128)
            {
                // End of the stream: this block is final and padded with zeros.
                Array.Clear(block, filled, 128 - filled);
                low += (ulong)filled;
                Compress(state, block, low, 0, true);
                return Finish(state, digestBytes);
            }

            // A full block is only final when nothing follows it, so look one byte ahead.
            var next = stream.ReadByte();
            if (next < 0)
            {
                low += 128;
                Compress(state, block, low, 0, true);
                return Finish(state, digestBytes);
            }

            low += 128;
            Compress(state, block, low, 0, false);
            pending = next;
            filled = 0;
        }
    }

    private static byte[] Finish(ulong[] state, int digestBytes)
    {
        Span<byte> full = stackalloc byte[64];
        for (var i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(full.Slice(i * 8, 8), state[i]);
        }

        return full[..digestBytes].ToArray();
    }

    private static void Compress(ulong[] h, ReadOnlySpan<byte> block, ulong low, ulong high, bool last)
    {
        Span<ulong> m = stackalloc ulong[16];
        for (var i = 0; i < 16; i++)
        {
            m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(i * 8, 8));
        }

        Span<ulong> v = stackalloc ulong[16];
        h.AsSpan().CopyTo(v);
        Iv.AsSpan().CopyTo(v[8..]);
        v[12] ^= low;
        v[13] ^= high;
        if (last)
        {
            v[14] = ~v[14];
        }

        for (var round = 0; round < 12; round++)
        {
            var s = Sigma[round];
            G(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
            G(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
            G(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
            G(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
            G(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
            G(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
            G(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
            G(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
        }

        for (var i = 0; i < 8; i++)
        {
            h[i] ^= v[i] ^ v[i + 8];
        }
    }

    private static void G(Span<ulong> v, int a, int b, int c, int d, ulong x, ulong y)
    {
        v[a] = v[a] + v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
        v[a] = v[a] + v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
    }
}
