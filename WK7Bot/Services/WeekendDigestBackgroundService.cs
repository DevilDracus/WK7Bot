namespace WK7Bot.Services;

using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;
using WK7Bot.Services.Interfaces;

/// <summary>
/// Background service that posts the Leipzig weekend digest: every Thursday at 14:15 it fetches the
/// upcoming weekend's events, curates three suggestions and posts them with a native Discord poll to
/// a dedicated channel. Dispatch state is persisted per guild and date so messages are never duplicated,
/// even across bot restarts.
/// </summary>
public class WeekendDigestBackgroundService : BackgroundService
{
    private readonly FeatureGate? _featureGate;
    /// <summary>
    /// Dispatch kind used for restart-safe duplicate suppression.
    /// </summary>
    public const string DispatchKind = "weekend_digest";

    private static readonly TimeSpan DispatchTime = new(14, 15, 0);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How often the Thursday dispatch is retried before the digest is skipped for the week.
    /// </summary>
    private const int MaxAttemptsPerDay = 4;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly IWeekendEventSource _eventSource;
    private readonly IWeatherService _weatherService;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<WeekendDigestBackgroundService> _logger;
    private readonly WeekendDigestDispatcher _dispatcher;

    private DateTime _attemptDay = DateTime.MinValue;
    private DateTime _nextAttemptAt = DateTime.MinValue;
    private int _attemptCount;
    private (Embed Embed, PollProperties? Poll)? _cachedDigest;

    /// <summary>
    /// Initializes a new instance of the <see cref="WeekendDigestBackgroundService"/> class.
    /// </summary>
    /// <param name="scopeFactory">The scope factory used to create database scopes for dispatch state.</param>
    /// <param name="discordClient">The connected Discord socket client instance.</param>
    /// <param name="eventSource">The weekend event source providing the listing data.</param>
    /// <param name="weatherService">The weather service providing the current conditions and forecast.</param>
    /// <param name="health">The feature health tracker recording the outcome of each schedule evaluation.</param>
    /// <param name="options">The strongly-typed application configuration options.</param>
    /// <param name="logger">The logging service instance for background execution diagnostics.</param>
    /// <param name="dispatcher">The guild-level digest dispatcher that handles channel resolution and posting.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public WeekendDigestBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        IWeekendEventSource eventSource,
        IWeatherService weatherService,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<WeekendDigestBackgroundService> logger,
        WeekendDigestDispatcher dispatcher, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _eventSource = eventSource ?? throw new ArgumentNullException(nameof(eventSource));
        _weatherService = weatherService ?? throw new ArgumentNullException(nameof(weatherService));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>
    /// Runs the schedule loop, evaluating the Thursday dispatch window every minute.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token monitored for background service shutdown.</param>
    /// <returns>A task representing the background execution process.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.WeekendDigest) ?? _options.Features.WeekendDigestEnabled))
        {
            _logger.LogInformation("Weekend digest background service is disabled via feature options.");
            return;
        }

        _logger.LogInformation("Starting Weekend Digest Background Service scheduler loop.");

