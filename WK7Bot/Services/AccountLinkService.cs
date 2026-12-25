namespace WK7Bot.Services;

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Constants;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Core.Utilities;
using WK7Bot.Options;
using WK7Bot.Services.Interfaces;

/// <summary>
/// Stores Discord user to Steam/Battle.net links and mirrors them into the add-on options so the
/// mapping is visible in the Home Assistant add-on configuration.
/// </summary>
public class AccountLinkService : IAccountLinkService
{
    private readonly IUserAccountLinkRepository _repository;
    private readonly AddOnOptionsWriter _optionsWriter;
    private readonly IOptions<Wk7BotOptions> _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AccountLinkService> _logger;

    /// <summary>Initializes a new instance of the <see cref="AccountLinkService"/> class.</summary>
    public AccountLinkService(
        IUserAccountLinkRepository repository,
        AddOnOptionsWriter optionsWriter,
        IOptions<Wk7BotOptions> options,
        HttpClient httpClient,
        ILogger<AccountLinkService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _optionsWriter = optionsWriter ?? throw new ArgumentNullException(nameof(optionsWriter));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<AccountLinkResult> LinkSteamAsync(ulong discordUserId, string input, CancellationToken cancellationToken = default)
    {
        var steamId = await ResolveSteamIdAsync(input, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(steamId))
        {
            return new AccountLinkResult(false, "Kein gültiger Steam-Account gefunden. Nutze eine SteamID64, eine Profil-URL oder eine Wishlist-URL.");
        }

        // Re-linking with a plain ID or profile URL used to blank a previously stored wishlist URL.
        var existing = await _repository.GetAsync(discordUserId, AccountProviders.Steam, cancellationToken).ConfigureAwait(false);
        var wishlistUrl = input.Contains("wishlist", StringComparison.OrdinalIgnoreCase)
            ? input
            : existing?.WishlistUrl;

        await _repository.UpsertAsync(new UserAccountLink
        {
            DiscordUserId = discordUserId,
            Provider = AccountProviders.Steam,
            ExternalId = steamId,
            DisplayName = existing?.DisplayName,
            WishlistUrl = wishlistUrl,
            LinkedAt = DateTime.UtcNow
        }, cancellationToken).ConfigureAwait(false);

        await MirrorSteamMappingAsync(discordUserId, steamId, wishlistUrl, cancellationToken).ConfigureAwait(false);
        return new AccountLinkResult(true, $"Steam-Account verknüpft: `{steamId}`.", steamId);
    }

    /// <inheritdoc />
    public async Task<AccountLinkResult> LinkBattleNetAsync(ulong discordUserId, string refreshToken, string? region, string? battleTag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return new AccountLinkResult(false, "Ein Battle.net Refresh-Token ist erforderlich.");
        }

        var effectiveRegion = string.IsNullOrWhiteSpace(region) ? _options.Value.BattleNetRegion : region!;
        await _repository.UpsertAsync(new UserAccountLink
        {
            DiscordUserId = discordUserId,
            Provider = AccountProviders.BattleNet,
            ExternalId = battleTag ?? "Battle.net",
            RefreshToken = refreshToken,
            Region = effectiveRegion,
            LinkedAt = DateTime.UtcNow
        }, cancellationToken).ConfigureAwait(false);

        await MirrorBattleNetMappingAsync(discordUserId, refreshToken, effectiveRegion, battleTag, cancellationToken).ConfigureAwait(false);
        return new AccountLinkResult(true, "Battle.net-Account verknüpft.", battleTag);
    }

    /// <inheritdoc />
    public async Task<AccountLinkResult> LinkWishlistAsync(ulong discordUserId, string wishlistUrl, CancellationToken cancellationToken = default)
    {
        var steamId = await ResolveSteamIdAsync(wishlistUrl, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(steamId))
        {
            return new AccountLinkResult(false, "Die Wishlist-URL konnte keinem Steam-Account zugeordnet werden.");
        }

        await _repository.UpsertAsync(new UserAccountLink
        {
            DiscordUserId = discordUserId,
            Provider = AccountProviders.Steam,
            ExternalId = steamId,
            WishlistUrl = wishlistUrl,
            LinkedAt = DateTime.UtcNow
        }, cancellationToken).ConfigureAwait(false);

        await MirrorSteamMappingAsync(discordUserId, steamId, wishlistUrl, cancellationToken).ConfigureAwait(false);
        return new AccountLinkResult(true, $"Wishlist verknüpft: `{steamId}`.", steamId);
    }

