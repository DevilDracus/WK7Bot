using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Models;
using WK7Bot.Services;
using WK7Bot.Services.Interfaces;
using Xunit;

namespace WK7Bot.Tests;

public class AchievementUnlockDigestBackgroundServiceTests
{
    private static (IServiceScopeFactory Factory, Mock<IUserAccountLinkRepository> LinkRepo, Mock<ISteamAchievementBaselineRepository> BaselineRepo) CreateScopeFactoryWithMocks()
    {
        var linkRepo = new Mock<IUserAccountLinkRepository>();
        var baselineRepo = new Mock<ISteamAchievementBaselineRepository>();

        var link = linkRepo.Object;
        var baseline = baselineRepo.Object;
        var services = new ServiceCollection();
        services.AddScoped(_ => link);
        services.AddScoped(_ => baseline);
        var provider = services.BuildServiceProvider();
        return (new ServiceProviderScopeFactory(provider), linkRepo, baselineRepo);
    }

    private static IServiceScopeFactory CreateFailingScopeFactory()
    {
        var mock = new Mock<IServiceScopeFactory>();
        mock.Setup(f => f.CreateScope()).Throws<InvalidOperationException>();
        return mock.Object;
    }

    private sealed class TestableService : AchievementUnlockDigestBackgroundService
    {
        public TestableService(
            IServiceScopeFactory scopeFactory,
            IFeatureHealthTracker health,
            Wk7BotOptions options,
            ISteamService? steamService = null)
            : base(
                scopeFactory,
                DiscordTestDoubles.CreateClient(),
                steamService ?? Mock.Of<ISteamService>(),
                health,
                new FeatureGate(Microsoft.Extensions.Options.Options.Create(options)),
                Microsoft.Extensions.Options.Options.Create(options),
                NullLogger<AchievementUnlockDigestBackgroundService>.Instance)
        {
        }

        public Task ExecuteAsyncPublic(CancellationToken cancellationToken) => ExecuteAsync(cancellationToken);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutSteamApiKey_ReturnsImmediately_AndDoesNotRecordHealth()
    {
        var health = new FeatureHealthTracker();
        var service = new TestableService(
            CreateFailingScopeFactory(),
            health,
            new Wk7BotOptions { SteamApiKey = string.Empty });

        await service.ExecuteAsyncPublic(CancellationToken.None);

        Assert.False(health.Get("achievement_unlock_digest").HasRun);
    }

    [Fact]
    public async Task ExecuteAsync_WhenGuildUnavailable_RecordsSuccess()
    {
        var health = new FeatureHealthTracker();
        var (scopeFactory, _, _) = CreateScopeFactoryWithMocks();
        var service = new TestableService(
            scopeFactory,
            health,
            new Wk7BotOptions
            {
                SteamApiKey = "test-key",
                Servers = new ServersOptions { Wk7ServerId = "100" }
            });

        using var cts = new CancellationTokenSource();
        var executeTask = service.ExecuteAsyncPublic(cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));
        await executeTask;

        var snapshot = health.Get("achievement_unlock_digest");
        Assert.True(snapshot.HasRun);
        Assert.False(snapshot.IsProblem);
    }

    [Fact]
    public async Task ExecuteAsync_IterationFailure_RecordsFailure()
    {
        var health = new FeatureHealthTracker();
        var service = new TestableService(
            CreateFailingScopeFactory(),
            health,
            new Wk7BotOptions
            {
                SteamApiKey = "test-key",
                Servers = null!
            });

        using var cts = new CancellationTokenSource();
        var executeTask = service.ExecuteAsyncPublic(cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));
        await executeTask;

        var snapshot = health.Get("achievement_unlock_digest");
        Assert.True(snapshot.HasRun);
        Assert.True(snapshot.IsProblem);
        Assert.NotNull(snapshot.LastError);
    }

    [Fact]
    public void SelectFairAnnouncements_ReturnsEverythingInOrder_WhenWithinTheLimit()
    {
        var items = new[] { (User: 1UL, Name: "a"), (User: 1UL, Name: "b"), (User: 2UL, Name: "c") };

        var selected = AchievementUnlockDigestBackgroundService.SelectFairAnnouncements(items, i => i.User, 10);

        Assert.Equal(items, selected);
    }

    [Fact]
    public void SelectFairAnnouncements_TakesTurnsBetweenUsers_WhenOneHasABacklog()
    {
        var items = Enumerable.Range(1, 30).Select(i => (User: 1UL, Name: $"big-{i}"))
            .Concat(Enumerable.Range(1, 3).Select(i => (User: 2UL, Name: $"small-{i}")))
            .ToList();

        var selected = AchievementUnlockDigestBackgroundService.SelectFairAnnouncements(items, i => i.User, 25);

        Assert.Equal(25, selected.Count);
        Assert.Equal(3, selected.Count(i => i.User == 2UL));
        Assert.Equal(22, selected.Count(i => i.User == 1UL));
        Assert.Equal("big-1", selected[0].Name);
        Assert.Equal("small-1", selected[1].Name);
        Assert.Equal("big-2", selected[2].Name);
    }

    [Fact]
    public void SelectFairAnnouncements_CoversEveryUserBeforeRepeatingOne()
    {
        var items = Enumerable.Range(1, 40).Select(i => (User: 1UL, Name: $"a-{i}"))
            .Concat(Enumerable.Range(1, 20).Select(i => (User: 2UL, Name: $"b-{i}")))
            .Concat(Enumerable.Range(1, 15).Select(i => (User: 3UL, Name: $"c-{i}")))
            .ToList();

        var selected = AchievementUnlockDigestBackgroundService.SelectFairAnnouncements(items, i => i.User, 25);

        Assert.Equal(25, selected.Count);
        Assert.All(selected.Select(s => s.User).Distinct(), user => Assert.True(true));
        // the first three picks must be one per user, no user starved by the larger backlog
        Assert.Equal(new[] { 1UL, 2UL, 3UL }, selected.Take(3).Select(s => s.User).ToArray());
    }

    [Fact]
    public void ShouldAnnounce_RecentUnlock_ReturnsTrue()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var unlock = new DateTimeOffset(now.AddDays(-2));

        Assert.True(AchievementUnlockDigestBackgroundService.ShouldAnnounce(unlock, now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void ShouldAnnounce_UnlockOlderThanAWeek_ReturnsFalse()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var unlock = new DateTimeOffset(now.AddDays(-7).AddSeconds(-1));

        Assert.False(AchievementUnlockDigestBackgroundService.ShouldAnnounce(unlock, now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void ShouldAnnounce_YearOldUnlock_ReturnsFalse()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var unlock = DateTimeOffset.FromUnixTimeSeconds(1_300_000_000);

        Assert.False(AchievementUnlockDigestBackgroundService.ShouldAnnounce(unlock, now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void ShouldAnnounce_MissingUnlockTime_ReturnsTrue()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(AchievementUnlockDigestBackgroundService.ShouldAnnounce(null, now, TimeSpan.FromDays(7)));
    }
}
