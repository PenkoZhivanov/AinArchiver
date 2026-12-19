using System.Buffers.Binary;

namespace ain_console;

/// <summary>Experimental byte rANS codec with a normalized 12-bit static model.</summary>
internal static class AnsCodec
{
    private const int ScaleBits = 12;
    private const int Scale = 1 << ScaleBits;
    private const uint RansByteLowerBound = 1 << 23;

    public static byte[]? Encode(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty) return null;
        Span<uint> counts = stackalloc uint[256];
        counts.Clear();
        foreach (var value in input) counts[value]++;
        var frequencies = Normalize(counts, input.Length);
        var cumulative = new int[256];
        var activeSymbols = new List<byte>();
        var sum = 0;
        for (var symbol = 0; symbol < 256; symbol++)
        {
            cumulative[symbol] = sum;
            if (frequencies[symbol] == 0) continue;
            activeSymbols.Add((byte)symbol);
            sum += frequencies[symbol];
        }
        if (sum != Scale) throw new InvalidOperationException("ANS normalization did not sum to the model scale.");

        var emitted = new List<byte>();
        ulong state = RansByteLowerBound;
        for (var i = input.Length - 1; i >= 0; i--)
        {
            var symbol = input[i];
            var frequency = (uint)frequencies[symbol];
            var maximumState = ((ulong)(RansByteLowerBound >> ScaleBits) << 8) * frequency;
            while (state >= maximumState)
            {
                emitted.Add((byte)state);
                state >>= 8;
            }
            state = ((state / frequency) << ScaleBits) + (state % frequency) + (uint)cumulative[symbol];
        }

        using var output = new MemoryStream();
        Span<byte> u32 = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)input.Length);
        output.Write(u32);
        Span<byte> u16 = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)activeSymbols.Count);
        output.Write(u16);
        foreach (var symbol in activeSymbols)
        {
            output.WriteByte(symbol);
            BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)frequencies[symbol]);
            output.Write(u16);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(u32, checked((uint)state));
        output.Write(u32);
        for (var i = emitted.Count - 1; i >= 0; i--) output.WriteByte(emitted[i]);
        return output.ToArray();
    }

    public static byte[] Decode(ReadOnlySpan<byte> payload, int maximumOutputLength)
    {
        var offset = 0;
        var outputLength = ReadUInt32(payload, ref offset);
        if (outputLength == 0 || outputLength > maximumOutputLength)
            throw new InvalidDataException("Invalid ANS decoded size.");
        var activeCount = ReadUInt16(payload, ref offset);
        if (activeCount is 0 or > 256) throw new InvalidDataException("Invalid ANS alphabet size.");

        Span<ushort> frequencies = stackalloc ushort[256];
        Span<ushort> cumulative = stackalloc ushort[256];
        Span<byte> symbolBySlot = stackalloc byte[Scale];
        frequencies.Clear();
        cumulative.Clear();
        var running = 0;
        for (var i = 0; i < activeCount; i++)
        {
            if (offset >= payload.Length) throw new InvalidDataException("Truncated ANS model.");
            var symbol = payload[offset++];
            var frequency = ReadUInt16(payload, ref offset);
            if (frequency == 0 || frequencies[symbol] != 0)
                throw new InvalidDataException("Invalid or duplicate ANS symbol frequency.");
            if (running + frequency > Scale) throw new InvalidDataException("ANS model exceeds its scale.");
            frequencies[symbol] = frequency;
            cumulative[symbol] = (ushort)running;
            symbolBySlot.Slice(running, frequency).Fill(symbol);
            running += frequency;
        }
        if (running != Scale) throw new InvalidDataException("ANS model does not fill its scale.");

        var state = ReadUInt32(payload, ref offset);
        if (state < RansByteLowerBound) throw new InvalidDataException("Invalid ANS initial state.");
        var result = new byte[(int)outputLength];
        for (var i = 0; i < result.Length; i++)
        {
            var slot = (int)(state & (Scale - 1));
            var symbol = symbolBySlot[slot];
            var frequency = frequencies[symbol];
            state = (uint)(frequency * (state >> ScaleBits) + (uint)(slot - cumulative[symbol]));
            while (state < RansByteLowerBound)
            {
                if (offset >= payload.Length) throw new InvalidDataException("Truncated ANS renormalization stream.");
                state = (state << 8) | payload[offset++];
            }
            result[i] = symbol;
        }

        if (offset != payload.Length || state != RansByteLowerBound)
            throw new InvalidDataException("ANS stream has an invalid final state or trailing bytes.");
        return result;
    }

    private static ushort[] Normalize(ReadOnlySpan<uint> counts, int total)
    {
        var frequencies = new ushort[256];
        var remainders = new double[256];
        var sum = 0;
        for (var symbol = 0; symbol < 256; symbol++)
        {
            if (counts[symbol] == 0) continue;
            var exact = counts[symbol] * (double)Scale / total;
            var roundedDown = Math.Max(1, (int)Math.Floor(exact));
            frequencies[symbol] = (ushort)roundedDown;
            remainders[symbol] = exact - Math.Floor(exact);
            sum += roundedDown;
        }

        while (sum < Scale)
        {
            var best = 0;
            for (var symbol = 1; symbol < 256; symbol++)
                if (counts[symbol] > counts[best]) best = symbol;
            frequencies[best]++;
            sum++;
        }

        while (sum > Scale)
        {
            var best = -1;
            for (var symbol = 0; symbol < 256; symbol++)
            {
                if (frequencies[symbol] <= 1) continue;
                if (best < 0 || frequencies[symbol] > frequencies[best]
                    || (frequencies[symbol] == frequencies[best] && remainders[symbol] < remainders[best]))
                    best = symbol;
            }
            if (best < 0) throw new InvalidOperationException("Cannot normalize ANS model.");
            frequencies[best]--;
            sum--;
        }
        return frequencies;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> payload, ref int offset)
    {
        if (payload.Length - offset < sizeof(ushort)) throw new InvalidDataException("Truncated ANS payload.");
        var value = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += sizeof(ushort);
        return value;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> payload, ref int offset)
    {
        if (payload.Length - offset < sizeof(uint)) throw new InvalidDataException("Truncated ANS payload.");
        var value = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
        offset += sizeof(uint);
        return value;
    }
}
