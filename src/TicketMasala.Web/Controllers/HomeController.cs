using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TicketMasala.Web.Configuration;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.GERDA.Tickets;
using TicketMasala.Web.Middleware;
using TicketMasala.Web.ViewModels.Shared;

namespace TicketMasala.Web.Controllers;

public class HomeController : Controller
{
    private readonly ILogger<HomeController> _logger;
    private readonly ITicketReadService _ticketReadService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly MasalaOptions _options;

    public HomeController(
        ILogger<HomeController> logger,
        ITicketReadService ticketReadService,
        IHttpContextAccessor httpContextAccessor,
        IOptions<MasalaOptions> options)
    {
        _logger = logger;
        _ticketReadService = ticketReadService;
        _httpContextAccessor = httpContextAccessor;
        _options = options.Value;
    }

    [Authorize]
    public IActionResult AgentChat(Guid? ticketId = null)
    {
        ViewBag.TicketId = ticketId;
        ViewBag.FastModel = _options.Gerda.OpenAiModelFast;
        ViewBag.QualityModel = _options.Gerda.OpenAiModel;
        return View();
    }

    [AllowAnonymous]
    public async Task<IActionResult> Index()
    {
        // If user is authenticated, fetch dynamic stats
        if (User.Identity?.IsAuthenticated != true)
        {
            return RedirectToPage("/Account/Login", new { area = "Identity" });
        }

        try
        {
            var userId = _httpContextAccessor.HttpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var isCustomer = User.IsInRole(TicketMasala.Domain.Common.Constants.RoleCustomer);

            var stats = await _ticketReadService.GetDashboardStatsAsync(userId, isCustomer);
            ViewBag.ProjectCount = stats.ProjectCount;
            ViewBag.ActiveTicketCount = stats.ActiveTicketCount;
            ViewBag.PendingTaskCount = stats.PendingTaskCount;
            ViewBag.CompletionRate = stats.CompletionRate;
            ViewBag.NewProjectsThisWeek = stats.NewProjectsThisWeek;
            ViewBag.CompletedToday = stats.CompletedToday;
            ViewBag.DueSoon = stats.DueSoon;
            ViewBag.HighRiskCount = stats.HighRiskCount;
            ViewBag.SentimentWarningCount = stats.SentimentWarningCount;

            // Fetch Recent Activity
            ViewBag.RecentActivity = await _ticketReadService.GetRecentActivityAsync(userId, 3);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch dashboard stats");
            // Fallback to defaults
            ViewBag.ProjectCount = 0;
            ViewBag.ActiveTicketCount = 0;
            ViewBag.PendingTaskCount = 0;
            ViewBag.CompletionRate = 0;
            ViewBag.RecentActivity = new List<TicketMasala.Web.ViewModels.Tickets.TicketViewModel>();
        }

        return View();
    }

    [AllowAnonymous]
    public IActionResult Demo()
    {
        return View();
    }

    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        // This action is what `UseExceptionHandler("/Home/Error")` re-executes, so
        // it — not the registered IExceptionHandler — is what an exception
        // actually reaches. It previously knew only about three exception types
        // and always produced an HTML page, so an API caller got HTML with a 500
        // and a domain refusal ("cannot transition from Pending") was reported as
        // a server fault (VULN-78).
        //
        // The mapping now lives in one table, ApiErrorMapping, which both this and
        // the IExceptionHandler read. Same input, same answer, whichever runs.
        var exceptionHandlerPathFeature =
            HttpContext.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
        var exception = exceptionHandlerPathFeature?.Error;

        var statusCode = exception is null ? 500 : ApiErrorMapping.StatusFor(exception);
        var errorMessage = exception is null
            ? "An unexpected error occurred."
            : ApiErrorMapping.MessageFor(exception);

        // A client error is not an unhandled fault. Logging it at Error paged
        // somebody for a caller's mistake and buried the ones that mattered.
        if (exception is not null)
        {
            if (statusCode >= StatusCodes.Status500InternalServerError)
            {
                _logger.LogError(exception, "Unhandled exception encountered");
            }
            else
            {
                _logger.LogWarning(
                    "Request refused by {ExceptionType}: {Message}",
                    exception.GetType().Name, exception.Message);
            }
        }

        Response.StatusCode = statusCode;

        if (ApiErrorMapping.WantsJson(Request))
        {
            return StatusCode(statusCode, new
            {
                error = ApiErrorMapping.CodeFor(exception ?? new InvalidOperationException()),
                message = errorMessage,
                correlationId = HttpContext.Items[CorrelationIdMiddleware.ContextKey]?.ToString()
                    ?? Activity.Current?.Id ?? HttpContext.TraceIdentifier
            });
        }

        var viewModel = new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier,
        };

        ViewData["ErrorMessage"] = errorMessage;
        ViewData["StatusCode"] = statusCode;

        return View(viewModel);
    }
}

