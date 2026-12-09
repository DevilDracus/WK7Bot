using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WK7Bot.Models;
using WK7Bot.Models.Steam;
using WK7Bot.Options;

namespace WK7Bot.Services;

public partial class SteamService
{
    /// <summary>Maximum number of recent games whose achievements are fetched for enrichment.</summary>
    private const int RecentGamesForAchievementsLimit = 5;

    /// <summary>Maximum number of recent achievements rendered.</summary>
    private const int RecentAchievementsLimit = 5;

    /// <summary>Cache lifetime for Steam schema responses.</summary>
    private static readonly TimeSpan SchemaCacheLifetime = TimeSpan.FromHours(24);

    /// <summary>Maximum number of characters retained from a forbidden response body in log output.</summary>
    private const int ForbiddenBodySnippetLength = 200;
    /// <summary>
    /// Requests player summary state including display name, online status, and current active game.
    /// </summary>
    /// <param name="steamId">The 64-bit Steam ID target.</param>
    /// <param name="cancellationToken">A cancellation token to monitor for task cancellation.</param>
    /// <returns>An initialized <see cref="SteamUserData"/> container populated with summary metadata, or null if request fails.</returns>
    private async Task<SteamUserData?> FetchPlayerSummaryAsync(string steamId, CancellationToken cancellationToken)
    {
        string url = $"https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v0002/?key={_options.SteamApiKey}&steamids={steamId}";

        using var response = await GetSteamApiWithRetryAsync(url, "GetPlayerSummaries", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Steam API returned status code {StatusCode} for GetPlayerSummaries (SteamId: {SteamId})",
                response.StatusCode,
                steamId);
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<SteamPlayerSummariesResponse>(cancellationToken: cancellationToken);

        var player = result?.Response?.Players?.FirstOrDefault();
        if (player == null)
        {
            return null;
        }

        var data = new SteamUserData
        {
            SteamId = steamId,
            PersonaName = player.PersonaName ?? string.Empty,
            PersonaState = MapPersonaState(player.PersonaState),
            SteamAvatarUrl = string.IsNullOrWhiteSpace(player.AvatarFull) ? null : player.AvatarFull
        };

        if (!string.IsNullOrWhiteSpace(player.GameExtraInfo))
        {
            data.CurrentGameTitle = player.GameExtraInfo;
        }

        if (!string.IsNullOrWhiteSpace(player.GameId) && uint.TryParse(player.GameId, out uint appId))
        {
            data.CurrentGameAppId = appId;
        }

        return data;
    }

    /// <summary>
    /// Retrieves recent game play times for the user over the prior 14 days.
    /// </summary>
    /// <param name="userData">The user data model to populate with recent game statistics.</param>
    /// <param name="cancellationToken">A cancellation token to monitor for task cancellation.</param>
    /// <returns>A task tracking the asynchronous operation.</returns>
    private async Task EnrichRecentGamesAsync(SteamUserData userData, CancellationToken cancellationToken)
    {
        string url = $"https://api.steampowered.com/IPlayerService/GetRecentlyPlayedGames/v0001/?key={_options.SteamApiKey}&steamid={userData.SteamId}&format=json";

        using var response = await GetSteamApiWithRetryAsync(url, "GetRecentlyPlayedGames", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Steam API returned status code {StatusCode} for GetRecentlyPlayedGames (SteamId: {SteamId})",
                response.StatusCode,
                userData.SteamId);
            return;
        }

        var result = await response.Content.ReadFromJsonAsync<SteamRecentlyPlayedGamesResponse>(cancellationToken: cancellationToken);

        var games = result?.Response?.Games;
        if (games == null || games.Count == 0)
        {
            return;
        }

        int totalTwoWeekMinutes = 0;
        foreach (var game in games)
        {
            totalTwoWeekMinutes += game.PlaytimeTwoWeeks;

            userData.RecentGames.Add(new SteamRecentGame
            {
                AppId = game.AppId,
                Name = game.Name ?? string.Empty,
                PlaytimeTwoWeeksMinutes = game.PlaytimeTwoWeeks,
                PlaytimeForeverMinutes = game.PlaytimeForever
            });
        }

