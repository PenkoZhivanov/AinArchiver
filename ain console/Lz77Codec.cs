using System.Buffers.Binary;

namespace ain_console;

/// <summary>
/// Block-local LZ77 codec. Tokens use one control byte; literals are followed by
/// 1..128 bytes, matches by a little-endian uint16 distance.
/// </summary>
internal static class Lz77Codec
{
    public const int WindowSize = 32 * 1024;
    private const int MinMatch = 3;
    private const int MaxMatch = 130;
    private const int HashSize = 1 << 16;

    public static byte[] Encode(ReadOnlySpan<byte> input, int searchDepth, bool optimalParsing = false, bool fullOptimal = false)
    {
        if (!optimalParsing) return EncodeGreedy(input, searchDepth);

        var seed = EncodeGreedy(input, searchDepth);
        if (seed.Length >= input.Length || (long)seed.Length * 5 <= (long)input.Length * 3)
            return seed;
        var costs = HuffmanCodec.GetCodeLengths(seed);
        if (costs is null) return seed;
        var firstPass = EncodeOptimal(input, searchDepth, costs, fullOptimal);
        var refinedCosts = HuffmanCodec.GetCodeLengths(firstPass);
        if (refinedCosts is null) return firstPass;
        var secondPass = EncodeOptimal(input, searchDepth, refinedCosts, fullOptimal);
        var firstSize = HuffmanCodec.Encode(firstPass)?.Length ?? firstPass.Length;
        var secondSize = HuffmanCodec.Encode(secondPass)?.Length ?? secondPass.Length;
        return secondSize < firstSize ? secondPass : firstPass;
    }

    private static byte[] EncodeGreedy(ReadOnlySpan<byte> input, int searchDepth)
    {
        if (input.IsEmpty) return [];
        using var output = new MemoryStream(input.Length);
        var heads = new int[HashSize];
        Array.Fill(heads, -1);
        var previous = new int[input.Length];
        Array.Fill(previous, -1);
        var literalStart = 0;
        var position = 0;
        var usedLazyMatch = false;
        Span<byte> distanceBytes = stackalloc byte[2];

        while (position < input.Length)
        {
            var (bestLength, bestDistance) = FindBestMatch(input, position, searchDepth, heads, previous);

            if (bestLength >= MinMatch)
            {
                // Lazy parsing can save a short match when the next byte begins
                // a substantially longer one. Insert this position first so it
                // is available to the following lookup and later match copies.
                Insert(input, position, heads, previous);
                if (position + 1 < input.Length)
                {
                    var (nextLength, _) = FindBestMatch(input, position + 1, searchDepth, heads, previous);
                    if (nextLength > bestLength + 1)
                    {
                        usedLazyMatch = true;
                        position++;
                        if (position - literalStart == 128)
                        {
                            WriteLiterals(output, input.Slice(literalStart, 128));
                            literalStart = position;
                        }
                        continue;
                    }
                }

                WriteLiterals(output, input.Slice(literalStart, position - literalStart));
                output.WriteByte((byte)(0x80 | (bestLength - MinMatch)));
                BinaryPrimitives.WriteUInt16LittleEndian(distanceBytes, (ushort)bestDistance);
                output.Write(distanceBytes);
                var end = position + bestLength;
                position++;
                while (position < end) Insert(input, position++, heads, previous);
                literalStart = position;
            }
            else
            {
                Insert(input, position, heads, previous);
                position++;
                if (position - literalStart == 128)
                {
                    WriteLiterals(output, input.Slice(literalStart, 128));
                    literalStart = position;
                }
            }
        }

        WriteLiterals(output, input[literalStart..]);
        var lazyResult = output.ToArray();
        if (!usedLazyMatch) return lazyResult;

        // Token count alone is not enough: a different parse can change the
        // Huffman model. Keep the v2 parse when it gives a smaller final payload.
        var v2Result = EncodeGreedyV2(input, searchDepth);
        var lazySize = HuffmanCodec.Encode(lazyResult)?.Length ?? lazyResult.Length;
        var v2Size = HuffmanCodec.Encode(v2Result)?.Length ?? v2Result.Length;
        return lazySize < v2Size ? lazyResult : v2Result;
    }

    // Kept in v3's benchmark harness as the exact v2 greedy baseline.
    internal static byte[] EncodeGreedyV2(ReadOnlySpan<byte> input, int searchDepth)
    {
        if (input.IsEmpty) return [];
        using var output = new MemoryStream(input.Length);
        var heads = new int[HashSize];
        Array.Fill(heads, -1);
        var previous = new int[input.Length];
        Array.Fill(previous, -1);
        var literalStart = 0;
        var position = 0;
        Span<byte> distanceBytes = stackalloc byte[2];

        while (position < input.Length)
        {
            var (bestLength, bestDistance) = FindBestMatch(input, position, searchDepth, heads, previous);
            if (bestLength >= MinMatch)
            {
                WriteLiterals(output, input.Slice(literalStart, position - literalStart));
                output.WriteByte((byte)(0x80 | (bestLength - MinMatch)));
                BinaryPrimitives.WriteUInt16LittleEndian(distanceBytes, (ushort)bestDistance);
                output.Write(distanceBytes);
                var end = position + bestLength;
                while (position < end) Insert(input, position++, heads, previous);
                literalStart = position;
            }
            else
            {
                Insert(input, position, heads, previous);
                position++;
                if (position - literalStart == 128)
                {
                    WriteLiterals(output, input.Slice(literalStart, 128));
                    literalStart = position;
                }
            }
        }
        WriteLiterals(output, input[literalStart..]);
        return output.ToArray();
    }

