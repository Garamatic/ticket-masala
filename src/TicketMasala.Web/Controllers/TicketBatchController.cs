using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;
using TicketMasala.Web.Abstractions;
using TicketMasala.Web.Engine.GERDA.Tickets;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using TicketMasala.Web.ViewModels.Tickets;
using TicketMasala.Web.Security;

namespace TicketMasala.Web.Controllers;

[Authorize]
public class TicketBatchController : Controller
{
    private readonly ITicketBatchService _ticketBatchService;
    private readonly ITicketReadService _ticketReadService;
    private readonly ITicketLifecycle _ticketLifecycle;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<TicketBatchController> _logger;
    private readonly ISystemClock _clock;

    public TicketBatchController(
        ITicketBatchService ticketBatchService,
        ITicketReadService ticketReadService,
        ITicketLifecycle ticketLifecycle,
        IHttpContextAccessor httpContextAccessor,
        ILogger<TicketBatchController> logger,
        ISystemClock clock)
    {
        _ticketBatchService = ticketBatchService;
        _ticketReadService = ticketReadService;
        _ticketLifecycle = ticketLifecycle;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _clock = clock;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = Constants.RoleEmployee + "," + Constants.RoleAdmin)]
    public async Task<IActionResult> BatchAssign(List<Guid> ticketIds, string agentId)
    {
        if (ticketIds != null && ticketIds.Any() && !string.IsNullOrEmpty(agentId))
        {
            await _ticketBatchService.BatchAssignToAgentAsync(ticketIds, agentId);
            TempData["Success"] = $"{ticketIds.Count} ticket(s) assigned successfully.";
        }
        return RedirectToAction("Index", "TicketSearch");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = Constants.RoleEmployee + "," + Constants.RoleAdmin)]
    public async Task<IActionResult> BatchStatus(List<Guid> ticketIds, Status status)
    {
        if (ticketIds != null && ticketIds.Any())
        {
            await _ticketBatchService.BatchUpdateStatusAsync(ticketIds, status);
            TempData["Success"] = $"{ticketIds.Count} ticket(s) updated successfully.";
        }
        return RedirectToAction("Index", "TicketSearch");
    }

    [HttpGet]
    public async Task<IActionResult> ExportTickets(TicketSearchViewModel searchModel)
    {
        try
        {
            var userId = _httpContextAccessor.HttpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var isCustomer = User.IsInRole(Constants.RoleCustomer);

            if (isCustomer && !string.IsNullOrEmpty(userId))
            {
                searchModel.CustomerId = userId;
            }

            var result = await _ticketReadService.SearchTicketsAsync(searchModel);

            var csv = new System.Text.StringBuilder();
            csv.AppendLine("Guid,Description,Status,Customer,Responsible,CreationDate,CompletionTarget");

            foreach (var ticket in result.Results)
            {
                var customerName = ticket.Customer != null ? $"{ticket.Customer.FirstName} {ticket.Customer.LastName}" : "Unknown";
                var responsibleName = ticket.Responsible != null ? $"{ticket.Responsible.FirstName} {ticket.Responsible.LastName}" : "Not Assigned";
                csv.AppendLine($"{ticket.Guid},{CsvCell.Escape(ticket.Description)},{ticket.TicketStatus},{CsvCell.Escape(customerName)},{CsvCell.Escape(responsibleName)},{ticket.CreationDate:yyyy-MM-dd},{ticket.CompletionTarget:yyyy-MM-dd}");
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes(csv.ToString());
            return File(bytes, "text/csv", $"tickets-export-{_clock.UtcNow:yyyyMMdd}.csv");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error exporting tickets");
            TempData["Error"] = "Failed to export tickets.";
            return RedirectToAction("Index", "TicketSearch");
        }
    }

    [HttpGet]
    [Authorize(Roles = Constants.RoleEmployee + "," + Constants.RoleAdmin)]
    public async Task<IActionResult> LogTime(Guid id)
    {
        var ticket = await _ticketReadService.GetTicketForEditAsync(id);
        if (ticket == null)
            return NotFound();

        ViewBag.TicketGuid = id;
        ViewBag.TicketDescription = ticket.Description;

        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = Constants.RoleEmployee + "," + Constants.RoleAdmin)]
    public async Task<IActionResult> LogTime(Guid id, double hours, DateTime date, string description)
    {
        if (hours <= 0 || hours > 24)
        {
            ModelState.AddModelError("hours", "Hours must be between 0.1 and 24");
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            ModelState.AddModelError("description", "Description is required");
        }

        if (!ModelState.IsValid)
        {
            var ticket = await _ticketReadService.GetTicketForEditAsync(id);
            ViewBag.TicketGuid = id;
            ViewBag.TicketDescription = ticket?.Description;
            return View();
        }

        var userId = _httpContextAccessor.HttpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        try
        {
            var logResult = await _ticketLifecycle.ExecuteAsync(
                new LogTimeCommand(id, hours, date, description),
                new TicketContext(userId));

            if (!logResult.Success)
            {
                _logger.LogWarning("LogTime failed for ticket {TicketId}: {Error}", id, logResult.ErrorMessage);
                TempData["Error"] = logResult.ErrorMessage ?? "Failed to log time. Please try again.";
                return RedirectToAction("Detail", "Ticket", new { id });
            }
            TempData["Success"] = $"Successfully logged {hours} hours on this ticket.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error logging time for ticket {TicketId}", id);
            TempData["Error"] = "Failed to log time. Please try again.";
        }

        return RedirectToAction("Detail", "Ticket", new { id });
    }
}
