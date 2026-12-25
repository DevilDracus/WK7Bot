namespace WK7Bot.Core.Interfaces;

using WK7Bot.Core.Entities;

/// <summary>
/// Data access for user XP and level profiles.
/// </summary>
public interface IXpRepository
{
    /// <summary>Returns the XP profile for a user in a guild, if any.</summary>
    Task<XpProfile?> GetByUserAsync(ulong discordUserId, ulong guildId, CancellationToken cancellationToken = default);

    /// <summary>Returns the XP profile for a user in a guild, creating a default one if missing.</summary>
    Task<XpProfile> GetOrCreateAsync(ulong discordUserId, ulong guildId, CancellationToken cancellationToken = default);

    /// <summary>Stores or updates an XP profile.</summary>
    Task UpsertAsync(XpProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Adds XP to a user's profile, creating it if needed.</summary>
    Task AddXpAsync(ulong discordUserId, ulong guildId, int amount, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically adds XP to a profile and stamps <paramref name="timestamp"/> as the last XP time,
    /// returning the stored profile after the increment. The increment runs in SQL so concurrent
    /// message and voice activity cannot overwrite each other's XP the way a read-modify-write did.
    /// </summary>
    /// <param name="discordUserId">The Discord user id.</param>
    /// <param name="guildId">The guild id.</param>
    /// <param name="amount">The XP to add.</param>
    /// <param name="timestamp">The timestamp to record as the last XP gain.</param>
    /// <param name="voiceMinutes">Optional voice minutes to add in the same statement.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The profile after the increment, or null when it could not be read back.</returns>
    Task<XpProfile?> AddXpAtomicAsync(ulong discordUserId, ulong guildId, int amount, DateTime timestamp, int voiceMinutes = 0, CancellationToken cancellationToken = default);

    /// <summary>Sets a user's level (and matching XP) in a guild.</summary>
    Task SetLevelAsync(ulong discordUserId, ulong guildId, int level, CancellationToken cancellationToken = default);

    /// <summary>Sets a user's XP and level in a guild.</summary>
    Task SetXpAsync(ulong discordUserId, ulong guildId, int xp, int level, CancellationToken cancellationToken = default);

    /// <summary>Resets a user's XP and level in a guild.</summary>
    Task ResetAsync(ulong discordUserId, ulong guildId, CancellationToken cancellationToken = default);

    /// <summary>Removes a user's XP profile from a guild.</summary>
    Task<bool> RemoveAsync(ulong discordUserId, ulong guildId, CancellationToken cancellationToken = default);

    /// <summary>Returns the top XP profiles for a guild.</summary>
    Task<IReadOnlyList<XpProfile>> GetLeaderboardAsync(ulong guildId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns the top XP profiles for a guild ordered by voice minutes.</summary>
    Task<IReadOnlyList<XpProfile>> GetVoiceLeaderboardAsync(ulong guildId, int limit, CancellationToken cancellationToken = default);
}