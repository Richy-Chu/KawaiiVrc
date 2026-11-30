using System.IO;

namespace VrcCompanion.Services;

/// <summary>
/// A raw LZMA1 decoder, enough to read the blocks of a UnityFS bundle. Unity stores a
/// block as the five property bytes followed by the compressed stream, with the decoded
/// size in the bundle's block table, so there is no archive header to parse here.
/// The algorithm is the reference LZMA decoder: a binary range coder over probability
/// models, with literals and length/distance pairs and the four repeat distances.
/// </summary>
internal static class LzmaDecoder
{
    private const int NumStates = 12;
    private const int NumPosStates = 16;
    private const int NumLenToPosStates = 4;
    private const int StartPosModelIndex = 4;
    private const int EndPosModelIndex = 14;
    private const int NumFullDistances = 1 << (EndPosModelIndex >> 1);
    private const int MatchMinLength = 2;

    /// <summary>Decodes at most <paramref name="outputSize"/> bytes; a limit lets a caller read only the start.</summary>
    public static byte[] Decode(
        byte[] input,
        int offset,
        int count,
        byte[] properties,
        int outputSize)
    {
        if (outputSize <= 0)
        {
            return Array.Empty<byte>();
        }

        if (properties is null || properties.Length < 5)
        {
            throw new InvalidDataException("The LZMA block has no properties.");
        }

        var property = properties[0];
        var literalContextBits = property % 9;
        var remainder = property / 9;
        var literalPositionBits = remainder % 5;
        var positionBits = remainder / 5;
        if (literalContextBits + literalPositionBits > 4 || positionBits > 4)
        {
            throw new InvalidDataException("The LZMA block has unsupported properties.");
        }

        var coder = new RangeDecoder(input, offset, count);
        var literalProbs = NewProbs(0x300 << (literalContextBits + literalPositionBits));
        var isMatch = NewProbs(NumStates * NumPosStates);
        var isRep = NewProbs(NumStates);
        var isRepG0 = NewProbs(NumStates);
        var isRepG1 = NewProbs(NumStates);
        var isRepG2 = NewProbs(NumStates);
        var isRep0Long = NewProbs(NumStates * NumPosStates);
        var posSlot = NewProbs(NumLenToPosStates * 64);
        var posDecoders = NewProbs(NumFullDistances - EndPosModelIndex);
        var align = NewProbs(16);
        var lengthDecoder = new LengthDecoder();
        var repLengthDecoder = new LengthDecoder();

        var output = new byte[outputSize];
        var position = 0;
        var state = 0;
        uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
        var posStateMask = (1 << positionBits) - 1;
        var literalPosMask = (1 << literalPositionBits) - 1;
        var literalStateMask = (1 << literalContextBits) - 1;

        while (position < outputSize)
        {
            var posState = position & posStateMask;
            if (coder.DecodeBit(isMatch, (state << 4) + posState) == 0)
            {
                var previous = position > 0 ? output[position - 1] : (byte)0;
                var probOffset = 0x300 * (((position & literalPosMask) << literalContextBits) +
                                          ((previous >> (8 - literalContextBits)) & literalStateMask));
                var symbol = 1;
                if (state >= 7)
                {
                    var matchByte = output[position - (int)rep0 - 1];
                    do
                    {
                        var matchBit = (matchByte >> 7) & 1;
                        matchByte <<= 1;
                        var bit = coder.DecodeBit(literalProbs, probOffset + ((1 + matchBit) << 8) + symbol);
                        symbol = (symbol << 1) | bit;
                        if (matchBit != bit)
                        {
                            break;
                        }
                    }
                    while (symbol < 0x100);
                }

                while (symbol < 0x100)
                {
                    symbol = (symbol << 1) | coder.DecodeBit(literalProbs, probOffset + symbol);
                }

                output[position++] = (byte)symbol;
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                continue;
            }

            int length;
            if (coder.DecodeBit(isRep, state) != 0)
            {
                if (coder.DecodeBit(isRepG0, state) == 0)
                {
                    if (coder.DecodeBit(isRep0Long, (state << 4) + posState) == 0)
                    {
                        state = state < 7 ? 9 : 11;
                        output[position] = output[position - (int)rep0 - 1];
                        position++;
                        continue;
                    }
                }
                else
                {
                    uint distance;
                    if (coder.DecodeBit(isRepG1, state) == 0)
                    {
                        distance = rep1;
                    }
                    else
                    {
                        if (coder.DecodeBit(isRepG2, state) == 0)
                        {
                            distance = rep2;
                        }
                        else
                        {
                            distance = rep3;
                            rep3 = rep2;
                        }

                        rep2 = rep1;
                    }

                    rep1 = rep0;
                    rep0 = distance;
                }

                length = repLengthDecoder.Decode(coder, posState) + MatchMinLength;
                state = state < 7 ? 8 : 11;
            }
            else
            {
                rep3 = rep2;
                rep2 = rep1;
                rep1 = rep0;
                length = lengthDecoder.Decode(coder, posState) + MatchMinLength;
                state = state < 7 ? 7 : 10;
                var lenToPosState = Math.Min(length - MatchMinLength, NumLenToPosStates - 1);
                var slot = DecodeBitTree(coder, posSlot, lenToPosState << 6, 6);
                if (slot < StartPosModelIndex)
                {
                    rep0 = (uint)slot;
                }
                else
                {
                    var directBits = (slot >> 1) - 1;
                    rep0 = (uint)((2 | (slot & 1)) << directBits);
                    if (slot < EndPosModelIndex)
                    {
                        // The reference decoder starts this tree one entry before the slot, which
                        // is what keeps the last slot inside the 114-entry table.
                        rep0 += (uint)DecodeReverseBitTree(coder, posDecoders, (int)rep0 - slot - 1, directBits);
                    }
                    else
                    {
                        rep0 += coder.DecodeDirectBits(directBits - 4) << 4;
                        rep0 += (uint)DecodeReverseBitTree(coder, align, 0, 4);
                        if (rep0 == uint.MaxValue)
                        {
                            break;
                        }
                    }
                }
            }

            var distance0 = (int)rep0 + 1;
            if (distance0 > position)
            {
                throw new InvalidDataException("The LZMA block refers to data before it starts.");
            }

            var copy = Math.Min(length, outputSize - position);
            for (var index = 0; index < copy; index++)
            {
                output[position] = output[position - distance0];
                position++;
            }
        }

        return output;
    }

