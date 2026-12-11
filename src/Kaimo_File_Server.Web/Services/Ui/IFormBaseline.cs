namespace Kaimo_File_Server.Web.Services.Ui;

/// <summary>Type-independent view of a <see cref="FormBaseline{T}"/>, so forms with different values can be handled alike.</summary>
public interface IFormBaseline
{
    bool IsDirty { get; }
    bool HasSwitchedOff { get; }
    void MarkSaved();
    void Discard();
}
