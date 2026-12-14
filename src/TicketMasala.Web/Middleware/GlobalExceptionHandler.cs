using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using TicketMasala.Web.ViewModels.Api;

namespace TicketMasala.Web.Middleware;

/// <summary>
/// Global exception handler that provides consistent error responses across the API.
/// </summary>
public class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Attempts to handle the exception and return an appropriate error response.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <param name="exception">The exception that occurred.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the exception was handled, false otherwise.</returns>
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        // Get correlation ID from context
        var correlationId = httpContext.Items[CorrelationIdMiddleware.ContextKey]?.ToString();

        // Log at the level the mapping justifies. A domain rule refusing a request
        // is not an unhandled fault: logging it as one paged somebody for a client
        // mistake and buried the errors that mattered (VULN-78).
        if (GetStatusCode(exception) >= StatusCodes.Status500InternalServerError)
        {
            _logger.LogError(exception,
                "Unhandled exception occurred. CorrelationId: {CorrelationId}",
                correlationId);
        }
        else
        {
            _logger.LogWarning(
                "Request refused by {ExceptionType}: {Message}. CorrelationId: {CorrelationId}",
                exception.GetType().Name, exception.Message, correlationId);
        }

        // Map exception to error response
        var errorResponse = MapExceptionToErrorResponse(exception, correlationId);

        // Set response status code and content type
        httpContext.Response.StatusCode = GetStatusCode(exception);
        httpContext.Response.ContentType = "application/json";

        // Serialize and write response
        var json = JsonSerializer.Serialize(errorResponse, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await httpContext.Response.WriteAsync(json, cancellationToken);

        return true;
    }

    /// <summary>
    /// Maps an exception to an ApiErrorResponse.
    /// </summary>
    private static ApiErrorResponse MapExceptionToErrorResponse(Exception exception, string? correlationId)
    {
        return new ApiErrorResponse
        {
            Error = ApiErrorMapping.CodeFor(exception),
            Message = ApiErrorMapping.MessageFor(exception),
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// Determines the appropriate HTTP status code for an exception.
    /// </summary>
    private static int GetStatusCode(Exception exception) => ApiErrorMapping.StatusFor(exception);
}
