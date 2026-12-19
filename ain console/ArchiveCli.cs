namespace ain_console;

internal static class ArchiveCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0) return Usage();
            switch (args[0].ToLowerInvariant())
            {
                case "create": return await CreateAsync(args);
                case "list" when args.Length == 2:
                {
                    var entries = await ArchiveContainer.ReadAsync(args[1], null, listOnly: true);
                    foreach (var entry in entries) Console.WriteLine($"{entry.Length,12}  {entry.Path}");
                    return 0;
                }
                case "test" when args.Length == 2:
                {
                    var entries = await ArchiveContainer.ReadAsync(args[1], null, listOnly: true);
                    Console.WriteLine($"OK: {entries.Count} entries verified.");
                    return 0;
                }
                case "extract" when args.Length == 3:
                {
                    var entries = await ArchiveContainer.ReadAsync(args[1], args[2], listOnly: false);
                    Console.WriteLine($"Extracted {entries.Count} entries.");
                    return 0;
                }
                default: return Usage();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> CreateAsync(string[] args)
    {
        if (args.Length < 3) return Usage();
        var archivePath = Path.GetFullPath(args[1]);
        var profile = CompressionProfile.Balanced;
        var enableExperimentalAns = false;
        int? blockSizeOverride = null;
        var inputs = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--experimental-ans")
            {
                enableExperimentalAns = true;
            }
            else if (args[i] == "--block-size" && i + 1 < args.Length)
            {
                blockSizeOverride = args[++i].ToLowerInvariant() switch
                {
                    "256k" or "256kb" => 256 * 1024,
                    "1m" or "1mb" => 1 * 1024 * 1024,
                    "4m" or "4mb" => 4 * 1024 * 1024,
                    _ => throw new ArgumentException("Block size must be 256k, 1m, or 4m.")
                };
            }
            else if (args[i] == "--profile" && i + 1 < args.Length)
            {
                profile = args[++i].ToLowerInvariant() switch
                {
                    "fast" => CompressionProfile.Fast,
                    "balanced" => CompressionProfile.Balanced,
                    "maximum" => CompressionProfile.Maximum,
                    _ => throw new ArgumentException("Profile must be fast, balanced, or maximum.")
                };
            }
            else inputs.Add(args[i]);
        }
        if (inputs.Count == 0) return Usage();

        var sources = new List<ArchiveContainer.Source>();
        foreach (var inputPath in inputs)
        {
            var full = Path.GetFullPath(inputPath);
            if (File.Exists(full))
            {
                sources.Add(new ArchiveContainer.Source(full, Path.GetFileName(full), new FileInfo(full).Length));
            }
            else if (Directory.Exists(full))
            {
                var rootName = new DirectoryInfo(full).Name;
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(full, file).Replace('\\', '/');
                    sources.Add(new ArchiveContainer.Source(file, $"{rootName}/{relative}", new FileInfo(file).Length));
                }
            }
            else throw new FileNotFoundException("Input path does not exist.", full);
        }
        sources.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.ArchivePath, b.ArchivePath));
        if (sources.Any(source => string.Equals(source.FullPath, archivePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new ArgumentException("Archive output path cannot overwrite an input file.");
        var options = ArchiveOptions.ForProfile(profile) with
        {
            EnableExperimentalAns = enableExperimentalAns,
            BlockSize = blockSizeOverride ?? ArchiveOptions.ForProfile(profile).BlockSize
        };
        await ArchiveContainerV2.CreateAsync(archivePath, sources, options);
        var codecSummary = enableExperimentalAns ? "raw/LZ77/Huffman/ANS experiment" : "raw/LZ77/Huffman";
        Console.WriteLine($"Created {archivePath} ({sources.Count} files, {codecSummary}, {profile}).");
        return 0;
    }

    private static int Usage()
    {
        Console.WriteLine("AIN Console v3 — new archive format\n" +
            "  create <archive> [--profile fast|balanced|maximum] [--block-size 256k|1m|4m] [--experimental-ans] <file-or-directory>...\n" +
            "  list <archive>\n" +
            "  test <archive>\n" +
            "  extract <archive> <destination-directory>");
        return 2;
    }
}
