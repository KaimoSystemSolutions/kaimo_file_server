namespace Kaimo_File_Server.Core.Storage;

/// <summary>Fill level of a volume, see <see cref="DiskSpaceGuard.Classify"/>.</summary>
public enum DiskSpaceLevel
{
    Ok = 0,
    /// <summary>Getting full: administrators are warned, writes still work.</summary>
    Low = 1,
    /// <summary>The reserve is reached: Kaimo refuses new writes.</summary>
    Critical = 2,
}

/// <summary>One probe of a volume.</summary>
public sealed record DiskSpaceStatus(DiskSpaceLevel Level, long FreeBytes, long TotalBytes);
