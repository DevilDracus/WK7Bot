using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;
using WK7Bot.Services.Interfaces;

namespace WK7Bot.Services;

/// <summary>
/// Background service that periodically checks for Leipzig waste collections,
/// posting daily confirmation notifications and weekly collection overviews to a dedicated Discord channel.
/// Dispatch state is persisted per guild and date so messages are never duplicated, even across bot restarts.
/// </summary>
public class LeipzigWasteBackgroundService : BackgroundService
{
    private readonly FeatureGate? _featureGate;

    /// <summary>Hour of day (local) at which the daily waste confirmation is dispatched.</summary>
    private const int DailyNotificationHour = 8;

    /// <summary>Hour of day (local, Monday only) at which the weekly waste overview is dispatched.</summary>
    private const int WeeklyOverviewHour = 9;

    /// <summary>Number of days covered by the weekly waste overview (Monday through Sunday).</summary>
    private const int WeeklyOverviewDayCount = 7;

    /// <summary>Offset from the starting Monday to the last day (Sunday) of the weekly overview.</summary>
    private const int WeeklyOverviewLastDayOffset = 6;

    /// <summary>Dispatch records older than this are pruned after each daily/weekly evaluation.</summary>
    private static readonly TimeSpan DispatchRetention = TimeSpan.FromDays(90);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly ILeipzigWasteService _wasteService;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<LeipzigWasteBackgroundService> _logger;

    private DateTime _lastDailyNotificationDate = DateTime.MinValue;
    private DateTime _lastWeeklyOverviewDate = DateTime.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="LeipzigWasteBackgroundService"/> class.
    /// </summary>
    /// <param name="scopeFactory">The scope factory used to create database scopes for dispatch state.</param>
    /// <param name="discordClient">The connected Discord socket client instance.</param>
    /// <param name="wasteService">The Leipzig waste schedule parser service.</param>
    /// <param name="health">The feature health tracker recording the outcome of each schedule pass.</param>
    /// <param name="options">The strongly-typed application configuration options.</param>
    /// <param name="logger">The logger instance for background execution diagnostics.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public LeipzigWasteBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        ILeipzigWasteService wasteService,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<LeipzigWasteBackgroundService> logger, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _wasteService = wasteService ?? throw new ArgumentNullException(nameof(wasteService));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Runs the schedule loop, evaluating daily checks every morning at 08:00 AM and weekly overviews on Mondays at 09:00 AM.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token monitored for background service shutdown.</param>
    /// <returns>A task representing the background execution process.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.LeipzigWaste) ?? _options.Features.LeipzigWasteEnabled))
        {
            _logger.LogInformation("Leipzig waste background service is disabled via feature options.");
            return;
        }

        _logger.LogInformation("Starting Leipzig Waste Background Service scheduler loop.");