    /// <inheritdoc />
    public async Task<AccountLinkResult> UnlinkAsync(ulong discordUserId, string provider, CancellationToken cancellationToken = default)
    {
        var removed = await _repository.RemoveAsync(discordUserId, provider, cancellationToken).ConfigureAwait(false);

        // The options mapping is the other half of the link: the resolver merges it with the table,
        // so deleting only the row left the account active everywhere after `/link-remove`.
        var mappingRemoved = await RemoveMirroredMappingAsync(discordUserId, provider, cancellationToken).ConfigureAwait(false);

        return removed || mappingRemoved
            ? new AccountLinkResult(true, $"Verknüpfung für `{provider}` entfernt.")
            : new AccountLinkResult(false, $"Keine Verknüpfung für `{provider}` gefunden.");
    }

    /// <summary>
    /// Removes the mirrored mapping for a user from the add-on options.
    /// </summary>
    /// <param name="discordUserId">The Discord user identifier.</param>
    /// <param name="provider">The provider name (steam or battlenet).</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns><see langword="true"/> when a mapping was actually removed.</returns>
    private async Task<bool> RemoveMirroredMappingAsync(ulong discordUserId, string provider, CancellationToken cancellationToken)
    {
        string? key = ResolveMappingKey(provider);
        if (key is null)
        {
            return false;
        }

        var current = await _optionsWriter.ReadCurrentOptionsAsync().ConfigureAwait(false);
        if (current[key] is not System.Text.Json.Nodes.JsonArray mappings)
        {
            return false;
        }

        var removed = false;
        for (int index = mappings.Count - 1; index >= 0; index--)
        {
            if (mappings[index] is System.Text.Json.Nodes.JsonObject obj
                && obj["discord_user_id"]?.ToString() == discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                mappings.RemoveAt(index);
                removed = true;
            }
        }

        if (!removed)
        {
            return false;
        }

        await _optionsWriter.MergeAsync(new Dictionary<string, object?>
        {
            [key] = JsonSerializer.Deserialize<object>(mappings.ToJsonString())
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Maps a provider name to its options array key.
    /// </summary>
    /// <param name="provider">The provider name.</param>
    /// <returns>The options key, or null for an unknown provider.</returns>
    private static string? ResolveMappingKey(string provider)
    {
        if (string.Equals(provider, AccountProviders.Steam, StringComparison.OrdinalIgnoreCase))
        {
            return "discord_steam_mappings";
        }

        if (string.Equals(provider, AccountProviders.BattleNet, StringComparison.OrdinalIgnoreCase))
        {
            return "discord_battlenet_mappings";
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserAccountLink>> GetLinksAsync(ulong discordUserId, CancellationToken cancellationToken = default)
    {
        var links = (await _repository.GetForUserAsync(discordUserId, cancellationToken).ConfigureAwait(false)).ToList();
        var options = _options.Value;

        // /link-status used to list only the runtime table, so accounts configured by hand in
        // options.json (discord_steam_mappings / discord_battlenet_mappings) did not appear even
        // though every feature resolved them through the shared resolver.
        var steamMapping = options.DiscordSteamMappings.FirstOrDefault(m =>
            ulong.TryParse(m.DiscordUserId, out var id) && id == discordUserId && !string.IsNullOrWhiteSpace(m.SteamId));
        if (steamMapping is not null
            && !links.Any(l => string.Equals(l.Provider, AccountProviders.Steam, StringComparison.OrdinalIgnoreCase)))
        {
            links.Add(new UserAccountLink
            {
                DiscordUserId = discordUserId,
                Provider = AccountProviders.Steam,
                ExternalId = steamMapping.SteamId,
                WishlistUrl = steamMapping.WishlistUrl,
                LinkedAt = DateTime.UtcNow
            });
        }

        var battleNetMapping = options.DiscordBattleNetMappings.FirstOrDefault(m =>
            ulong.TryParse(m.DiscordUserId, out var id) && id == discordUserId && !string.IsNullOrWhiteSpace(m.RefreshToken));
        if (battleNetMapping is not null
            && !links.Any(l => string.Equals(l.Provider, AccountProviders.BattleNet, StringComparison.OrdinalIgnoreCase)))
        {
            links.Add(new UserAccountLink
            {
                DiscordUserId = discordUserId,
                Provider = AccountProviders.BattleNet,
                ExternalId = battleNetMapping.BattleTag ?? "Battle.net",
                Region = battleNetMapping.Region,
                LinkedAt = DateTime.UtcNow
            });
        }

        return links;
    }

    private async Task<string?> ResolveSteamIdAsync(string input, CancellationToken cancellationToken)
    {
        if (SteamUrlParser.TryGetSteamId(input, out var steamId))
        {
            return steamId;
        }

        if (!SteamUrlParser.TryGetVanity(input, out var vanity) || string.IsNullOrWhiteSpace(vanity))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(_options.Value.SteamApiKey))
        {
            return null;
        }

        var url = $"https://api.steampowered.com/ISteamUser/ResolveVanityURL/v0001/?key={_options.Value.SteamApiKey}&vanityurl={Uri.EscapeDataString(vanity)}";
        try
        {
            using var response = await HttpRetry.ExecuteAsync(
                () => _httpClient.GetAsync(url, cancellationToken),
                3,
                HttpRetry.IsTransientResponse,
                HttpRetry.LinearBackoff,
                null,
                null,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.TryGetProperty("response", out var resolved) &&
                resolved.TryGetProperty("success", out var success) &&
                success.GetInt32() == 1 &&
                resolved.TryGetProperty("steamid", out var id))
            {
                return id.GetString();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Steam vanity resolution failed for {Vanity}.", vanity);
        }

        return null;
    }

    /// <summary>Mirrors a Steam mapping to the linked account store.</summary>
    /// <param name="discordUserId">The Discord user id.</param>
    /// <param name="steamId">The Steam id.</param>
    /// <param name="wishlistUrl">The optional wishlist URL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task tracking the operation.</returns>
    private async Task MirrorSteamMappingAsync(ulong discordUserId, string steamId, string? wishlistUrl = null, CancellationToken cancellationToken = default)
    {
        if (!_options.Value.LinkAutoWriteOptions)
        {
            return;
        }

        var current = await _optionsWriter.ReadCurrentOptionsAsync().ConfigureAwait(false);
        var mappings = current["discord_steam_mappings"]?.AsArray() ?? new System.Text.Json.Nodes.JsonArray();

        // Re-linking a different account must replace the mirrored entry; skipping it left the old
        // Steam ID in the add-on options, which option-only readers then kept using.
        var existing = mappings
            .OfType<System.Text.Json.Nodes.JsonObject>()
            .FirstOrDefault(obj => obj["discord_user_id"]?.ToString() == discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (existing is null)
        {
            existing = new System.Text.Json.Nodes.JsonObject
            {
                ["discord_user_id"] = discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            mappings.Add(existing);
        }

        existing["steam_id"] = steamId;
        if (!string.IsNullOrWhiteSpace(wishlistUrl))
        {
            existing["wishlist_url"] = wishlistUrl;
        }

        await _optionsWriter.MergeAsync(new Dictionary<string, object?>
        {
            ["discord_steam_mappings"] = JsonSerializer.Deserialize<object>(mappings.ToJsonString())
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Mirrors a Battle.net mapping to the linked account store.</summary>
    /// <param name="discordUserId">The Discord user id.</param>
    /// <param name="refreshToken">The refresh token.</param>
    /// <param name="region">The region.</param>
    /// <param name="battleTag">The optional battle tag.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task tracking the operation.</returns>
    private async Task MirrorBattleNetMappingAsync(ulong discordUserId, string refreshToken, string region, string? battleTag, CancellationToken cancellationToken)
    {
        if (!_options.Value.LinkAutoWriteOptions)
        {
            return;
        }

        var current = await _optionsWriter.ReadCurrentOptionsAsync().ConfigureAwait(false);
        var mappings = current["discord_battlenet_mappings"]?.AsArray() ?? new System.Text.Json.Nodes.JsonArray();

        var existing = mappings
            .OfType<System.Text.Json.Nodes.JsonObject>()
            .FirstOrDefault(obj => obj["discord_user_id"]?.ToString() == discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (existing is null)
        {
            existing = new System.Text.Json.Nodes.JsonObject
            {
                ["discord_user_id"] = discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            mappings.Add(existing);
        }

        existing["refresh_token"] = refreshToken;
        existing["region"] = region;
        existing["battle_tag"] = battleTag;

        await _optionsWriter.MergeAsync(new Dictionary<string, object?>
        {
            ["discord_battlenet_mappings"] = JsonSerializer.Deserialize<object>(mappings.ToJsonString())
        }, cancellationToken).ConfigureAwait(false);
    }
}
