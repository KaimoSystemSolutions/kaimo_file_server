using System.Globalization;
using System.Security.Claims;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Services.Auth;

namespace Kaimo_File_Server.Web.Middleware;

/// <summary>
/// Reads "app.language" from IConfigRepository and sets
/// CultureInfo.CurrentCulture / CurrentUICulture for every request.
///
/// This makes Resources.resx pick the correct language globally.
/// On the Blazor hub, where a signed-in user's circuit starts, the user's own
/// language (<c>User.PreferredLanguage</c>) wins over the global default.
///
/// Register in Program.cs:
///   app.UseRequestLocalization();         // built-in (optional)
///   app.UseMiddleware&lt;ConfigLocalizationMiddleware&gt;();
/// </summary>
public class ConfigLocalizationMiddleware
{
    private readonly RequestDelegate _next;

    public ConfigLocalizationMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IConfigRepository config, IUserRepository users)
    {
        var lang = await UserLanguageAsync(context, users)
                   ?? await config.GetStringAsync("app.language", "de");
        var culture = ResolveCulture(lang);

        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        await _next(context);
    }

    // Only the hub request matters for the UI (the circuit keeps its culture), so other
    // requests (client API, WebDAV, static files) never pay for the lookup.
    private static async Task<string?> UserLanguageAsync(HttpContext context, IUserRepository users)
    {
        if (!context.Request.Path.StartsWithSegments(WebSessionCookie.BlazorHubPath)
            || !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return null;
        var lang = await users.GetPreferredLanguageAsync(userId);
        return lang is not null && Components.ViewModels.SettingsViewModel.AvailableLanguages.ContainsKey(lang) ? lang : null;
    }

    /// <summary>
    /// Sets the AppDomain-wide default culture. Threads that never pass through
    /// the request pipeline — Blazor interactive circuit continuations resuming
    /// on fresh thread-pool threads, background jobs — inherit this instead of
    /// the OS default, so resources resolve in the configured language rather
    /// than intermittently falling back to English.
    ///
    /// Called once at startup and again from SettingsViewModel when the
    /// language changes.
    /// </summary>
    public static void ApplyDefaultCulture(string lang)
    {
        var culture = ResolveCulture(lang);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    private static CultureInfo ResolveCulture(string lang)
    {
        try
        {
            return new CultureInfo(lang);
        }
        catch (CultureNotFoundException)
        {
            // Invalid culture code in DB — fall back to default
            return new CultureInfo("de");
        }
    }
}