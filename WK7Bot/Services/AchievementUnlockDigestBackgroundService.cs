namespace WK7Bot.Services;

using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Constants;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Models;
using WK7Bot.Options;
using WK7Bot.Services.Interfaces;

/// <summary>
/// Polls Steam achievement progress for linked users and posts newly unlocked achievements
/// to the WK7 guild's achievement channel.
/// </summary>
public class AchievementUnlockDigestBackgroundService : BackgroundService
{
    /// <summary>Polling cadence for the digest.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(30);

    /// <summary>Most achievements announced in one cycle, so a backlog cannot flood the channel.</summary>
    private const int MaxAchievementsPerDigest = 25;

    /// <summary>Embeds per message; Discord rejects more than ten in one message.</summary>
    private const int EmbedsPerMessage = 10;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly ISteamService _steamService;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<AchievementUnlockDigestBackgroundService> _logger;

    /// <summary>Initializes a new instance of the <see cref="AchievementUnlockDigestBackgroundService"/> class.</summary>
    public AchievementUnlockDigestBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        ISteamService steamService,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<AchievementUnlockDigestBackgroundService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _steamService = steamService ?? throw new ArgumentNullException(nameof(steamService));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_options.SteamApiKey))
        {
            _logger.LogWarning("Achievement unlock digest is enabled but no Steam API key is configured.");
            return;
        }

        _logger.LogInformation("Starting Achievement Unlock Digest Background Service (polling every {Interval} minutes).", PollInterval.TotalMinutes);

        await BackgroundServiceResilience.RunWithResilienceAsync(
            iteration: RunDigestAsync,
            featureKey: "achievement_unlock_digest",
            health: _health,
            logger: _logger,
            interval: PollInterval,
            stoppingToken: stoppingToken).ConfigureAwait(false);
    }

    /// <summary>Runs a single digest pass.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task RunDigestAsync(CancellationToken cancellationToken)
    {
        if (!_options.Servers.TryGetWk7ServerId(out var guildId))
        {
            _logger.LogDebug("WK7 server ID is not configured; skipping achievement unlock digest.");
            return;
        }

        var guild = _discordClient.GetGuild(guildId);
        if (guild is null)
        {
            _logger.LogWarning("WK7 guild {GuildId} is not available; skipping achievement unlock digest.", guildId);
            return;
        }

        var channel = guild.TextChannels
            .FirstOrDefault(c => c.Name.Contains("achievement", StringComparison.OrdinalIgnoreCase));

        if (channel is null)
        {
            _logger.LogWarning("No text channel whose name contains 'achievement' found in guild {GuildId}; achievement unlocks will not be posted.", guildId);
        }

        using var scope = _scopeFactory.CreateScope();
        var linkRepository = scope.ServiceProvider.GetRequiredService<IUserAccountLinkRepository>();
        var baselineRepository = scope.ServiceProvider.GetRequiredService<ISteamAchievementBaselineRepository>();

        var links = await linkRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var steamLinks = links
            .Where(l => string.Equals(l.Provider, AccountProviders.Steam, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(l.ExternalId))
            .ToList();

        if (steamLinks.Count == 0)
        {
            _logger.LogDebug("No linked Steam users found; skipping achievement unlock digest.");
            return;
        }

        List<(string GameName, SteamAchievement Achievement, ulong DiscordUserId)> newAchievements = [];

        foreach (var link in steamLinks)
        {
            var steamId = link.ExternalId;
            IReadOnlyList<(uint AppId, string Name)> ownedGames;
            try
            {
                ownedGames = await _steamService.GetOwnedGamesAsync(steamId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch owned games for Steam ID {SteamId}.", steamId);
                continue;
            }

            foreach (var game in ownedGames)
            {
                IReadOnlyList<SteamAchievement> achievements;
                try
                {
                    achievements = await _steamService.GetEnrichedAchievementsAsync(steamId, game.AppId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to fetch achievements for AppId {AppId} and Steam ID {SteamId}.", game.AppId, steamId);
                    continue;
                }

                if (achievements.Count == 0)
                {
                    continue;
                }

                var baselineRows = await baselineRepository
                    .GetBaselineAsync(link.DiscordUserId, steamId, game.AppId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var baselineByApi = baselineRows.ToDictionary(b => b.ApiName, StringComparer.OrdinalIgnoreCase);

                var now = DateTime.UtcNow;
                List<SteamAchievementBaseline> toUpsert = [];

                foreach (var achievement in achievements)
                {
                    var existing = baselineByApi.TryGetValue(achievement.ApiName, out var row) ? row : null;
                    var isNew = existing is null || !existing.Achieved;

                    if (isNew)
                    {
                        newAchievements.Add((string.IsNullOrWhiteSpace(game.Name) ? $"App {game.AppId}" : game.Name, achievement, link.DiscordUserId));
                    }

                    toUpsert.Add(new SteamAchievementBaseline
                    {
                        DiscordUserId = link.DiscordUserId,
                        SteamId = steamId,
                        AppId = game.AppId,
                        ApiName = achievement.ApiName,
                        Achieved = true,
                        UnlockTime = achievement.UnlockTime?.UtcDateTime,
                        LastChecked = now
                    });
                }

                if (toUpsert.Count > 0)
                {
                    try
                    {
                        await baselineRepository.UpsertManyAsync(toUpsert, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to upsert achievement baseline for AppId {AppId}.", game.AppId);
                    }
                }
            }
        }

        if (newAchievements.Count == 0)
        {
            _logger.LogDebug("No new achievement unlocks detected.");
            return;
        }

        if (channel is null)
        {
            return;
        }

        try
        {
            int posted = 0;

            foreach (var chunk in newAchievements.Take(MaxAchievementsPerDigest).Chunk(EmbedsPerMessage))
            {
                var embeds = chunk.Select(BuildAchievementEmbed).ToArray();
                await channel.SendMessageAsync(embeds: embeds).ConfigureAwait(false);
                posted += embeds.Length;
            }

            _logger.LogInformation("Posted {Count} new achievement unlock(s) to {Channel}.", posted, channel.Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to post achievement unlock digest to {Channel}.", channel.Name);
        }
    }

    /// <summary>
    /// Builds one embed per achievement so each entry can carry its own icon as a thumbnail.
    /// </summary>
    /// <remarks>
    /// A single embed holds one thumbnail, so the previous design printed the icon URL as text —
    /// Discord does not render links inside embed fields, which is why no icon was visible.
    /// </remarks>
    /// <param name="item">The unlocked achievement, its game, and the Discord user who unlocked it.</param>
    /// <returns>A ready-to-send embed.</returns>
    private static Embed BuildAchievementEmbed((string GameName, SteamAchievement Achievement, ulong DiscordUserId) item)
    {
        var achievement = item.Achievement;

        var builder = new EmbedBuilder()
            .WithAuthor(item.GameName)
            .WithTitle($"🏆 {achievement.Name}")
            .WithColor(new Color(AchievementRarity.ColorValue(achievement.PercentUnlocked)))
            .WithFooter("WK7 Bot • Achievement Unlock Digest")
            .WithTimestamp(DateTimeOffset.UtcNow);

        if (!string.IsNullOrWhiteSpace(achievement.Description))
        {
            builder.WithDescription(achievement.Description);
        }

        builder.AddField("Rarity", AchievementRarity.Format(achievement.PercentUnlocked), inline: true);

        if (item.DiscordUserId > 0)
        {
            builder.AddField("Unlocked by", $"<@{item.DiscordUserId}>", inline: true);
        }

        if (achievement.UnlockTime is { } unlockedAt)
        {
            builder.AddField("When", $"<t:{unlockedAt.ToUnixTimeSeconds()}:R>", inline: true);
        }

        if (!string.IsNullOrWhiteSpace(achievement.IconUrl)
            && Uri.TryCreate(achievement.IconUrl, UriKind.Absolute, out _))
        {
            builder.WithThumbnailUrl(achievement.IconUrl);
        }

        return builder.Build();
    }


}
