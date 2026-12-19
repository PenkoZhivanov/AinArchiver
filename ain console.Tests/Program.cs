using System.Text;
using ain_console;

var checks = 0;
void Assert(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException($"Check failed: {message}");
}

void ExpectFailure(Action action, string message)
{
    checks++;
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException($"Expected InvalidDataException: {message}");
}

var crcVector = Encoding.ASCII.GetBytes("123456789");
Assert(Crc32C.Compute(crcVector) == 0xE3069283, "CRC-32C known vector");

var random = new Random(149);
var lzCases = new[]
{
    Array.Empty<byte>(),
    new byte[] { 0x42 },
    new byte[] { 1, 2, 3, 4, 5 },
    Enumerable.Repeat((byte)0x41, 4096).ToArray(),
    Enumerable.Range(0, 8192).Select(i => (byte)(i % 13)).ToArray(),
    RandomBytes(random, 4096),
    RandomBytes(random, 8192)
};

foreach (var data in lzCases)
{
    var greedy = Lz77Codec.Encode(data, 32);
    var greedyDecoded = new byte[data.Length];
    Lz77Codec.Decode(greedy, greedyDecoded);
    Assert(data.AsSpan().SequenceEqual(greedyDecoded), $"LZ77 greedy round-trip ({data.Length} bytes)");

    if (data.Length <= 8192)
    {
        var parsed = Lz77Codec.Encode(data, 32, optimalParsing: true, fullOptimal: true);
        var parsedDecoded = new byte[data.Length];
        Lz77Codec.Decode(parsed, parsedDecoded);
        Assert(data.AsSpan().SequenceEqual(parsedDecoded), $"LZ77 optimal round-trip ({data.Length} bytes)");
    }
}

var huffmanSource = Lz77Codec.Encode(Enumerable.Repeat((byte)0x37, 30_000).ToArray(), 16);
var huffmanPayload = HuffmanCodec.Encode(huffmanSource);
Assert(huffmanPayload is not null, "Huffman compresses repetitive LZ77 stream");
var huffmanDecoded = HuffmanCodec.Decode(huffmanPayload!, huffmanSource.Length * 2);
Assert(huffmanSource.AsSpan().SequenceEqual(huffmanDecoded), "Huffman round-trip");

var malformedTable = huffmanPayload!.ToArray();
Array.Clear(malformedTable, sizeof(uint), 256);
ExpectFailure(() => HuffmanCodec.Decode(malformedTable, huffmanSource.Length * 2), "empty Huffman table rejected");

var ansCases = new[]
{
    new byte[] { 0xA5 },
    Enumerable.Repeat((byte)0xA5, 30_000).ToArray(),
    Enumerable.Range(0, 12_000).Select(i => (byte)(i % 7)).ToArray(),
    RandomBytes(random, 8_192)
};
foreach (var data in ansCases)
{
    var encoded = AnsCodec.Encode(data)!;
    var decoded = AnsCodec.Decode(encoded, data.Length);
    Assert(data.AsSpan().SequenceEqual(decoded), $"ANS round-trip ({data.Length} bytes)");
    if (data.Length == 1)
        Assert(encoded.AsSpan().SequenceEqual(new byte[] { 1, 0, 0, 0, 1, 0, 0xA5, 0, 0x10, 0, 0, 0x80, 0 }),
            "ANS single-symbol fixed vector");
}
var malformedAns = AnsCodec.Encode(ansCases[1])!;
malformedAns[7] = 0;
malformedAns[8] = 0;
ExpectFailure(() => AnsCodec.Decode(malformedAns, ansCases[1].Length), "zero-frequency ANS symbol rejected");

for (var i = 0; i < 256; i++)
{
    var malformed = RandomBytes(random, random.Next(0, 128));
    try { Lz77Codec.Decode(malformed, new byte[random.Next(0, 256)]); }
    catch (InvalidDataException) { }
    try { _ = HuffmanCodec.Decode(malformed, 256); }
    catch (InvalidDataException) { }
    try { _ = AnsCodec.Decode(malformed, 256); }
    catch (InvalidDataException) { }
}
Assert(true, "random malformed codec payloads fail in a controlled way");

