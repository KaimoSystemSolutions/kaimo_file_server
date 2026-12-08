namespace Kaimo_File_Server.Core.Domain;

/// <summary>
/// How a push run finds out what changed. Persisted as part of
/// <see cref="CloudSyncAdvancedSettings"/>; ignored by pull and two-way runs.
/// </summary>
public enum PushComparisonMode
{
    /// <summary>
    /// Trust the previous run's local index: folders unchanged locally are not listed on the
    /// remote. Changes made directly on the remote are caught by the periodic full check
    /// (see <see cref="CloudSyncAdvancedSettings.PushVerifyIntervalHours"/>).
    /// </summary>
    Index = 0,

    /// <summary>Every run lists the remote completely.</summary>
    Full = 1
}
