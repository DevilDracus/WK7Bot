namespace WK7Bot.Options;

using Microsoft.Extensions.Configuration;

/// <summary>
/// Feature toggles for controlling background services.
/// </summary>
public class FeatureOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether RSS feed polling is enabled.
    /// </summary>
    [ConfigurationKeyName("rss_polling_enabled")]
    public bool RssPollingEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Home Assistant notification listener is enabled.
    /// </summary>
    [ConfigurationKeyName("home_assistant_notifier_enabled")]
    public bool HomeAssistantNotifierEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Leipzig waste collection schedule tracking is enabled.
    /// </summary>
    [ConfigurationKeyName("leipzig_waste_enabled")]
    public bool LeipzigWasteEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Alexa notifications are enabled.
    /// </summary>
    [ConfigurationKeyName("alexa_notifications_enabled")]
    public bool AlexaNotificationsEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Discord presence syncing via MQTT is enabled.
    /// </summary>
    [ConfigurationKeyName("discord_presence_mqtt_enabled")]
    public bool DiscordPresenceMqttEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Steam presence tracking is enabled.
    /// </summary>
    [ConfigurationKeyName("steam_presence_enabled")]
    public bool SteamPresenceEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Battle.net profile enrichment is enabled.
    /// </summary>
    [ConfigurationKeyName("battlenet_presence_enabled")]
    public bool BattleNetPresenceEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the monthly seasonal food and weekly recipe background service is enabled.
    /// </summary>
    [ConfigurationKeyName("food_service_enabled")]
    public bool FoodServiceEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether expired spontaneous meetups ("Spontan-Treff") are closed automatically.
    /// </summary>
    [ConfigurationKeyName("spontan_treff_enabled")]
    public bool SpontanTreffEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the game night scheduler feature is enabled.
    /// </summary>
    [ConfigurationKeyName("game_night_enabled")]
    public bool GameNightEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the weekly Leipzig weekend digest with voting poll is posted.
    /// </summary>
    [ConfigurationKeyName("weekend_digest_enabled")]
    public bool WeekendDigestEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether local DWD rain and storm warnings are polled and posted.
    /// </summary>
    [ConfigurationKeyName("dwd_warning_enabled")]
    public bool DwdWarningEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether captured errors are additionally sent to Discord as direct messages.
    /// </summary>
    [ConfigurationKeyName("error_notifications_enabled")]
    public bool ErrorNotificationsEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the bot publishes its own status (availability, uptime and
    /// per-feature health) to Home Assistant as MQTT discovery entities.
    /// </summary>
    [ConfigurationKeyName("mqtt_bot_status_enabled")]
    public bool MqttBotStatusEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Steam wishlist deal alerts are enabled.
    /// </summary>
    [ConfigurationKeyName("wishlist_deal_alerts_enabled")]
    public bool WishlistDealAlertsEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the Steam/Battle.net leaderboard is enabled.
    /// </summary>
    [ConfigurationKeyName("leaderboard_enabled")]
    public bool LeaderboardEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether per-user deal watchlists are enabled.
    /// </summary>
    [ConfigurationKeyName("deal_watchlist_enabled")]
    public bool DealWatchlistEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether native Discord guild scheduled events are created
    /// for Spontan-Treff and the weekend digest.
    /// </summary>
    [ConfigurationKeyName("discord_events_enabled")]
    public bool DiscordEventsEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the daily DWD pollen and UV index post is enabled.
    /// </summary>
    [ConfigurationKeyName("pollen_alerts_enabled")]
    public bool PollenAlertsEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether personal reminders (<c>/remind</c>) are delivered.
    /// </summary>
    [ConfigurationKeyName("reminders_enabled")]
    public bool RemindersEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the birthday tracker and daily/weekly birthday posts are enabled.
    /// </summary>
    [ConfigurationKeyName("birthday_enabled")]
    public bool BirthdayEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether game release-date reminders are enabled.
    /// </summary>
    [ConfigurationKeyName("release_date_reminders_enabled")]
    public bool ReleaseDateRemindersEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the Steam friend activity digest is enabled.
    /// </summary>
    [ConfigurationKeyName("steam_friend_digest_enabled")]
    public bool SteamFriendDigestEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether price history snapshots are recorded.
    /// </summary>
    [ConfigurationKeyName("price_history_enabled")]
    public bool PriceHistoryEnabled { get; init; } = true;


    /// <summary>
    /// Gets or sets a value indicating whether the leveling &amp; XP system is enabled.
    /// </summary>
    [ConfigurationKeyName("xp_enabled")]
    public bool XpEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets whether the Steam achievement unlock digest polls for linked users.
    /// </summary>
    [ConfigurationKeyName("achievement_digest_enabled")]
    public bool AchievementDigestEnabled { get; init; } = true;

    /// <summary>
    /// Resolves the enabled state of a feature key against the bound flags. Keys are matched
    /// case-insensitively; an unknown key is treated as enabled so a new key does not silently disable a
    /// feature on older configuration.
    /// </summary>
    /// <param name="featureKey">The snake_case feature key (e.g. <c>food_service_enabled</c>).</param>
    /// <returns><see langword="true"/> when the feature is enabled.</returns>
    public bool IsEnabled(string featureKey) => featureKey?.ToLowerInvariant() switch
    {
        FeatureKeys.RssPolling => RssPollingEnabled,
        FeatureKeys.HomeAssistantNotifier => HomeAssistantNotifierEnabled,
        FeatureKeys.LeipzigWaste => LeipzigWasteEnabled,
        FeatureKeys.AlexaNotifications => AlexaNotificationsEnabled,
        FeatureKeys.DiscordPresenceMqtt => DiscordPresenceMqttEnabled,
        FeatureKeys.SteamPresence => SteamPresenceEnabled,
        FeatureKeys.BattleNetPresence => BattleNetPresenceEnabled,
        FeatureKeys.FoodService => FoodServiceEnabled,
        FeatureKeys.SpontanTreff => SpontanTreffEnabled,
        FeatureKeys.GameNight => GameNightEnabled,
        FeatureKeys.WeekendDigest => WeekendDigestEnabled,
        FeatureKeys.DwdWarning => DwdWarningEnabled,
        FeatureKeys.ErrorNotifications => ErrorNotificationsEnabled,
        FeatureKeys.MqttBotStatus => MqttBotStatusEnabled,
        FeatureKeys.WishlistDealAlerts => WishlistDealAlertsEnabled,
        FeatureKeys.Leaderboard => LeaderboardEnabled,
        FeatureKeys.DealWatchlist => DealWatchlistEnabled,
        FeatureKeys.DiscordEvents => DiscordEventsEnabled,
        FeatureKeys.PollenAlerts => PollenAlertsEnabled,
        FeatureKeys.Reminders => RemindersEnabled,
        FeatureKeys.Birthdays => BirthdayEnabled,
        FeatureKeys.ReleaseDateReminders => ReleaseDateRemindersEnabled,
        FeatureKeys.SteamFriendDigest => SteamFriendDigestEnabled,
        FeatureKeys.PriceHistory => PriceHistoryEnabled,
        FeatureKeys.Xp => XpEnabled,
        FeatureKeys.AchievementDigest => AchievementDigestEnabled,
        _ => true
    };
}
