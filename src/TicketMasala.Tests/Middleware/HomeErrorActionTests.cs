using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TicketMasala.Domain.Exceptions;
using TicketMasala.Web.Configuration;
using TicketMasala.Web.Controllers;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.GERDA.Tickets;
using Xunit;

namespace TicketMasala.Tests.Middleware;

/// <summary>
/// `UseExceptionHandler("/Home/Error")` re-executes the page, so this action — not
/// the registered `IExceptionHandler` — is what an exception actually reaches.
/// Before these tests it knew three exception types and always answered HTML: an
/// API caller got an HTML 500, and a domain refusal ("cannot transition from
/// Pending to Completed") was reported to the caller as a server fault they could
/// do nothing about (VULN-78).
/// </summary>
public class HomeErrorActionTests
{
    private static HomeController Build(DefaultHttpContext context)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(context);

        var controller = new HomeController(
            Mock.Of<ILogger<HomeController>>(),
            Mock.Of<ITicketReadService>(),
            accessor.Object,
            Options.Create(new MasalaOptions()));

        // `Controller.Response` and `Request` come from ControllerContext, which a
        // unit test has to supply; the accessor alone is not enough.
        controller.ControllerContext = new ControllerContext { HttpContext = context };

        return controller;
    }

    private static DefaultHttpContext ApiContextWith(Exception? exception)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/work-items/ignored/resolve";
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = new MemoryStream();

        if (exception is not null)
        {
            var feature = new ExceptionHandlerFeature { Error = exception, Path = context.Request.Path };
            context.Features.Set<IExceptionHandlerPathFeature>(feature);
        }

        return context;
    }

    [Fact]
    public void DomainRefusal_IsAnsweredAs_409_Json_Not_500_Html()
    {
        var context = ApiContextWith(new DomainException(
            "Cannot transition ticket from Pending to Completed. Valid transitions from Pending are: Assigned, Cancelled, InProgress"));

        var result = Build(context).Error();

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, status.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
    }

    [Fact]
    public void DomainRuleViolation_IsAnsweredAs_422()
    {
        var context = ApiContextWith(new DomainRuleException("Amount must be positive."));

        var result = Build(context).Error();

        Assert.Equal(
            StatusCodes.Status422UnprocessableEntity,
            Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public void UnmappedException_Stays_500_And_Leaks_Nothing()
    {
        var context = ApiContextWith(new InvalidProgramException("connection string password=hunter2"));

        var result = Build(context).Error();

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, status.StatusCode);

        var body = System.Text.Json.JsonSerializer.Serialize(status.Value);
        Assert.DoesNotContain("hunter2", body);
        Assert.DoesNotContain("InvalidProgram", body);
    }

    [Fact]
    public void BrowserRequest_Still_Gets_The_Html_Page()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/Ticket/Details/1";
        context.Request.Headers.Accept = "text/html";
        context.Features.Set<IExceptionHandlerPathFeature>(
            new ExceptionHandlerFeature { Error = new InvalidOperationException("nope"), Path = context.Request.Path });

        var result = Build(context).Error();

        // A page request must not start answering JSON.
        Assert.IsType<ViewResult>(result);
    }
}
