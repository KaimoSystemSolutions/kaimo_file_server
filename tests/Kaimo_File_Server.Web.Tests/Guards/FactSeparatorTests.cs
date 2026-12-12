using System.Text.RegularExpressions;
using System.Xml.Linq;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// DESIGN_SPEC §10.5: facts that stand side by side are separated by layout, never by a middle
/// dot or bullet. Comments may use both characters, shown text may not.
/// </summary>
public sealed class FactSeparatorTests
{
    private static readonly Regex Separator = new("·|•|&middot;|&bull;", RegexOptions.Compiled);

    // Razor and HTML comments, block comments, then line comments (not the "//" of a URL).
    private static readonly Regex Comments = new(
        @"@\*.*?\*@|<!--.*?-->|/\*.*?\*/|(?<![:""])//[^\n]*", RegexOptions.Singleline | RegexOptions.Compiled);

    [Fact]
    public void ShownText_HasNoSeparatorDots()
    {
        var src = Path.Combine(FindRepoRoot(), "src");
        var offending = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".razor" or ".cs" or ".ts" or ".css" or ".liquid")
            .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin|node_modules|lib)[\\/]|\.Designer\.cs$"))
            .SelectMany(f => Comments.Replace(File.ReadAllText(f), m => new string('\n', m.Value.Count(c => c == '\n')))
                .Split('\n')
                .Select((line, i) => (line, i))
                .Where(l => Separator.IsMatch(l.line))
                .Select(l => $"{Path.GetRelativePath(src, f)}:{l.i + 1}: {l.line.Trim()}"))
            .ToList();

        Assert.True(offending.Count == 0, string.Join("\n", offending));
    }

    [Theory]
    [InlineData("Resources.resx")]
    [InlineData("Resources.de.resx")]
    public void Resources_HaveNoSeparatorDots(string file)
    {
        var path = Path.Combine(FindRepoRoot(), "src/Kaimo_File_Server.Core/Language", file);
        var offending = XDocument.Load(path).Root!.Elements("data")
            .Where(e => Separator.IsMatch((string?)e.Element("value") ?? ""))
            .Select(e => (string)e.Attribute("name")!)
            .ToList();

        Assert.Empty(offending);
    }

    [Fact]
    public void ScheduleText_ReadsAsDaysAtTimes()
    {
        var schedule = new BackupSchedule { Days = [.. BackupUi.WeekDays], Times = [new TimeOnly(2, 0), new TimeOnly(14, 0)] };

        Assert.Equal(
            string.Format(BackupViewModel.R("Web_Backup_Schedule_DaysAt"), BackupViewModel.R("Web_Backup_Schedule_Daily"), "02:00, 14:00"),
            BackupUi.ScheduleText(schedule, t => t.ToString("HH:mm")));
    }

    [Fact]
    public void SaveBanner_NamesTheSectionsAfterAColon()
        => Assert.EndsWith(": SMB, WebDAV", SaveBanner.UnsavedCount(3, "SMB, WebDAV"));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kaimo_File_Server.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