    private static ushort[] NewProbs(int count)
    {
        var probs = new ushort[count];
        Array.Fill(probs, (ushort)1024);
        return probs;
    }

    private static int DecodeBitTree(RangeDecoder coder, ushort[] probs, int offset, int bits)
    {
        var symbol = 1;
        for (var index = 0; index < bits; index++)
        {
            symbol = (symbol << 1) | coder.DecodeBit(probs, offset + symbol);
        }

        return symbol - (1 << bits);
    }

    private static int DecodeReverseBitTree(RangeDecoder coder, ushort[] probs, int offset, int bits)
    {
        var symbol = 1;
        var result = 0;
        for (var index = 0; index < bits; index++)
        {
            var bit = coder.DecodeBit(probs, offset + symbol);
            symbol = (symbol << 1) | bit;
            result |= bit << index;
        }

        return result;
    }

    /// <summary>LZMA's length model: short, mid and long lengths over the position state.</summary>
    private sealed class LengthDecoder
    {
        private readonly ushort[] _choice = NewProbs(2);
        private readonly ushort[][] _low = new ushort[NumPosStates][];
        private readonly ushort[][] _mid = new ushort[NumPosStates][];
        private readonly ushort[] _high = NewProbs(256);

        public LengthDecoder()
        {
            for (var index = 0; index < NumPosStates; index++)
            {
                _low[index] = NewProbs(8);
                _mid[index] = NewProbs(8);
            }
        }

        public int Decode(RangeDecoder coder, int posState)
        {
            if (coder.DecodeBit(_choice, 0) == 0)
            {
                return DecodeBitTree(coder, _low[posState], 0, 3);
            }

            if (coder.DecodeBit(_choice, 1) == 0)
            {
                return 8 + DecodeBitTree(coder, _mid[posState], 0, 3);
            }

            return 16 + DecodeBitTree(coder, _high, 0, 8);
        }
    }

    /// <summary>The binary range coder every LZMA symbol goes through.</summary>
    private sealed class RangeDecoder
    {
        private readonly byte[] _data;
        private readonly int _end;
        private uint _code;
        private uint _range = uint.MaxValue;
        private int _position;

        public RangeDecoder(byte[] data, int offset, int count)
        {
            _data = data;
            _position = offset;
            _end = offset + count;

            for (var index = 0; index < 5; index++)
            {
                _code = (_code << 8) | NextByte();
            }
        }

        private byte NextByte()
        {
            if (_position >= _end)
            {
                // A truncated block reads as zero rather than throwing mid-symbol; the
                // caller already knows the expected size and treats short output as unknown.
                return 0;
            }

            return _data[_position++];
        }

        public int DecodeBit(ushort[] probs, int index)
        {
            var prob = probs[index];
            var bound = (_range >> 11) * prob;
            int bit;
            if (_code < bound)
            {
                _range = bound;
                prob += (ushort)((2048 - prob) >> 5);
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                prob -= (ushort)(prob >> 5);
                bit = 1;
            }

            probs[index] = prob;
            if (_range < 0x01000000)
            {
                _range <<= 8;
                _code = (_code << 8) | NextByte();
            }

            return bit;
        }

        public uint DecodeDirectBits(int count)
        {
            uint result = 0;
            while (count-- > 0)
            {
                _range >>= 1;
                uint bit;
                if (_code >= _range)
                {
                    _code -= _range;
                    bit = 1;
                }
                else
                {
                    bit = 0;
                }

                if (_range < 0x01000000)
                {
                    _range <<= 8;
                    _code = (_code << 8) | NextByte();
                }

                result = (result << 1) | bit;
            }

            return result;
        }
    }
}
