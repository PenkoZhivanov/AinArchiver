using System.Diagnostics;
using System.Text;
using ain_console;

var root = Path.Combine(Path.GetTempPath(), "ain-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    const int profileBytes = 256 * 1024;
    var corpora = new Dictionary<string, byte[]>
    {
        ["repetitive"] = Repeat(Encoding.UTF8.GetBytes("ABRACADABRA|AIN-ARCHIVE|"), profileBytes),
        ["text"] = Repeat(Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog. AIN archives use independent blocks.\n"), profileBytes),
        ["random"] = RandomData(profileBytes, 20261113),
        ["mixed"] = MixedData(profileBytes, 20261113),
        ["light-mix"] = LightMixedData(profileBytes, 20261113),
        ["lazy-pattern"] = LazyPatternData(profileBytes, 20261206)
    };

    Console.WriteLine("Profile comparison (256 KiB input; one archive per run)");
    Console.WriteLine("Corpus       Profile     Block     Archive    Ratio    Encode MiB/s");
    foreach (var (name, data) in corpora)
    {
        var inputPath = Path.Combine(root, name + ".bin");
        await File.WriteAllBytesAsync(inputPath, data);
        foreach (var profile in Enum.GetValues<CompressionProfile>())
        {
            var options = ArchiveOptions.ForProfile(profile);
            var archivePath = Path.Combine(root, $"{name}-{profile}.ainc");
            var elapsed = await TimeCreateAsync(archivePath, inputPath, data.Length, options);
            var archiveLength = new FileInfo(archivePath).Length;
            var throughput = data.Length / 1024d / 1024d / elapsed.TotalSeconds;
            Console.WriteLine($"{name,-12} {profile,-10} {options.BlockSize / 1024,4} KiB {archiveLength,9} {archiveLength / (double)data.Length,7:P1} {throughput,13:F2}");
        }
        var ansOptions = ArchiveOptions.ForProfile(CompressionProfile.Fast) with { EnableExperimentalAns = true };
        var ansArchivePath = Path.Combine(root, $"{name}-ans.ainc");
        var ansElapsed = await TimeCreateAsync(ansArchivePath, inputPath, data.Length, ansOptions);
        var ansArchiveLength = new FileInfo(ansArchivePath).Length;
        var ansThroughput = data.Length / 1024d / 1024d / ansElapsed.TotalSeconds;
        Console.WriteLine($"{name,-12} {"Fast+ANS",-10} {ansOptions.BlockSize / 1024,4} KiB {ansArchiveLength,9} {ansArchiveLength / (double)data.Length,7:P1} {ansThroughput,13:F2}");
    }

    Console.WriteLine("\nv2/v3 LZ77 comparison (v2 depth 16; v3 depth 32, Huffman payload sizes)");
    Console.WriteLine("Corpus       v2 Huffman   v3 Huffman   Change");
    foreach (var (name, data) in corpora)
    {
        var oldTokens = Lz77Codec.EncodeGreedyV2(data, 16);
        var newTokens = Lz77Codec.Encode(data, 32);
        var oldPayload = HuffmanCodec.Encode(oldTokens) ?? oldTokens;
        var newPayload = HuffmanCodec.Encode(newTokens) ?? newTokens;
        Console.WriteLine($"{name,-12} {oldPayload.Length,11:N0} {newPayload.Length,11:N0} {((newPayload.Length / (double)oldPayload.Length) - 1),8:P1}");
    }

    const int blockComparisonBytes = 4 * 1024 * 1024;
    var blockData = Repeat(Encoding.UTF8.GetBytes("common repeated material across archive blocks; "), blockComparisonBytes);
    var blockInputPath = Path.Combine(root, "block-size.bin");
    await File.WriteAllBytesAsync(blockInputPath, blockData);
    Console.WriteLine("\nBalanced profile block-size comparison (4 MiB repetitive input)");
    Console.WriteLine("Block      Archive    Ratio    Encode MiB/s");
    foreach (var blockSize in new[] { 256 * 1024, 1 * 1024 * 1024, 4 * 1024 * 1024 })
    {
        var options = new ArchiveOptions { BlockSize = blockSize, Profile = CompressionProfile.Balanced };
        var archivePath = Path.Combine(root, $"block-{blockSize}.ainc");
        var elapsed = await TimeCreateAsync(archivePath, blockInputPath, blockData.Length, options);
        var archiveLength = new FileInfo(archivePath).Length;
        var throughput = blockData.Length / 1024d / 1024d / elapsed.TotalSeconds;
        Console.WriteLine($"{blockSize / 1024,4} KiB {archiveLength,9} {archiveLength / (double)blockData.Length,7:P1} {throughput,13:F2}");
    }

    var shared = RandomData(16 * 1024, 20261206);
    var first = Path.Combine(root, "shared-a.bin");
    var second = Path.Combine(root, "shared-b.bin");
    await File.WriteAllBytesAsync(first, shared);
    await File.WriteAllBytesAsync(second, shared);
    var sharedSources = new[]
    {
        new ArchiveContainer.Source(first, "a.bin", shared.Length),
        new ArchiveContainer.Source(second, "b.bin", shared.Length)
    };
    var v1Archive = Path.Combine(root, "shared-v1.ainc");
    var v2Archive = Path.Combine(root, "shared-v2.ainc");
    await ArchiveContainer.CreateAsync(v1Archive, sharedSources, ArchiveOptions.ForProfile(CompressionProfile.Fast));
    await ArchiveContainerV2.CreateAsync(v2Archive, sharedSources, ArchiveOptions.ForProfile(CompressionProfile.Fast));
    Console.WriteLine($"\nCross-file repeated data (two identical 16 KiB random files): v1 {new FileInfo(v1Archive).Length:N0} bytes; v2 solid {new FileInfo(v2Archive).Length:N0} bytes.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static byte[] Repeat(byte[] pattern, int length)
{
    var result = new byte[length];
    for (var offset = 0; offset < result.Length; offset += pattern.Length)
        pattern.AsSpan(0, Math.Min(pattern.Length, result.Length - offset)).CopyTo(result.AsSpan(offset));
    return result;
}

static byte[] RandomData(int length, int seed)
{
    var result = new byte[length];
    new Random(seed).NextBytes(result);
    return result;
}

static byte[] MixedData(int length, int seed)
{
    var prefix = Repeat(Encoding.UTF8.GetBytes("AIN mixed workload with repeated text; "), length / 2);
    var result = new byte[length];
    prefix.CopyTo(result, 0);
    RandomData(length - prefix.Length, seed).CopyTo(result, prefix.Length);
    return result;
}

static byte[] LightMixedData(int length, int seed)
{
    var prefix = Repeat(Encoding.UTF8.GetBytes("AIN modestly compressible prefix; "), length / 5);
    var result = new byte[length];
    prefix.CopyTo(result, 0);
    RandomData(length - prefix.Length, seed).CopyTo(result, prefix.Length);
    return result;
}

static byte[] LazyPatternData(int length, int seed)
{
    using var stream = new MemoryStream(length);
    var random = new Random(seed);
    var distractor = Encoding.ASCII.GetBytes("ABCx");
    var source = Encoding.ASCII.GetBytes("ABCxBCDEFGHIJKLMN");
    var target = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP");
    Span<byte> noise = stackalloc byte[12];
    while (stream.Length + 16 * distractor.Length + source.Length + target.Length + 12 <= length)
    {
        for (var i = 0; i < 16; i++)
        {
            stream.Write(distractor);
            stream.WriteByte((byte)random.Next(0, 256));
        }
        stream.Write(source);
        stream.Write(target);
        random.NextBytes(noise);
        stream.Write(noise);
    }
    while (stream.Length < length) stream.WriteByte((byte)random.Next(0, 256));
    return stream.ToArray();
}

static async Task<TimeSpan> TimeCreateAsync(string archivePath, string inputPath, long length, ArchiveOptions options)
{
    var source = new ArchiveContainer.Source(inputPath, Path.GetFileName(inputPath), length);
    var stopwatch = Stopwatch.StartNew();
    await ArchiveContainerV2.CreateAsync(archivePath, [source], options);
    stopwatch.Stop();
    return stopwatch.Elapsed;
}
