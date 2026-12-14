using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace TicketMasala.Web.Middleware;

/// <summary>
/// Middleware for adding security headers to all responses.
/// Implements Content Security Policy and other security best practices.
/// </summary>
public class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next;
        // connect-src is 'self' only: the chat page reaches the agent through
        // AgentProxyController, so no cross-origin connection is needed and no
        // agent origin needs to be allowed in the policy.
    }

    /// <summary>
    /// The per-response nonce a Razor view must stamp on every inline
    /// <c>&lt;script&gt;</c> block. Read as <c>@Context.Items["csp-nonce"]</c>.
    /// </summary>
    public const string NonceItemKey = "csp-nonce";

    public async Task InvokeAsync(HttpContext context)
    {
        // A nonce, not 'unsafe-inline' (T-38). Injected markup cannot guess a
        // value that changes every response, so a stored XSS payload in ticket
        // prose or AI output cannot execute even though it is rendered inside
        // the page. 'unsafe-eval' is gone too: nothing in the application calls
        // eval, Function() or setTimeout with a string, and leaving it in meant a
        // payload needed only one gadget rather than a nonce match.
        // base64url, without padding, and 128 bits of entropy: the CSP nonce
        // grammar accepts '-' and '_', while standard base64 emits '+' and '/',
        // which Razor HTML-encodes when the view stamps the attribute. A browser
        // decodes the entity and matches either way, but the rendered bytes then
        // disagree with the header for roughly one response in three, so every
        // textual check of the policy reports a mismatch that is not there.
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        context.Items[NonceItemKey] = nonce;

        // Content Security Policy - prevents XSS and data injection attacks
        context.Response.Headers.Append("Content-Security-Policy",
            "default-src 'self'; " +
            $"script-src 'self' 'nonce-{nonce}' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://unpkg.com https://code.jquery.com; " +
            // Inline styles stay allowed on purpose: Razor and Bootstrap emit
            // style="" attributes, which no nonce can cover, and a style
            // attribute cannot execute script. Recorded as the residual on T-38.
            "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://fonts.googleapis.com https://cdnjs.cloudflare.com; " +
            "font-src 'self' https://fonts.gstatic.com https://cdnjs.cloudflare.com; " +
            "img-src 'self' data: https:; " +
            "connect-src 'self'; " +
            "frame-ancestors 'self'; " +
            "form-action 'self'; " +
            "base-uri 'self';");

        // Prevent MIME type sniffing
        context.Response.Headers.Append("X-Content-Type-Options", "nosniff");

        // Prevent clickjacking
        context.Response.Headers.Append("X-Frame-Options", "SAMEORIGIN");

        // Enable XSS filter in older browsers
        context.Response.Headers.Append("X-XSS-Protection", "1; mode=block");

        // Referrer policy
        context.Response.Headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");

        // Permissions policy (formerly Feature-Policy)
        context.Response.Headers.Append("Permissions-Policy",
            "accelerometer=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()");

        // Cross-origin isolation. COOP severs the window.opener handle a hostile
        // page would use to script this one; CORP stops other origins embedding
        // our responses as subresources. COEP is deliberately NOT set: it is only
        // needed for cross-origin isolation APIs (SharedArrayBuffer et al.), which
        // this application does not use, and `require-corp` would break the CDN
        // assets the Razor views load.
        context.Response.Headers.Append("Cross-Origin-Opener-Policy", "same-origin");
        context.Response.Headers.Append("Cross-Origin-Resource-Policy", "same-origin");

        await _next(context);
    }
}

/// <summary>
/// Extension methods for security middleware.
/// </summary>
public static class SecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<SecurityHeadersMiddleware>();
    }

}
