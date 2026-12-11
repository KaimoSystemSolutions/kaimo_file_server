namespace Kaimo_File_Server.Web.Services.Ui;

/// <summary>How an edited value on a save-banner form is marked until it is saved.</summary>
public enum ChangeMark
{
    /// <summary>Same as stored: no mark.</summary>
    None,

    /// <summary>Differs from the stored value (yellow).</summary>
    Changed,

    /// <summary>A switch that is on in the stored state and off in the form (red).</summary>
    Off,
}
