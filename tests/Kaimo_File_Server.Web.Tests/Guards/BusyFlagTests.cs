using System.Text.RegularExpressions;
using Kaimo_File_Server.Web.Tests.Services;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// Blazor renders when a handler first awaits and again at its end. A busy flag set after the first
/// await (typically the permission check) therefore never shows, and the button stays clickable: a
/// double click created two groups. The flag must be set before the first await.
/// </summary>
public partial class BusyFlagTests
{
    [GeneratedRegex(@"^    (public|private|internal|protected)\b.*\(")]
    private static partial Regex MethodStart();

    [GeneratedRegex(@"^\s*(Is(Saving|Busy|Testing|Renaming|MovingPool|Deleting)|_busy|_saving)\s*=\s*true;")]
    private static partial Regex FlagSet();

    [GeneratedRegex(@"\bawait\b")]
    private static partial Regex Await();

    [Fact]
    public void BusyFlags_AreSetBeforeTheFirstAwait()
    {
        var components = Path.GetFullPath(Path.Combine(MailNotificationTests.FindWebRoot(), "..", "Components"));
        var checkedFlags = 0;
        var late = new List<string>();
        foreach (var file in Directory.EnumerateFiles(components, "*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs")))
        {
            var awaited = false;
            foreach (var (line, index) in File.ReadLines(file).Select((line, index) => (line, index)))
            {
                if (MethodStart().IsMatch(line)) awaited = false;
                if (FlagSet().IsMatch(line))
                {
                    checkedFlags++;
                    if (awaited) late.Add($"{Path.GetFileName(file)}:{index + 1}");
                }
                if (!line.TrimStart().StartsWith("//") && Await().IsMatch(line)) awaited = true;
            }
        }

        Assert.True(checkedFlags >= 20, $"Expected to find the busy flags, got {checkedFlags}.");
        Assert.Empty(late);
    }
}