    private static (int Length, int Distance) FindBestMatch(ReadOnlySpan<byte> input, int position, int searchDepth,
        int[] heads, int[] previous)
    {
        var bestLength = 0;
        var bestDistance = 0;
        if (position + MinMatch > input.Length) return (bestLength, bestDistance);
        var candidate = heads[Hash(input, position)];
        var searched = 0;
        var maxLength = Math.Min(MaxMatch, input.Length - position);
        while (candidate >= 0 && position - candidate <= WindowSize && searched < searchDepth)
        {
            var length = MatchLength(input, candidate, position, maxLength);
            if (length > bestLength)
            {
                bestLength = length;
                bestDistance = position - candidate;
                if (length == maxLength) break;
            }
            candidate = previous[candidate];
            searched++;
        }
        return (bestLength, bestDistance);
    }

    private static byte[] EncodeOptimal(ReadOnlySpan<byte> input, int searchDepth, byte[] codeLengths, bool fullOptimal)
    {
        if (input.IsEmpty) return [];
        var size = input.Length;
        var heads = new int[HashSize];
        Array.Fill(heads, -1);
        var previous = new int[size];
        Array.Fill(previous, -1);

        // Build each position's chain of earlier occurrences once. The reverse
        // DP can then score several distance candidates without retaining a
        // large per-position match table.
        for (var position = 0; position < size; position++)
            Insert(input, position, heads, previous);

        var literalCosts = new byte[size];
        var literalPrefixCosts = new long[size + 1];
        for (var i = 0; i < size; i++)
        {
            literalCosts[i] = SymbolCost(codeLengths, input[i]);
            literalPrefixCosts[i + 1] = literalPrefixCosts[i] + literalCosts[i];
        }

        var bestCosts = new long[size + 1];
        var decisions = new short[size]; // positive = literal run, negative = match length
        var chosenDistances = new ushort[size];
        var exactDistanceCosts = new byte[MaxMatch + 1];
        var exactDistances = new ushort[MaxMatch + 1];
        const long infinity = long.MaxValue / 4;
        bestCosts[size] = 0;
        int[]? literalChoices = fullOptimal ? null : [1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128];
        int[]? matchChoices = fullOptimal ? null : [3, 4, 5, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 130];

        for (var position = size - 1; position >= 0; position--)
        {
            var maxLiteral = Math.Min(128, size - position);
            var best = infinity;
            var bestDecision = 1;
            ushort bestDecisionDistance = 0;
            if (fullOptimal)
            {
                for (var length = 1; length <= maxLiteral; length++)
                    ConsiderLiteral(length);
            }
            else
            {
                foreach (var length in literalChoices!)
                    if (length <= maxLiteral) ConsiderLiteral(length);
                if (!literalChoices!.Contains(maxLiteral)) ConsiderLiteral(maxLiteral);
            }

            Array.Fill(exactDistanceCosts, byte.MaxValue);
            var candidate = position >= MinMatch ? previous[position] : -1;
            var searched = 0;
            var maxMatch = 0;
            var maxLengthAtPosition = Math.Min(MaxMatch, size - position);
            var distanceSearchLimit = Math.Min(searchDepth, fullOptimal ? 16 : 8);
            while (candidate >= 0 && position - candidate <= WindowSize && searched < distanceSearchLimit)
            {
                var matchLength = MatchLength(input, candidate, position, maxLengthAtPosition);
                if (matchLength >= MinMatch)
                {
                    maxMatch = Math.Max(maxMatch, matchLength);
                    var distance = position - candidate;
                    var distanceCost = (byte)(SymbolCost(codeLengths, (byte)distance)
                                               + SymbolCost(codeLengths, (byte)(distance >> 8)));
                    if (distanceCost < exactDistanceCosts[matchLength])
                    {
                        exactDistanceCosts[matchLength] = distanceCost;
                        exactDistances[matchLength] = (ushort)distance;
                    }
                    if (matchLength == maxLengthAtPosition && distanceCost == 2) break;
                }
                candidate = previous[candidate];
                searched++;
            }

            // For each match length, keep the cheapest distance among all
            // examined candidates that can produce at least that many bytes.
            var cheapestDistanceCost = byte.MaxValue;
            ushort cheapestDistance = 0;
            for (var length = maxMatch; length >= MinMatch; length--)
            {
                if (exactDistanceCosts[length] < cheapestDistanceCost)
                {
                    cheapestDistanceCost = exactDistanceCosts[length];
                    cheapestDistance = exactDistances[length];
                }
                exactDistanceCosts[length] = cheapestDistanceCost;
                exactDistances[length] = cheapestDistance;
            }

            if (maxMatch >= MinMatch)
            {
                if (fullOptimal)
                {
                    for (var length = MinMatch; length <= maxMatch; length++)
                        if (exactDistanceCosts[length] != byte.MaxValue) ConsiderMatch(length);
                }
                else
                {
                    foreach (var length in matchChoices!)
                        if (length <= maxMatch && exactDistanceCosts[length] != byte.MaxValue) ConsiderMatch(length);
                    if (!matchChoices!.Contains(maxMatch) && exactDistanceCosts[maxMatch] != byte.MaxValue)
                        ConsiderMatch(maxMatch);
                }
            }

            bestCosts[position] = best;
            decisions[position] = (short)bestDecision;
            chosenDistances[position] = bestDecisionDistance;

            void ConsiderLiteral(int length)
            {
                var controlCost = SymbolCost(codeLengths, (byte)(length - 1));
                var byteCost = literalPrefixCosts[position + length] - literalPrefixCosts[position];
                var candidateCost = controlCost + byteCost + bestCosts[position + length];
                if (candidateCost < best)
                {
                    best = candidateCost;
                    bestDecision = length;
                }
            }

            void ConsiderMatch(int length)
            {
                var tokenCost = SymbolCost(codeLengths, (byte)(0x80 | (length - MinMatch)))
                                + exactDistanceCosts[length];
                var candidateCost = tokenCost + bestCosts[position + length];
                if (candidateCost < best)
                {
                    best = candidateCost;
                    bestDecision = -length;
                    bestDecisionDistance = exactDistances[length];
                }
            }
        }

        using var output = new MemoryStream(input.Length);
        Span<byte> distanceBytes = stackalloc byte[2];
        for (var position = 0; position < size;)
        {
            var decision = decisions[position];
            if (decision > 0)
            {
                var length = decision;
                output.WriteByte((byte)(length - 1));
                output.Write(input.Slice(position, length));
                position += length;
            }
            else
            {
                var length = -decision;
                output.WriteByte((byte)(0x80 | (length - MinMatch)));
                BinaryPrimitives.WriteUInt16LittleEndian(distanceBytes, chosenDistances[position]);
                output.Write(distanceBytes);
                position += length;
            }
        }
        return output.ToArray();
    }

