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

    public async Task InvokeAsync(HttpContext context)
    {
        // Content Security Policy - prevents XSS and data injection attacks
        context.Response.Headers.Append("Content-Security-Policy",
            "default-src 'self'; " +
            "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://unpkg.com https://code.jquery.com; " +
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
