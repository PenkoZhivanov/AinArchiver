using System.Buffers.Binary;

namespace ain_console;

/// <summary>Canonical byte Huffman codec used on the LZ77 token stream.</summary>
internal static class HuffmanCodec
{
    private const int SymbolCount = 256;
    private const int MaxCodeLength = 24;
    private const int HeaderSize = sizeof(uint) + SymbolCount;

    private sealed class Node(int symbol, long weight, Node? left = null, Node? right = null)
    {
        public int Symbol { get; } = symbol;
        public long Weight { get; } = weight;
        public int MinSymbol { get; } = symbol >= 0 ? symbol : Math.Min(left!.MinSymbol, right!.MinSymbol);
        public Node? Left { get; } = left;
        public Node? Right { get; } = right;
    }

    public static byte[]? Encode(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty) return null;
        Span<long> frequencies = stackalloc long[SymbolCount];
        frequencies.Clear();
        foreach (var value in input) frequencies[value]++;
        var lengths = BuildLengths(frequencies);
        if (lengths is null) return null;
        var codes = BuildCodes(lengths);

        using var output = new MemoryStream();
        Span<byte> lengthBytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBytes, (uint)input.Length);
        output.Write(lengthBytes);
        output.Write(lengths);
        var bitWriter = new BitWriter(output);
        foreach (var value in input)
        {
            var (code, length) = codes[value];
            bitWriter.Write(code, length);
        }
        bitWriter.Finish();
        return output.ToArray();
    }

    public static byte[]? GetCodeLengths(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty) return null;
        Span<long> frequencies = stackalloc long[SymbolCount];
        frequencies.Clear();
        foreach (var value in input) frequencies[value]++;
        return BuildLengths(frequencies);
    }

    public static byte[] Decode(ReadOnlySpan<byte> payload, int maximumOutputLength)
    {
        if (payload.Length < HeaderSize) throw new InvalidDataException("Truncated Huffman block.");
        var outputLength = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (outputLength == 0 || outputLength > maximumOutputLength)
            throw new InvalidDataException("Invalid Huffman decoded size.");
        var lengths = payload.Slice(sizeof(uint), SymbolCount).ToArray();
        var codes = BuildCodes(lengths);
        if (codes.Count(static item => item.Length != 0) == 0)
            throw new InvalidDataException("Empty Huffman alphabet.");

        var lookup = new Dictionary<uint, byte>();
        for (var symbol = 0; symbol < SymbolCount; symbol++)
        {
            var (code, length) = codes[symbol];
            if (length != 0) lookup[Key(code, length)] = (byte)symbol;
        }

        var result = new byte[(int)outputLength];
        var reader = new BitReader(payload[HeaderSize..]);
        for (var i = 0; i < result.Length; i++)
        {
            uint code = 0;
            var found = false;
            for (var length = 1; length <= MaxCodeLength; length++)
            {
                code = (code << 1) | (uint)reader.ReadBit();
                if (lookup.TryGetValue(Key(code, length), out result[i]))
                {
                    found = true;
                    break;
                }
            }
            if (!found) throw new InvalidDataException("Invalid Huffman code.");
        }
        reader.Finish();
        return result;
    }

    private static byte[]? BuildLengths(ReadOnlySpan<long> frequencies)
    {
        var queue = new PriorityQueue<Node, (long Frequency, int MinSymbol, int Sequence)>();
        var sequence = 0;
        for (var symbol = 0; symbol < SymbolCount; symbol++)
        {
            if (frequencies[symbol] > 0)
                queue.Enqueue(new Node(symbol, frequencies[symbol]), (frequencies[symbol], symbol, sequence++));
        }
        if (queue.Count == 1)
        {
            var only = queue.Dequeue();
            var lengths = new byte[SymbolCount];
            lengths[only.Symbol] = 1;
            return lengths;
        }

        while (queue.Count > 1)
        {
            var left = queue.Dequeue();
            var right = queue.Dequeue();
            var parent = new Node(-1, checked(left.Weight + right.Weight), left, right);
            queue.Enqueue(parent, (parent.Weight, parent.MinSymbol, sequence++));
        }

        var root = queue.Dequeue();
        var result = new byte[SymbolCount];
        var stack = new Stack<(Node Node, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count != 0)
        {
            var (node, depth) = stack.Pop();
            if (node.Symbol >= 0)
            {
                if (depth is 0 or > MaxCodeLength) return null;
                result[node.Symbol] = (byte)depth;
            }
            else
            {
                stack.Push((node.Right!, depth + 1));
                stack.Push((node.Left!, depth + 1));
            }
        }
        return result;
    }

    private static (uint Code, int Length)[] BuildCodes(ReadOnlySpan<byte> lengths)
    {
        if (lengths.Length != SymbolCount) throw new InvalidDataException("Invalid Huffman table size.");
        Span<int> counts = stackalloc int[MaxCodeLength + 1];
        var maxLength = 0;
        for (var symbol = 0; symbol < lengths.Length; symbol++)
        {
            var length = lengths[symbol];
            if (length > MaxCodeLength) throw new InvalidDataException("Huffman code length exceeds limit.");
            if (length != 0)
            {
                counts[length]++;
                maxLength = Math.Max(maxLength, length);
            }
        }

        var code = 0;
        Span<uint> nextCode = stackalloc uint[MaxCodeLength + 1];
        for (var bits = 1; bits <= MaxCodeLength; bits++)
        {
            code = (code + counts[bits - 1]) << 1;
            if (code + counts[bits] > (1 << bits))
                throw new InvalidDataException("Oversubscribed Huffman table.");
            nextCode[bits] = (uint)code;
        }

        var symbols = 0;
        foreach (var length in lengths) if (length != 0) symbols++;
        if (symbols > 1)
        {
            var remainingCodes = 1;
            for (var bits = 1; bits <= maxLength; bits++)
                remainingCodes = (remainingCodes << 1) - counts[bits];
            if (remainingCodes != 0) throw new InvalidDataException("Incomplete Huffman table.");
        }

        var result = new (uint Code, int Length)[SymbolCount];
        for (var symbol = 0; symbol < SymbolCount; symbol++)
        {
            var length = lengths[symbol];
            if (length != 0) result[symbol] = (nextCode[length]++, length);
        }
        return result;
    }

    private static uint Key(uint code, int length) => ((uint)length << 24) | code;

    private sealed class BitWriter(Stream output)
    {
        private byte _value;
        private int _bits;

        public void Write(uint code, int length)
        {
            for (var bit = length - 1; bit >= 0; bit--)
            {
                _value = (byte)(((uint)_value << 1) | ((code >> bit) & 1u));
                if (++_bits == 8)
                {
                    output.WriteByte(_value);
                    _value = 0;
                    _bits = 0;
                }
            }
        }

        public void Finish()
        {
            if (_bits == 0) return;
            _value <<= 8 - _bits;
            output.WriteByte(_value);
        }
    }

    private ref struct BitReader(ReadOnlySpan<byte> input)
    {
        private int _bitPosition;
        private readonly ReadOnlySpan<byte> _input = input;

        public int ReadBit()
        {
            if (_bitPosition >= _input.Length * 8) throw new InvalidDataException("Truncated Huffman bitstream.");
            var value = (_input[_bitPosition >> 3] >> (7 - (_bitPosition & 7))) & 1;
            _bitPosition++;
            return value;
        }

        public void Finish()
        {
            var remaining = _input.Length * 8 - _bitPosition;
            if (remaining is < 0 or > 7) throw new InvalidDataException("Unexpected trailing Huffman data.");
            while (_bitPosition < _input.Length * 8)
            {
                if (ReadBit() != 0) throw new InvalidDataException("Nonzero Huffman padding bits.");
            }
        }
    }
}
