using System.Buffers;
using System.Text;

namespace ain_console;

internal static class ArchiveContainer
{
    private static readonly byte[] Magic = "AINCNEW1"u8.ToArray();
    private const ushort Version = 1;
    private const ushort RawCodec = 0;
    private const ushort Lz77CodecId = 1;
    private const ushort HuffmanCodecId = 2;
    private const ushort AnsCodecId = 3;
    private const int MaxEntries = 100_000;
    private const int MaxPathBytes = 4_096;
    private const long MaxEntryBytes = 1L << 40;
    private const long MaxTotalBytes = 1L << 42;

    internal sealed record Source(string FullPath, string ArchivePath, long Length);
    internal sealed record Entry(string Path, long Length, uint BlockCount);

    public static async Task CreateAsync(string archivePath, IReadOnlyList<Source> sources, ArchiveOptions options)
    {
        options.Validate();
        if (sources.Count is 0 or > MaxEntries)
            throw new InvalidDataException($"Archive must contain between 1 and {MaxEntries} files.");

        long totalInputSize = 0;
        foreach (var source in sources)
        {
            if (source.Length < 0 || source.Length > MaxEntryBytes)
                throw new InvalidDataException("An input file exceeds the supported size limit.");
            totalInputSize = checked(totalInputSize + source.Length);
            if (totalInputSize > MaxTotalBytes) throw new InvalidDataException("Input set exceeds the supported total size limit.");
        }

        var entries = sources.Select(s =>
        {
            var pathBytes = Encoding.UTF8.GetBytes(NormalizeArchivePath(s.ArchivePath));
            if (pathBytes.Length > MaxPathBytes) throw new InvalidDataException("Archive path is too long.");
            var count = s.Length == 0 ? 0U : checked((uint)((s.Length + options.BlockSize - 1) / options.BlockSize));
            return (Source: s, PathBytes: pathBytes, Entry: new Entry(NormalizeArchivePath(s.ArchivePath), s.Length, count));
        }).ToArray();

        if (entries.Select(x => x.Entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidDataException("Archive contains duplicate paths.");

        var fullArchivePath = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullArchivePath)!);
        var tempPath = fullArchivePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
                using var indexBuffer = new MemoryStream();
                using var indexWriter = new BinaryWriter(indexBuffer, Encoding.UTF8, leaveOpen: true);
                indexWriter.Write(Magic);
                indexWriter.Write(Version);
                indexWriter.Write((ushort)0); // flags; v1 requires zero
                indexWriter.Write((uint)options.BlockSize);
                indexWriter.Write((uint)entries.Length);
                foreach (var item in entries)
                {
                    indexWriter.Write((ushort)item.PathBytes.Length);
                    indexWriter.Write(item.PathBytes);
                    indexWriter.Write((byte)1); // regular file
                    indexWriter.Write(item.Entry.Length);
                    indexWriter.Write(item.Entry.BlockCount);
                }
                indexWriter.Flush();
                var indexBytes = indexBuffer.ToArray();
                await output.WriteAsync(indexBytes);
                writer.Write(Crc32C.Compute(indexBytes));

                var buffer = ArrayPool<byte>.Shared.Rent(options.BlockSize);
                try
                {
                    foreach (var item in entries)
                    {
                        await using var input = new FileStream(item.Source.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        if (input.Length != item.Entry.Length)
                            throw new IOException($"Source changed while archiving: {item.Source.FullPath}");
                        for (uint block = 0; block < item.Entry.BlockCount; block++)
                        {
                            var wanted = (int)Math.Min(options.BlockSize, item.Entry.Length - (long)block * options.BlockSize);
                            await ReadExactlyAsync(input, buffer.AsMemory(0, wanted));
                            var lz77 = Lz77Codec.Encode(buffer.AsSpan(0, wanted), options.Profile switch
                            {
                                CompressionProfile.Fast => 16,
                                CompressionProfile.Balanced => 64,
                                CompressionProfile.Maximum => 256,
                                _ => throw new InvalidOperationException("Unknown compression profile.")
                            }, optimalParsing: options.Profile != CompressionProfile.Fast,
                                fullOptimal: options.Profile == CompressionProfile.Maximum);
                            var huffman = HuffmanCodec.Encode(lz77);
                            var ans = options.EnableExperimentalAns ? AnsCodec.Encode(lz77) : null;
                            ushort selectedCodec = RawCodec;
                            byte[]? selectedPayload = null;
                            if (lz77.Length < wanted)
                            {
                                selectedCodec = Lz77CodecId;
                                selectedPayload = lz77;
                            }
                            if (huffman is not null && huffman.Length < (selectedPayload?.Length ?? wanted))
                            {
                                selectedCodec = HuffmanCodecId;
                                selectedPayload = huffman;
                            }
                            if (ans is not null && ans.Length < (selectedPayload?.Length ?? wanted))
                            {
                                selectedCodec = AnsCodecId;
                                selectedPayload = ans;
                            }

                            writer.Write(selectedCodec);
                            writer.Write((uint)(selectedPayload?.Length ?? wanted)); // stored size
                            writer.Write((uint)wanted); // unpacked size
                            writer.Write(Crc32C.Compute(buffer.AsSpan(0, wanted)));
                            if (selectedPayload is not null) await output.WriteAsync(selectedPayload);
                            else await output.WriteAsync(buffer.AsMemory(0, wanted));
                        }
                    }
                    await output.FlushAsync();
                    output.Flush(flushToDisk: true);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            File.Move(tempPath, fullArchivePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    public static async Task<IReadOnlyList<Entry>> ReadAsync(string archivePath, string? destination, bool listOnly)
    {
        if (await ArchiveContainerV2.IsV2Async(archivePath))
            return await ArchiveContainerV2.ReadAsync(archivePath, destination, listOnly);
        if (destination is not null && !listOnly)
        {
            var validatedEntries = await ReadAsync(archivePath, null, listOnly: true);
            var preflightRoot = Path.GetFullPath(destination);
            Directory.CreateDirectory(preflightRoot);
            foreach (var entry in validatedEntries) _ = ResolveSafePath(preflightRoot, entry.Path);
        }

        await using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        using var indexCapture = new MemoryStream();
        using var indexWriter = new BinaryWriter(indexCapture, Encoding.UTF8, leaveOpen: true);
        var magic = ReadExact(reader, Magic.Length);
        if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not a supported new-format archive.");
        indexWriter.Write(magic);
        var version = reader.ReadUInt16();
        indexWriter.Write(version);
        if (version != Version) throw new InvalidDataException("Unsupported archive version.");
        var flags = reader.ReadUInt16();
        indexWriter.Write(flags);
        if (flags != 0) throw new InvalidDataException("Unsupported archive flags.");
        var blockSize = reader.ReadUInt32();
        indexWriter.Write(blockSize);
        if (blockSize is not (262_144 or 1_048_576 or 4_194_304)) throw new InvalidDataException("Invalid block size.");
        var count = reader.ReadUInt32();
        indexWriter.Write(count);
        if (count is 0 or > MaxEntries) throw new InvalidDataException("Invalid entry count.");

        var entries = new List<Entry>((int)count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalSize = 0;
        for (var i = 0; i < count; i++)
        {
            var pathLength = reader.ReadUInt16();
            indexWriter.Write(pathLength);
            if (pathLength is 0 or > MaxPathBytes) throw new InvalidDataException("Invalid path length.");
            var pathBytes = ReadExact(reader, pathLength);
            indexWriter.Write(pathBytes);
            var decodedPath = new UTF8Encoding(false, true).GetString(pathBytes);
            var path = NormalizeArchivePath(decodedPath);
            if (!string.Equals(path, decodedPath, StringComparison.Ordinal))
                throw new InvalidDataException("Archive path is not in canonical Unicode form.");
            if (!names.Add(path)) throw new InvalidDataException("Duplicate archive path.");
            var type = reader.ReadByte();
            indexWriter.Write(type);
            if (type != 1) throw new InvalidDataException("Unsupported entry type.");
            var length = reader.ReadInt64();
            indexWriter.Write(length);
            var blocks = reader.ReadUInt32();
            indexWriter.Write(blocks);
            if (length < 0 || length > MaxEntryBytes) throw new InvalidDataException("Entry size exceeds limits.");
            totalSize = checked(totalSize + length);
            if (totalSize > MaxTotalBytes) throw new InvalidDataException("Archive size exceeds limits.");
            var expectedBlocks = length == 0 ? 0UL : (ulong)((length + blockSize - 1) / blockSize);
            if (blocks != expectedBlocks) throw new InvalidDataException("Invalid block count.");
            entries.Add(new Entry(path, length, blocks));
        }

        indexWriter.Flush();
        var indexChecksum = reader.ReadUInt32();
        if (indexChecksum != Crc32C.Compute(indexCapture.GetBuffer().AsSpan(0, (int)indexCapture.Length)))
            throw new InvalidDataException("Header/index checksum mismatch.");

        string? destinationRoot = destination is null ? null : Path.GetFullPath(destination);
        if (destinationRoot is not null) Directory.CreateDirectory(destinationRoot);
        var buffer = ArrayPool<byte>.Shared.Rent((int)blockSize);
        try
        {
            foreach (var entry in entries)
            {
                string? finalPath = null;
                string? tempPath = null;
                FileStream? output = null;
                if (!listOnly && destinationRoot is not null)
                {
                    finalPath = ResolveSafePath(destinationRoot, entry.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                    tempPath = finalPath + ".tmp-" + Guid.NewGuid().ToString("N");
                    output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                }
                try
                {
                    long written = 0;
                    for (uint block = 0; block < entry.BlockCount; block++)
                    {
                        var codec = reader.ReadUInt16();
                        var storedSize = reader.ReadUInt32();
                        var unpackedSize = reader.ReadUInt32();
                        var checksum = reader.ReadUInt32();
                        var expected = (uint)Math.Min((long)blockSize, entry.Length - written);
                        var maxStoredSize = blockSize * 2;
                        if (storedSize == 0 || storedSize > maxStoredSize || unpackedSize != expected)
                            throw new InvalidDataException("Invalid block descriptor.");
                        if (codec == RawCodec)
                        {
                            if (storedSize != unpackedSize) throw new InvalidDataException("Invalid raw block sizes.");
                            await ReadExactlyAsync(input, buffer.AsMemory(0, (int)storedSize));
                        }
                        else if (codec == Lz77CodecId)
                        {
                            var compressed = new byte[(int)storedSize];
                            await ReadExactlyAsync(input, compressed);
                            Lz77Codec.Decode(compressed, buffer.AsSpan(0, (int)unpackedSize));
                        }
                        else if (codec == HuffmanCodecId)
                        {
                            var compressed = new byte[(int)storedSize];
                            await ReadExactlyAsync(input, compressed);
                            var maxTokenSize = checked((int)unpackedSize * 2);
                            var lz77 = HuffmanCodec.Decode(compressed, maxTokenSize);
                            Lz77Codec.Decode(lz77, buffer.AsSpan(0, (int)unpackedSize));
                        }
                        else if (codec == AnsCodecId)
                        {
                            var compressed = new byte[(int)storedSize];
                            await ReadExactlyAsync(input, compressed);
                            var maxTokenSize = checked((int)unpackedSize * 2);
                            var lz77 = AnsCodec.Decode(compressed, maxTokenSize);
                            Lz77Codec.Decode(lz77, buffer.AsSpan(0, (int)unpackedSize));
                        }
                        else throw new InvalidDataException($"Unsupported block codec: {codec}.");

                        if (Crc32C.Compute(buffer.AsSpan(0, (int)unpackedSize)) != checksum)
                            throw new InvalidDataException($"Checksum mismatch in {entry.Path}, block {block}.");
                        if (output is not null) await output.WriteAsync(buffer.AsMemory(0, (int)unpackedSize));
                        written += unpackedSize;
                    }
                    if (written != entry.Length) throw new InvalidDataException("Entry size mismatch.");
                    if (output is not null)
                    {
                        await output.FlushAsync();
                        output.Flush(flushToDisk: true);
                        await output.DisposeAsync();
                        output = null;
                        File.Move(tempPath!, finalPath!, overwrite: true);
                    }
                }
                finally
                {
                    if (output is not null) await output.DisposeAsync();
                    if (tempPath is not null && File.Exists(tempPath)) File.Delete(tempPath);
                }
            }
            if (input.Position != input.Length) throw new InvalidDataException("Unexpected trailing data.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return entries;
    }

    internal static string ResolveSafePath(string root, string archivePath)
    {
        var normalized = archivePath.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Archive path escapes destination directory.");

        var relative = Path.GetRelativePath(root, Path.GetDirectoryName(full)!);
        var current = root;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Destination directory cannot be a symbolic link or reparse point.");
        if (relative != ".")
        {
            foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Extraction through a symbolic link or reparse point is forbidden.");
            }
        }
        return full;
    }

    internal static string NormalizeArchivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw new InvalidDataException("Invalid archive path.");
        var normalized = path.Replace('\\', '/').Normalize(NormalizationForm.FormC);
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized)) throw new InvalidDataException("Absolute archive path is forbidden.");
        var parts = normalized.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or "..")) throw new InvalidDataException("Unsafe archive path.");
        foreach (var part in parts)
        {
            if (part.EndsWith('.') || part.EndsWith(' ')
                || part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c)))
                throw new InvalidDataException("Archive path contains characters unsupported on Windows.");

            var deviceBase = part.Split('.')[0].TrimEnd(' ', '.');
            if (IsWindowsDeviceName(deviceBase))
                throw new InvalidDataException("Archive path contains a reserved Windows device name.");
        }
        return normalized;
    }

    private static bool IsWindowsDeviceName(string value)
    {
        if (value.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || value.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || value.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || value.Equals("NUL", StringComparison.OrdinalIgnoreCase)) return true;
        return value.Length == 4
               && (value.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                   || value.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
               && value[3] is >= '1' and <= '9';
    }

    private static byte[] ReadExact(BinaryReader reader, int length)
    {
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException("Truncated archive.");
        return bytes;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..]);
            if (read == 0) throw new EndOfStreamException("Unexpected end of file.");
            offset += read;
        }
    }
}

internal static class Crc32C
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data) crc = Table[(crc ^ value) & 0xff] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] BuildTable()
    {
        const uint polynomial = 0x82F63B78;
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? (value >> 1) ^ polynomial : value >> 1;
            table[i] = value;
        }
        return table;
    }
}
