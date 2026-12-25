namespace WK7Bot.Services;

using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;

/// <summary>
/// Delivers due reminders: as a channel post that mentions the creator when the reminder was created
/// with <c>hier:true</c>, otherwise as a direct message. Delivered reminders are pruned after 30 days.
/// </summary>
public class ReminderBackgroundService : BackgroundService
{
    private readonly FeatureGate? _featureGate;
    /// <summary>Delivery tick. Reminders are minute-granular, so 30 seconds is a safe cadence.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    /// <summary>Retention for delivered reminders.</summary>
    private static readonly TimeSpan DeliveredRetention = TimeSpan.FromDays(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<ReminderBackgroundService> _logger;

    /// <summary>Initializes a new instance of the <see cref="ReminderBackgroundService"/> class.</summary>
    /// <param name="scopeFactory">The scope factory used for the reminder repository.</param>
    /// <param name="discordClient">The connected Discord socket client.</param>
    /// <param name="health">The feature health tracker.</param>
    /// <param name="options">The strongly-typed bot options.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public ReminderBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<ReminderBackgroundService> logger, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.Reminders) ?? _options.Features.RemindersEnabled))
        {
            _logger.LogInformation("Reminder background service is disabled via feature options.");
            return;
        }

        _logger.LogInformation("Reminder background service started.");

        await BackgroundServiceResilience.RunWithResilienceAsync(
            iteration: DeliverDueAsync,
            featureKey: FeatureKeys.Reminders,
            health: _health,
            logger: _logger,
            interval: Tick,
            stoppingToken: stoppingToken);
    }

    /// <summary>
    /// Delivers every reminder whose due time has passed. A delivery failure (for example closed DMs)
    /// still marks the reminder delivered so it is not retried forever; the failure is logged.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of reminders processed.</returns>
    internal async Task<int> DeliverDueAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IReminderRepository>();

        var due = await repository.GetDueAsync(DateTime.UtcNow, cancellationToken);
        List<int> deliveredIds = [];
        List<(int Id, DateTime NewDueAt)> rescheduled = [];
        foreach (var reminder in due)
        {
            try
            {
                if (reminder.ChannelId > 0 && _discordClient.GetChannel(reminder.ChannelId) is IMessageChannel channel)
                {
                    await channel.SendMessageAsync($"⏰ <@{reminder.DiscordUserId}> Erinnerung: {reminder.Text}").ConfigureAwait(false);
                }
                else
                {
                    var user = await _discordClient.GetUserAsync(reminder.DiscordUserId);
                    if (user is null)
                    {
                        _logger.LogWarning("Could not resolve Discord user {UserId} for reminder {ReminderId}.", reminder.DiscordUserId, reminder.Id);
                    }
                    else
                    {
                        await user.SendMessageAsync($"⏰ Erinnerung: {reminder.Text}").ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not deliver reminder {ReminderId}.", reminder.Id);
            }

            if (reminder.IsRecurring && reminder.RecurrenceTicks > 0)
            {
                var nextDue = DateTime.UtcNow.AddTicks(reminder.RecurrenceTicks);
                rescheduled.Add((reminder.Id, nextDue));
            }
            else
            {
                deliveredIds.Add(reminder.Id);
            }
        }

        await repository.MarkDeliveredManyAsync(deliveredIds, cancellationToken).ConfigureAwait(false);
        await repository.RescheduleManyAsync(rescheduled, cancellationToken).ConfigureAwait(false);
        await repository.PruneDeliveredAsync(DateTime.UtcNow - DeliveredRetention, cancellationToken).ConfigureAwait(false);
        return due.Count;
    }
}
