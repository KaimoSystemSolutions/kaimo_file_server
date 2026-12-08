namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// When a push sync last compared its local index against the complete remote, and when it does
/// so next (see <see cref="ExternalStorageSyncViewModel.FullCheckStatus"/>).
/// </summary>
/// <param name="LastUtc">
/// Start of the last run that listed the remote; <c>null</c> when none is recorded for the
/// sync's current local/remote pair.
/// </param>
/// <param name="NextUtc">
/// When the index stops being trusted; <c>null</c> when the next run is a full check anyway
/// (nothing recorded, or a full check was requested) or <paramref name="EveryRun"/> is set.
/// </param>
/// <param name="EveryRun">The sync uses the full comparison: every run lists the remote.</param>
public sealed record PushFullCheckStatus(DateTime? LastUtc, DateTime? NextUtc, bool EveryRun);