        await BackgroundServiceResilience.RunWithResilienceAsync(
            async ct =>
            {
                await EvaluateScheduleAsync(DateTime.UtcNow, ct).ConfigureAwait(false);
            },
            FeatureKeys.WeekendDigest,
            _health,
            _logger,
            TimeSpan.FromMinutes(1),
            stoppingToken: stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Evaluates the Thursday dispatch rule for the given point in time. The digest is attempted at
    /// 14:15 and retried at 15-minute intervals (at most <see cref="MaxAttemptsPerDay"/> times) while
    /// fetching or posting fails; a completed attempt ends the day. The persisted per-guild dispatch
    /// state is the authoritative duplicate guard, so restarting the bot does not re-send the digest.
    /// </summary>
    /// <param name="now">The current local date and time.</param>
    /// <param name="stoppingToken">Cancellation token for network and database operations.</param>
    /// <returns>A task representing the asynchronous schedule evaluation.</returns>
    protected virtual async Task EvaluateScheduleAsync(DateTime now, CancellationToken stoppingToken)
    {
        if (now.DayOfWeek != DayOfWeek.Thursday || now.TimeOfDay < DispatchTime)
        {
            return;
        }

        if (_attemptDay != now.Date)
        {
            _attemptDay = now.Date;
            _attemptCount = 0;
            _nextAttemptAt = DateTime.MinValue;
            _cachedDigest = null;
        }

        if (now < _nextAttemptAt)
        {
            return;
        }

        _attemptCount++;

        try
        {
            await DispatchDigestAsync(now.Date, now, stoppingToken).ConfigureAwait(false);

            // A completed attempt (even one that skipped guilds without a channel) ends the day.
            _nextAttemptAt = DateTime.MaxValue;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // Handled here (no rethrow) so one failed attempt produces exactly one log entry;
            // retries log as warnings and only the final give-up is an error. Shutdown
            // cancellation is not a failure and must not mutate the retry state.
            if (_attemptCount >= MaxAttemptsPerDay)
            {
                _logger.LogError(
                    ex,
                    "Giving up on the weekend digest for {Thursday:dd.MM.yyyy} after {Attempts} failed attempts.",
                    now.Date,
                    _attemptCount);
                _nextAttemptAt = DateTime.MaxValue;
            }
            else
            {
                _nextAttemptAt = now.Add(RetryDelay);
                _logger.LogWarning(
                    ex,
                    "Weekend digest attempt {Attempt}/{MaxAttempts} for {Thursday:dd.MM.yyyy} failed; retrying at {NextAttemptAt:HH:mm}.",
                    _attemptCount,
                    MaxAttemptsPerDay,
                    now.Date,
                    _nextAttemptAt);
            }
        }
    }

    /// <summary>
    /// Builds the digest once (reused across guilds and retries) and posts it to every guild that has
    /// not received this Thursday's digest yet, recording success per guild so a partial failure retries
    /// only the guilds that did not receive the message.
    /// </summary>
    /// <param name="thursday">The Thursday date identifying the dispatch.</param>
    /// <param name="now">The current local time, anchoring the poll duration.</param>
    /// <param name="cancellationToken">Cancellation token for network and database operations.</param>
    /// <returns>A task representing the asynchronous dispatch process.</returns>
    private async Task DispatchDigestAsync(DateTime thursday, DateTime now, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dispatchRepository = scope.ServiceProvider.GetRequiredService<IWasteDispatchRepository>();

        var targetGuildIds = GetTargetGuildIds();

        var digest = _cachedDigest ?? await BuildDigestAsync(thursday, now, cancellationToken);
        if (digest is null)
        {
            _logger.LogWarning(
                "No weekend events found for the weekend after {Thursday:dd.MM.yyyy}; marking the digest as handled.",
                thursday);

            var pendingGuildIds = await dispatchRepository.FilterNotSentAsync(targetGuildIds, DispatchKind, thursday, cancellationToken).ConfigureAwait(false);
            if (pendingGuildIds.Count > 0)
            {
                await dispatchRepository.MarkSentManyAsync(pendingGuildIds, DispatchKind, thursday, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await _dispatcher.DispatchAsync(thursday, digest.Value, dispatchRepository, targetGuildIds, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the upcoming weekend's events, curates the suggestions and builds the embed plus poll.
    /// The result is cached for the dispatch day so retries and additional guilds do not re-fetch.
    /// </summary>
    /// <param name="thursday">The Thursday date identifying the dispatch.</param>
    /// <param name="now">The current local time, anchoring the poll duration.</param>
    /// <param name="cancellationToken">Cancellation token for network operations.</param>
    /// <returns>The digest, or <see langword="null"/> when the weekend has no usable events.</returns>
    private async Task<(Embed Embed, PollProperties? Poll)?> BuildDigestAsync(
        DateTime thursday,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var weekendFriday = thursday.AddDays(1);
        var events = await _eventSource.FetchWeekendEventsAsync(weekendFriday, cancellationToken);

        var suggestions = WeekendDigestCurator.PickSuggestions(events, weekendFriday, bannedWords: _options.WeekendDigestBannedWords);
        if (suggestions.Count == 0)
        {
            return null;
        }

        var weather = await _weatherService.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var digest = WeekendDigestMessageBuilder.Build(suggestions, weekendFriday, now, weather);
        _cachedDigest = digest;
        return digest;
    }

    /// <summary>
    /// Returns the IDs of the guilds that should receive the weekend digest: the configured WK7
    /// server (or the bot test server while <c>weekend_digest</c> is listed in
    /// <c>servers.testing_features</c>), falling back to every guild while no server ID is
    /// configured. Virtual for testability.
    /// </summary>
    /// <returns>The target Discord guild IDs.</returns>
    protected virtual IReadOnlyList<ulong> GetTargetGuildIds()
        => AutomaticTargetResolver.Resolve(
            _options.Servers,
            FeatureKeys.RoutedFeatures.WeekendDigest,
            _discordClient.Guilds.Select(g => g.Id),
            _logger);

}
