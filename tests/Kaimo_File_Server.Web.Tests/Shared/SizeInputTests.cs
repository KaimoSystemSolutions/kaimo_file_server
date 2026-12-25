using System.Globalization;
using Bunit;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Shared;

/// <summary>Size field: number, unit and a readout that says whether the size is valid and how much it is.</summary>
public sealed class SizeInputTests : IDisposable
{
    private const long GiB = 1L << 30;
    private const long MiB = 1L << 20;

    private readonly BunitContext _ctx = new();
    private readonly CultureInfo _previousUi = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
    private long? _value;

    public SizeInputTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = new CultureInfo("en");
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
    }

    public void Dispose()
    {
        _ctx.Dispose();
        CultureInfo.CurrentUICulture = _previousUi;
        CultureInfo.CurrentCulture = _previous;
    }

    private IRenderedComponent<SizeInput> Render(long? value, long? max = null, bool required = false)
    {
        _value = value;
        return _ctx.Render<SizeInput>(p => p
            .Add(c => c.Value, value)
            .Add(c => c.ValueChanged, v => _value = v)
            .Add(c => c.Max, max)
            .Add(c => c.Required, required)
            .Add(c => c.EmptyText, "Unlimited")
            .Add(c => c.Label, "Size"));
    }

    private static (string? Number, string? Unit) Shown(IRenderedComponent<SizeInput> cut)
        => (cut.Find("input").GetAttribute("value"), cut.Find("select").GetAttribute("value"));

    private static string Readout(IRenderedComponent<SizeInput> cut) => cut.Find(".size-input__readout").TextContent.Trim();

    [Theory]
    [InlineData(4 * GiB, "4", "GiB")]
    [InlineData(3 * GiB / 2, "1.5", "GiB")]
    [InlineData(100 * MiB, "100", "MiB")]
    [InlineData(30_000_000_000, "30", "GB")]
    [InlineData(100_000_000, "100", "MB")]
    public void StoredSize_IsShownInTheUnitItWasEnteredIn(long bytes, string number, string unit)
        => Assert.Equal((number, unit), Shown(Render(bytes)));

    [Fact]
    public void ValidSize_ShowsBothUnitSystems()
    {
        var cut = Render(4 * GiB, max: 30 * GiB);
        Assert.Equal("4 GiB (4.29 GB)", Readout(cut));
        Assert.Null(cut.Find("input").GetAttribute("aria-invalid"));
    }

    [Fact]
    public void Typing_ReportsBytes_AndUpdatesTheReadoutAtOnce()
    {
        var cut = Render(null);
        Assert.Equal("Unlimited", Readout(cut));

        cut.Find("select").Change("GB");
        cut.Find("input").Input("30");

        Assert.Equal(30_000_000_000, _value);
        Assert.Equal("27.94 GiB (30 GB)", Readout(cut));
    }

    [Fact]
    public void ChangingTheUnit_KeepsTheNumber()
    {
        var cut = Render(4 * GiB);
        cut.Find("select").Change("MiB");
        Assert.Equal(4 * MiB, _value);
        Assert.Equal(("4", "MiB"), Shown(cut));
    }

    /// <summary>The form hands the value back; that must not reformat what is being typed (1024 MiB into 1 GiB).</summary>
    [Fact]
    public void ValueHandedBack_DoesNotReformatTheEntry()
    {
        var cut = Render(1 * MiB);
        cut.Find("input").Input("1024");
        cut.Render(p => p.Add(c => c.Value, _value));
        Assert.Equal(GiB, _value);
        Assert.Equal(("1024", "MiB"), Shown(cut));
    }

    [Theory]
    [InlineData("31", "At most 30 GiB (32.21 GB)")]
    [InlineData("0", "Must be greater than 0")]
    [InlineData("-5", "Must be greater than 0")]
    [InlineData("99999999999999999999999999", "At most 30 GiB (32.21 GB)")]
    [InlineData("", "Enter a size")]
    public void InvalidSize_IsMarkedAndExplained(string typed, string problem)
    {
        var cut = Render(4 * GiB, max: 30 * GiB, required: true);
        cut.Find("input").Input(typed);

        Assert.Equal(problem, Readout(cut));
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.Equal(problem, SizeInput.ProblemOf(_value, 30 * GiB, required: true));
    }

    [Fact]
    public void EmptyOptionalSize_IsValid()
        => Assert.Null(SizeInput.ProblemOf(null, 30 * GiB));
}
