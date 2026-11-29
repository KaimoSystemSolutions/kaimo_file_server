namespace Kaimo_File_Server.Core.Domain.Identity;

/// <summary>
/// What is remembered about a deleted account, so leftovers that still carry its id (the home
/// folder <c>users/&lt;id&gt;</c>) can be attributed to a person. Written by the user delete and
/// stored as an id→record map under <see cref="ConfigKey"/>.
/// </summary>
public sealed record DeletedUserRecord(
    string Username,
    string Name,
    IReadOnlyList<string> Departments,
    DateTime DeletedAtUtc,
    string? DeletedBy)
{
    /// <summary>Config key holding the id→record map (a JSON object).</summary>
    public const string ConfigKey = "users.deleted";
}
