namespace WK7Bot.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;

/// <summary>
/// Watches every readable Discord channel for mentions of the target user and forwards them to the
/// getnotify.me Alexa API using HTTP Basic Authentication.
/// </summary>
/// <remarks>
/// Two paths feed the same notification: the gateway event, which fires within a second, and a
/// periodic sweep of every channel's history, which catches mentions that arrived while the gateway
/// was disconnected or reconnecting. Discord does not replay gateway events after a reconnect, so
/// without the sweep a mention raised during an outage is lost until the next restart — which is the
/// delay this service previously showed.
/// </remarks>
public class AlexaMentionNotificationService : IHostedService, IDisposable
{
    private readonly FeatureGate? _featureGate;
    /// <summary>Maximum characters of message text forwarded to Alexa.</summary>
    private const int MaxForwardedCharacters = 180;

    /// <summary>Most messages fetched per channel per sweep; anything beyond arrives on the next tick.</summary>
    private const int MessagesPerSweep = 100;

    /// <summary>Upper bound on pages drained from one channel in a single sweep.</summary>
    private const int MaxPagesPerSweep = 5;

    private readonly DiscordSocketClient _discordClient;
    private readonly HttpClient _httpClient;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<AlexaMentionNotificationService> _logger;
    private readonly MentionWatchState _state;
    private readonly CancellationTokenSource _shutdownCts = new();

