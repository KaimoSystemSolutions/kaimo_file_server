namespace Kaimo_File_Server.Search;

/// <summary>Why a search hit is hidden by default (shown only with "Show hidden").</summary>
public enum SearchHiddenReason
{
    /// <summary>Visible by default.</summary>
    None = 0,

    /// <summary>In a recycle bin, and the user keeps recycle bins out of their search.</summary>
    RecycleBin = 1,

    /// <summary>The user hid it (or a folder above it) from their own search.</summary>
    Own = 2,

    /// <summary>An administrator hid it (or a folder above it) from search for everyone.</summary>
    Everyone = 3,
}
