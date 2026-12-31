using System.Globalization;

namespace WinMatsch.Core;

/// <summary>
/// Byte ceilings for untrusted archives, shared by installer analysis and preflight validation
/// so that an archive accepted by one is not rejected by the other. Both can be changed per
/// environment via <c>WINMATSCH_MAX_ENTRY_BYTES</c> and
/// <c>WINMATSCH_MAX_EXPANDED_ARCHIVE_BYTES</c>.
/// </summary>
/// <param name="MaxEntryBytes">Largest single entry, which analysis may buffer in memory.</param>
/// <param name="MaxExpandedArchiveBytes">Largest declared total of all entries.</param>
public sealed record ArchiveSizeLimits(long MaxEntryBytes, long MaxExpandedArchiveBytes)
{
    public const string MaxEntryBytesVariable = "WINMATSCH_MAX_ENTRY_BYTES";
    public const string MaxExpandedArchiveBytesVariable = "WINMATSCH_MAX_EXPANDED_ARCHIVE_BYTES";

    /// <summary>
    /// Highest usable limit: the largest <c>byte[]</c> the runtime can allocate
    /// (<see cref="Array.MaxLength"/>), 56 bytes below <see cref="int.MaxValue"/>.
    /// </summary>
    public const long MaxConfigurableBytes = 0x7FFFFFC7;

    public const long DefaultMaxEntryBytes = 512L * 1024 * 1024;
    public const long DefaultMaxExpandedArchiveBytes = MaxConfigurableBytes;

    /// <summary>The limits of this process, read from the environment once.</summary>
    public static ArchiveSizeLimits Current { get; } = FromEnvironment();

    public static ArchiveSizeLimits FromEnvironment() => new(
        ReadConfiguredLimit(MaxEntryBytesVariable, DefaultMaxEntryBytes),
        ReadConfiguredLimit(MaxExpandedArchiveBytesVariable, DefaultMaxExpandedArchiveBytes));

    /// <summary>
    /// Reads a positive byte count of at most <see cref="int.MaxValue"/>, capped at
    /// <see cref="MaxConfigurableBytes"/>; anything else yields <paramref name="defaultValue"/>.
    /// </summary>
    public static long ReadConfiguredLimit(string variable, long defaultValue)
    {
        string? raw = Environment.GetEnvironmentVariable(variable);
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed)
            && parsed > 0
            && parsed <= int.MaxValue
            ? Math.Min(parsed, MaxConfigurableBytes)
            : defaultValue;
    }
}
