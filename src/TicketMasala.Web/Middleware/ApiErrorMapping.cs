using TicketMasala.Domain.Exceptions;

namespace TicketMasala.Web.Middleware;

/// <summary>
/// The single place an exception becomes an HTTP status and an API error code.
///
/// Two things read this: <see cref="GlobalExceptionHandler"/>, which is the
/// `IExceptionHandler` registered in DI, and <c>HomeController.Error</c>, which is
/// what <c>UseExceptionHandler("/Home/Error")</c> re-executes. Splitting the table
/// across both is how they drifted in the first place — the API handler knew about
/// <see cref="DomainRuleException"/> while the page handler knew about neither, and
/// whichever one actually runs decided what a client saw.
/// </summary>
public static class ApiErrorMapping
{
    /// <summary>True when the caller asked for JSON, i.e. an API request.</summary>
    public static bool WantsJson(HttpRequest request)
    {
        if (request.Path.StartsWithSegments("/api"))
        {
            return true;
        }

        var accept = request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The HTTP status an exception represents.</summary>
    public static int StatusFor(Exception exception) => exception switch
    {
        ArgumentException => StatusCodes.Status400BadRequest,
        KeyNotFoundException => StatusCodes.Status404NotFound,
        UnauthorizedAccessException => StatusCodes.Status401Unauthorized,
        InvalidOperationException => StatusCodes.Status400BadRequest,
        // A rule violation with a well-formed request.
        DomainRuleException => StatusCodes.Status422UnprocessableEntity,
        // The aggregate's own refusal — "cannot transition from Pending to
        // Completed". The request is understood and the caller can fix it by
        // changing state, so this is a conflict, not a server fault (VULN-78).
        DomainException => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status500InternalServerError
    };

    /// <summary>A stable machine-readable code for the response body.</summary>
    public static string CodeFor(Exception exception) => exception switch
    {
        ArgumentException => "VALIDATION_ERROR",
        KeyNotFoundException => "NOT_FOUND",
        UnauthorizedAccessException => "UNAUTHORIZED",
        InvalidOperationException => "INVALID_OPERATION",
        DomainRuleException => "DOMAIN_RULE_VIOLATION",
        DomainException => "DOMAIN_CONFLICT",
        _ => "INTERNAL_ERROR"
    };

    /// <summary>
    /// The client-facing message. Nothing internal escapes: an unmapped exception
    /// gets a generic sentence, never its message or type.
    /// </summary>
    public static string MessageFor(Exception exception) => exception switch
    {
        ArgumentException => exception.Message,
        KeyNotFoundException => exception.Message,
        UnauthorizedAccessException => "Authentication is required to access this resource.",
        InvalidOperationException => exception.Message,
        DomainRuleException => exception.Message,
        DomainException => exception.Message,
        _ => "An unexpected error occurred. Please try again later."
    };
}
