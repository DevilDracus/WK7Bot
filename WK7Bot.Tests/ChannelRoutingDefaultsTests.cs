namespace WK7Bot.Tests;

using WK7Bot.Options;
using Xunit;

/// <summary>
/// Guards the channel defaults: a digest posted to the wrong channel is invisible rather than
/// broken, so nothing else would fail loudly if these drifted.
/// </summary>
public class ChannelRoutingDefaultsTests
{
    /// <summary>
    /// The Steam friend digest belongs with the weekly playtime leaderboard, not with deal alerts.
    /// </summary>
    [Fact]
    public void SteamFriendDigest_TargetsLeaderboardChannel()
    {
        var options = new Wk7BotOptions();

        Assert.Equal(options.LeaderboardChannelName, options.SteamFriendDigestChannelName);
        Assert.Contains("leaderboard", options.SteamFriendDigestChannelName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deal alerts keep their own channel; the digest move must not drag them along.
    /// </summary>
    [Fact]
    public void DealAlerts_StillTargetGameDealsChannel()
    {
        var options = new Wk7BotOptions();

        Assert.Contains("game-deals", options.DealAlertChannelName, StringComparison.OrdinalIgnoreCase);
    }
}
