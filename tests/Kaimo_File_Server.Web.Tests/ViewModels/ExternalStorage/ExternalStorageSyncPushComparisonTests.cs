using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>
/// The push comparison options of the sync editor: they are validated only where the editor
/// shows them (push with the local index) and saved into the advanced settings.
/// </summary>
public class ExternalStorageSyncPushComparisonTests
{
    private static ExternalStorageSyncEditModel ValidModel(SyncMode mode) => new()
    {
        DisplayName = "Backup",
        RemotePath = "/backup",
        Mode = mode
    };

    [Theory]
    [InlineData(0)]
    [InlineData(721)]
    public void An_out_of_range_check_interval_is_rejected_for_an_indexed_push(int hours)
    {
        var model = ValidModel(SyncMode.Push);
        model.PushVerifyIntervalHours = hours;

        Assert.NotNull(ExternalStorageSyncViewModel.GetFieldError(model));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(720)]
    public void An_empty_or_in_range_check_interval_is_accepted(int? hours)
    {
        var model = ValidModel(SyncMode.Push);
        model.PushVerifyIntervalHours = hours;

        Assert.Null(ExternalStorageSyncViewModel.GetFieldError(model));
    }

    [Theory]
    [InlineData(SyncMode.Pull, PushComparisonMode.Index)]
    [InlineData(SyncMode.TwoWay, PushComparisonMode.Index)]
    [InlineData(SyncMode.Push, PushComparisonMode.Full)]
    public void A_hidden_check_interval_never_blocks_saving(SyncMode mode, PushComparisonMode comparison)
    {
        var model = ValidModel(mode);
        model.PushComparison = comparison;
        model.PushVerifyIntervalHours = 0;

        Assert.Null(ExternalStorageSyncViewModel.GetFieldError(model));
    }

    [Fact]
    public void The_comparison_and_the_check_interval_are_saved_into_the_advanced_settings()
    {
        var model = ValidModel(SyncMode.Push);
        model.PushComparison = PushComparisonMode.Full;
        model.PushVerifyIntervalHours = 12;

        var settings = ExternalStorageSyncViewModel.BuildAdvancedSettings(model);

        Assert.Equal(PushComparisonMode.Full, settings.PushComparison);
        Assert.Equal(12, settings.PushVerifyIntervalHours);
    }

    [Fact]
    public void A_new_sync_uses_the_local_index_with_the_default_interval()
    {
        var settings = ExternalStorageSyncViewModel.BuildAdvancedSettings(ValidModel(SyncMode.Push));

        Assert.Equal(PushComparisonMode.Index, settings.PushComparison);
        Assert.Null(settings.PushVerifyIntervalHours);
    }

    [Fact]
    public void The_push_mirror_is_saved_into_the_advanced_settings()
    {
        var model = ValidModel(SyncMode.Push);
        model.PushMirror = true;

        Assert.True(ExternalStorageSyncViewModel.BuildAdvancedSettings(model).PushMirror);
    }
}
