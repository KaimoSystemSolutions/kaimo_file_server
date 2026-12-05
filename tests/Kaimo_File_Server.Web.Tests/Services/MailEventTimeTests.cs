using Kaimo_File_Server.Core.Repositories.Notifications;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Notifications;
using Kaimo_File_Server.Infrastructure.Time;
using Kaimo_File_Server.Web.Services.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>A mail has no browser: {{ event.time }} is shown in the server time zone, with the zone named.</summary>
public sealed class MailEventTimeTests
{
    [Theory]
    [InlineData("Europe/Berlin", "2026-08-20 05:15 (Europe/Berlin)")]
    [InlineData("UTC", "2026-08-20 03:15 (UTC)")]
    public async Task Event_time_is_rendered_in_the_server_zone(string zone, string expected)
    {
        var time = new ServerTimeProvider();
        time.Apply(zone);
        var composer = new NotificationMailComposer(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<INotificationRepository>(), Mock.Of<ISmtpConfigStore>(),
            new MailTemplateRenderer(), time);

        var mail = await composer.RenderAsync(
            new MailTemplateSource("{{ event.time }}", "<p>{{ event.time }}</p>"),
            new MailEnvironment(MailLayoutSettings.Default(), "srv", "https://srv", "en"),
            new Dictionary<string, string>(), "en", "Ann", "ann@example.test",
            new DateTime(2026, 8, 20, 3, 15, 0, DateTimeKind.Utc));

        Assert.Equal(expected, mail.Subject);
    }
}
