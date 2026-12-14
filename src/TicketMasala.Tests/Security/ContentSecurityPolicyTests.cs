using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TicketMasala.Web.Middleware;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// T-38: the policy must not carry the two tokens that made it decorative.
///
/// The old header allowed <c>'unsafe-inline'</c> and <c>'unsafe-eval'</c> in
/// <c>script-src</c>, so a stored XSS payload in ticket prose or AI output
/// executed even though the application had a Content Security Policy. That is
/// worse than no policy: it is the control a reviewer sees and stops looking.
///
/// These tests assert the property, not the string that happens to implement it:
/// a nonce exists, it differs per response, no inline script is allowed without
/// one, and nothing in the policy permits eval.
/// </summary>
public class ContentSecurityPolicyTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public ContentSecurityPolicyTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private static string ScriptDirective(string policy)
    {
        return policy.Split(';')
            .Select(part => part.Trim())
            .First(part => part.StartsWith("script-src", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Middleware_emits_a_per_response_nonce()
    {
        var (first, firstNonce) = await FetchPolicy();
        var (second, secondNonce) = await FetchPolicy();

        // base64url: WebEncoders.Base64UrlEncode emits '-' and '_' instead of '+' and
        // '/', so a standard-base64 class here passed only when the random nonce
        // happened to contain neither — roughly half the time.
        Assert.Matches(@"'nonce-[A-Za-z0-9_-]{16,}'", first);
        Assert.NotEqual(firstNonce, secondNonce);
    }

    [Fact]
    public async Task Nonce_needs_no_html_escaping_so_the_rendered_attribute_matches_the_header()
    {
        // views stamp the nonce as nonce="@Context.Items["csp-nonce"]", and Razor
        // HTML-encodes attribute values. Standard base64 emits '+' and '/', so for
        // roughly one response in three the attribute rendered as `&#x2B;…` and no
        // longer matched the header byte for byte. A browser entity-decodes the
        // attribute and accepted it either way; every textual check of the policy
        // reported a mismatch that did not exist, which is how this surfaced as an
        // intermittent failure in the live CSP checker. base64url keeps the value
        // inside an alphabet Razor never escapes.
        var middleware = new SecurityHeadersMiddleware(_ => Task.CompletedTask);
        var alphabet = new System.Text.RegularExpressions.Regex("^[A-Za-z0-9_-]+$");

        for (int attempt = 0; attempt < 200; attempt++)
        {
            var context = new DefaultHttpContext();
            await middleware.InvokeAsync(context);

            var nonce = (string)context.Items[SecurityHeadersMiddleware.NonceItemKey]!;
            Assert.Matches(alphabet, nonce);
            Assert.DoesNotContain("+", nonce);
            Assert.DoesNotContain("/", nonce);
            Assert.DoesNotContain("=", nonce);

            var header = context.Response.Headers["Content-Security-Policy"].ToString();
            Assert.Contains($"'nonce-{nonce}'", header);
        }
    }

    [Fact]
    public async Task Script_directive_has_no_unsafe_inline_or_eval()
    {
        var (policy, _) = await FetchPolicy();
        var scriptSrc = ScriptDirective(policy);

        Assert.Contains("'nonce-", scriptSrc);
        Assert.DoesNotContain("'unsafe-inline'", scriptSrc);
        Assert.DoesNotContain("'unsafe-eval'", scriptSrc);
        Assert.DoesNotContain("unsafe-eval", policy);
    }

    [Fact]
    public async Task Policy_still_allows_the_cdns_the_views_load()
    {
        // Narrowing the policy must not break the pages: the layout loads jQuery,
        // Bootstrap, htmx and Font Awesome from these origins, and the login page
        // loads Google Fonts.
        var (policy, _) = await FetchPolicy();

        Assert.Contains("https://code.jquery.com", policy);
        Assert.Contains("https://cdn.jsdelivr.net", policy);
        Assert.Contains("https://unpkg.com", policy);
        Assert.Contains("https://fonts.googleapis.com", policy);
        Assert.Contains("default-src 'self'", policy);
        Assert.Contains("frame-ancestors 'self'", policy);
    }

    private async Task<(string Policy, string Nonce)> FetchPolicy()
    {
        HttpClient client = _factory.WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing")).CreateClient();

        HttpResponseMessage response = await client.GetAsync("/Identity/Account/Login");
        response.EnsureSuccessStatusCode();

        string policy = response.Headers.GetValues("Content-Security-Policy").Single();
        string nonce = policy.Split("'nonce-")[1].Split('\'')[0];
        return (policy, nonce);
    }
}
