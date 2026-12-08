namespace WK7Bot.Core.Utilities;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Decides whether a Discord message is a mention of the watched user.
/// </summary>
/// <remarks>
/// The check exists in one place because two code paths use it: the gateway event handler, which
/// catches a mention within a second, and the poller, which catches everything the gateway missed
/// while disconnected.
/// </remarks>
public static class MentionDetection
{
    /// <summary>
    /// Determines whether a message mentions the target user.
    /// </summary>
    /// <param name="authorId">The author's user identifier.</param>
    /// <param name="authorIsBot">Whether the author is a bot.</param>
    /// <param name="mentionedUserIds">User identifiers Discord reported as mentioned.</param>
    /// <param name="content">The raw message content.</param>
    /// <param name="targetUserId">The watched user identifier.</param>
    /// <returns><see langword="true"/> when the message should notify the target user.</returns>
    public static bool IsMention(
        ulong authorId,
        bool authorIsBot,
        IReadOnlyCollection<ulong> mentionedUserIds,
        string? content,
        ulong targetUserId)
    {
        if (authorIsBot || authorId == targetUserId)
        {
            return false;
        }

        foreach (ulong mentionedId in mentionedUserIds)
        {
            if (mentionedId == targetUserId)
            {
                return true;
            }
        }

        if (string.IsNullOrEmpty(content))
        {
            return false;
        }

        // Discord fills MentionedUserIds from cached message content; a message fetched fresh from
        // the REST API can arrive before that parsing, so the raw token is checked as well.
        string plain = string.Create(CultureInfo.InvariantCulture, $"<@{targetUserId}>");
        string nickname = string.Create(CultureInfo.InvariantCulture, $"<@!{targetUserId}>");

        return content.Contains(plain, StringComparison.Ordinal)
            || content.Contains(nickname, StringComparison.Ordinal);
    }
}
