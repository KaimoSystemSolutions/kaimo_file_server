using System.Text.RegularExpressions;
using Kaimo_File_Server.Web.Tests.Services;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// A click on a label associated with a select (<c>&lt;label for&gt;</c>) opens the select's
/// dropdown again. Users click beside an open dropdown to close it and often hit the
/// full-width label, so the dropdown reopened instead. Selects are named with
/// <c>aria-labelledby</c> / <c>aria-label</c>, like everywhere else in the app.
/// </summary>
public class SelectLabelTests
{
    private static readonly Regex LabelFor = new("<label[^>]*\\bfor=\"(?<id>[^\"@]+)\"", RegexOptions.Compiled);
    private static readonly Regex SelectId = new("<select[^>]*\\bid=\"(?<id>[^\"@]+)\"", RegexOptions.Compiled);

    [Fact]
    public void RazorMarkup_HasNoLabelForASelect()
    {
        var projectDir = Directory.GetParent(MailNotificationTests.FindWebRoot())!.FullName;
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(projectDir, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            var markup = File.ReadAllText(file);
            var selectIds = SelectId.Matches(markup).Select(m => m.Groups["id"].Value).ToHashSet();
            offenders.AddRange(LabelFor.Matches(markup)
                .Select(m => m.Groups["id"].Value)
                .Where(selectIds.Contains)
                .Select(id => $"{Path.GetRelativePath(projectDir, file)}: label for=\"{id}\""));
        }

        Assert.True(offenders.Count == 0, "Label associated with a select:\n" + string.Join("\n", offenders));
    }
}
