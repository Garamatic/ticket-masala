using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RabbitMqConnector;

namespace GatekeeperApi.Tests;

/// <summary>A deployment that deliberately runs broader ingestion (the demo) can.</summary>
public class ContractOptInTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task An_explicit_contract_is_honoured()
    {
        var published = new List<string>();
        using var client = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Gatekeeper:ApiKey", "k");
            builder.UseSetting("Gatekeeper:AllowedEventTypes", "ticket.created,ticket.resolved");
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IRabbitMqPublisher>(new Capture(published)));
        }).CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent("""{"event_type":"ticket.resolved","ticket_id":"T-1"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Api-Key", "k");
        var allowed = await client.SendAsync(request);

        using var refusal = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent("""{"event_type":"email.send"}""", Encoding.UTF8, "application/json")
        };
        refusal.Headers.Add("X-Api-Key", "k");
        var refused = await client.SendAsync(refusal);

        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        Assert.Equal(["event.ticket.resolved"], published);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    private sealed class Capture(List<string> sink) : IRabbitMqPublisher
    {
        public Task PublishAsync<T>(T message, string routingKey, CancellationToken ct = default)
        {
            sink.Add(routingKey);
            return Task.CompletedTask;
        }
    }
}
