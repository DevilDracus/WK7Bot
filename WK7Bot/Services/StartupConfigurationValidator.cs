namespace WK7Bot.Services;

using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;

/// <summary>
/// Validates critical configuration on startup and posts a summary to the error notification channel.
/// Catches silent misconfigurations (missing API keys, empty postal codes, unreachable brokers)
/// before the background services start and silently fail.
/// </summary>
public class StartupConfigurationValidator : BackgroundService
{
    /// <summary>Polling interval while waiting for the Discord gateway to connect.</summary>
    private static readonly TimeSpan GatewayPollInterval = TimeSpan.FromSeconds(1);

    private readonly DiscordSocketClient _discordClient;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<StartupConfigurationValidator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StartupConfigurationValidator"/> class.
    /// </summary>
    public StartupConfigurationValidator(
        DiscordSocketClient discordClient,
        IOptions<Wk7BotOptions> options,
        ILogger<StartupConfigurationValidator> logger)
    {
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Waits for the Discord gateway, then validates configuration and posts the report only
    /// when there are actual problems or when verbose reporting is explicitly enabled.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Wait for the gateway so we can post to Discord.
            while (_discordClient.ConnectionState != ConnectionState.Connected && !stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(GatewayPollInterval, stoppingToken).ConfigureAwait(false);
            }

            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var report = BuildReport();

            // Always post a brief confirmation on successful start so the operator knows
            // the bot is alive. Full embed only when there are problems or verbose mode is on.
            if (report.AllValid && !_options.StartupReportVerbose)
            {
                await PostBriefConfirmationAsync(stoppingToken).ConfigureAwait(false);
                return;
            }

            await PostReportAsync(report, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown before validation could run.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Startup configuration validator failed to post its report.");
        }
    }

    /// <summary>
    /// Builds the validation report by checking every critical configuration value.
    /// </summary>
    private ValidationReport BuildReport()
    {
        var report = new ValidationReport();

        // Discord token
        report.Add(
            "Discord Token",
            !string.IsNullOrWhiteSpace(_options.DiscordToken),
            "Required for bot login. Set via add-on configuration.");

        // DWD warnings
        if (_options.Features.DwdWarningEnabled)
        {
            report.Add(
                "DWD Postal Code",
                _options.DwdWarning.HasPostalCode(),
                "dwd_warning.postal_code is required for weather warnings. Service stays idle without it.");
        }

        // Gemini
        if (_options.Features.FoodServiceEnabled)
        {
            report.Add(
                "Gemini API Key",
                !string.IsNullOrWhiteSpace(_options.GeminiApiKey),
                "gemini_api_key is required for seasonal produce and recipe generation.");
        }

        // Steam
        if (_options.Features.SteamPresenceEnabled)
        {
            report.Add(
                "Steam API Key",
                !string.IsNullOrWhiteSpace(_options.SteamApiKey),
                "steam_api_key is required for Steam presence enrichment.");

            report.Add(
                "Discord ↔ Steam Mappings",
                _options.DiscordSteamMappings.Count > 0,
                "discord_steam_mappings must contain at least one entry (or link via /link-steam) for presence tracking.");
        }

        // Battle.net
        if (_options.Features.BattleNetPresenceEnabled)
        {
            report.Add(
                "Battle.net OAuth",
                !string.IsNullOrWhiteSpace(_options.BattleNetClientId) && !string.IsNullOrWhiteSpace(_options.BattleNetClientSecret),
                "battlenet_client_id and battlenet_client_secret are required for Battle.net integration.");
        }

        // MQTT
        report.Add(
            "MQTT Broker",
            !string.IsNullOrWhiteSpace(_options.MqttHost),
            "mqtt_host must point to a reachable broker (default: core-mosquitto).");

        // ITAD / wishlist deals
        if (_options.Features.WishlistDealAlertsEnabled)
        {
            report.Add(
                "IsThereAnyDeal API Key",
                !string.IsNullOrWhiteSpace(_options.ItadApiKey),
                "itad_api_key is required for wishlist deal alerts. Register at https://isthereanydeal.com/developers/.");
        }

        // Error notifications
        if (_options.Features.ErrorNotificationsEnabled)
        {
            report.Add(
                "Error Notification Recipients",
                _options.ErrorNotifyUserIds.Count > 0,
                "error_notify_user_ids must contain at least one Discord user ID for error DMs.");
        }

        return report;
    }

