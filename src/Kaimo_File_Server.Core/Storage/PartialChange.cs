namespace Kaimo_File_Server.Core.Storage;

/// <summary>
/// Marks the exception of an operation on a folder that failed after it had already changed part of
/// the content. The exception keeps its type, so error handling is the same with and without the mark;
/// the audit log uses it to record a change that callers only see as a failure.
/// </summary>
public static class PartialChange
{
    private const string Key = "Kaimo.PartialChange";

    public static void Mark(Exception exception) => exception.Data[Key] = true;

    /// <summary>Also finds the mark on an exception that was translated into another one on its way.</summary>
    public static bool IsMarked(Exception exception)
        => exception.Data.Contains(Key) || exception.InnerException is { } inner && IsMarked(inner);
}