        userData.PlaytimeLastTwoWeeksMinutes = totalTwoWeekMinutes;
    }

    /// <summary>
    /// Enriches the supplied user data with achievement progress for the current and recently played games.
    /// </summary>
    /// <param name="userData">The user data model to populate with achievement statistics.</param>
    /// <param name="cancellationToken">A cancellation token to monitor for task cancellation.</param>
    /// <returns>A task tracking the asynchronous operation.</returns>
    private async Task EnrichAchievementsAsync(SteamUserData userData, CancellationToken cancellationToken)
    {
        var steamId = userData.SteamId;

        HashSet<uint> appIdsToFetch = [];

        if (userData.CurrentGameAppId.HasValue)
        {
            appIdsToFetch.Add(userData.CurrentGameAppId.Value);
        }

        foreach (var recentGame in userData.RecentGames.Take(RecentGamesForAchievementsLimit))
        {
            appIdsToFetch.Add(recentGame.AppId);
        }

        if (appIdsToFetch.Count == 0)
        {
            _logger.LogInformation(
                "No current game and no recently played games for Steam ID {SteamId}; skipping achievement fetch.",
                steamId);
            return;
        }

        var appIds = appIdsToFetch.ToArray();
        var fetchTasks = appIds.Select(appId => GetEnrichedAchievementsAsync(steamId, appId, cancellationToken));
        var achievementsArrays = await Task.WhenAll(fetchTasks);

        for (int i = 0; i < appIds.Length; i++)
        {
            _logger.LogDebug(
                "Steam achievements for AppId {AppId}: {Count} unlocked for Steam ID {SteamId}",
                appIds[i],
                achievementsArrays[i].Count,
                steamId);
        }

        Dictionary<uint, (int Unlocked, int Total)> progressByAppId = [];
        for (int i = 0; i < appIds.Length; i++)
        {
            var schema = await GetGameSchemaAsync(appIds[i], cancellationToken);
            int unlocked = achievementsArrays[i].Count;
            int total = schema.Count;
            progressByAppId[appIds[i]] = (unlocked, total);

            if (userData.CurrentGameAppId.HasValue
                && userData.CurrentGameAppId.Value == appIds[i]
                && total > 0)
            {
                userData.CurrentGameAchievementsUnlocked = unlocked;
                userData.CurrentGameAchievementsTotal = total;
            }
        }

        foreach (var recentGame in userData.RecentGames)
        {
            if (progressByAppId.TryGetValue(recentGame.AppId, out var progress) && progress.Total > 0)
            {
                recentGame.AchievementsUnlocked = progress.Unlocked;
                recentGame.AchievementsTotal = progress.Total;
            }
        }

        userData.RecentAchievements = achievementsArrays
            .SelectMany(a => a)
            .OrderByDescending(a => a.UnlockTime)
            .Take(RecentAchievementsLimit)
            .ToList();

        _logger.LogDebug(
            "Steam ID {SteamId}: {Unlocked} recent achievements selected from {Apps} games.",
            steamId,
            userData.RecentAchievements.Count,
            appIds.Length);
    }

    /// <summary>
    /// Retrieves game achievement schema metadata from the Steam Web API or cache, mapping API names to display names, descriptions, and icon URLs.
    /// </summary>
    /// <param name="appId">The unique application identifier for the game.</param>
    /// <param name="cancellationToken">A token to monitor for operation cancellation.</param>
    /// <returns>A dictionary mapping achievement API names to their schema definition containing display properties.</returns>
    private async Task<IReadOnlyDictionary<string, SchemaAchievementItem>> GetGameSchemaAsync(uint appId, CancellationToken cancellationToken)
    {
        var cacheKey = $"steam_schema_achievements_v2_{appId}";

        if (_cache.TryGetValue<IReadOnlyDictionary<string, SchemaAchievementItem>>(cacheKey, out var cached) && cached != null)
        {
            return cached;
        }

        try
        {
            string url = $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={_options.SteamApiKey}&appid={appId}&l=english";
            using var response = await GetSteamApiWithRetryAsync(url, "GetSchemaForGame", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Steam API returned status code {StatusCode} for GetSchemaForGame (AppId: {AppId}). Schema is not cached.",
                    response.StatusCode,
                    appId);
                return new Dictionary<string, SchemaAchievementItem>();
            }

            var schemaResponse = await response.Content.ReadFromJsonAsync<SteamSchemaResponse>(cancellationToken: cancellationToken);

            var achievements = schemaResponse?.Game?.AvailableGameStats?.Achievements;
            if (achievements == null || achievements.Count == 0)
            {
                Dictionary<string, SchemaAchievementItem> emptySchema = [];
                _cache.Set(cacheKey, emptySchema, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = SchemaCacheLifetime, Size = 1 });
                return emptySchema;
            }

            var schemaMap = achievements
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.First(),
                    StringComparer.OrdinalIgnoreCase);

            _cache.Set(cacheKey, schemaMap, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = SchemaCacheLifetime, Size = 1 });
            return schemaMap;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to retrieve game schema for AppId {AppId}; Steam schema may be slow or unavailable", appId);
            return new Dictionary<string, SchemaAchievementItem>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to retrieve game schema for AppId {AppId}. Schema is not cached.", appId);
            return new Dictionary<string, SchemaAchievementItem>();
        }
    }

    /// <summary>
    /// Requests player achievement progress and unlock timestamps from the Steam Web API.
    /// </summary>
    /// <param name="steamId">The 64-bit Steam ID of the user.</param>
    /// <param name="appId">The application identifier for the game.</param>
    /// <param name="cancellationToken">A token to monitor for operation cancellation.</param>
    /// <returns>A list of unlocked player achievements populated with API names, titles, descriptions, and unlock times.</returns>
    private async Task<List<SteamAchievement>> GetPlayerAchievementsAsync(string steamId, uint appId, CancellationToken cancellationToken)
    {
        string url = $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v0001/?key={_options.SteamApiKey}&steamid={steamId}&appid={appId}&l=english";

        using var response = await GetSteamApiWithRetryAsync(url, "GetPlayerAchievements", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
                var bodySnippet = string.IsNullOrEmpty(body)
                    ? "(empty)"
                    : body.Length > ForbiddenBodySnippetLength ? body[..ForbiddenBodySnippetLength] : body;

                _logger.LogWarning(
                    "Steam API returned 403 Forbidden for GetPlayerAchievements (AppId: {AppId}, SteamId: {SteamId}). "
                    + "This usually means the target user's 'Game details' privacy setting is not Public (friends-only is "
                    + "not enough for the Web API); falling back to GetTopAchievementsForGames, which still returns "
                    + "unlocked achievements but without unlock timestamps. Body: {Body}",
                    appId,
                    steamId,
                    bodySnippet);

                var fallback = await GetTopAchievementsFallbackAsync(steamId, appId, cancellationToken);
                if (fallback.Count > 0)
                {
                    _logger.LogInformation(
                        "GetTopAchievementsForGames fallback recovered {Count} unlocked achievement(s) (AppId: {AppId}, SteamId: {SteamId}).",
                        fallback.Count,
                        appId,
                        steamId);
                }

                return fallback;
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                // 400 typically means the game has no achievements or the API key lacks access.
                // Treat as "no achievements" without warning spam — expected for many games.
                _logger.LogDebug(
                    "Steam API returned 400 BadRequest for GetPlayerAchievements (AppId: {AppId}, SteamId: {SteamId}); game likely has no achievements.",
                    appId,
                    steamId);
                return [];
            }

            _logger.LogWarning("Steam API returned status code {StatusCode} for GetPlayerAchievements (AppId: {AppId}, SteamId: {SteamId})", response.StatusCode, appId, steamId);
            return [];
        }

        var options = new JsonSerializerOptions
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            PropertyNameCaseInsensitive = true
        };

        var achievementResponse = await response.Content.ReadFromJsonAsync<SteamPlayerAchievementsResponse>(options, cancellationToken);

        var playerStats = achievementResponse?.PlayerStats;
        if (playerStats == null || !playerStats.Success || playerStats.Achievements == null)
        {
            _logger.LogWarning(
                "GetPlayerAchievements returned no usable data (AppId: {AppId}, SteamId: {SteamId}). Success: {Success}, Error: {Error}",
                appId,
                steamId,
                playerStats?.Success,
                playerStats?.Error ?? "none");
            return [];
        }

        List<SteamAchievement> results = [];

        foreach (var item in playerStats.Achievements.Where(a => a.IsAchieved))
        {
            DateTimeOffset? unlockDateTime = item.UnlockTime > 0
                ? DateTimeOffset.FromUnixTimeSeconds(item.UnlockTime)
                : null;

            results.Add(new SteamAchievement
            {
                ApiName = item.ApiName,
                Name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name : item.ApiName,
                Description = item.Description ?? string.Empty,
                UnlockTime = unlockDateTime
            });
        }

        await ApplyGlobalPercentagesAsync(results, appId, cancellationToken).ConfigureAwait(false);

        return results;
    }

    /// <summary>
    /// Fallback for users whose 'Game details' privacy blocks <c>GetPlayerAchievements</c> (HTTP 403):
    /// retrieves the user's unlocked achievements via <c>IPlayerService/GetTopAchievementsForGames</c>,
    /// which honors only profile-level visibility. The response carries display names, descriptions, and
    /// icon file names but no unlock timestamps, so <see cref="SteamAchievement.UnlockTime"/> stays <see langword="null"/>.
    /// </summary>
    /// <param name="steamId">The 64-bit Steam ID of the user.</param>
    /// <param name="appId">The application identifier for the game.</param>
    /// <param name="cancellationToken">A token to monitor for operation cancellation.</param>
    /// <returns>The unlocked achievements reported by the fallback endpoint, or an empty list when unavailable.</returns>
    private async Task<List<SteamAchievement>> GetTopAchievementsFallbackAsync(string steamId, uint appId, CancellationToken cancellationToken)
    {
        string url = $"https://api.steampowered.com/IPlayerService/GetTopAchievementsForGames/v1/?key={_options.SteamApiKey}&steamid={steamId}&language=en&max_achievements=1000&appids[0]={appId}";

        using var response = await GetSteamApiWithRetryAsync(url, "GetTopAchievementsForGames", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Steam API returned status code {StatusCode} for GetTopAchievementsForGames fallback (AppId: {AppId}, SteamId: {SteamId})",
                response.StatusCode,
                appId,
                steamId);
            return [];
        }

        var payload = await response.Content.ReadFromJsonAsync<SteamTopAchievementsResponse>(cancellationToken: cancellationToken);
        var game = payload?.Response?.Games?.FirstOrDefault(g => g.AppId == appId);
        if (game?.Achievements == null || game.Achievements.Count == 0)
        {
            return [];
        }

        List<SteamAchievement> results = [];

        foreach (var item in game.Achievements)
        {
            var displayName = !string.IsNullOrWhiteSpace(item.Name) ? item.Name : string.Empty;
            var iconUrl = string.IsNullOrEmpty(item.Icon)
                ? string.Empty
                : $"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/{appId}/{item.Icon}";

            results.Add(new SteamAchievement
            {
                ApiName = displayName,
                Name = displayName,
                Description = item.Desc ?? string.Empty,
                UnlockTime = null,
                IconUrl = iconUrl,
                Hidden = item.Hidden,
                PercentUnlocked = item.PercentUnlocked
            });
        }

        await ApplyGlobalPercentagesAsync(results, appId, cancellationToken).ConfigureAwait(false);

        return results;
    }

    /// <summary>
    /// Copies the global unlock percentage onto each achievement in place.
    /// </summary>
    /// <remarks>
    /// The player-stats endpoint returns only the caller's own progress, so without this call every
    /// digest entry reads "Rarity: unknown".
    /// </remarks>
    /// <param name="achievements">Achievements to enrich; matched by API name, then by display name.</param>
    /// <param name="appId">The application identifier.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation.</param>
    /// <returns>A task representing the enrichment.</returns>
    private async Task ApplyGlobalPercentagesAsync(List<SteamAchievement> achievements, uint appId, CancellationToken cancellationToken)
    {
        if (achievements.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, double> percentages = await GetGlobalAchievementPercentagesAsync(appId, cancellationToken)
            .ConfigureAwait(false);

        if (percentages.Count == 0)
        {
            return;
        }

        foreach (SteamAchievement achievement in achievements)
        {
            if (achievement.PercentUnlocked > 0)
            {
                continue;
            }

            if (percentages.TryGetValue(achievement.ApiName, out double percent)
                || percentages.TryGetValue(achievement.Name, out percent))
            {
                achievement.PercentUnlocked = percent;
            }
        }
    }

    /// <summary>
    /// Builds an absolute icon address from a schema entry, which normally holds a bare file name
    /// but sometimes arrives as a complete URL.
    /// </summary>
    /// <param name="appId">The application identifier.</param>
    /// <param name="icon">The icon field from the game schema.</param>
    /// <returns>An absolute URL, or an empty string when the schema carried no icon.</returns>
    internal static string BuildAchievementIconUrl(uint appId, string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return string.Empty;
        }

        return icon.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? icon
            : $"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/{appId}/{icon}";
    }

    /// <summary>
    /// Requests the global unlock percentage of every achievement defined for an app.
    /// </summary>
    /// <remarks>
    /// This lives in its own Steam endpoint. The player-stats endpoint returns only the caller's own
    /// progress, so without this call every digest entry reads "Rarity: unknown". Results are cached
    /// per app because the percentages move slowly and the digest checks several games per cycle.
    /// </remarks>
    /// <param name="appId">The application identifier.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation.</param>
    /// <returns>A map of achievement name to global unlock percentage, empty when unavailable.</returns>
    private async Task<IReadOnlyDictionary<string, double>> GetGlobalAchievementPercentagesAsync(uint appId, CancellationToken cancellationToken)
    {
        string cacheKey = $"steam-global-achievement-percentages-{appId}";
        if (_cache.TryGetValue<IReadOnlyDictionary<string, double>>(cacheKey, out IReadOnlyDictionary<string, double>? cached) && cached is not null)
        {
            return cached;
        }

        Dictionary<string, double> percentages = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            string url = $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v0002/?gameid={appId}&format=json";

            using HttpResponseMessage response = await GetSteamApiWithRetryAsync(url, "GetGlobalAchievementPercentagesForApp", cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Steam returned {StatusCode} for GetGlobalAchievementPercentagesForApp (AppId: {AppId}); rarity stays unknown.",
                    response.StatusCode,
                    appId);
                return percentages;
            }

            var options = new JsonSerializerOptions
            {
                NumberHandling = JsonNumberHandling.AllowReadingFromString,
                PropertyNameCaseInsensitive = true
            };

            SteamGlobalAchievementsResponse? payload = await response.Content
                .ReadFromJsonAsync<SteamGlobalAchievementsResponse>(options, cancellationToken)
                .ConfigureAwait(false);

            foreach (SteamGlobalAchievementPercent item in payload?.Data?.Achievements ?? [])
            {
                if (!string.IsNullOrWhiteSpace(item.Name) && item.Percent > 0)
                {
                    percentages[item.Name] = item.Percent;
                }
            }

            _cache.Set(
                cacheKey,
                (IReadOnlyDictionary<string, double>)percentages,
                new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = SchemaCacheLifetime, Size = 1 });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or IOException)
        {
            _logger.LogDebug(ex, "Could not read global achievement percentages for AppId {AppId}.", appId);
        }

        return percentages;
    }
}
