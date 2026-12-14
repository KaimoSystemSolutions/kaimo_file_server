using System.Text.RegularExpressions;
using Kaimo_File_Server.Web.Tests.Services;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// <c>.main</c> is the only page scroller. It must be positioned: otherwise absolutely positioned
/// descendants without a positioned parent (e.g. the visually hidden chip labels of the sync
/// history) escape its overflow, make the document itself scrollable and let the whole layout
/// scroll out of view next to a second scrollbar.
/// </summary>
public class MainScrollContainerTests
{
    [Fact]
    public void Main_ScrollsAndContainsAbsolutelyPositionedDescendants()
    {
        string css = File.ReadAllText(Path.Combine(MailNotificationTests.FindWebRoot(), "..",
            "Components", "Layout", "MainLayout.razor.css"));

        var rule = Regex.Match(css, @"^\.main\s*\{(?<body>[^}]*)\}", RegexOptions.Multiline);

        Assert.True(rule.Success, ".main rule not found");
        Assert.Matches(@"overflow-y\s*:\s*auto", rule.Groups["body"].Value);
        Assert.Matches(@"position\s*:\s*relative", rule.Groups["body"].Value);
    }
}
