using TicketMasala.Web.Engine.Projects;
using TicketMasala.Web.Facades;
using TicketMasala.Web.ViewModels.Tickets;

namespace TicketMasala.Web.Engine.GERDA.Tickets;

/// <summary>
/// Service for ticket create view operations.
/// Single responsibility: Create view concerns only.
/// </summary>
public interface ITicketCreateService
{
    /// <summary>
    /// Gets the context needed for the ticket creation view.
    /// </summary>
    /// <remarks>
    /// Note: CancellationToken is accepted for API consistency but not yet propagated
    /// to underlying services (planned for future enhancement).
    /// </remarks>
    Task<TicketCreateContext> GetCreateContextAsync(
        bool isCustomer,
        string? preselectedCustomerId = null,
        Guid? projectGuid = null,
        CancellationToken cancellationToken = default);
}

public class TicketCreateService : ITicketCreateService
{
    private readonly ITicketReadService _ticketReadService;
    private readonly IProjectReadService _projectReadService;

    public TicketCreateService(
        ITicketReadService ticketReadService,
        IProjectReadService projectReadService)
    {
        _ticketReadService = ticketReadService;
        _projectReadService = projectReadService;
    }

    public async Task<TicketCreateContext> GetCreateContextAsync(
        bool isCustomer,
        string? preselectedCustomerId = null,
        Guid? projectGuid = null,
        CancellationToken cancellationToken = default)
    {
        // Note: cancellationToken is not yet propagated to underlying services
        // (ITicketReadService and IProjectReadService need CancellationToken support)
        var context = new TicketCreateContext
        {
            IsCustomer = isCustomer,
            // Customers pick neither the assignee nor from other customers' projects.
            Employees = isCustomer
                ? []
                : await _ticketReadService.GetEmployeeSelectListAsync().ConfigureAwait(false),
            Projects = isCustomer
                ? await _ticketReadService.GetCustomerProjectSelectListAsync(preselectedCustomerId ?? string.Empty).ConfigureAwait(false)
                : await _ticketReadService.GetProjectSelectListAsync().ConfigureAwait(false)
        };

        if (isCustomer && !context.Projects.Any(p => p.Value == projectGuid?.ToString()))
        {
            projectGuid = null;
        }

        if (projectGuid.HasValue)
        {
            var project = await _projectReadService.GetProjectDetailsAsync(projectGuid.Value).ConfigureAwait(false);
            if (project != null && project.ProjectDetails != null)
            {
                context.PreselectedProjectId = project.ProjectDetails.Guid;
                if (!isCustomer && !string.IsNullOrEmpty(project.ProjectDetails.CustomerId))
                {
                    preselectedCustomerId = project.ProjectDetails.CustomerId;
                }
            }
        }

        if (!isCustomer)
        {
            context.Customers = await _ticketReadService.GetCustomerSelectListAsync().ConfigureAwait(false);
            context.PreselectedCustomerId = preselectedCustomerId;
        }
        else
        {
            context.PreselectedCustomerId = preselectedCustomerId;
        }

        // Note: Domain configuration is set by the caller using IDomainConfigurationService
        // This keeps the service focused on data fetching only

        return context;
    }
}
