using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TicketMasala.Tests.IntegrationTests;
using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// The endpoint the agent asks "who is this for?" (AI-04).
///
/// The agentic service holds no signing key, so it cannot read the token it
/// forwards. It asks the issuer instead, and the answer decides which threads a
/// conversation can address. That makes this a security boundary rather than a
/// convenience: if the shared key alone could call it, one credential would still
/// name anyone it liked.
/// </summary>
public class AgentIdentityEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string ApiKey = "agent-shared-key";
    private const string DelegationKey =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string StaffId = "6f1c2f0a-7d3b-4c8e-9a11-2b3c4d5e6f70";

    private readonly CustomWebApplicationFactory _factory;

    public AgentIdentityEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private WebApplicationFactory<Program> Configured() =>
        _factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agentic:ApiKey"] = ApiKey,
                    ["Agentic:DelegationKey"] = DelegationKey
                })));

    private static HttpClient ClientFor(WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        if (!string.IsNullOrEmpty(token))
        {
            client.DefaultRequestHeaders.Add(IAgentDelegationService.HeaderName, token);
        }

        return client;
    }

    [Fact]
    public async Task The_shared_key_alone_cannot_name_anybody()
    {
        using var factory = Configured();
        using var client = ClientFor(factory, token: string.Empty);

        var response = await client.GetAsync("/api/v1/agent/identity");

        // A key-only caller is a Service principal: it may read one notification
        // recipient, and it may not exchange itself for an identity.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_delegated_staff_token_is_answered_with_its_subject_and_roles()
    {
        using var factory = Configured();
        var delegation = factory.Services.GetRequiredService<IAgentDelegationService>();
        var token = delegation.CreateToken(StaffId, ["Employee"], TimeSpan.FromMinutes(5));
        using var client = ClientFor(factory, token);

        var response = await client.GetAsync("/api/v1/agent/identity");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(StaffId, body.RootElement.GetProperty("subject").GetString());
        var roles = body.RootElement.GetProperty("roles").EnumerateArray()
            .Select(r => r.GetString()).ToArray();
        Assert.Contains("Employee", roles);
    }

    [Fact]
    public async Task An_invalid_token_is_refused_rather_than_degraded_to_service()
    {
        using var factory = Configured();
        using var client = ClientFor(factory, "v1.not-a-real-payload.not-a-real-signature");

        var response = await client.GetAsync("/api/v1/agent/identity");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task No_key_is_refused()
    {
        using var factory = Configured();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/agent/identity");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
