using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using TicketMasala.Domain.Common;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.GERDA;
using TicketMasala.Web.Engine.GERDA.Tickets;
using TicketMasala.Web.Engine.GERDA.Tickets.Lifecycle;
using TicketMasala.Web.Engine.Projects;
using TicketMasala.Web.ViewModels.Portal;
using TicketMasala.Web.ViewModels.Tickets;

namespace TicketMasala.Web.Controllers;

[Authorize(Roles = Constants.RoleCustomer)]
public class PortalController : Controller
{
    private readonly ITicketLifecycle _ticketLifecycle;
    private readonly ITicketReadService _ticketReadService;
    private readonly IGerda _gerda;
    private readonly ILogger<PortalController> _logger;

    public PortalController(
        ITicketLifecycle ticketLifecycle,
        ITicketReadService ticketReadService,
        IGerda gerda,
        ILogger<PortalController> logger)
    {
        _ticketLifecycle = ticketLifecycle;
        _ticketReadService = ticketReadService;
        _gerda = gerda;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        // Show recent tickets for this customer
        var searchModel = new TicketSearchViewModel
        {
            CustomerId = userId,
            Page = 1,
            PageSize = 10
        };

        var result = await _ticketReadService.SearchTicketsAsync(searchModel);

        return View(result);
    }

    [HttpGet]
    public async Task<IActionResult> CreateTicket()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var model = new InternalCreateTicketViewModel
        {
            Projects = await GetCustomerProjectsSelectList(userId!)
        };

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateTicket(InternalCreateTicketViewModel model)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (model.ProjectGuid.HasValue && model.ProjectGuid != Guid.Empty
            && !(await GetCustomerProjectsSelectList(userId!)).Any(p => p.Value == model.ProjectGuid.Value.ToString()))
        {
            ModelState.AddModelError(nameof(model.ProjectGuid), "Unknown project");
        }

        if (!ModelState.IsValid)
        {
            model.Projects = await GetCustomerProjectsSelectList(userId!);
            return View(model);
        }

        try
        {
            // Create ticket - Customer is implicitly the Creator and CustomerId
            var fullDescription = $"subject: {model.Title}\n\n{model.Description}";

            var result = await _ticketLifecycle.ExecuteAsync(
                new CreateTicketCommand(fullDescription, userId!, null, model.ProjectGuid, null),
                new TicketContext(userId!));

            if (!result.Success)
            {
                _logger.LogError("Portal ticket creation failed: {Error}", result.ErrorMessage);
                ModelState.AddModelError("", result.ErrorMessage ?? "An error occurred while creating the ticket. Please try again.");
                model.Projects = await GetCustomerProjectsSelectList(userId!);
                return View(model);
            }

            var ticket = result.Ticket!;

            // Trigger GERDA processing
            _logger.LogInformation("Processing customer portal ticket {TicketGuid} with GERDA AI", ticket.Guid);
            await _gerda.ProcessAsync(ticket.Guid);

            TempData["Success"] = "Ticket created successfully!";
            return RedirectToAction(nameof(Index));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating ticket from portal");
            ModelState.AddModelError("", "An error occurred while creating the ticket. Please try again.");
            model.Projects = await GetCustomerProjectsSelectList(userId!);
            return View(model);
        }
    }

    private async Task<IEnumerable<SelectListItem>> GetCustomerProjectsSelectList(string userId)
    {
        return await _ticketReadService.GetCustomerProjectSelectListAsync(userId);
    }
}
