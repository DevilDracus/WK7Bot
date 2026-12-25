namespace WK7Bot.Options;

/// <summary>
/// The snake_case feature keys used by configuration (<c>features.*</c>) and by
/// <c>servers.testing_features</c>, in one place so the option attributes, the DI registration and
/// the automatic target routing cannot drift apart.
/// </summary>
public static class FeatureKeys
{
    /// <summary>Key of the RSS polling feature.</summary>
    public const string RssPolling = "rss_polling_enabled";

    /// <summary>Key of the Home Assistant notifier feature.</summary>
    public const string HomeAssistantNotifier = "home_assistant_notifier_enabled";

    /// <summary>Key of the Leipzig waste reminders feature.</summary>
    public const string LeipzigWaste = "leipzig_waste_enabled";

    /// <summary>Key of the Alexa mention notifications feature.</summary>
    public const string AlexaNotifications = "alexa_notifications_enabled";

    /// <summary>Key of the Discord presence MQTT bridge feature.</summary>
    public const string DiscordPresenceMqtt = "discord_presence_mqtt_enabled";

    /// <summary>Key of the Steam presence enrichment feature.</summary>
    public const string SteamPresence = "steam_presence_enabled";

    /// <summary>Key of the Battle.net profile enrichment feature.</summary>
    public const string BattleNetPresence = "battlenet_presence_enabled";

    /// <summary>Key of the monthly produce and weekly recipe publisher feature.</summary>
    public const string FoodService = "food_service_enabled";

    /// <summary>Key of the spontaneous meetup expiry feature.</summary>
    public const string SpontanTreff = "spontan_treff_enabled";

    /// <summary>Key of the game night scheduler feature.</summary>
    public const string GameNight = "game_night_enabled";

    /// <summary>Key of the weekend digest feature.</summary>
    public const string WeekendDigest = "weekend_digest_enabled";

    /// <summary>Key of the DWD rain and storm warning feature.</summary>
    public const string DwdWarning = "dwd_warning_enabled";

    /// <summary>Key of the error notification feature.</summary>
    public const string ErrorNotifications = "error_notifications_enabled";

    /// <summary>Key of the MQTT bot status entities feature.</summary>
    public const string MqttBotStatus = "mqtt_bot_status_enabled";

    /// <summary>Key of the Steam wishlist deal alert feature.</summary>
    public const string WishlistDealAlerts = "wishlist_deal_alerts_enabled";

    /// <summary>Key of the Steam/Battle.net leaderboard feature.</summary>
    public const string Leaderboard = "leaderboard_enabled";

    /// <summary>Key of the per-user deal watchlist feature.</summary>
    public const string DealWatchlist = "deal_watchlist_enabled";

    /// <summary>Key of the Discord guild scheduled events feature.</summary>
    public const string DiscordEvents = "discord_events_enabled";

    /// <summary>Key of the daily DWD pollen and UV index post.</summary>
    public const string PollenAlerts = "pollen_alerts_enabled";

    /// <summary>Key of the personal reminder delivery service.</summary>
    public const string Reminders = "reminders_enabled";

    /// <summary>Key of the birthday announcement feature.</summary>
    public const string Birthdays = "birthday_enabled";

    /// <summary>Key of the game release-date reminder feature.</summary>
    public const string ReleaseDateReminders = "release_date_reminders_enabled";

    /// <summary>Key of the Steam friend activity digest feature.</summary>
    public const string SteamFriendDigest = "steam_friend_digest_enabled";

    /// <summary>Key of the price history snapshot feature.</summary>
    public const string PriceHistory = "price_history_enabled";

    /// <summary>Key of the leveling &amp; XP feature.</summary>
    public const string Xp = "xp_enabled";

    /// <summary>Feature key of the Steam achievement unlock digest.</summary>
    public const string AchievementDigest = "achievement_digest_enabled";

    /// <summary>
    /// Every known feature key. Used by the runtime <c>/config feature</c> command to validate input
    /// and to render the current state of all switches.
    /// </summary>
    public static readonly string[] All =
    {
        RssPolling,
        HomeAssistantNotifier,
        LeipzigWaste,
        AlexaNotifications,
        DiscordPresenceMqtt,
        SteamPresence,
        BattleNetPresence,
        FoodService,
        SpontanTreff,
        GameNight,
        WeekendDigest,
        DwdWarning,
        ErrorNotifications,
        MqttBotStatus,
        WishlistDealAlerts,
        Leaderboard,
        DealWatchlist,
        DiscordEvents,
        PollenAlerts,
        Reminders,
        Birthdays,
        ReleaseDateReminders,
        SteamFriendDigest,
        PriceHistory,
        Xp,
        AchievementDigest
    };

    /// <summary>
    /// The keys of the features that post automatically and therefore honour
    /// <c>servers.testing_features</c> routing.
    /// </summary>
    public static class RoutedFeatures
    {
        /// <summary>Routing key of the Leipzig waste reminders.</summary>
        public const string LeipzigWaste = "leipzig_waste";

        /// <summary>Routing key of the food publisher.</summary>
        public const string FoodService = "food_service";

        /// <summary>Routing key of the weekend digest.</summary>
        public const string WeekendDigest = "weekend_digest";

        /// <summary>Routing key of the DWD warnings.</summary>
        public const string DwdWarning = "dwd_warning";

        /// <summary>Routing key of the error notifications.</summary>
        public const string ErrorNotifications = "error_notifications";

        /// <summary>Routing key of the wishlist deal alerts.</summary>
        public const string WishlistDealAlerts = "wishlist_deal_alerts";

        /// <summary>Routing key of the weekly leaderboard post.</summary>
        public const string Leaderboard = "leaderboard";

        /// <summary>Routing key of the daily pollen and UV index post.</summary>
        public const string PollenAlerts = "pollen_alerts";

        /// <summary>Routing key of the birthday announcements.</summary>
        public const string Birthdays = "birthdays";

        /// <summary>Routing key of the Steam friend activity digest.</summary>
        public const string SteamFriendDigest = "steam_friend_digest";
    }
}
