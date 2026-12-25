using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;

namespace WK7Bot.Services;

/// <summary>
/// Background service that periodically polls registered RSS feeds and broadcasts updates to Discord.
/// </summary>
public class RssPollingBackgroundService : BackgroundService
{
    private readonly FeatureGate? _featureGate;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DiscordSocketClient _discordClient;
    private readonly IFeatureHealthTracker _health;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<RssPollingBackgroundService> _logger;
    private volatile bool _isClientReady;

    /// <summary>Loop tick; individual feeds are polled at their own <see cref="RssFeed.RefreshIntervalMinutes"/>.</summary>
    private static readonly TimeSpan PollTick = TimeSpan.FromMinutes(1);

    /// <summary>Fallback interval when a feed's <see cref="RssFeed.RefreshIntervalMinutes"/> is not positive.</summary>
    private const int DefaultRefreshIntervalMinutes = 15;

    /// <summary>
    /// Initializes a new instance of the <see cref="RssPollingBackgroundService"/> class.
    /// </summary>
    /// <param name="scopeFactory">The scope factory to create database scopes.</param>
    /// <param name="discordClient">The active Discord client instance.</param>
    /// <param name="health">The feature health tracker recording the outcome of each polling pass.</param>
    /// <param name="options">The strongly-typed application configuration options.</param>
    /// <param name="logger">The logger instance for operational tracking.</param>
    /// <param name="featureGate">Optional feature gate; runtime overrides take precedence over the bound feature options.</param>
    public RssPollingBackgroundService(
        IServiceScopeFactory scopeFactory,
        DiscordSocketClient discordClient,
        IFeatureHealthTracker health,
        IOptions<Wk7BotOptions> options,
        ILogger<RssPollingBackgroundService> logger, FeatureGate? featureGate = null)
    {
        _featureGate = featureGate;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _discordClient = discordClient ?? throw new ArgumentNullException(nameof(discordClient));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Detaches the gateway subscription on shutdown so the service cannot keep the client referenced
    /// after the host stops it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token indicating service shutdown.</param>
    /// <returns>A task representing the asynchronous stop operation.</returns>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _discordClient.Ready -= OnDiscordClientReadyAsync;
        return base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Handles the internal Ready event emitted by the Discord client, marking the service as ready to broadcast feed updates.
    /// </summary>
    /// <returns>A completed task representing the synchronous state update.</returns>
    private Task OnDiscordClientReadyAsync()
    {
        _isClientReady = true;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Executes the background polling loop while the host service is running.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token indicating service shutdown.</param>
    /// <returns>A task representing the background processing lifecycle.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_featureGate?.IsEnabled(FeatureKeys.RssPolling) ?? _options.Features.RssPollingEnabled))
        {
            _logger.LogInformation("RSS polling service is disabled via feature options.");
            return;
        }

        _discordClient.Ready += OnDiscordClientReadyAsync;

        await BackgroundServiceResilience.RunWithResilienceAsync(
            async token =>
            {
                if (!_isClientReady)
                {
                    _logger.LogInformation("Discord client is not fully ready. Skipping this RSS polling cycle.");
                    return;
                }

                // A pass is only healthy when every due feed was processed cleanly: the per-feed
                // failures are swallowed so one broken feed cannot abort the sweep.
                if (!await PollAllFeedsAsync(token))
                {
                    throw new InvalidOperationException("At least one RSS feed failed during the polling pass.");
                }
            },
            FeatureKeys.RssPolling,
            _health,
            _logger,
            PollTick,
            maxConsecutiveFailures: BackgroundServiceResilience.DefaultMaxConsecutiveFailures,
            restartDelay: BackgroundServiceResilience.DefaultRestartDelay,
            stoppingToken);
    }

    /// <summary>
    /// Queries all configured feeds and processes those whose refresh interval has elapsed. Each feed
    /// is isolated, so one failing feed cannot abort the sweep for the others. Modified feeds are
    /// persisted in a single batch at the end to avoid an N+1 update pattern.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to observe.</param>
    /// <returns>
    /// <see langword="true"/> when every due feed was processed cleanly; <see langword="false"/> when at
    /// least one feed failed, so the pass is not reported as a success.
    /// </returns>
    private async Task<bool> PollAllFeedsAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var parser = scope.ServiceProvider.GetRequiredService<RssParserService>();
        var repository = scope.ServiceProvider.GetRequiredService<IRssRepository>();

        var feeds = await repository.GetAllFeedsAsync(cancellationToken);
        var clean = true;
        List<RssFeed> touchedFeeds = [];

        foreach (var feed in feeds)
        {
            if (feed.IsPaused)
            {
                continue;
            }

            if (!IsDue(feed))
            {
                continue;
            }

            try
            {
                clean &= await PollFeedAsync(parser, feed, cancellationToken);
                touchedFeeds.Add(feed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                clean = false;

                // Stamp the attempt anyway so a persistently failing feed is retried at its own
                // interval instead of once per loop tick.
                _logger.LogWarning(ex, "Failed to process feed '{FeedName}'; retrying at its next interval.", feed.Name);
                _health.RecordFailure(FeatureKeys.RssPolling, ex.Message);

                feed.LastPolledAt = DateTime.UtcNow;
                touchedFeeds.Add(feed);
            }
        }

        if (touchedFeeds.Count > 0)
        {
            try
            {
                await repository.UpdateFeedsAsync(touchedFeeds, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not persist the RSS polling state for {Count} touched feed(s).", touchedFeeds.Count);
                clean = false;
            }
        }

        return clean;
    }

    /// <summary>
    /// Determines whether a feed's refresh interval has elapsed since its last poll attempt.
    /// </summary>
    /// <param name="feed">The feed to evaluate.</param>
    /// <returns><see langword="true"/> when the feed should be polled now.</returns>
    private static bool IsDue(RssFeed feed)
    {
        var minutes = feed.RefreshIntervalMinutes > 0 ? feed.RefreshIntervalMinutes : DefaultRefreshIntervalMinutes;
        return !feed.LastPolledAt.HasValue
            || DateTime.UtcNow - feed.LastPolledAt.Value >= TimeSpan.FromMinutes(minutes);
    }

    /// <summary>
    /// Polls a single feed: fetches new items, posts embeds and advances the baseline on the in-memory
    /// feed entity. The caller persists all touched feeds in a single batch.
    /// </summary>
    /// <param name="parser">The RSS parser service used for the fetch.</param>
    /// <param name="feed">The feed entity to process.</param>
    /// <param name="cancellationToken">Cancellation token to observe.</param>
    /// <returns>
    /// <see langword="true"/> when the feed was processed cleanly; <see langword="false"/> when an item
    /// could not be delivered (or the target channel is unusable), so the pass is not reported healthy.
    /// </returns>
    private async Task<bool> PollFeedAsync(RssParserService parser, RssFeed feed, CancellationToken cancellationToken)
    {
        var newItems = await parser.FetchNewItemsAsync(feed, cancellationToken);

        if (!newItems.Any())
        {
            // Advance the baseline so the history is never re-posted and a failing feed waits its
            // full interval before the next attempt. The caller persists the change in a batch.
            feed.LastPolledAt = DateTime.UtcNow;
            return true;
        }

        if (_discordClient.GetChannel(feed.ChannelId) is not ITextChannel channel)
        {
            // The configured channel is gone (or no longer a text channel). Stamp the attempt so the
            // feed is not re-downloaded on every tick, but keep the baseline so nothing is lost once
            // the channel exists again.
            _logger.LogWarning(
                "RSS feed '{FeedName}' targets channel {ChannelId}, which is not a text channel; skipping this cycle.",
                feed.Name,
                feed.ChannelId);
            feed.LastPolledAt = DateTime.UtcNow;
            _health.RecordFailure(FeatureKeys.RssPolling, $"RSS feed '{feed.Name}' targets channel {feed.ChannelId}, which is not a text channel.");
            return false;
        }

        var clean = true;

        foreach (var item in newItems)
        {
            try
            {
                await SendFeedEmbedAsync(channel, feed, item).ConfigureAwait(false);

                // Advance the baseline per item so a failure on a later item does not re-post the
                // items that already went out. The values are persisted once after the outer loop, so a
                // hard crash mid-batch can still re-post the delivered items.
                feed.LastItemGuid = item.Id;
                feed.LastPublishedDate = item.PublishingDate.HasValue ? item.PublishingDate.Value.ToUniversalTime() : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Stop the batch without advancing past this item, so the failed item and every
                // item after it are retried on the next cycle instead of being dropped.
                _logger.LogError(ex, "Could not post item '{ItemTitle}' of feed '{FeedName}'; it is retried on the next cycle.", item.Title, feed.Name);
                clean = false;
                break;
            }
        }

        feed.LastPolledAt = DateTime.UtcNow;
        return clean;
    }

    /// <summary>
    /// Formats an individual feed entry as a rich Discord embed and sends it with a role mention.
    /// </summary>
    /// <param name="channel">The target Discord channel for the feed.</param>
    /// <param name="feed">The associated feed tracking entity.</param>
    /// <param name="item">The newly retrieved feed item.</param>
    /// <returns>A task representing the send operation.</returns>
    private async Task SendFeedEmbedAsync(ITextChannel channel, RssFeed feed, CodeHollow.FeedReader.FeedItem item)
    {
        // Strip accidental newlines, tabs or trailing whitespace from the feed parser. An item
        // without a usable link is still posted (title + description) — dropping it would lose the
        // entry forever, because the baseline advances past it.
        var sanitizedUrl = item.Link?.Trim();
        var hasValidUrl = !string.IsNullOrWhiteSpace(sanitizedUrl)
            && Uri.IsWellFormedUriString(sanitizedUrl, UriKind.Absolute);

        var embedBuilder = new EmbedBuilder()
            .WithTitle(item.Title);

        if (hasValidUrl)
        {
            embedBuilder = embedBuilder.WithUrl(sanitizedUrl);
        }

        embedBuilder = embedBuilder
            .WithDescription(FeedTextFormatter.SanitizeFeedDescription(item.Description))
            .WithColor(Color.Blue)
            .WithFooter(text: feed.Name)
            .WithTimestamp(item.PublishingDate ?? DateTimeOffset.UtcNow);

        var mentionText = $"<@&{feed.RoleId}>";
        await channel.SendMessageAsync(text: mentionText, embed: embedBuilder.Build()).ConfigureAwait(false);
    }
}