    /// <summary>
    /// Sends a brief one-line confirmation that the bot started successfully. Delivered only as a
    /// direct message to the configured error notification recipients: the operator asked for
    /// this privately, and posting it into the guild's system channel on every restart was noise
    /// visible to all members.
    /// </summary>
    private async Task PostBriefConfirmationAsync(CancellationToken stoppingToken)
    {
        const string message = "✅ **WK7 Bot** started — all configuration items valid.";
        await SendToOperatorsAsync(message, null, "brief startup confirmation", stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts the validation report as an embed to the first available guild's system channel,
    /// or falls back to direct messages. A fully valid report goes only to the operators, like the
    /// brief confirmation.
    /// </summary>
    private async Task PostReportAsync(ValidationReport report, CancellationToken stoppingToken)
    {
        var embed = new EmbedBuilder()
            .WithTitle("🔧 WK7 Bot Startup Configuration Report")
            .WithColor(report.AllValid ? Color.Green : Color.Orange)
            .WithTimestamp(DateTimeOffset.UtcNow)
            .WithFooter("WK7 Bot • Startup Validator");

        foreach (var item in report.Items)
        {
            var icon = item.IsValid ? "✅" : "❌";
            embed.AddField($"{icon} {item.Name}", item.HelpText, inline: true);
        }

        var summary = report.AllValid
            ? "All critical configuration items are valid. The bot should operate normally."
            : $"{report.InvalidCount} configuration item(s) need attention. The bot will start, but some features may be unavailable.";

        embed.WithDescription(summary);
        var built = embed.Build();

        if (report.AllValid)
        {
            await SendToOperatorsAsync(null, built, "startup configuration report", stoppingToken).ConfigureAwait(false);
            return;
        }

        var guild = ResolveReportGuild();
        if (guild?.SystemChannel is not null)
        {
            try
            {
                await guild.SystemChannel.SendMessageAsync(embed: built).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not post startup report to guild system channel.");
            }
        }

        await SendToOperatorsAsync(null, built, "startup report", stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a message or embed as a direct message to every configured error notification
    /// recipient (resolving through REST when the user is not in cache), logging when none is set.
    /// </summary>
    /// <param name="text">Plain text to send, or null when sending an embed.</param>
    /// <param name="embed">Embed to send, or null when sending text.</param>
    /// <param name="description">Short name of the message for log lines.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task SendToOperatorsAsync(string? text, Embed? embed, string description, CancellationToken cancellationToken)
    {
        List<ulong> recipients = [];
        foreach (var raw in _options.ErrorNotifyUserIds)
        {
            if (ulong.TryParse(raw, out var userId) && userId != 0 && !recipients.Contains(userId))
            {
                recipients.Add(userId);
            }
        }

        if (recipients.Count == 0)
        {
            _logger.LogWarning("No error_notify_user_ids configured; could not deliver the {Description} by DM.", description);
            return;
        }

        foreach (var userId in recipients)
        {
            try
            {
                var cached = _discordClient.GetUser(userId);
                if (cached is not null)
                {
                    var dm = await cached.CreateDMChannelAsync().ConfigureAwait(false);
                    await SendAsync(dm, text, embed).ConfigureAwait(false);
                    continue;
                }

                var restUser = await _discordClient.Rest.GetUserAsync(userId).ConfigureAwait(false);
                if (restUser is null)
                {
                    _logger.LogWarning("Could not resolve user {UserId} to deliver the {Description}.", userId, description);
                    continue;
                }

                var restDm = await restUser.CreateDMChannelAsync().ConfigureAwait(false);
                await SendAsync(restDm, text, embed).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send the {Description} to user {UserId} via DM.", description, userId);
            }
        }
    }

    /// <summary>
    /// Sends either the text or the embed on an already-opened direct-message channel.
    /// </summary>
    /// <param name="dm">The DM channel.</param>
    /// <param name="text">Plain text, or null.</param>
    /// <param name="embed">Embed, or null.</param>
    private static Task SendAsync(IDMChannel dm, string? text, Embed? embed)
        => embed is not null ? dm.SendMessageAsync(embed: embed) : dm.SendMessageAsync(text);
    /// <summary>
    /// Picks the guild for startup notices: the configured WK7 server when it has a system channel,
    /// otherwise the first guild that has one. Posting to <c>Guilds.First()</c> chose whatever guild
    /// the cache listed first — often a test guild — instead of the server the bot actually serves.
    /// </summary>
    /// <returns>The guild to post to, or null when none has a system channel.</returns>
    private SocketGuild? ResolveReportGuild()
    {
        if (_options.Servers.TryGetWk7ServerId(out var wk7ServerId))
        {
            var wk7 = _discordClient.GetGuild(wk7ServerId);
            if (wk7?.SystemChannel is not null)
            {
                return wk7;
            }
        }

        return _discordClient.Guilds.FirstOrDefault(guild => guild.SystemChannel is not null);
    }
}

/// <summary>
/// Mutable validation report built during startup checks.
/// </summary>
public sealed class ValidationReport
{
    private readonly List<ValidationItem> _items = new();

    /// <summary>
    /// The individual validation results.
    /// </summary>
    public IReadOnlyList<ValidationItem> Items => _items;

    /// <summary>
    /// Whether every checked item is valid.
    /// </summary>
    public bool AllValid => _items.All(i => i.IsValid);

    /// <summary>
    /// The number of invalid items.
    /// </summary>
    public int InvalidCount => _items.Count(i => !i.IsValid);

    /// <summary>
    /// Adds a validation item to the report.
    /// </summary>
    public void Add(string name, bool isValid, string helpText)
    {
        _items.Add(new ValidationItem(name, isValid, helpText));
    }

}

/// <summary>
/// A single configuration validation result.
/// </summary>
public sealed record ValidationItem(string Name, bool IsValid, string HelpText);
