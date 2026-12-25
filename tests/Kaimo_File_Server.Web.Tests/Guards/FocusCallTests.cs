using System.Text.RegularExpressions;
using Kaimo_File_Server.Web.Tests.Services;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// <c>ElementReference.FocusAsync</c> throws when the element is gone, e.g. because the user closed
/// the dialog meanwhile, and an unhandled script error ends the circuit. No analyzer reports it, so
/// components must use <c>AppComponentBase.TryFocusAsync</c> or catch the failure in the same line.
/// </summary>
public class FocusCallTests
{
    [Fact]
    public void Components_NeverFocusUnguarded()
    {
        var components = Path.GetFullPath(Path.Combine(MailNotificationTests.FindWebRoot(), "..", "Components"));
        var unguarded = Directory.EnumerateFiles(components, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
            .Where(l => l.Text.Contains(".FocusAsync(") && !Regex.IsMatch(l.Text, @"\btry\b"))
            .Select(l => $"{l.File}:{l.Line}");

        Assert.Empty(unguarded);
    }
}
