namespace ain_console;

/// <summary>Encoder effort preset. The profile is not stored as a decoding requirement.</summary>
public enum CompressionProfile
{
    Fast,
    Balanced,
    Maximum
}

/// <summary>Container settings shared by archive creation and format validation.</summary>
public sealed record ArchiveOptions
{
    public const int DefaultBlockSize = 1 * 1024 * 1024;

    private static readonly HashSet<int> SupportedBlockSizes =
    [
        256 * 1024,
        1 * 1024 * 1024,
        4 * 1024 * 1024
    ];

    public int BlockSize { get; init; } = DefaultBlockSize;
    public CompressionProfile Profile { get; init; } = CompressionProfile.Balanced;
    public bool EnableExperimentalAns { get; init; }

    public ArchiveOptions Validate()
    {
        if (!SupportedBlockSizes.Contains(BlockSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(BlockSize),
                BlockSize,
                "Supported block sizes are 256 KiB, 1 MiB, and 4 MiB.");
        }

        if (!Enum.IsDefined(Profile))
        {
            throw new ArgumentOutOfRangeException(nameof(Profile), Profile, "Unknown compression profile.");
        }

        return this;
    }

    public static ArchiveOptions ForProfile(CompressionProfile profile) => profile switch
    {
        CompressionProfile.Fast => new ArchiveOptions
        {
            Profile = profile,
            BlockSize = 256 * 1024
        },
        CompressionProfile.Balanced => new ArchiveOptions
        {
            Profile = profile,
            BlockSize = 1 * 1024 * 1024
        },
        CompressionProfile.Maximum => new ArchiveOptions
        {
            Profile = profile,
            BlockSize = 4 * 1024 * 1024
        },
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown compression profile.")
    };
}
