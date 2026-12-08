namespace WK7Bot.Tests;

using System;
using System.IO;
using WK7Bot.Core.Utilities;
using WK7Bot.Services;
using Xunit;

/// <summary>
/// Covers the pieces of the Alexa mention watcher that can be reasoned about without a live gateway:
/// deciding what counts as a mention, and the durable cursor/de-duplication state.
/// </summary>
public class MentionNotificationTests
{
    private const ulong TargetUser = 162201162257399808UL;
    private const ulong OtherUser = 42UL;

    /// <summary>
    /// A direct mention and a nickname-style token both count.
    /// </summary>
    [Theory]
    [InlineData("<@162201162257399808> schau mal", true)]
    [InlineData("<@!162201162257399808> schau mal", true)]
    [InlineData("nur Text ohne Erwähnung", false)]
    [InlineData("<@42> jemand anderes", false)]
    [InlineData("", false)]
    public void IsMention_MatchesRawTokens(string content, bool expected)
    {
        bool actual = MentionDetection.IsMention(OtherUser, false, Array.Empty<ulong>(), content, TargetUser);

        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Discord's parsed mention list is authoritative when it is present.
    /// </summary>
    [Fact]
    public void IsMention_UsesParsedMentionList()
    {
        bool actual = MentionDetection.IsMention(
            OtherUser,
            false,
            new[] { OtherUser, TargetUser },
            "ohne Token im Text",
            TargetUser);

        Assert.True(actual);
    }

    /// <summary>
    /// The watcher must not announce its own messages, bots, or the target user mentioning themselves.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IsMention_IgnoresBotsAndSelfMentions(bool authorIsBot, bool authorIsTarget)
    {
        ulong authorId = authorIsTarget ? TargetUser : OtherUser;

        bool actual = MentionDetection.IsMention(
            authorId,
            authorIsBot,
            new[] { TargetUser },
            "<@162201162257399808>",
            TargetUser);

        Assert.False(actual);
    }

    /// <summary>
    /// A message is announced once, even though the gateway path and the sweep both see it.
    /// </summary>
    [Fact]
    public void TryClaim_AllowsOneNotificationPerMessage()
    {
        var state = new MentionWatchState(Path.Combine(Path.GetTempPath(), $"mention-{Guid.NewGuid():N}.json"));

        Assert.True(state.TryClaim(1));
        Assert.False(state.TryClaim(1));
        Assert.True(state.TryClaim(2));
    }

    /// <summary>
    /// Cursors only move forward, and they survive a save/load cycle so a restart does not replay
    /// or skip messages.
    /// </summary>
    [Fact]
    public void Cursor_RoundTripsThroughDiskAndNeverGoesBackwards()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mention-{Guid.NewGuid():N}.json");

        try
        {
            var state = new MentionWatchState(path);
            state.SetCursor(100, 500);
            state.SetCursor(100, 400);
            state.SetCursor(200, 900);
            state.TryClaim(1234);
            state.Save();

            var reloaded = new MentionWatchState(path);
            reloaded.Load();

            Assert.True(reloaded.TryGetCursor(100, out ulong channel100));
            Assert.Equal(500UL, channel100);
            Assert.True(reloaded.TryGetCursor(200, out ulong channel200));
            Assert.Equal(900UL, channel200);
            Assert.Equal(2, reloaded.CursorCount);
            Assert.False(reloaded.TryClaim(1234));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// The de-duplication ledger is bounded, so a long-running bot cannot grow it without limit.
    /// </summary>
    [Fact]
    public void NotifiedLedger_StaysBounded()
    {
        var state = new MentionWatchState(Path.Combine(Path.GetTempPath(), $"mention-{Guid.NewGuid():N}.json"));

        for (ulong messageId = 1; messageId <= 600; messageId++)
        {
            Assert.True(state.TryClaim(messageId));
        }

        // The oldest entries have been evicted, the newest are still held.
        Assert.True(state.TryClaim(1));
        Assert.False(state.TryClaim(600));
    }

    /// <summary>
    /// A corrupt state file must not stop the watcher from running.
    /// </summary>
    [Fact]
    public void Load_IgnoresCorruptStateFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mention-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(path, "{ this is not json");

            var state = new MentionWatchState(path);
            state.Load();

            Assert.Equal(0, state.CursorCount);
            Assert.True(state.TryClaim(7));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
