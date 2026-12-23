using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// The values of one object as "field: value" lines. Nested data is flattened, so a comparison of
/// two of them yields exactly the fields that changed. Secrets take part in the comparison but are
/// only ever written as <see cref="Mask"/>.
/// </summary>
internal sealed partial class AuditValues
{
    public const string Mask = "***";

    /// <summary>A single long value (certificate, description) must not push the others out of the entry.</summary>
    private const int MaxFieldLength = 500;

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly Dictionary<string, (string Text, bool Masked)> _fields = new(StringComparer.Ordinal);

    /// <summary>Names of list items by the id they are compared by.</summary>
    private readonly Dictionary<string, string> _itemNames = new(StringComparer.Ordinal);

    public bool IsEmpty => _fields.Count == 0;
    public bool OnlyMasked => _fields.Values.All(value => value.Masked);
    public IEnumerable<string> Texts => _fields.Values.Where(value => !value.Masked).Select(value => value.Text);

    public void Add(string name, object? value, bool masked = false)
    {
        switch (value)
        {
            case null or "" or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined }:
                break;
            case string text:
                _fields[name] = (text, masked);
                break;
            case bool flag:
                _fields[name] = (flag ? "true" : "false", masked);
                break;
            case DateTime time:
                _fields[name] = (time.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture), masked);
                break;
            case JsonElement json:
                AddJson(name, json, masked);
                break;
            case Enum:
                _fields[name] = (value.ToString()!, masked);
                break;
            case IFormattable formattable:
                _fields[name] = (formattable.ToString(null, CultureInfo.InvariantCulture), masked);
                break;
            default:
                AddJson(name, JsonSerializer.SerializeToElement(value, value.GetType(), Json), masked);
                break;
        }
    }

    /// <summary>Adds stored JSON field by field; other text is masked by default, as nothing is known about it.</summary>
    public void AddJsonText(string name, string? json, bool maskOther = true)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            using var document = JsonDocument.Parse(json);
            AddJson(name, document.RootElement, masked: false);
        }
        catch (JsonException)
        {
            Add(name, json, maskOther);
        }
    }

    /// <summary>
    /// Adds the value of a setting. Strings are stored as they are, not as JSON; they are shown unless
    /// the key sounds like a secret. Broken JSON stays masked.
    /// </summary>
    public void AddSetting(string key, string? value)
        => AddJsonText("", value, maskOther: SecretName().IsMatch(key) || value?.TrimStart() is ['{' or '[', ..]);

    private void AddJson(string name, JsonElement json, bool masked)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in json.EnumerateObject())
                    AddJson(name.Length == 0 ? property.Name : $"{name}.{property.Name}", property.Value, masked || SecretName().IsMatch(property.Name));
                break;
            case JsonValueKind.Array when json.EnumerateArray().All(item => item.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)):
                Add(name, string.Join(", ", json.EnumerateArray().Select(item => item.ToString())), masked);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in json.EnumerateArray())
                    AddItem(name, index++, item, masked);
                break;
            case JsonValueKind.String:
                Add(name, json.GetString(), masked);
                break;
            // A number or a switch is no secret, whatever its name says ("PasswordMinLength").
            case JsonValueKind.Number:
                Add(name, json.GetRawText());
                break;
            case JsonValueKind.True or JsonValueKind.False:
                Add(name, json.GetBoolean());
                break;
        }
    }

    /// <summary>
    /// Items with an id are compared by it: by position, removing one would make all after it look
    /// changed. The id itself is no information for the reader, the name is.
    /// </summary>
    private void AddItem(string list, int index, JsonElement item, bool masked)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Id", out var idValue)
            || idValue.ToString() is not { Length: > 0 } id)
        {
            AddJson($"{list}[{index}]", item, masked);
            return;
        }
        AddJson($"{list}[{id}]", item, masked);
        _fields.Remove($"{list}[{id}].Id");
        if (item.TryGetProperty("Name", out var name) && name.ToString() is { Length: > 0 } text)
            _itemNames[id] = text;
    }

    /// <summary>Removes the fields that are the same on both sides.</summary>
    public static void KeepDifferences(AuditValues before, AuditValues after)
    {
        foreach (var (name, value) in before._fields.ToList())
            if (after._fields.TryGetValue(name, out var other) && other.Text == value.Text)
            {
                before._fields.Remove(name);
                after._fields.Remove(name);
            }
    }

    /// <summary>The lines, or null without any field.</summary>
    public string? Render(Func<string, string> withNames)
        => IsEmpty ? null : string.Join('\n', _fields.Select(field =>
        {
            var text = field.Value.Masked ? Mask : UrlUser().Replace(withNames(field.Value.Text), Mask + "@");
            if (text.Length > MaxFieldLength)
                text = text[..MaxFieldLength] + "…";
            var key = _itemNames.Aggregate(field.Key, (current, item) => current.Replace($"[{item.Key}]", $"[{item.Value}]"));
            return key.Length == 0 ? text : $"{key}: {text}";
        }));

    [GeneratedRegex("passw|passphrase|secret|token|credential|private_?key|api_?key|access_?key|encrypted|protected", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    /// <summary>User name and password inside a URL.</summary>
    [GeneratedRegex(@"(?<=://)[^/\s@]+:[^/\s@]*@")]
    private static partial Regex UrlUser();
}
