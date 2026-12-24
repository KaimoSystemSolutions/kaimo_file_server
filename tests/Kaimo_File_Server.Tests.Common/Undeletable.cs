namespace Kaimo_File_Server.Tests.Common;

/// <summary>Keeps a file from being deleted until it is disposed: held open on Windows, in a read-only folder elsewhere.</summary>
public static class Undeletable
{
    public static IDisposable File(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        // Root ignores the mode of the folder; the tests that need this do not run as root.
        var folder = Path.GetDirectoryName(path)!;
        var mode = System.IO.File.GetUnixFileMode(folder);
        System.IO.File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Restore(() => { if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(folder, mode); });
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
