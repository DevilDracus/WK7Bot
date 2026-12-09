namespace WK7Bot.Tests;

using System.Text.Json;
using WK7Bot.Core.Utilities;
using WK7Bot.Models.Steam;
using Xunit;

/// <summary>
/// Covers the two reasons the achievement digest read badly: a bare percentage with no band, and a
/// rarity of "unknown" caused by never asking Steam for the global percentages.
/// </summary>
public class AchievementRarityTests
{
    /// <summary>
    /// Percentages map onto the bands players recognise, and zero means genuinely unknown.
    /// </summary>
    [Theory]
    [InlineData(0.0, "unknown", "unknown")]
    [InlineData(1.4, "very rare", "1.4% of players (very rare)")]
    [InlineData(4.99, "very rare", "5.0% of players (very rare)")]
    [InlineData(5.0, "rare", "5.0% of players (rare)")]
    [InlineData(14.9, "rare", "14.9% of players (rare)")]
    [InlineData(15.0, "uncommon", "15.0% of players (uncommon)")]
    [InlineData(39.9, "uncommon", "39.9% of players (uncommon)")]
    [InlineData(40.0, "common", "40.0% of players (common)")]
    [InlineData(93.2, "common", "93.2% of players (common)")]
    public void Format_NamesTheRarityBand(double percent, string expectedBand, string expectedText)
    {
        Assert.Equal(expectedBand, AchievementRarity.Band(percent));
        Assert.Equal(expectedText, AchievementRarity.Format(percent));
    }

    /// <summary>
    /// Each band gets a distinct colour, so a digest is readable at a glance.
    /// </summary>
    [Fact]
    public void ColorValue_DiffersPerBand()
    {
        uint[] colours =
        [
            AchievementRarity.ColorValue(0),
            AchievementRarity.ColorValue(2),
            AchievementRarity.ColorValue(10),
            AchievementRarity.ColorValue(25),
            AchievementRarity.ColorValue(70)
        ];

        Assert.Equal(colours.Length, colours.Distinct().Count());
    }

    /// <summary>
    /// Steam sends the percentage as a string; the converter must not drop it, because a dropped
    /// value is exactly what produced "Rarity: unknown" in the digest.
    /// </summary>
    [Fact]
    public void GlobalPercentages_ParseFromSteamResponse()
    {
        const string json = """
        {
          "achievementpercentages": {
            "achievements": [
              { "name": "ACH_ONE", "percent": 12.3 },
              { "name": "ACH_TWO", "percent": "0.4" }
            ]
          }
        }
        """;

        var payload = JsonSerializer.Deserialize(json, Wk7BotJsonContext.Default.SteamGlobalAchievementsResponse);

        Assert.NotNull(payload);
        Assert.NotNull(payload.Data);
        Assert.Equal(2, payload.Data.Achievements.Count);
        Assert.Equal("ACH_ONE", payload.Data.Achievements[0].Name);
        Assert.Equal(12.3, payload.Data.Achievements[0].Percent, 3);
        Assert.Equal(0.4, payload.Data.Achievements[1].Percent, 3);
    }
}
