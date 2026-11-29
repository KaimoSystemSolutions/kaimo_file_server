using System.Text.RegularExpressions;
using Bunit;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using Kaimo_File_Server.Web.Tests.Services;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// Blazor renders a bool-bound attribute as <c>attr=""</c> when true and drops it when false.
/// For ARIA state attributes that is invalid: screen readers then see no selected tab, no
/// pressed toggle and no expanded menu. Their values must be the strings "true"/"false".
/// </summary>
public class AriaStateAttributeTests
{
    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void Tab_RendersAriaSelectedAsString(bool active, string expected)
    {
        using var ctx = new BunitContext();
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));

        var cut = ctx.Render<Tab>(p => p.Add(t => t.Active, active).Add(t => t.Label, "Tab"));

        Assert.Equal(expected, cut.Find("button[role=tab]").GetAttribute("aria-selected"));
    }

    // aria-*="@expr" whose expression does not itself produce the "true"/"false" strings.
    private static readonly Regex BoolBoundAriaState = new(
        "aria-(selected|pressed|expanded|checked)=\"@(?<expr>\\(.*?\\)|[\\w.!]+)\"",
        RegexOptions.Compiled);

    [Fact]
    public void RazorMarkup_BindsAriaStateAttributesToStrings()
    {
        var projectDir = Directory.GetParent(MailNotificationTests.FindWebRoot())!.FullName;
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(projectDir, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (System.Text.RegularExpressions.Match m in BoolBoundAriaState.Matches(lines[i]))
                {
                    if (!m.Groups["expr"].Value.Contains("\"true\"", StringComparison.Ordinal))
                        offenders.Add($"{Path.GetRelativePath(projectDir, file)}:{i + 1}: {m.Value}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "ARIA state bound to a bool:\n" + string.Join("\n", offenders));
    }

    // A conditional row-selection class such as `? "sync-row--selected"` or `? "homes-selected"`.
    // Inner name spans (`dept-tree-name--selected`) and generic `is-selected` helpers are not rows.
    private static readonly Regex SelectedRowClass = new(
        "\\?\\s*\"(?!is-)(?<cls>[a-z-]+-selected)\"",
        RegexOptions.Compiled);

    private static readonly Regex AriaSelectionState = new(
        "aria-(selected|pressed|current)=\"",
        RegexOptions.Compiled);

    // Rows that deliberately have no ARIA selection state yet, with the reason.
    private static readonly Dictionary<string, string> SelectionStateExemptions = new()
    {
        // Multi-select grid: aria-selected needs role="grid"/"row"/"gridcell" on the whole table.
        ["file-row--selected"] = "file browser grid has no ARIA grid roles yet",
        // Selection is a labelled checkbox in the row, which already carries the state.
        ["backup-browse-row--selected"] = "selected via labelled checkbox",
    };

    /// <summary>
    /// Selection is shown visually by background and frame only (no left-edge bar). Every
    /// selectable row must also expose its state to screen readers (DESIGN_SPEC §13).
    /// </summary>
    [Fact]
    public void SelectableRows_ExposeSelectionState()
    {
        var projectDir = Directory.GetParent(MailNotificationTests.FindWebRoot())!.FullName;
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(projectDir, "Components"), "*.razor", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match m in SelectedRowClass.Matches(text))
            {
                var cls = m.Groups["cls"].Value;
                if (cls.Contains("name", StringComparison.Ordinal) || SelectionStateExemptions.ContainsKey(cls))
                    continue;

                var tag = ReadOpeningTag(text, text.LastIndexOf('<', m.Index));
                if (!AriaSelectionState.IsMatch(tag))
                {
                    var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                    offenders.Add($"{Path.GetRelativePath(projectDir, file)}:{line}: {cls}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Selectable row without aria-selected/-pressed/-current:\n" + string.Join("\n", offenders));
    }

    // Reads `<tag ...>` up to the first '>' outside an attribute value, so `() => x` handlers do not end it.
    private static string ReadOpeningTag(string text, int start)
    {
        var inQuote = false;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '"') inQuote = !inQuote;
            else if (text[i] == '>' && !inQuote) return text[start..(i + 1)];
        }
        return text[start..];
    }
}
