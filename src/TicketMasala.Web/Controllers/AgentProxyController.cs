using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketMasala.Web.Security;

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
///
/// The identity does not stop here any more (AI-03). The key says *the agent is
/// calling*; it says nothing about *who for*, and the agent's tool calls used to
/// arrive as a fixed `system` principal able to read every ticket. Each request
/// now mints a five-minute delegation token naming the signed-in staff member and
/// their roles, which the agent echoes back on every tool call.
/// </summary>
[Authorize(Roles = "Admin,Employee")]
[Route("api/agent")]
public class AgentProxyController : ControllerBase
{
    /// <summary>
    /// Long enough that a slow streamed answer cannot have its tool calls
    /// rejected mid-conversation, short enough that a token copied out of a log is
    /// not a session. The token is never persisted and never reaches the browser.
    /// </summary>
    private static readonly TimeSpan DelegationLifetime = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly IAgentDelegationService _delegation;
    private readonly ILogger<AgentProxyController> _logger;

    public AgentProxyController(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IAgentDelegationService delegation,
        ILogger<AgentProxyController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _delegation = delegation;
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
    [ValidateAntiForgeryToken]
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
    [ValidateAntiForgeryToken]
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
        request.Headers.TryAddWithoutValidation(IAgentDelegationService.HeaderName, MintDelegationToken());

        var client = _httpClientFactory.CreateClient();
        // The chat stream can stay open for a long time; the default 100 s timeout
        // would cut a long answer in half.
        client.Timeout = Timeout.InfiniteTimeSpan;
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>
    /// Short-lived proof of who this call is for. The roles are captured as they
    /// are now, so a demotion takes effect at the next message rather than lasting
    /// as long as a session.
    /// </summary>
    private string MintDelegationToken()
    {
        if (!_delegation.IsConfigured)
        {
            throw new InvalidOperationException("Agentic:DelegationKey is not configured");
        }

        var subjectId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            // [Authorize] guarantees a session, but not that it carries a subject;
            // minting an empty one would hand the agent an anonymous identity.
            throw new InvalidOperationException("The signed-in user has no NameIdentifier claim");
        }

        var roles = User.FindAll(ClaimTypes.Role).Select(claim => claim.Value);
        return _delegation.CreateToken(subjectId, roles, DelegationLifetime);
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
