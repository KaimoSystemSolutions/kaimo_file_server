using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Services.CloudSync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

public sealed class CloudSyncSchedulerServiceTests
{
    [Fact]
    public void Schedule_DefaultsToSixtySecondsAndAcceptsPerEntryOverrides()
    {
        var defaults = new CloudSyncSchedule();
        var overridden = new CloudSyncSchedule
        {
            IntervalSeconds = 15
        };

        Assert.Equal(60, defaults.GetEffectiveIntervalSeconds());
        Assert.True(defaults.HasValidInterval);
        Assert.Equal(15, overridden.GetEffectiveIntervalSeconds());
        Assert.True(overridden.HasValidInterval);
        Assert.False(new CloudSyncSchedule
        {
            IntervalSeconds = 0
        }.HasValidInterval);
    }

    [Fact]
    public void IsDue_RequiresEnabledCurrentSlotAndConfiguredIntervalSinceLastSuccessfulRun()
    {
        var schedule = new CloudSyncSchedule
        {
            IsEnabled = true,
            IntervalSeconds = 15 * 60,
            ActiveSlots = [CloudSyncSchedule.ToSlot(DayOfWeek.Monday, 10)]
        };
        var now = new DateTimeOffset(2026, 8, 3, 10, 42, 0, TimeSpan.Zero);

        Assert.True(CloudSyncSchedulerService.IsDue(
            schedule, new DateTime(2026, 8, 3, 9, 59, 0, DateTimeKind.Utc), now, TimeZoneInfo.Utc));
        Assert.False(CloudSyncSchedulerService.IsDue(
            schedule, new DateTime(2026, 8, 3, 10, 30, 0, DateTimeKind.Utc), now, TimeZoneInfo.Utc));
        Assert.True(CloudSyncSchedulerService.IsDue(
            schedule, new DateTime(2026, 8, 3, 10, 20, 0, DateTimeKind.Utc), now, TimeZoneInfo.Utc));

        schedule.IsEnabled = false;
        Assert.False(CloudSyncSchedulerService.IsDue(
            schedule, null, now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void IsDue_HourSkippedByTheSpringGap_RunsInTheHourAfterIt()
    {
        // 2026-03-29 (Sunday): Berlin jumps 02:00 → 03:00, so the active hour 2 never occurs.
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var schedule = new CloudSyncSchedule
        {
            IsEnabled = true,
            IntervalSeconds = 15 * 60,
            ActiveSlots = [CloudSyncSchedule.ToSlot(DayOfWeek.Sunday, 2)]
        };

        Assert.True(CloudSyncSchedulerService.IsDue(
            schedule, null, new DateTimeOffset(2026, 3, 29, 3, 20, 0, TimeSpan.FromHours(2)), berlin));
        Assert.False(CloudSyncSchedulerService.IsDue(
            schedule, null, new DateTimeOffset(2026, 3, 29, 4, 20, 0, TimeSpan.FromHours(2)), berlin));
        // A normal Sunday: hour 3 is not active, hour 2 already happened.
        Assert.False(CloudSyncSchedulerService.IsDue(
            schedule, null, new DateTimeOffset(2026, 4, 5, 3, 20, 0, TimeSpan.FromHours(2)), berlin));
    }

    [Fact]
    public async Task CheckNowAsync_RunsDueMappingWithPersistedExecutionUser()
    {
        var now = new DateTimeOffset(2026, 8, 3, 10, 15, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        var shareId = Guid.NewGuid();
        var actor = new UserContext(
            new User(Guid.NewGuid(), "Scheduler", "scheduler", "hash", "nt"),
            [], [], []);
        var definition = new SyncDefinition
        {
            LocalShareId = shareId,
            LocalPath = "projects",
            RunAsUserId = actor.User.Id,
            Schedule = new CloudSyncSchedule
            {
                IsEnabled = true,
                ActiveSlots = [CloudSyncSchedule.ToSlot(DayOfWeek.Monday, 10)]
            }
        };
        var definitions = new Mock<ISyncDefinitionRepository>();
        definitions.Setup(repository => repository.GetEnabledScheduledAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SyncDefinitionScheduleEntry(definition, null)]);
        var migration = new Mock<ILegacyCloudSyncMigrationService>();
        var users = new Mock<IUserContextFactory>();
        users.Setup(factory => factory.CreateByUserIdAsync(actor.User.Id))
            .ReturnsAsync(actor);
        var jobRunner = new Mock<ICloudSyncJobRunner>();

        var services = new ServiceCollection();
        services.AddSingleton(definitions.Object);
        services.AddSingleton(migration.Object);
        services.AddSingleton(users.Object);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var sut = new CloudSyncSchedulerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            time,
            new CloudSyncSchedulerSignal(),
            jobRunner.Object,
            NullLogger<CloudSyncSchedulerService>.Instance);

        await sut.CheckNowAsync();

        jobRunner.Verify(runner => runner.Enqueue(
            shareId,
            "projects",
            actor.User.Id,
            It.IsAny<string>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task CheckNowAsync_RespectsEachMappingsOwnEvaluationInterval()
    {
        var time = new FixedTimeProvider(
            new DateTimeOffset(2026, 8, 3, 10, 15, 0, TimeSpan.Zero));
        var shareId = Guid.NewGuid();
        var actor = new UserContext(
            new User(Guid.NewGuid(), "Scheduler", "scheduler", "hash", "nt"),
            [], [], []);
        var definition = new SyncDefinition
        {
            LocalShareId = shareId,
            LocalPath = "projects",
            RunAsUserId = actor.User.Id,
            Schedule = new CloudSyncSchedule
            {
                IsEnabled = true,
                IntervalSeconds = 15,
                ActiveSlots = [CloudSyncSchedule.ToSlot(DayOfWeek.Monday, 10)]
            }
        };
        var definitions = new Mock<ISyncDefinitionRepository>();
        definitions.Setup(repository => repository.GetEnabledScheduledAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SyncDefinitionScheduleEntry(definition, null)]);
        var migration = new Mock<ILegacyCloudSyncMigrationService>();
        var users = new Mock<IUserContextFactory>();
        users.Setup(factory => factory.CreateByUserIdAsync(actor.User.Id)).ReturnsAsync(actor);
        var jobRunner = new Mock<ICloudSyncJobRunner>();
        var services = new ServiceCollection();
        services.AddSingleton(definitions.Object);
        services.AddSingleton(migration.Object);
        services.AddSingleton(users.Object);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var sut = new CloudSyncSchedulerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            time,
            new CloudSyncSchedulerSignal(),
            jobRunner.Object,
            NullLogger<CloudSyncSchedulerService>.Instance);

        Assert.Equal(TimeSpan.FromSeconds(15), await sut.CheckNowAsync());
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(TimeSpan.FromSeconds(1), await sut.CheckNowAsync());
        jobRunner.Verify(runner => runner.Enqueue(
            shareId, "projects", actor.User.Id,
            It.IsAny<string>(), It.IsAny<string>()), Times.Once);

        time.Advance(TimeSpan.FromSeconds(1));
        await sut.CheckNowAsync();
        jobRunner.Verify(runner => runner.Enqueue(
            shareId, "projects", actor.User.Id,
            It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
    }

    [Fact]
    public void CloudSettings_RoundTripsHourlySchedule()
    {
        var settings = new CloudSettings(new Dictionary<string, SyncedFolder>
        {
            ["projects"] = new SyncedFolder("google", new Dictionary<string, string>())
            {
                Schedule = new CloudSyncSchedule
                {
                    IsEnabled = true,
                    IntervalSeconds = 15,
                    RunAsUsername = "scheduler",
                    ActiveSlots =
                    [
                        CloudSyncSchedule.ToSlot(DayOfWeek.Monday, 8),
                        CloudSyncSchedule.ToSlot(DayOfWeek.Friday, 18)
                    ]
                }
            }
        });

        CloudSettings restored = CloudSettings.Deserialize(settings.Serialize());
        CloudSyncSchedule schedule = restored.Folders["projects"].Schedule;

        Assert.True(schedule.IsEnabled);
        Assert.Equal("scheduler", schedule.RunAsUsername);
        Assert.Equal(15, schedule.IntervalSeconds);
        Assert.True(schedule.IsActive(DayOfWeek.Monday, 8));
        Assert.True(schedule.IsActive(DayOfWeek.Friday, 18));
        Assert.False(schedule.IsActive(DayOfWeek.Sunday, 8));
    }

    [Fact]
    public void CloudSettings_LegacyJsonDefaultsToDisabledSchedule()
    {
        const string legacyJson =
            """{"Folders":{"projects":{"Provider":"google","Data":{},"RemotePath":"/","LastSync":null,"Mode":0}}}""";

        CloudSyncSchedule schedule = CloudSettings.Deserialize(legacyJson)
            .Folders["projects"].Schedule;

        Assert.NotNull(schedule);
        Assert.False(schedule.IsEnabled);
        Assert.Empty(schedule.ActiveSlots);
        Assert.Equal(CloudSyncSchedule.DefaultIntervalSeconds, schedule.IntervalSeconds);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan amount) => _utcNow += amount;
    }
}
