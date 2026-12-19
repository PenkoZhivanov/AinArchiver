using System.Buffers;
using System.Text;

namespace ain_console;

/// <summary>Version 2 container: one continuous input stream compressed in solid groups.</summary>
internal static class ArchiveContainerV2
{
    private static readonly byte[] Magic = "AINCNEW2"u8.ToArray();
    private const int MaxEntries = 100_000;
    private const int MaxGroups = 1_000_000;
    private const int MaxPathBytes = 4_096;
    private const long MaxEntryBytes = 1L << 40;
    private const long MaxTotalBytes = 1L << 42;

    private sealed record Item(ArchiveContainer.Source Source, string Path, byte[] PathBytes, long Offset);
    private sealed record IndexedItem(string Path, long Length, long Offset);

    public static async Task CreateAsync(string archivePath, IReadOnlyList<ArchiveContainer.Source> sources, ArchiveOptions options)
    {
        options.Validate();
        if (sources.Count is 0 or > MaxEntries) throw new InvalidDataException($"Archive must contain between 1 and {MaxEntries} files.");
        long total = 0;
        var items = new List<Item>(sources.Count);
        foreach (var source in sources)
        {
            if (source.Length < 0 || source.Length > MaxEntryBytes) throw new InvalidDataException("An input file exceeds the supported size limit.");
            var path = ArchiveContainer.NormalizeArchivePath(source.ArchivePath);
            var pathBytes = Encoding.UTF8.GetBytes(path);
            if (pathBytes.Length is 0 or > MaxPathBytes) throw new InvalidDataException("Archive path is too long.");
            items.Add(new Item(source, path, pathBytes, total));
            total = checked(total + source.Length);
            if (total > MaxTotalBytes) throw new InvalidDataException("Input set exceeds the supported total size limit.");
        }
        if (items.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new InvalidDataException("Archive contains duplicate paths.");
        var groups = total == 0 ? 0 : checked((int)((total + options.BlockSize - 1) / options.BlockSize));
        if (groups > MaxGroups) throw new InvalidDataException("Input set requires too many solid groups.");

        var fullPath = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
                using var index = new MemoryStream();
                using (var iw = new BinaryWriter(index, Encoding.UTF8, leaveOpen: true))
                {
                    iw.Write(Magic); iw.Write((ushort)2); iw.Write((ushort)1); // flag bit 0 = solid
                    iw.Write((uint)options.BlockSize); iw.Write((uint)items.Count); iw.Write((uint)groups);
                    foreach (var item in items)
                    {
                        iw.Write((ushort)item.PathBytes.Length); iw.Write(item.PathBytes); iw.Write((byte)1);
                        iw.Write(item.Source.Length); iw.Write(item.Offset);
                    }
                }
                var indexBytes = index.ToArray();
                await output.WriteAsync(indexBytes);
                writer.Write(Crc32C.Compute(indexBytes));

                var buffer = ArrayPool<byte>.Shared.Rent(options.BlockSize);
                try
                {
                    var sourceIndex = 0;
                    FileStream? current = null;
                    try
                    {
                        for (var group = 0; group < groups; group++)
                        {
                            var rawSize = (int)Math.Min(options.BlockSize, total - (long)group * options.BlockSize);
                            var filled = 0;
                            while (filled < rawSize)
                            {
                                while (sourceIndex < items.Count && current is null)
                                {
                                    current = new FileStream(items[sourceIndex].Source.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                                    if (current.Length != items[sourceIndex].Source.Length)
                                        throw new IOException($"Source changed while archiving: {items[sourceIndex].Source.FullPath}");
                                    if (current.Length == 0) { await current.DisposeAsync(); current = null; sourceIndex++; }
                                }
                                if (current is null) throw new EndOfStreamException("Source files changed while archiving.");
                                var remaining = (int)Math.Min(rawSize - filled, current.Length - current.Position);
                                await ReadExactlyAsync(current, buffer.AsMemory(filled, remaining));
                                filled += remaining;
                                if (current.Position == current.Length) { await current.DisposeAsync(); current = null; sourceIndex++; }
                            }
                            var (codec, payload) = Encode(buffer.AsSpan(0, rawSize), options);
                            writer.Write(codec); writer.Write((uint)payload.Length); writer.Write((uint)rawSize);
                            writer.Write(Crc32C.Compute(buffer.AsSpan(0, rawSize)));
                            await output.WriteAsync(payload);
                        }
                    }
                    finally { if (current is not null) await current.DisposeAsync(); }
                    await output.FlushAsync(); output.Flush(flushToDisk: true);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }

    public static async Task<bool> IsV2Async(string archivePath)
    {
        var bytes = new byte[8];
        await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8, FileOptions.Asynchronous);
        var n = await stream.ReadAsync(bytes);
        return n == 8 && bytes.AsSpan().SequenceEqual(Magic);
    }

    public static async Task<IReadOnlyList<ArchiveContainer.Entry>> ReadAsync(string archivePath, string? destination, bool listOnly)
    {
        await using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        using var index = new MemoryStream();
        using var iw = new BinaryWriter(index, Encoding.UTF8, leaveOpen: true);
        var magic = ReadExact(reader, 8);
        if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not a supported v2 archive.");
        iw.Write(magic);
        var version = reader.ReadUInt16(); iw.Write(version);
        var flags = reader.ReadUInt16(); iw.Write(flags);
        var groupSize = reader.ReadUInt32(); iw.Write(groupSize);
        var entryCount = reader.ReadUInt32(); iw.Write(entryCount);
        var groupCount = reader.ReadUInt32(); iw.Write(groupCount);
        if (version != 2 || flags != 1) throw new InvalidDataException("Unsupported v2 archive version or flags.");
        if (groupSize is not (262_144 or 1_048_576 or 4_194_304)) throw new InvalidDataException("Invalid solid group size.");
        if (entryCount is 0 or > MaxEntries || groupCount > MaxGroups) throw new InvalidDataException("Invalid entry or group count.");
        var entries = new List<IndexedItem>((int)entryCount);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        for (var i = 0; i < entryCount; i++)
        {
            var pathLength = reader.ReadUInt16(); iw.Write(pathLength);
            if (pathLength is 0 or > MaxPathBytes) throw new InvalidDataException("Invalid path length.");
            var pathBytes = ReadExact(reader, pathLength); iw.Write(pathBytes);
            var decoded = new UTF8Encoding(false, true).GetString(pathBytes);
            var path = ArchiveContainer.NormalizeArchivePath(decoded);
            if (path != decoded || !names.Add(path)) throw new InvalidDataException("Noncanonical or duplicate archive path.");
            var type = reader.ReadByte(); iw.Write(type);
            if (type != 1) throw new InvalidDataException("Unsupported entry type.");
            var length = reader.ReadInt64(); iw.Write(length);
            var offset = reader.ReadInt64(); iw.Write(offset);
            if (length < 0 || length > MaxEntryBytes || offset != total) throw new InvalidDataException("Invalid entry size or solid offset.");
            total = checked(total + length);
            if (total > MaxTotalBytes) throw new InvalidDataException("Archive size exceeds limits.");
            entries.Add(new IndexedItem(path, length, offset));
        }
        var expectedGroups = total == 0 ? 0UL : (ulong)((total + groupSize - 1) / groupSize);
        if (groupCount != expectedGroups) throw new InvalidDataException("Solid group count mismatch.");
        iw.Flush();
        if (reader.ReadUInt32() != Crc32C.Compute(index.GetBuffer().AsSpan(0, checked((int)index.Length))))
            throw new InvalidDataException("Header/index checksum mismatch.");

        string? root = destination is null || listOnly ? null : Path.GetFullPath(destination);
        if (root is not null)
        {
            Directory.CreateDirectory(root);
            foreach (var entry in entries) _ = ArchiveContainer.ResolveSafePath(root, entry.Path);
        }
        var staging = root is null ? null : Path.Combine(Path.GetTempPath(), "ain-solid-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var rawFile = staging is null ? null : new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var raw = ArrayPool<byte>.Shared.Rent((int)groupSize);
            try
            {
                for (var group = 0; group < groupCount; group++)
                {
                    var codec = reader.ReadUInt16(); var storedSize = reader.ReadUInt32(); var rawSize = reader.ReadUInt32(); var checksum = reader.ReadUInt32();
                    var expectedRaw = (uint)Math.Min((long)groupSize, total - (long)group * groupSize);
                    if (rawSize != expectedRaw || storedSize == 0 || storedSize > groupSize * 2) throw new InvalidDataException("Invalid solid group descriptor.");
                    if (codec == 0)
                    {
                        if (storedSize != rawSize) throw new InvalidDataException("Invalid raw group size.");
                        await ReadExactlyAsync(input, raw.AsMemory(0, (int)rawSize));
                    }
                    else
                    {
                        var payload = new byte[(int)storedSize]; await ReadExactlyAsync(input, payload);
                        var tokenLimit = checked((int)rawSize * 2);
                        byte[] tokens = codec switch
                        {
                            1 => payload,
                            2 => HuffmanCodec.Decode(payload, tokenLimit),
                            3 => AnsCodec.Decode(payload, tokenLimit),
                            _ => throw new InvalidDataException($"Unsupported group codec: {codec}.")
                        };
                        if (codec == 1) Lz77Codec.Decode(tokens, raw.AsSpan(0, (int)rawSize));
                        else Lz77Codec.Decode(tokens, raw.AsSpan(0, (int)rawSize));
                    }
                    if (Crc32C.Compute(raw.AsSpan(0, (int)rawSize)) != checksum) throw new InvalidDataException($"Checksum mismatch in solid group {group}.");
                    if (rawFile is not null) await rawFile.WriteAsync(raw.AsMemory(0, (int)rawSize));
                }
                if (input.Position != input.Length) throw new InvalidDataException("Unexpected trailing data.");
            }
            finally { ArrayPool<byte>.Shared.Return(raw); }
            if (rawFile is not null)
            {
                await rawFile.FlushAsync(); rawFile.Flush(flushToDisk: true); await rawFile.DisposeAsync();
                foreach (var entry in entries)
                {
                    var final = ArchiveContainer.ResolveSafePath(root!, entry.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                    var temp = final + ".tmp-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        await using (var src = new FileStream(staging!, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
                        await using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                        {
                            src.Position = entry.Offset;
                            var remaining = entry.Length;
                            var chunk = new byte[128 * 1024];
                            while (remaining > 0) { var n = (int)Math.Min(chunk.Length, remaining); await ReadExactlyAsync(src, chunk.AsMemory(0, n)); await dst.WriteAsync(chunk.AsMemory(0, n)); remaining -= n; }
                            await dst.FlushAsync(); dst.Flush(flushToDisk: true);
                        }
                        File.Move(temp, final, overwrite: true);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
            }
        }
        finally { if (staging is not null && File.Exists(staging)) File.Delete(staging); }
        return entries.Select(e => new ArchiveContainer.Entry(e.Path, e.Length,
            e.Length == 0 ? 0U : checked((uint)((e.Length + groupSize - 1) / groupSize)))).ToArray();
    }

    private static (ushort Codec, byte[] Payload) Encode(ReadOnlySpan<byte> raw, ArchiveOptions options)
    {
        var effort = options.Profile switch { CompressionProfile.Fast => 32, CompressionProfile.Balanced => 64, _ => 256 };
        var tokens = Lz77Codec.Encode(raw, effort, options.Profile != CompressionProfile.Fast, options.Profile == CompressionProfile.Maximum);
        var huffman = HuffmanCodec.Encode(tokens);
        var ans = options.EnableExperimentalAns ? AnsCodec.Encode(tokens) : null;
        ushort codec = 0; byte[] selected = raw.ToArray();
        if (tokens.Length < selected.Length) { codec = 1; selected = tokens; }
        if (huffman is not null && huffman.Length < selected.Length) { codec = 2; selected = huffman; }
        if (ans is not null && ans.Length < selected.Length) { codec = 3; selected = ans; }
        return (codec, selected);
    }

    private static byte[] ReadExact(BinaryReader reader, int length) { var b = reader.ReadBytes(length); if (b.Length != length) throw new EndOfStreamException("Truncated archive."); return b; }
    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length) { var n = await stream.ReadAsync(buffer[offset..]); if (n == 0) throw new EndOfStreamException("Truncated archive payload."); offset += n; }
    }
}
