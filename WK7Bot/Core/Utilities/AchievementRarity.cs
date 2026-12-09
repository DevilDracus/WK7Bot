namespace WK7Bot.Core.Utilities;

using System;
using System.Globalization;

/// <summary>
/// Turns a global unlock percentage into a rarity band, its display text, and its embed colour.
/// </summary>
/// <remarks>
/// The bands follow the wording players already know from Steam and achievement trackers, so a bare
/// percentage is not left to interpretation.
/// </remarks>
public static class AchievementRarity
{
    /// <summary>
    /// Gets the band name for a percentage.
    /// </summary>
    /// <param name="percent">Share of all players who unlocked the achievement.</param>
    /// <returns>One of "very rare", "rare", "uncommon", "common", or "unknown" when unset.</returns>
    public static string Band(double percent) => percent switch
    {
        <= 0 => "unknown",
        < 5 => "very rare",
        < 15 => "rare",
        < 40 => "uncommon",
        _ => "common"
    };

    /// <summary>
    /// Formats the percentage with its band, for example "3.2% of players (very rare)".
    /// </summary>
    /// <param name="percent">Share of all players who unlocked the achievement.</param>
    /// <returns>The display text.</returns>
    public static string Format(double percent)
    {
        if (percent <= 0)
        {
            return "unknown";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{percent:F1}% of players ({Band(percent)})");
    }

    /// <summary>
    /// Gets the 24-bit colour that encodes the rarity band.
    /// </summary>
    /// <param name="percent">Share of all players who unlocked the achievement.</param>
    /// <returns>An RGB value.</returns>
    public static uint ColorValue(double percent) => percent switch
    {
        <= 0 => 0x95A5A6,
        < 5 => 0xE67E22,
        < 15 => 0x9B59B6,
        < 40 => 0x3498DB,
        _ => 0x2ECC71
    };
}