        await BackgroundServiceResilience.RunWithResilienceAsync(
            async token =>
            {
                await EvaluateScheduleAsync(DateTime.UtcNow, token).ConfigureAwait(false);
            },
            FeatureKeys.LeipzigWaste,
            _health,
            _logger,
            TimeSpan.FromMinutes(1),
            maxConsecutiveFailures: BackgroundServiceResilience.DefaultMaxConsecutiveFailures,
            restartDelay: BackgroundServiceResilience.DefaultRestartDelay,
            stoppingToken);
    }

    /// <summary>
    /// Evaluates the daily and weekly dispatch rules for the given point in time.
    /// In-memory flags only serve as a fast path; the persisted per-guild dispatch state is the
    /// authoritative duplicate guard, so restarting the bot does not re-send today's messages.
    /// </summary>
    /// <param name="now">The current local date and time.</param>
    /// <param name="stoppingToken">Cancellation token for network and database operations.</param>
    /// <returns>A task representing the asynchronous schedule evaluation.</returns>
    protected virtual async Task EvaluateScheduleAsync(DateTime now, CancellationToken stoppingToken)
    {
        if (now.Hour >= DailyNotificationHour && _lastDailyNotificationDate.Date < now.Date)
        {
            // The in-memory flag only advances when the dispatch actually completed. Advancing it on
            // a partial failure (a guild whose channel could not be resolved) would suppress every
            // retry until the next day, silently losing that day's notification.
            if (await CheckAndSendWasteNotificationsAsync(now.Date, stoppingToken))
            {
                _lastDailyNotificationDate = now.Date;
            }
        }

        if (now.DayOfWeek == DayOfWeek.Monday && now.Hour >= WeeklyOverviewHour && _lastWeeklyOverviewDate.Date < now.Date)
        {
            if (await SendWeeklyWasteOverviewAsync(now.Date, stoppingToken))
            {
                _lastWeeklyOverviewDate = now.Date;
            }
        }
    }

    /// <summary>
    /// Queries yesterday's waste collections and dispatches the confirmation embed to guilds that
    /// have not received it yet today.
    /// </summary>
    /// <param name="date">The calendar date the confirmation is dispatched for bookkeeping.</param>
    /// <param name="cancellationToken">Cancellation token for network operations.</param>
    /// <returns><see langword="true"/> when every pending guild received the message.</returns>
    private async Task<bool> CheckAndSendWasteNotificationsAsync(DateTime date, CancellationToken cancellationToken)
    {
        return await DispatchAsync(WasteDispatchKinds.DailyConfirmation, date, async () =>
        {
            var yesterday = date.AddDays(-1);
            var collectionsYesterday = await _wasteService.GetWasteTypesForDateAsync(yesterday, cancellationToken);

            if (collectionsYesterday.Count == 0)
            {
                return null;
            }

            return BuildWasteNotificationEmbed(collectionsYesterday, yesterday);
        }, cancellationToken);
    }

    /// <summary>
    /// Builds the weekly overview embed and dispatches it to guilds that have not received this week's overview yet.
    /// </summary>
    /// <param name="monday">The Monday date identifying the target week.</param>
    /// <param name="cancellationToken">Cancellation token for network operations.</param>
    /// <returns><see langword="true"/> when every pending guild received the message.</returns>
    private async Task<bool> SendWeeklyWasteOverviewAsync(DateTime monday, CancellationToken cancellationToken)
    {
        return await DispatchAsync(WasteDispatchKinds.WeeklyOverview, monday,
            () => BuildWeeklyOverviewEmbedAsync(monday, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Filters target guilds through the persisted dispatch state, builds the embed lazily (only when a
    /// guild is still pending), posts it, and records success per guild so a partial failure retries
    /// only the guilds that did not receive the message.
    /// </summary>
    /// <param name="kind">The dispatch kind identifying the message type.</param>
    /// <param name="date">The calendar date used as the deduplication key.</param>
    /// <param name="embedFactory">Factory producing the embed, or <see langword="null"/> when nothing should be sent.</param>
    /// <param name="cancellationToken">Cancellation token for network and database operations.</param>
    /// <returns>
    /// <see langword="true"/> when every pending guild received the message (or when there was nothing
    /// left to send); <see langword="false"/> when at least one guild could not be delivered to, so the
    /// caller retries on the next tick instead of treating the day as done.
    /// </returns>
    private async Task<bool> DispatchAsync(string kind, DateTime date, Func<Task<Embed?>> embedFactory, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dispatchRepository = scope.ServiceProvider.GetRequiredService<IWasteDispatchRepository>();

        // The waste table also stores weekend-digest records; keep it bounded by the same retention.
        await dispatchRepository.PruneAsync(DateTime.UtcNow.Date - DispatchRetention, cancellationToken).ConfigureAwait(false);

        var targetGuildIds = GetTargetGuildIds();
        var pendingGuildIds = await dispatchRepository.FilterNotSentAsync(targetGuildIds, kind, date, cancellationToken).ConfigureAwait(false);

        if (pendingGuildIds.Count == 0)
        {
            _logger.LogInformation(
                "Skipping {Kind} dispatch for {Date}: already sent to all {Count} guild(s) before a restart.",
                kind,
                date,
                targetGuildIds.Count);
            return true;
        }

        var embed = await embedFactory();
        if (embed == null)
        {
            return true;
        }

        List<ulong> deliveredGuildIds = [];
        foreach (var guildId in pendingGuildIds)
        {
            var channel = await GetOrCreateWasteChannelAsync(guildId);
            if (channel == null)
            {
                // Not marked sent on purpose, but the day must stay open so the next tick retries.
                _logger.LogWarning("Could not resolve or create the waste channel for guild {GuildId}; skipping.", guildId);
                continue;
            }

            try
            {
                bool posted = await PostToWasteChannelAsync(channel, embed).ConfigureAwait(false);
                if (!posted)
                {
                    _logger.LogWarning("Posting the waste reminder to guild {GuildId} failed; will retry.", guildId);
                    continue;
                }

                deliveredGuildIds.Add(guildId);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Record the successful posts before rethrowing so a partial failure retries only the
                // guilds that did not receive the message.
                if (deliveredGuildIds.Count > 0)
                {
                    await dispatchRepository.MarkSentManyAsync(deliveredGuildIds, kind, date, cancellationToken).ConfigureAwait(false);
                }

                throw;
            }
        }

        // Record only after successful sends so a crash or failure retries those guilds next tick
        // while guilds that already received the message stay suppressed.
        if (deliveredGuildIds.Count > 0)
        {
            await dispatchRepository.MarkSentManyAsync(deliveredGuildIds, kind, date, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug(
            "Dispatched {Kind} for {Date} to {Count} guild(s).",
            kind,
            date,
            deliveredGuildIds.Count);

        return deliveredGuildIds.Count == pendingGuildIds.Count;
    }

    /// <summary>
    /// Returns the IDs of the guilds that should receive waste notifications: the configured WK7
    /// server (or the bot test server while <c>leipzig_waste</c> is listed in
    /// <c>servers.testing_features</c>), falling back to every guild while no server ID is
    /// configured. Virtual for testability.
    /// </summary>
    /// <returns>The target Discord guild IDs.</returns>
    protected virtual IReadOnlyList<ulong> GetTargetGuildIds()
        => AutomaticTargetResolver.Resolve(
            _options.Servers,
            FeatureKeys.RoutedFeatures.LeipzigWaste,
            _discordClient.Guilds.Select(g => g.Id),
            _logger);

    /// <summary>
    /// Constructs a structured Discord Embed confirming the waste pickup from the previous day.
    /// </summary>
    /// <param name="wasteTypes">The list of waste collection types that were picked up yesterday.</param>
    /// <param name="date">The date on which the collection occurred.</param>
    /// <returns>The constructed embed ready for channel broadcast.</returns>
    private Embed BuildWasteNotificationEmbed(List<string> wasteTypes, DateTime date)
    {
        var formattedWasteList = string.Join("\n• ", wasteTypes);

        return new EmbedBuilder()
            .WithTitle("🗑️ Müllabholung Bestätigung")
            .WithDescription($"Gestern (**{date:dd.MM.yyyy}**) wurden folgende Tonnen abgeholt:\n\n• {formattedWasteList}\n\n Die Tonne(n) sollten nun leer sein!")
            .WithColor(Color.DarkGreen)
            .WithCurrentTimestamp()
            .Build();
    }

    /// <summary>
    /// Constructs a structured Discord Embed summarizing upcoming waste collections for the next 7 days in the style of the interaction module.
    /// </summary>
    /// <param name="startDate">The starting Monday date for the weekly overview evaluation.</param>
    /// <param name="cancellationToken">Cancellation token for calendar queries.</param>
    /// <returns>A task returning the constructed weekly overview embed.</returns>
    private async Task<Embed?> BuildWeeklyOverviewEmbedAsync(DateTime startDate, CancellationToken cancellationToken)
    {
        var endDate = startDate.AddDays(WeeklyOverviewLastDayOffset);

        var embedBuilder = new EmbedBuilder()
            .WithTitle("🗑️ Stadtreinigung Leipzig — Wochenübersicht")
            .WithDescription($"Anstehende Müllabholungen für die Woche vom **{startDate:dd.MM.yyyy}** bis **{endDate:dd.MM.yyyy}**:")
            .WithColor(Color.Blue)
            .WithCurrentTimestamp();

        var foundAny = false;

        for (var i = 0; i < WeeklyOverviewDayCount; i++)
        {
            var targetDate = startDate.AddDays(i);
            var collections = await _wasteService.GetWasteTypesForDateAsync(targetDate, cancellationToken);

            if (collections.Count == 0)
            {
                continue;
            }

            foundAny = true;

            var dayLabel = i switch
            {
                0 => "Heute (Montag)",
                _ => targetDate.GermanDayName()
            };

            var formattedText = string.Join("\n• ", collections);

            embedBuilder.AddField($"{dayLabel} ({targetDate:dd.MM.yyyy})", $"• {formattedText}", inline: false);
        }

        if (!foundAny)
        {
            embedBuilder.WithDescription($"In der Woche vom **{startDate:dd.MM.yyyy}** bis **{endDate:dd.MM.yyyy}** stehen keine Müllabholungen an.");
        }

        return embedBuilder.Build();
    }

    /// <summary>
    /// Resolves the waste notification channel for a guild by ID, creating a new read-only channel when missing.
    /// </summary>
    /// <param name="guildId">The target guild where channel existence is evaluated.</param>
    /// <returns>The text channel instance, or <see langword="null"/> when the guild cannot be resolved.</returns>
    protected virtual Task<ITextChannel?> GetOrCreateWasteChannelAsync(ulong guildId)
    {
        var guild = _discordClient.GetGuild(guildId);
        return guild is null
            ? Task.FromResult<ITextChannel?>(null)
            : ChannelResolver.TryGetOrCreateFeatureChannelAsync(
                guild,
                _discordClient.CurrentUser?.Id ?? 0,
                _options.LeipzigWasteChannelName,
                "Benachrichtigungen und Bestätigungen zur Stadtreinigung Leipzig Müllabholung.",
                _logger,
                allowReactions: true);
    }

    /// <summary>
    /// Posts the constructed embed to the resolved waste channel. Virtual for testability.
    /// </summary>
    /// <param name="channel">The channel that receives the embed.</param>
    /// <param name="embed">The embed to publish.</param>
    /// <returns>A task that completes once the message has been sent.</returns>
    protected virtual Task<bool> PostToWasteChannelAsync(ITextChannel channel, Embed embed)
        => CardSender.SendCardAsync(channel, CardBuilder.FromEmbed(embed), embed, _logger);
}