var workspace = Path.Combine(Path.GetTempPath(), "ain-console-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);
try
{
    var inputDirectory = Path.Combine(workspace, "inputs");
    Directory.CreateDirectory(Path.Combine(inputDirectory, "folder"));
    var repeatedPath = Path.Combine(inputDirectory, "folder", "repeat.bin");
    var randomPath = Path.Combine(inputDirectory, "random.bin");
    var repeatedData = Enumerable.Repeat((byte)0x55, 300_000).ToArray();
    var randomData = RandomBytes(random, 35_000);
    await File.WriteAllBytesAsync(repeatedPath, repeatedData);
    await File.WriteAllBytesAsync(randomPath, randomData);

    var archivePath = Path.Combine(workspace, "sample.ainc");
    var options = ArchiveOptions.ForProfile(CompressionProfile.Fast);
    var sources = new[]
    {
        new ArchiveContainer.Source(repeatedPath, "folder/repeat.bin", repeatedData.Length),
        new ArchiveContainer.Source(randomPath, "random.bin", randomData.Length)
    };
    await ArchiveContainer.CreateAsync(archivePath, sources, options);
    var listed = await ArchiveContainer.ReadAsync(archivePath, null, listOnly: true);
    Assert(listed.Count == 2, "archive list count");
    Assert(listed.Sum(entry => entry.Length) == repeatedData.Length + randomData.Length, "archive list sizes");

    var destination = Path.Combine(workspace, "extracted");
    await ArchiveContainer.ReadAsync(archivePath, destination, listOnly: false);
    Assert((await File.ReadAllBytesAsync(Path.Combine(destination, "folder", "repeat.bin"))).AsSpan().SequenceEqual(repeatedData),
        "repetitive archive extraction");
    Assert((await File.ReadAllBytesAsync(Path.Combine(destination, "random.bin"))).AsSpan().SequenceEqual(randomData),
        "raw fallback archive extraction");

    var ansArchivePath = Path.Combine(workspace, "ans.ainc");
    var priorOutput = Console.Out;
    using (var quietOutput = new StringWriter())
    {
        Console.SetOut(quietOutput);
        try
        {
            var cliResult = await ArchiveCli.RunAsync([
                "create", ansArchivePath, "--profile", "fast", "--block-size", "256k", "--experimental-ans", repeatedPath
            ]);
            Assert(cliResult == 0, "CLI accepts profile, block size, and experimental ANS options");
        }
        finally { Console.SetOut(priorOutput); }
    }
    var ansEntries = await ArchiveContainer.ReadAsync(ansArchivePath, null, listOnly: true);
    Assert(ansEntries.Count == 1, "ANS-enabled archive validation");
    Assert(ArchiveBlockSize(ansArchivePath) == 256 * 1024, "CLI block-size override is encoded in archive header");
    Assert(FirstBlockCodec(ansArchivePath) == 3, "experimental ANS selected for repetitive block");
    Assert(Encoding.ASCII.GetString(File.ReadAllBytes(ansArchivePath), 0, 8) == "AINCNEW2", "CLI creates v2 archives");

    var solidA = Path.Combine(workspace, "solid-a.bin");
    var solidB = Path.Combine(workspace, "solid-b.bin");
    var sharedRandom = RandomBytes(random, 16_000);
    await File.WriteAllBytesAsync(solidA, sharedRandom);
    await File.WriteAllBytesAsync(solidB, sharedRandom);
    var solidSources = new[]
    {
        new ArchiveContainer.Source(solidA, "a.bin", sharedRandom.Length),
        new ArchiveContainer.Source(solidB, "b.bin", sharedRandom.Length)
    };
    var v2SolidPath = Path.Combine(workspace, "solid-v2.ainc");
    var v1IndependentPath = Path.Combine(workspace, "independent-v1.ainc");
    await ArchiveContainerV2.CreateAsync(v2SolidPath, solidSources, ArchiveOptions.ForProfile(CompressionProfile.Fast));
    await ArchiveContainer.CreateAsync(v1IndependentPath, solidSources, ArchiveOptions.ForProfile(CompressionProfile.Fast));
    Assert(new FileInfo(v2SolidPath).Length < new FileInfo(v1IndependentPath).Length,
        "solid groups compress repeated data across file boundaries");
    var solidDestination = Path.Combine(workspace, "solid-extracted");
    await ArchiveContainer.ReadAsync(v2SolidPath, solidDestination, listOnly: false);
    Assert((await File.ReadAllBytesAsync(Path.Combine(solidDestination, "a.bin"))).AsSpan().SequenceEqual(sharedRandom)
        && (await File.ReadAllBytesAsync(Path.Combine(solidDestination, "b.bin"))).AsSpan().SequenceEqual(sharedRandom),
        "v2 solid archive round-trip");

    var priorError = Console.Error;
    using (var quietError = new StringWriter())
    {
        Console.SetError(quietError);
        try
        {
            var conflictResult = await ArchiveCli.RunAsync(["create", repeatedPath, repeatedPath]);
            Assert(conflictResult == 1, "CLI prevents replacing an input with the archive output");
        }
        finally { Console.SetError(priorError); }
    }

    var corruptPath = Path.Combine(workspace, "corrupt.ainc");
    File.Copy(archivePath, corruptPath);
    using (var stream = new FileStream(corruptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        stream.Position = stream.Length - 1;
        var last = stream.ReadByte();
        stream.Position--;
        stream.WriteByte((byte)(last ^ 0x80));
    }
    await ExpectFailureAsync(() => ArchiveContainer.ReadAsync(corruptPath, null, listOnly: true), "corrupt block checksum rejected");
    var failedExtraction = Path.Combine(workspace, "failed-extraction");
    await ExpectFailureAsync(() => ArchiveContainer.ReadAsync(corruptPath, failedExtraction, listOnly: false),
        "corrupt archive rejected before extraction");
    Assert(!Directory.Exists(Path.Combine(failedExtraction, "folder")), "preflight leaves no partially extracted files");

    var badIndexPath = Path.Combine(workspace, "bad-index.ainc");
    File.Copy(archivePath, badIndexPath);
    using (var stream = new FileStream(badIndexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        stream.Position = 22 + Encoding.UTF8.GetByteCount("folder/repeat.bin") - 1;
        stream.WriteByte((byte)'m');
    }
    await ExpectFailureAsync(() => ArchiveContainer.ReadAsync(badIndexPath, null, listOnly: true), "header/index checksum rejected");

    var traversalPath = Path.Combine(workspace, "traversal.ainc");
    File.Copy(archivePath, traversalPath);
    using (var stream = new FileStream(traversalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        // First path starts after the 20-byte fixed header and its two-byte length.
        stream.Position = 22;
        stream.Write(Encoding.UTF8.GetBytes("../evilpathxx.bin"));
    }
    await ExpectFailureAsync(() => ArchiveContainer.ReadAsync(traversalPath, null, listOnly: true), "path traversal rejected");
}
finally
{
    Directory.Delete(workspace, recursive: true);
}

Console.WriteLine($"Passed {checks} checks.");
return;

static byte[] RandomBytes(Random random, int length)
{
    var bytes = new byte[length];
    random.NextBytes(bytes);
    return bytes;
}

static async Task ExpectFailureAsync(Func<Task> action, string message)
{
    try { await action(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException($"Expected InvalidDataException: {message}");
}

static ushort FirstBlockCodec(string archivePath)
{
    using var stream = File.OpenRead(archivePath);
    using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
    _ = reader.ReadBytes(8);
    _ = reader.ReadUInt16();
    _ = reader.ReadUInt16();
    _ = reader.ReadUInt32();
    var count = reader.ReadUInt32(); // entry count
    _ = reader.ReadUInt32(); // group count
    for (var i = 0; i < count; i++)
    {
        var pathLength = reader.ReadUInt16();
        _ = reader.ReadBytes(pathLength);
        _ = reader.ReadByte();
        _ = reader.ReadInt64();
        _ = reader.ReadInt64();
    }
    _ = reader.ReadUInt32(); // index CRC
    return reader.ReadUInt16();
}

static uint ArchiveBlockSize(string archivePath)
{
    using var stream = File.OpenRead(archivePath);
    using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
    _ = reader.ReadBytes(8);
    _ = reader.ReadUInt16();
    _ = reader.ReadUInt16();
    return reader.ReadUInt32();
}
