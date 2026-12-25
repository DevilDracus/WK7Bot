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
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);

    /// <summary>Most achievements announced in one cycle, so a backlog cannot flood the channel.</summary>
    private const int MaxAchievementsPerDigest = 25;

    /// <summary>Embeds per message; Discord rejects more than ten in one message.</summary>
    private const int EmbedsPerMessage = 10;

    /// <summary>
    /// How far back an unlock may lie and still be announced. Without this, the first pass for a
    /// newly linked account treated every achievement the account had ever unlocked — often years
    /// old — as new, because no baseline rows existed for it yet.
    /// </summary>
    private static readonly TimeSpan AnnouncementLookback = TimeSpan.FromDays(7);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly ISteamService _steamService;
    private readonly IFeatureHealthTracker _health;
    private readonly FeatureGate _featureGate;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<AchievementUnlockDigestBackgroundService> _logger;

    /// <summary>Initializes a new instance of the <see cref="AchievementUnlockDigestBackgroundService"/> class.</summary>
    public AchievementUnlockDigestBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        ISteamService steamService,
        IFeatureHealthTracker health,
        FeatureGate featureGate,
        IOptions<Wk7BotOptions> options,
        ILogger<AchievementUnlockDigestBackgroundService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _steamService = steamService ?? throw new ArgumentNullException(nameof(steamService));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _featureGate = featureGate ?? throw new ArgumentNullException(nameof(featureGate));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_featureGate.IsEnabled(FeatureKeys.AchievementDigest))
        {
            _logger.LogInformation("Achievement unlock digest is disabled via feature options.");
            return;
        }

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
        var baselineRepository = scope.ServiceProvider.GetRequiredService<ISteamAchievementBaselineRepository>();
        var linkResolver = scope.ServiceProvider.GetRequiredService<IAccountLinkResolver>();

        // The resolver merges discord_steam_mappings from the add-on options with the runtime links
        // written by /link-steam. Reading the link table alone (as this service used to) ignored
        // every account that was mapped in the options, so only self-linked users got a digest.
        var steamLinks = await linkResolver.GetSteamLinksAsync(cancellationToken).ConfigureAwait(false);

        if (steamLinks.Count == 0)
        {
            _logger.LogDebug("No Steam accounts found in options or links; skipping achievement unlock digest.");
            return;
        }

        List<PendingUnlock> pending = [];
        HashSet<(ulong User, string SteamId, uint AppId, string ApiName)> pendingKeys = [];

        foreach (var link in steamLinks)
        {
            var steamId = link.SteamId;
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

            if (ownedGames.Count == 0)
            {
                // Steam answers with an empty list when a profile's game details are private, so
                // this is the first place to look when a linked user never appears in the digest.
                _logger.LogDebug(
                    "Steam returned no owned games for Steam ID {SteamId}; game details may be private.",
                    steamId);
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
                // GroupBy rather than ToDictionary: a duplicate row would throw and abort the whole
                // pass, silencing every user after this one.
                var baselineByApi = baselineRows
                    .GroupBy(b => b.ApiName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var now = DateTime.UtcNow;
                List<SteamAchievementBaseline> knownRows = [];
                var gameName = string.IsNullOrWhiteSpace(game.Name) ? $"App {game.AppId}" : game.Name;

                foreach (var achievement in achievements)
                {
                    var existing = baselineByApi.TryGetValue(achievement.ApiName, out var row) ? row : null;
                    var isNew = existing is null || !existing.Achieved;

                    if (isNew)
                    {
                        if (ShouldAnnounce(achievement.UnlockTime, now, AnnouncementLookback)
                            && pendingKeys.Add((link.DiscordUserId, steamId, game.AppId, achievement.ApiName)))
                        {
                            // Deliberately not written to the baseline yet: the row is created only
                            // once the unlock has actually been posted. Writing it here marked
                            // everything beyond the per-cycle cap as seen and dropped it for good.
                            pending.Add(new PendingUnlock(link.DiscordUserId, steamId, game.AppId, gameName, achievement));
                        }
                        else
                        {
                            // Too old, has no unlock timestamp Steam can vouch for, or already queued
                            // in this pass. Record it as seen so the next pass never reconsiders it.
                            knownRows.Add(new SteamAchievementBaseline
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
                    }
                    else
                    {
                        // Already announced earlier: only the freshness stamp and unlock time move.
                        knownRows.Add(new SteamAchievementBaseline
                        {
                            DiscordUserId = link.DiscordUserId,
                            SteamId = steamId,
                            AppId = game.AppId,
                            ApiName = achievement.ApiName,
                            Achieved = true,
                            UnlockTime = achievement.UnlockTime?.UtcDateTime ?? existing!.UnlockTime,
                            LastChecked = now
                        });
                    }
                }

                if (knownRows.Count > 0)
                {
                    try
                    {
                        await baselineRepository.UpsertManyAsync(knownRows, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to refresh achievement baseline for AppId {AppId}.", game.AppId);
                    }
                }
            }
        }

        if (pending.Count == 0)
        {
            _logger.LogDebug("No new achievement unlocks detected.");
            return;
        }

        if (channel is null)
        {
            return;
        }

        _logger.LogDebug(
            "Pending achievement unlocks by user: {Breakdown}",
            string.Join(", ", pending.GroupBy(p => p.DiscordUserId).Select(g => $"{g.Key}:{g.Count()}")));

        List<PendingUnlock> selected = SelectFairAnnouncements(pending, item => item.DiscordUserId, MaxAchievementsPerDigest);

        int posted = 0;

        try
        {
            foreach (var chunk in selected.Chunk(EmbedsPerMessage))
            {
                var embeds = chunk.Select(BuildAchievementEmbed).ToArray();
                await channel.SendMessageAsync(embeds: embeds).ConfigureAwait(false);
                posted += embeds.Length;

                // Record each chunk as soon as it landed. Recording only after the whole loop
                // meant a failure on a later message threw the batch away and the already-posted
                // achievements were announced again on the next pass.
                await RecordAnnouncedAsync(baselineRepository, chunk, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Posted {Count} new achievement unlock(s) to {Channel} ({Pending} pending before the cap).",
                posted,
                channel.Name,
                pending.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to post achievement unlock digest to {Channel} after {Posted} announcement(s); the rest stay pending for the next cycle.",
                channel.Name,
                posted);
        }
    }

    /// <summary>
    /// Persists the achievements that were just announced as seen so they are never posted twice.
    /// </summary>
    /// <param name="baselineRepository">The baseline repository.</param>
    /// <param name="announced">The unlocks contained in a message that was delivered.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task RecordAnnouncedAsync(
        ISteamAchievementBaselineRepository baselineRepository,
        IReadOnlyList<PendingUnlock> announced,
        CancellationToken cancellationToken)
    {
        foreach (var group in announced.GroupBy(item => (item.DiscordUserId, item.SteamId, item.AppId)))
        {
            List<SteamAchievementBaseline> rows = group
                .Select(item => new SteamAchievementBaseline
                {
                    DiscordUserId = item.DiscordUserId,
                    SteamId = item.SteamId,
                    AppId = item.AppId,
                    ApiName = item.Achievement.ApiName,
                    Achieved = true,
                    UnlockTime = item.Achievement.UnlockTime?.UtcDateTime,
                    LastChecked = DateTime.UtcNow
                })
                .ToList();

            try
            {
                await baselineRepository.UpsertManyAsync(rows, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to store achievement baseline for AppId {AppId}.", group.Key.AppId);
            }
        }
    }

    /// <summary>
    /// Determines whether an unlock is recent enough to announce. An unlock Steam reports without
    /// a timestamp (the privacy fallback path) is still announced, since the baseline is what
    /// prevents repeats; only a dated unlock older than the window is treated as history.
    /// </summary>
    /// <param name="unlockTime">The unlock timestamp reported by Steam, if any.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <param name="lookback">The maximum age of an announceable unlock.</param>
    /// <returns><see langword="true"/> when the unlock is undated or lies within the lookback window.</returns>
    internal static bool ShouldAnnounce(DateTimeOffset? unlockTime, DateTime nowUtc, TimeSpan lookback)
        => unlockTime is null || unlockTime.Value.UtcDateTime >= nowUtc - lookback;

    /// <summary>
    /// Picks at most <paramref name="limit"/> unlocks, taking turns across users so one account
    /// with a large backlog cannot push everybody else out of the digest.
    /// </summary>
    /// <typeparam name="T">The unlock entry type.</typeparam>
    /// <param name="items">All pending unlocks in the order they were discovered.</param>
    /// <param name="userSelector">Selects the Discord user each entry belongs to.</param>
    /// <param name="limit">Maximum entries to announce in this cycle.</param>
    /// <returns>The selected entries, in round-robin order.</returns>
    internal static List<T> SelectFairAnnouncements<T>(
        IReadOnlyList<T> items,
        Func<T, ulong> userSelector,
        int limit)
    {
        if (items.Count <= limit)
        {
            return [.. items];
        }

        List<Queue<T>> queues = [];
        Dictionary<ulong, Queue<T>> byUser = [];

        foreach (T item in items)
        {
            ulong user = userSelector(item);
            if (!byUser.TryGetValue(user, out Queue<T>? queue))
            {
                queue = new Queue<T>();
                byUser[user] = queue;
                queues.Add(queue);
            }

            queue.Enqueue(item);
        }

        List<T> selected = new(limit);

        while (selected.Count < limit)
        {
            bool anyLeft = false;

            foreach (Queue<T> queue in queues)
            {
                if (queue.Count == 0)
                {
                    continue;
                }

                selected.Add(queue.Dequeue());
                anyLeft = true;

                if (selected.Count == limit)
                {
                    break;
                }
            }

            if (!anyLeft)
            {
                break;
            }
        }

        return selected;
    }

    /// <summary>
    /// An unlock discovered in this pass that has not been announced yet.
    /// </summary>
    /// <param name="DiscordUserId">The Discord user who owns the linked account.</param>
    /// <param name="SteamId">The Steam identifier the achievements were fetched for.</param>
    /// <param name="AppId">The Steam application identifier.</param>
    /// <param name="GameName">The display name of the game.</param>
    /// <param name="Achievement">The unlocked achievement.</param>
    private sealed record PendingUnlock(
        ulong DiscordUserId,
        string SteamId,
        uint AppId,
        string GameName,
        SteamAchievement Achievement);

    /// <summary>
    /// Builds one embed per achievement so each entry can carry its own icon as a thumbnail.
    /// </summary>
    /// <remarks>
    /// A single embed holds one thumbnail, so the previous design printed the icon URL as text —
    /// Discord does not render links inside embed fields, which is why no icon was visible.
    /// </remarks>
    /// <param name="item">The unlocked achievement, its game, and the Discord user who unlocked it.</param>
    /// <returns>A ready-to-send embed.</returns>
    private static Embed BuildAchievementEmbed(PendingUnlock item)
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
