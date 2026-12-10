namespace Kaimo_File_Server.Core.Storage;

/// <summary>
/// A write was refused because it would eat into the free-space reserve. Carries the ENOSPC
/// errno as HResult, so every existing disk-full handler (<see cref="Helpers.StorageErrors.IsDiskFull"/>:
/// REST 507, sync without retry) treats it like a real full disk.
/// </summary>
public sealed class InsufficientStorageException : IOException
{
    private const int Enospc = 28;

    public InsufficientStorageException(string message) : base(message, Enospc) { }
}
