namespace WK7Bot.Services;

using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;

/// <summary>
/// Background service that closes spontaneous meetups once their deadline passed: the meetup is marked as closed
/// and its message is re-rendered without buttons so late taps are visibly over.
/// </summary>
public class SpontanTreffExpiryService : BackgroundService
{
    private readonly FeatureGate? _featureGate;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<SpontanTreffExpiryService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SpontanTreffExpiryService"/> class.
    /// </summary>
    /// <param name="scopeFactory">The scope factory used to create database scopes.</param>
    /// <param name="discordClient">The connected Discord socket client instance.</param>
    /// <param name="health">The feature health tracker recording the outcome of each sweep.</param>
    /// <param name="options">The strongly-typed application configuration options.</param>
    /// <param name="logger">The logger instance for background execution diagnostics.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public SpontanTreffExpiryService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<SpontanTreffExpiryService> logger, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Runs the expiry loop, sweeping every minute for meetups whose deadline has passed.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token monitored for background service shutdown.</param>
    /// <returns>A task representing the background execution process.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.SpontanTreff) ?? _options.Features.SpontanTreffEnabled))
        {
            _logger.LogInformation("Spontan-Treff expiry service is disabled via feature options.");
            return;
        }

        _logger.LogInformation("Starting Spontan-Treff expiry scheduler loop.");

        await BackgroundServiceResilience.RunWithResilienceAsync(
            async ct =>
            {
                if (await SweepAsync(DateTime.UtcNow, ct).ConfigureAwait(false))
                {
                    _health.RecordSuccess(FeatureKeys.SpontanTreff);
                }
            },
            FeatureKeys.SpontanTreff,
            _health,
            _logger,
            TimeSpan.FromMinutes(1),
            stoppingToken: stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes every meetup whose deadline has passed. Each meetup is handled independently so a single deleted
    /// Discord message does not block the remaining sweep.
    /// </summary>
    /// <param name="now">The current local date and time.</param>
    /// <param name="stoppingToken">Cancellation token for network and database operations.</param>
    /// <returns><see langword="true"/> when every expired meetup was processed cleanly.</returns>
    protected virtual async Task<bool> SweepAsync(DateTime now, CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ISpontanTreffRepository>();

        var expired = await repository.GetExpiredAsync(now, stoppingToken);
        if (expired.Count == 0)
        {
            return true;
        }

        // Close every expired meetup and fetch all responses in single round-trips.
        await repository.CloseManyAsync(expired.Select(m => m.Id), stoppingToken).ConfigureAwait(false);
        var responsesByMeetup = await repository.GetResponsesForManyAsync(expired.Select(m => m.Id), stoppingToken);
        foreach (var meetup in expired)
        {
            meetup.Closed = true;
        }

        var allClean = true;
        foreach (var meetup in expired)
        {
            stoppingToken.ThrowIfCancellationRequested();

            try
            {
                responsesByMeetup.TryGetValue(meetup.Id, out var responses);
                var (embed, components) = SpontanTreffMessageBuilder.Build(meetup, responses ?? Array.Empty<SpontanTreffResponse>(), now);
                await EditMeetupMessageAsync(meetup, embed, components).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                allClean = false;
                _logger.LogWarning(ex, "Could not update the closed Spontan-Treff message {MeetupId}.", meetup.Id);
                _health.RecordFailure(FeatureKeys.SpontanTreff, ex.Message);
            }
        }

        if (expired.Count > 0)
        {
            _logger.LogInformation("Closed {Count} expired Spontan-Treff meetup(s).", expired.Count);
        }

        return allClean;
    }

    /// <summary>
    /// Removes the buttons from an expired meetup message and marks it as over. Virtual for testability.
    /// </summary>
    /// <param name="meetup">The meetup whose message is closed.</param>
    /// <param name="embed">The closed state embed.</param>
    /// <param name="components">The empty component row that removes the buttons.</param>
    /// <returns>A task that completes once the message has been edited.</returns>
    protected virtual async Task EditMeetupMessageAsync(SpontanTreff meetup, Embed embed, MessageComponent components)
    {
        if (_discordClient.GetChannel(meetup.ChannelId) is not IMessageChannel channel)
        {
            return;
        }

        if (await channel.GetMessageAsync(meetup.MessageId) is not IUserMessage message)
        {
            return;
        }

        await message.ModifyAsync(props =>
        {
            props.Embed = embed;
            props.Components = components;
        });
    }
}