    private static byte SymbolCost(byte[] codeLengths, byte symbol)
    {
        var cost = codeLengths[symbol];
        return cost == 0 ? (byte)9 : cost;
    }

    public static void Decode(ReadOnlySpan<byte> encoded, Span<byte> output)
    {
        var inputPosition = 0;
        var outputPosition = 0;
        while (inputPosition < encoded.Length)
        {
            var control = encoded[inputPosition++];
            if ((control & 0x80) == 0)
            {
                var length = (control & 0x7f) + 1;
                if (length > encoded.Length - inputPosition || length > output.Length - outputPosition)
                    throw new InvalidDataException("Invalid LZ77 literal run.");
                encoded.Slice(inputPosition, length).CopyTo(output[outputPosition..]);
                inputPosition += length;
                outputPosition += length;
                continue;
            }

            var matchLength = (control & 0x7f) + MinMatch;
            if (encoded.Length - inputPosition < 2) throw new InvalidDataException("Truncated LZ77 match.");
            var distance = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(inputPosition, 2));
            inputPosition += 2;
            if (distance == 0 || distance > WindowSize || distance > outputPosition || matchLength > output.Length - outputPosition)
                throw new InvalidDataException("Invalid LZ77 match reference.");

            for (var i = 0; i < matchLength; i++)
                output[outputPosition + i] = output[outputPosition + i - distance];
            outputPosition += matchLength;
        }

        if (outputPosition != output.Length) throw new InvalidDataException("LZ77 output size mismatch.");
    }

    private static void WriteLiterals(Stream output, ReadOnlySpan<byte> literals)
    {
        while (!literals.IsEmpty)
        {
            var length = Math.Min(128, literals.Length);
            output.WriteByte((byte)(length - 1));
            output.Write(literals[..length]);
            literals = literals[length..];
        }
    }

    private static void Insert(ReadOnlySpan<byte> input, int position, int[] heads, int[] previous)
    {
        if (position + MinMatch > input.Length) return;
        var hash = Hash(input, position);
        previous[position] = heads[hash];
        heads[hash] = position;
    }

    private static int Hash(ReadOnlySpan<byte> input, int position)
    {
        var value = (input[position] * 251 + input[position + 1]) * 251 + input[position + 2];
        return (value ^ (value >> 16)) & (HashSize - 1);
    }

    private static int MatchLength(ReadOnlySpan<byte> input, int candidate, int position, int maximum)
    {
        var length = 0;
        while (length + sizeof(ulong) <= maximum)
        {
            var left = BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(candidate + length, sizeof(ulong)));
            var right = BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(position + length, sizeof(ulong)));
            var difference = left ^ right;
            if (difference != 0)
                return length + System.Numerics.BitOperations.TrailingZeroCount(difference) / 8;
            length += sizeof(ulong);
        }
        while (length < maximum && input[candidate + length] == input[position + length]) length++;
        return length;
    }
}
