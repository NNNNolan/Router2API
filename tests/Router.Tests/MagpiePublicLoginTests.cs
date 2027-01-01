using FluentAssertions;
using Router.Host.Plugins;

namespace Router.Tests;

[TestClass]
public sealed class MagpiePublicLoginTests
{
    [TestMethod]
    public void OAuthSessionsAreAliasedAndBoundToGeneration()
    {
        var sessions = new MagpieLoginSessionScope();
        var alias = sessions.Issue("generation-a", "1");
        alias.Should().NotBe("1").And.MatchRegex("^[0-9a-f]{64}$");
        sessions.Resolve(alias, "generation-b").Should().BeNull();

        var nextAlias = sessions.Issue("generation-a", "2");
        sessions.Resolve(nextAlias, "generation-a").Should().Be("2");
        sessions.Resolve(nextAlias, "generation-a").Should().BeNull();
        sessions.Resolve(alias, "generation-a").Should().Be("1");

        var pending = sessions.Issue("generation-a", "3");
        sessions.Clear();
        sessions.Resolve(pending, "generation-a").Should().BeNull();
        sessions.Resolve(sessions.Issue("generation-a", "4"), "generation-a").Should().Be("4");
    }
}
