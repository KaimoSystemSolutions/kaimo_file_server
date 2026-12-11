using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kaimo_File_Server.Web.Services.Ui;

/// <summary>
/// Unsaved-changes tracking for a settings form with a save banner: <see cref="MarkSaved"/>
/// remembers the values last loaded or saved, <see cref="IsDirty"/> compares the working copy
/// with them, <see cref="Mark"/> does so for a single field and <see cref="Discard"/> writes a
/// deep copy of them back.
/// </summary>
/// <remarks>
/// Values are compared and copied through JSON, so <typeparamref name="T"/> (usually a value
/// tuple of the edited fields) and the objects in it must round-trip through System.Text.Json;
/// get-only (derived) properties are ignored. Meant for small forms: every
/// <see cref="IsDirty"/> call serializes the working copy once.
/// </remarks>
public sealed class FormBaseline<T>(Func<T> capture, Action<T> restore) : IFormBaseline
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true, IgnoreReadOnlyProperties = true };

    private string? _saved;

    /// <summary>The stored values, for comparing with the form only (never edit them); default before the first <see cref="MarkSaved"/>.</summary>
    public T? Saved { get; private set; }

    /// <summary>Takes the current values as the stored state.</summary>
    public void MarkSaved()
    {
        _saved = Json(capture());
        Saved = Parse(_saved);
    }

    /// <summary>
    /// Takes the values <paramref name="load"/> puts into the form as the stored state. An edit
    /// that is not saved yet stays in the form, so a status refresh cannot throw it away.
    /// </summary>
    public void Rebase(Action load)
    {
        var edit = IsDirty ? Json(capture()) : null;
        load();
        MarkSaved();
        if (edit is not null) restore(Parse(edit));
    }

    /// <summary>Whether the working copy differs from the stored state; false before the first <see cref="MarkSaved"/>.</summary>
    public bool IsDirty => _saved is not null && Json(capture()) != _saved;

    /// <summary>How one field (or any value derived from the form) is to be marked.</summary>
    public ChangeMark Mark<TField>(Func<T, TField> field)
    {
        if (_saved is null) return ChangeMark.None;
        var (saved, current) = (field(Saved!), field(capture()));
        return Json(saved) == Json(current) ? ChangeMark.None : ChangeMarks.Of(saved, current);
    }

    /// <summary>Any switch of the form is on in the stored state and off now, i.e. some field has the red mark.</summary>
    public bool HasSwitchedOff
        => _saved is not null && SwitchedOff(JsonNode.Parse(_saved), JsonNode.Parse(Json(capture())));

    /// <summary>Restores the stored state.</summary>
    public void Discard()
    {
        if (_saved is not null) restore(Parse(_saved));
    }

    private static bool SwitchedOff(JsonNode? saved, JsonNode? current) => (saved, current) switch
    {
        (JsonObject s, JsonObject c) => s.Any(p => SwitchedOff(p.Value, c[p.Key])),
        (JsonValue s, JsonValue c) => s.GetValueKind() == JsonValueKind.True && c.GetValueKind() == JsonValueKind.False,
        _ => false,
    };

    private static string Json<TValue>(TValue value) => JsonSerializer.Serialize(value, Options);

    private static T Parse(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}
