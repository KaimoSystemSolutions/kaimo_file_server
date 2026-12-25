using System.Security.Claims;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// User details → "Language &amp; region" of the own account: interface language, date format,
/// time format and time zone. Blank means "default" (global language / global format /
/// browser zone). Stored on the account, so every browser and device shows the same; the
/// save always writes to the signed-in user, never to the user a page happens to show.
/// </summary>
public sealed class UserRegionPreferencesViewModel(
    AuthenticationStateProvider authState,
    IUserRepository users,
    IConfigRepository config,
    ILogger<UserRegionPreferencesViewModel> logger)
{
    public string Language { get; set; } = "";
    public string DateFormat { get; set; } = "";
    public string TimeFormat { get; set; } = "";
    public string TimeZone { get; set; } = "";

    /// <summary>The global default language, shown on the "Default" option.</summary>
    public string GlobalLanguage { get; private set; } = "de";

    public bool IsSaving { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task LoadAsync(User user)
    {
        Language = user.PreferredLanguage ?? "";
        DateFormat = user.PreferredDateFormat ?? "";
        TimeFormat = user.PreferredTimeFormat ?? "";
        TimeZone = user.PreferredTimeZone ?? "";
        ErrorMessage = null;
        try
        {
            GlobalLanguage = await config.GetStringAsync("app.language", "de");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read the global language");
        }
    }

    /// <summary>Validates and stores the choices for the signed-in user; false (with <see cref="ErrorMessage"/>) otherwise.</summary>
    public async Task<bool> SaveAsync()
    {
        if (IsSaving) return false;
        ErrorMessage = null;
        var userId = Guid.Empty;
        IsSaving = true;
        try
        {
            var principal = (await authState.GetAuthenticationStateAsync()).User;
            if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out userId)
                || !IsValid())
            {
                ErrorMessage = Resources.Web_Error_SaveFailed;
                return false;
            }

            await users.UpdateRegionPreferencesAsync(userId,
                Blank(Language), Blank(DateFormat), Blank(TimeFormat), Blank(TimeZone));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save the region preferences of user {UserId}", userId);
            ErrorMessage = Resources.Web_Error_SaveFailed;
            return false;
        }
        finally { IsSaving = false; }
    }

    // The selects only offer valid values; this guards against forged circuit events.
    private bool IsValid()
        => (Language == "" || SettingsViewModel.AvailableLanguages.ContainsKey(Language))
           && (DateFormat == "" || DateFormatService.IsDateFormat(DateFormat))
           && (TimeFormat == "" || DateFormatService.IsTimeFormat(TimeFormat))
           && (TimeZone == "" || System.TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out _));

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
