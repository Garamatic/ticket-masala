using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using TicketMasala.Web.Middleware;
using TicketMasala.Web.ViewModels.Api;
using Xunit;

namespace TicketMasala.Tests.Middleware;

public class GlobalExceptionHandlerTests
{
    [Theory]
    [MemberData(nameof(ExceptionTestData))]
    public async Task TryHandleAsync_Should_Return_Consistent_Error_Response(Exception exception, string expectedError, int expectedStatusCode)
    {
        // Arrange
        var logger = Mock.Of<ILogger<GlobalExceptionHandler>>();
        var handler = new GlobalExceptionHandler(logger);
        var correlationId = Guid.NewGuid().ToString();
        var context = CreateHttpContext(correlationId);

        // Act
        var result = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedStatusCode, context.Response.StatusCode);

        var responseBody = GetResponseBody(context);
        var errorResponse = JsonSerializer.Deserialize<ApiErrorResponse>(responseBody, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        Assert.NotNull(errorResponse);
        Assert.Equal(expectedError, errorResponse.Error);
        Assert.Equal(correlationId, errorResponse.CorrelationId);

        if (expectedError == "INTERNAL_ERROR")
        {
            Assert.Equal("An unexpected error occurred. Please try again later.", errorResponse.Message);
        }
        else if (expectedError == "UNAUTHORIZED")
        {
            Assert.Equal("Authentication is required to access this resource.", errorResponse.Message);
        }
        else
        {
            Assert.Equal(exception.Message, errorResponse.Message);
        }
    }

    public static IEnumerable<object[]> ExceptionTestData =>
        new List<object[]>
        {
            new object[] { new ArgumentException("Validation failed"), "VALIDATION_ERROR", 400 },
            new object[] { new KeyNotFoundException("Item not found"), "NOT_FOUND", 404 },
            new object[] { new UnauthorizedAccessException("Access denied"), "UNAUTHORIZED", 401 },
            new object[] { new InvalidOperationException("Invalid state"), "INVALID_OPERATION", 400 },
            // The aggregate throws DomainException when a transition is not
            // allowed. Before this arm existed it fell through to INTERNAL_ERROR
            // and HTTP 500, so "cannot transition from Pending to Completed" — a
            // client's mistake, in a request the caller can fix — told the caller
            // the server had broken, and the agent's retry policy dutifully
            // retried it (VULN-78).
            new object[]
            {
                new TicketMasala.Domain.Exceptions.DomainException(
                    "Cannot transition ticket from Pending to Completed."),
                "DOMAIN_CONFLICT",
                409
            },
            new object[] { new Exception("Crash"), "INTERNAL_ERROR", 500 }
        };

    [Fact]
    public async Task TryHandleAsync_Domain_Refusal_Is_Logged_As_A_Warning()
    {
        // A refused transition is not an unhandled exception. Logging it at Error
        // paged somebody for a client mistake and buried the faults that mattered.
        var logger = new Mock<ILogger<GlobalExceptionHandler>>();
        var handler = new GlobalExceptionHandler(logger.Object);
        var context = CreateHttpContext("cid");

        await handler.TryHandleAsync(
            context,
            new TicketMasala.Domain.Exceptions.DomainException("Cannot transition ticket from Pending to Completed."),
            CancellationToken.None);

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        logger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    private HttpContext CreateHttpContext(string? correlationId)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        if (correlationId != null)
        {
            context.Items[CorrelationIdMiddleware.ContextKey] = correlationId;
        }

        return context;
    }

    private string GetResponseBody(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body);
        return reader.ReadToEnd();
    }
}
