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

/// <summary>
/// VULN-84: the ingestion endpoint is external ticket intake, and a `ticket.resolved`
/// it accepts becomes a posted Odoo invoice. The default contract must not include it.
/// </summary>
public class IngestionContractTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Key = "gatekeeper-test-key";
    private readonly WebApplicationFactory<Program> _factory;

    public IngestionContractTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        Published = new List<(string RoutingKey, string Body)>();
        Client = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Gatekeeper:ApiKey", Key);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IRabbitMqPublisher>(new RecordingPublisher(Published));
            });
        }).CreateClient();
    }

    private List<(string RoutingKey, string Body)> Published { get; }
    private HttpClient Client { get; }

    private async Task<HttpResponseMessage> Post(string json, bool withKey = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (withKey)
            request.Headers.Add("X-Api-Key", Key);
        return await Client.SendAsync(request);
    }

    private sealed class RecordingPublisher(List<(string, string)> sink) : IRabbitMqPublisher
    {
        public Task PublishAsync<T>(T message, string routingKey, CancellationToken ct = default)
        {
            sink.Add((routingKey, JsonSerializer.Serialize(message)));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Without_the_key_nothing_is_published()
    {
        var response = await Post("""{"event_type":"ticket.created","ticket_id":"T-1","customer_email":"a@b.be","customer_name":"A"}""", withKey: false);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(Published);
    }

    [Fact]
    public async Task A_ticket_can_be_submitted_and_the_legacy_shape_still_works()
    {
        var direct = await Post("""{"event_type":"ticket.created","ticket_id":"T-1","customer_email":"a@b.be","customer_name":"A"}""");
        var legacy = await Post("""{"Template":"web","Data":{"email":"a@b.be","name":"A","subject":"broken"}}""");

        Assert.Equal(HttpStatusCode.Accepted, direct.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, legacy.StatusCode);
        Assert.Equal(["event.ticket.created", "event.ticket.created"], Published.Select(p => p.RoutingKey));
    }

    [Theory]
    [InlineData("""{"event_type":"ticket.resolved","ticket_id":"T-1","customer_email":"a@b.be","amount":9999}""")]
    [InlineData("""{"event_type":"invoice.created","invoice_id":"INV-1","customer_email":"a@b.be","amount":9999}""")]
    [InlineData("""{"event_type":"email.send","to_email":"anyone@example.com","subject":"x","body_html":"y"}""")]
    [InlineData("""{"event_type":"payment.received","customer_email":"a@b.be","amount":50}""")]
    public async Task By_default_the_contract_cannot_bill_or_mail(string body)
    {
        var response = await Post(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(Published);
    }
}
