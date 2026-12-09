using Rdc.Agent.Core;

namespace Rdc.Agent.Core.Tests;

public class AgentConfigTests
{
    [Theory]
    [InlineData("http://agent.rdc.example")]
    [InlineData("https://user:pw@agent.rdc.example")]
    [InlineData("https://agent.rdc.example/?x=1")]
    [InlineData("agent.rdc.example")]
    public void Rejects_insecure_or_ambiguous_endpoints(string endpoint) =>
        Assert.Throws<ArgumentException>(() => AgentConfig.Parse(endpoint));

    [Fact]
    public void Normalises_a_valid_endpoint() =>
        Assert.Equal("https://agent.rdc.example/api/", AgentConfig.Parse("https://agent.rdc.example/api").AgentEndpoint.ToString());
}