    private Task? _sweepTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlexaMentionNotificationService"/> class.
    /// </summary>
    /// <param name="discordClient">The active Discord socket client instance.</param>
    /// <param name="httpClient">The HTTP client instance for outbound REST API requests.</param>
    /// <param name="options">The strongly-typed application configuration options.</param>
    /// <param name="logger">The logger instance for operational diagnostics.</param>
    /// <param name="state">Optional state store; defaults to the add-on data directory.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public AlexaMentionNotificationService(
        DiscordSocketClient discordClient,
        HttpClient httpClient,
        IOptions<Wk7BotOptions> options,
        ILogger<AlexaMentionNotificationService> logger,
        MentionWatchState? state = null, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _state = state ?? new MentionWatchState(MentionWatchState.DefaultPath);
    }

    /// <summary>
    /// Subscribes to gateway messages and starts the periodic channel sweep when the feature is enabled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token monitored during application startup.</param>
    /// <returns>A completed task representing startup initialization.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.AlexaNotifications) ?? _options.Features.AlexaNotificationsEnabled))
        {
            _logger.LogInformation("Alexa mention notification service is disabled via feature options.");
            return Task.CompletedTask;
        }

        _state.Load();
        _discordClient.MessageReceived += HandleMessageReceivedAsync;
        _sweepTask = Task.Run(() => SweepLoopAsync(_shutdownCts.Token), CancellationToken.None);

        _logger.LogInformation(
            "Alexa mention watcher started; sweeping every {Seconds} s across {Channels} known channel(s).",
            SweepIntervalSeconds,
            _state.CursorCount);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the sweep loop, detaches the event handler and flushes the cursor state.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token monitored during application shutdown.</param>
    /// <returns>A task representing shutdown cleanup.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if ((_featureGate?.IsEnabled(FeatureKeys.AlexaNotifications) ?? _options.Features.AlexaNotificationsEnabled))
        {
            _discordClient.MessageReceived -= HandleMessageReceivedAsync;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        if (_sweepTask is not null)
        {
            try
            {
                await _sweepTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Shutting down; an unfinished sweep is harmless because the cursor is kept per message.
            }
        }

        _state.Save();
    }

    /// <summary>
    /// Releases the shutdown cancellation token source held by this service.
    /// </summary>
    public void Dispose()
    {
        _shutdownCts.Dispose();
    }

    /// <summary>
    /// Gets the sweep interval in seconds, clamped to a range that is prompt but not abusive.
    /// </summary>
    private int SweepIntervalSeconds => Math.Clamp(_options.AlexaNotification.PollSeconds, 15, 300);

    /// <summary>
    /// Runs the periodic sweep until shutdown.
    /// </summary>
    /// <param name="cancellationToken">Token cancelled when the service stops.</param>
    /// <returns>A task that completes when the loop exits.</returns>
    private async Task SweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(SweepIntervalSeconds));

        try
        {
            // The gateway needs a moment to populate its guild and channel cache; sweeping before
            // that would anchor every cursor to nothing and then re-anchor on the next tick.
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

            do
            {
                await SweepAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Alexa mention sweep loop stopped unexpectedly.");
        }
    }

    /// <summary>
    /// Sweeps every readable text channel of every guild once.
    /// </summary>
    /// <param name="cancellationToken">Token cancelled when the service stops.</param>
    /// <returns>A task representing the sweep.</returns>
    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (_discordClient.LoginState != LoginState.LoggedIn
            || _discordClient.ConnectionState != ConnectionState.Connected)
        {
            return;
        }

        if (!ulong.TryParse(_options.AlexaNotification.TargetUserId, out ulong targetUserId))
        {
            return;
        }

        int announced = 0;

        foreach (SocketGuild guild in _discordClient.Guilds)
        {
            if (guild.CurrentUser is null)
            {
                continue;
            }

            foreach (SocketTextChannel channel in guild.TextChannels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ChannelPermissions permissions = guild.CurrentUser.GetPermissions(channel);
                if (!permissions.ViewChannel || !permissions.ReadMessageHistory)
                {
                    continue;
                }

                try
                {
                    announced += await ScanChannelAsync(channel, targetUserId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
                {
                    // One unreadable channel must not abandon the sweep for every other channel.
                    _logger.LogDebug(ex, "Skipped channel {ChannelName} during the mention sweep.", channel.Name);
                }
            }
        }

        _state.Save();

        if (announced > 0)
        {
            _logger.LogInformation("Mention sweep announced {Count} message(s).", announced);
        }
    }

    /// <summary>
    /// Reads a single channel forward from its cursor and announces new mentions.
    /// </summary>
    /// <param name="channel">The channel to scan.</param>
    /// <param name="targetUserId">The watched user identifier.</param>
    /// <param name="cancellationToken">Token cancelled when the service stops.</param>
    /// <returns>The number of announcements sent for this channel.</returns>
    private async Task<int> ScanChannelAsync(SocketTextChannel channel, ulong targetUserId, CancellationToken cancellationToken)
    {
        if (!_state.TryGetCursor(channel.Id, out ulong cursor))
        {
            // First sighting of this channel: anchor to the newest message instead of replaying
            // history, which would otherwise announce weeks of old mentions on first deploy.
            IMessage? top = (await channel
                .GetMessagesAsync(1)
                .FlattenAsync()
                .ConfigureAwait(false))
                .OrderByDescending(message => message.Id)
                .FirstOrDefault();
            if (top is not null)
            {
                _state.SetCursor(channel.Id, top.Id);
            }

            return 0;
        }

        int announced = 0;
        int pages = 0;

        // Drain in pages so a burst larger than one page is caught up within the same sweep instead
        // of silently leaving a gap behind the cursor.
        while (pages < MaxPagesPerSweep)
        {
            pages++;

            IEnumerable<IMessage> fetched = await channel
                .GetMessagesAsync(cursor, Direction.After, MessagesPerSweep)
                .FlattenAsync()
                .ConfigureAwait(false);

            IMessage[] page = fetched.OrderBy(message => message.Id).ToArray();
            if (page.Length == 0)
            {
                break;
            }

            foreach (IMessage message in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _state.SetCursor(channel.Id, message.Id);

                bool isMention = MentionDetection.IsMention(
                    message.Author.Id,
                    message.Author.IsBot,
                    message.MentionedUserIds,
                    message.Content,
                    targetUserId);

                if (!isMention || !_state.TryClaim(message.Id))
                {
                    continue;
                }

                await SendAlexaNotificationAsync(BuildNotificationText(message, channel), cancellationToken)
                    .ConfigureAwait(false);
                announced++;
            }

            if (page.Length < MessagesPerSweep || !_state.TryGetCursor(channel.Id, out ulong advanced))
            {
                break;
            }

            if (advanced == cursor)
            {
                // Nothing moved: the API returned the same window, so further pages would repeat it.
                break;
            }

            cursor = advanced;
        }

        return announced;
    }

    /// <summary>
    /// Evaluates gateway messages so a mention that arrives while connected is announced immediately
    /// rather than waiting for the next sweep.
    /// </summary>
    /// <param name="rawMessage">The raw incoming socket message received from the Discord gateway.</param>
    /// <returns>A task representing the asynchronous message evaluation process.</returns>
    private Task HandleMessageReceivedAsync(SocketMessage rawMessage)
    {
        try
        {
            if (rawMessage.Channel is not SocketTextChannel channel)
            {
                return Task.CompletedTask;
            }

            if (!ulong.TryParse(_options.AlexaNotification.TargetUserId, out ulong targetUserId))
            {
                return Task.CompletedTask;
            }

            bool isMention = MentionDetection.IsMention(
                rawMessage.Author.Id,
                rawMessage.Author.IsBot,
                rawMessage.MentionedUserIds,
                rawMessage.Content,
                targetUserId);

            // The claim is what stops the sweep from announcing the same mention a minute later.
            if (!isMention || !_state.TryClaim(rawMessage.Id) || _shutdownCts.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            _logger.LogInformation("Discord mention detected for user {TargetUserId}. Forwarding to Alexa API.", targetUserId);

            string text = BuildNotificationText(rawMessage, channel);

            // Fire-and-forget: awaiting the notification inside the gateway event would stall
            // message dispatch for every other handler while the endpoint is slow.
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await SendAlexaNotificationAsync(text, _shutdownCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Alexa notification dispatch failed.");
                    }
                },
                CancellationToken.None);

            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred while evaluating incoming Discord message for Alexa notifications.");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Formats the spoken notification, naming the author and the channel so the announcement is
    /// intelligible without looking at Discord.
    /// </summary>
    /// <param name="message">The message that mentioned the target user.</param>
    /// <param name="channel">The channel the message was posted in.</param>
    /// <returns>The notification text.</returns>
    private static string BuildNotificationText(IMessage message, SocketTextChannel channel)
    {
        string authorName = message.Author is SocketGuildUser guildUser
            ? guildUser.DisplayName
            : message.Author.GlobalName ?? message.Author.Username;

        string body = message.CleanContent?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            body = message.Attachments.Count > 0 ? "[Anhang]" : "[ohne Text]";
        }

        if (body.Length > MaxForwardedCharacters)
        {
            body = string.Concat(body.AsSpan(0, MaxForwardedCharacters), " …");
        }

        return $"Neue Nachricht von {authorName} in #{channel.Name}: {body}";
    }

    /// <summary>
    /// Dispatches the formatted notification payload to getnotify.me using HTTP Basic Authentication.
    /// </summary>
    /// <param name="notificationText">The formatted message content to be queued for Alexa.</param>
    /// <param name="cancellationToken">Cancellation token used to abort the HTTP dispatch during shutdown.</param>
    /// <returns>A task representing the asynchronous HTTP request operation.</returns>
    private async Task SendAlexaNotificationAsync(string notificationText, CancellationToken cancellationToken = default)
    {
        var apiToken = _options.AlexaNotification.ApiToken;
        var apiSecret = _options.AlexaNotification.ApiSecret;
        var endpointUrl = _options.AlexaNotification.EndpointUrl;

        if (string.IsNullOrWhiteSpace(apiToken) || string.IsNullOrWhiteSpace(apiSecret))
        {
            _logger.LogWarning("Alexa notification API token or secret is not configured in settings. Skipping dispatch.");
            return;
        }

        try
        {
            using var response = await HttpRetry.ExecuteAsync(
                async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
                    var cleanToken = apiToken.Trim();
                    var cleanSecret = apiSecret.Trim();
                    var authBytes = Encoding.UTF8.GetBytes($"{cleanToken}:{cleanSecret}");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
                    var payload = new AlexaNotificationPayload { Message = notificationText };
                    var json = JsonSerializer.Serialize(payload, Wk7BotJsonContext.Default.GetTypeInfo(typeof(AlexaNotificationPayload))!);
                    req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    return await _httpClient.SendAsync(req, cancellationToken);
                },
                3,
                HttpRetry.IsTransientResponse,
                HttpRetry.LinearBackoff,
                null,
                null,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            _logger.LogInformation("Successfully dispatched persistent notification to getnotify.me API.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deliver persistent notification to getnotify.me API.");
        }
    }
}
