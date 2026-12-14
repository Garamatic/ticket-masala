using TicketMasala.Domain.Exceptions;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using Xunit;

namespace TicketMasala.Tests.Engine;

/// <summary>
/// A failed lifecycle command has to carry the exception it failed with.
///
/// It used to carry only `ErrorMessage`, so the API layer could not tell a domain
/// refusal from an internal fault and answered 500 for both — which is how
/// "cannot transition from Pending to Completed" reached a caller as a server
/// error, and why a retry policy would treat it as worth retrying (VULN-78).
/// </summary>
public class TicketResultTests
{
    [Fact]
    public void Fail_With_Exception_Preserves_The_Type()
    {
        var exception = new DomainException("Cannot transition ticket from Pending to Completed.");

        var result = TicketResult.Fail(exception);

        Assert.False(result.Success);
        Assert.Same(exception, result.Error);
        Assert.Equal(exception.Message, result.ErrorMessage);
    }

    [Fact]
    public void Fail_With_Message_Carries_No_Exception()
    {
        // A message-only failure has nothing to classify; the caller must fall
        // back to its own rules rather than invent a type.
        var result = TicketResult.Fail("something happened");

        Assert.False(result.Success);
        Assert.Null(result.Error);
        Assert.Equal("something happened", result.ErrorMessage);
    }
}
