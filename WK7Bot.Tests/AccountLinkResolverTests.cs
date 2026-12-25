using Microsoft.Extensions.Options;
using Moq;
using WK7Bot.Core.Constants;
using WK7Bot.Core.Entities;
using WK7Bot.Core.Interfaces;
using WK7Bot.Options;
using WK7Bot.Services;
using Xunit;

namespace WK7Bot.Tests;

/// <summary>
/// Guards the merged view of account links: anything that needs "every Steam account the bot knows"
/// must go through this resolver, not the runtime table alone, or option-mapped accounts vanish.
/// </summary>
public class AccountLinkResolverTests
{
    private const ulong MappedUser = 111UL;
    private const ulong SelfLinkedUser = 222UL;

    private static AccountLinkResolver Create(IEnumerable<UserAccountLink> rows, params DiscordSteamMappingOptions[] mappings)
    {
        var repository = new Mock<IUserAccountLinkRepository>();
        repository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows.ToList());

        var options = new Wk7BotOptions
        {
            DiscordSteamMappings = mappings.ToList()
        };

        return new AccountLinkResolver(repository.Object, Microsoft.Extensions.Options.Options.Create(options));
    }

    [Fact]
    public async Task GetSteamLinksAsync_IncludesAccountsMappedOnlyInOptions()
    {
        var resolver = Create(
            [],
            new DiscordSteamMappingOptions { DiscordUserId = MappedUser.ToString(), SteamId = "76561198000000001" });

        var links = await resolver.GetSteamLinksAsync();

        var link = Assert.Single(links);
        Assert.Equal(MappedUser, link.DiscordUserId);
        Assert.Equal("76561198000000001", link.SteamId);
    }

    [Fact]
    public async Task GetSteamLinksAsync_MergesOptionMappingsAndRuntimeLinks()
    {
        var resolver = Create(
            [new UserAccountLink { DiscordUserId = SelfLinkedUser, Provider = AccountProviders.Steam, ExternalId = "76561198000000002" }],
            new DiscordSteamMappingOptions { DiscordUserId = MappedUser.ToString(), SteamId = "76561198000000001" });

        var links = await resolver.GetSteamLinksAsync();

        Assert.Equal(2, links.Count);
        Assert.Contains(links, l => l.DiscordUserId == MappedUser);
        Assert.Contains(links, l => l.DiscordUserId == SelfLinkedUser);
    }

    [Fact]
    public async Task SteamLinks_runtimeLinkWinsOverOptionMapping_ForSameUser()
    {
        var resolver = Create(
            [new UserAccountLink { DiscordUserId = MappedUser, Provider = AccountProviders.Steam, ExternalId = "76561198000000099" }],
            new DiscordSteamMappingOptions { DiscordUserId = MappedUser.ToString(), SteamId = "76561198000000001" });

        var links = await resolver.GetSteamLinksAsync();

        var link = Assert.Single(links);
        Assert.Equal("76561198000000099", link.SteamId);
    }
}
