using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace TicketMasala.Web.Controllers;

/// <summary>
/// Server-side proxy for the agentic service.
///
/// Why this exists: the chat page used to call the agent directly from the
/// browser (`http://localhost:3001/agent/...`). That only ever worked for a staff
/// member running the stack on their own machine, and once the agent endpoints
/// required an API key (VULN-02) it broke outright — the page rendered, then every
/// call came back 401. The other way out would be to put the key into the page,
/// which hands every visitor a credential that executes tools.
///
/// So the browser talks to this controller with its Identity session, and this
/// controller adds the key. The staff member's identity is the authorisation
/// decision; the key only identifies the service to the agent.
/// </summary>
[Authorize(Roles = "Admin,Employee")]
[Route("api/agent")]
public class AgentProxyController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AgentProxyController> _logger;

    public AgentProxyController(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<AgentProxyController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    // Internal address on the compose network. `Agentic:ApiUrl` is the
    // browser-facing value and is only a fallback for local runs.
    private string BaseUrl =>
        (_configuration["Agentic:InternalUrl"]
         ?? _configuration["Agentic:ApiUrl"]
         ?? "http://agentic-service:3001").TrimEnd('/');

    private string ApiKey => _configuration["Agentic:ApiKey"] ?? string.Empty;

    [HttpGet("threads")]
    public async Task<IActionResult> Threads(CancellationToken cancellationToken)
    {
        using var upstream = await SendAsync(HttpMethod.Get, "threads", content: null, cancellationToken);
        return await RelayJsonAsync(upstream, cancellationToken);
    }

    [HttpGet("threads/{threadId}")]
    public async Task<IActionResult> Thread(string threadId, CancellationToken cancellationToken)
    {
        using var upstream = await SendAsync(HttpMethod.Get, $"threads/{Uri.EscapeDataString(threadId)}", null, cancellationToken);
        return await RelayJsonAsync(upstream, cancellationToken);
    }

    [HttpDelete("threads/{threadId}")]
    public async Task<IActionResult> DeleteThread(string threadId, CancellationToken cancellationToken)
    {
        using var upstream = await SendAsync(HttpMethod.Delete, $"threads/{Uri.EscapeDataString(threadId)}", null, cancellationToken);
        return await RelayJsonAsync(upstream, cancellationToken);
    }

    /// <summary>
    /// Streams the agent's server-sent events to the browser unchanged. The body
    /// is copied as it arrives: buffering a chat response would defeat the point
    /// of streaming it.
    /// </summary>
    [HttpPost("chat/stream")]
    public async Task ChatStream(CancellationToken cancellationToken)
    {
        var content = new StreamContent(Request.Body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        HttpResponseMessage upstream;
        try
        {
            upstream = await SendAsync(HttpMethod.Post, "chat/stream", content, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent chat stream could not be reached at {BaseUrl}", BaseUrl);
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = "The assistant is not reachable right now." }, cancellationToken);
            return;
        }

        using (upstream)
        {
            Response.StatusCode = (int)upstream.StatusCode;
            Response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "text/event-stream";
            Response.Headers.CacheControl = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";

            try
            {
                await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
                await body.CopyToAsync(Response.Body, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Client closed the stream (or navigated away): nothing to report.
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            // Fail closed and say why: without a key the agent answers 401 and the
            // page would look broken for a reason nobody can see.
            throw new InvalidOperationException("Agentic:ApiKey is not configured");
        }

        var request = new HttpRequestMessage(method, new Uri($"{BaseUrl}/agent/{path}"))
        {
            Content = content
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);

        var client = _httpClientFactory.CreateClient();
        // The chat stream can stay open for a long time; the default 100 s timeout
        // would cut a long answer in half.
        client.Timeout = Timeout.InfiniteTimeSpan;
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async Task<IActionResult> RelayJsonAsync(HttpResponseMessage upstream, CancellationToken cancellationToken)
    {
        var payload = await upstream.Content.ReadAsStringAsync(cancellationToken);
        var contentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
        return new ContentResult
        {
            StatusCode = (int)upstream.StatusCode,
            ContentType = contentType,
            Content = payload
        };
    }
}
