using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Ports;
using TicketMasala.Web.Controllers;
using TicketMasala.Web.Engine.Projects;
using TicketMasala.Web.ViewModels.Projects;
using TicketMasala.Web.ViewModels.Tickets;
using Xunit;

namespace TicketMasala.Tests.Security;

public class ProjectAuthorizationTests
{
    private readonly Mock<IProjectReadService> _projectReadService = new();
    private readonly Mock<IProjectWorkflowService> _projectWorkflowService = new();
    private readonly Mock<IAIGenerationPort> _aiPort = new();
    private readonly Mock<ILogger<ProjectsController>> _logger = new();

    private ProjectsController CreateController(string userId, string role)
    {
        var controller = new ProjectsController(
            _projectReadService.Object,
            _projectWorkflowService.Object,
            _aiPort.Object,
            _logger.Object);

        var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Role, role)
        }, "mock"));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };

        return controller;
    }

    private static ProjectTicketViewModel MakeProject(Guid id, string customerId) => new()
    {
        ProjectDetails = new ProjectViewModel
        {
            Guid = id,
            Name = "Confidential Project",
            Description = "Internal rollout",
            CustomerId = customerId
        },
        Tasks = new List<TicketViewModel>()
    };

    [Fact]
    public async Task Details_ReturnsForbid_WhenCustomerRequestsAnotherCustomersProject()
    {
        var projectId = Guid.NewGuid();
        _projectReadService.Setup(s => s.GetProjectDetailsAsync(projectId))
            .ReturnsAsync(MakeProject(projectId, "customer-b"));

        var controller = CreateController("customer-a", Constants.RoleCustomer);

        var result = await controller.Details(projectId);

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task Details_ReturnsView_WhenCustomerRequestsOwnProject()
    {
        var projectId = Guid.NewGuid();
        _projectReadService.Setup(s => s.GetProjectDetailsAsync(projectId))
            .ReturnsAsync(MakeProject(projectId, "customer-a"));

        var controller = CreateController("customer-a", Constants.RoleCustomer);

        var result = await controller.Details(projectId);

        Assert.IsType<ViewResult>(result);
    }

    [Fact]
    public async Task GenerateAiRoadmap_ReturnsForbid_WhenCustomerRequestsAnotherCustomersProject()
    {
        var projectId = Guid.NewGuid();
        _projectReadService.Setup(s => s.GetProjectDetailsAsync(projectId))
            .ReturnsAsync(MakeProject(projectId, "customer-b"));

        var controller = CreateController("customer-a", Constants.RoleCustomer);

        var result = await controller.GenerateAiRoadmap(projectId);

        Assert.IsType<ForbidResult>(result);
        _aiPort.Verify(a => a.CompleteAsync(It.IsAny<AICompletionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GenerateAiRoadmap_AllowsEmployeeForAnyProject()
    {
        var projectId = Guid.NewGuid();
        _projectReadService.Setup(s => s.GetProjectDetailsAsync(projectId))
            .ReturnsAsync(MakeProject(projectId, "customer-b"));
        _aiPort.Setup(a => a.CompleteAsync(It.IsAny<AICompletionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AICompletion { Text = "Phase 1" });

        var controller = CreateController("employee-1", Constants.RoleEmployee);

        var result = await controller.GenerateAiRoadmap(projectId);

        Assert.IsType<JsonResult>(result);
    }

    [Fact]
    public void EditActions_RequireStaffRole()
    {
        var editMethods = typeof(ProjectsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(ProjectsController.Edit))
            .ToList();

        Assert.Equal(2, editMethods.Count);
        foreach (var method in editMethods)
        {
            var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Contains(Constants.RoleEmployee, authorize!.Roles);
            Assert.Contains(Constants.RoleAdmin, authorize.Roles);
            Assert.DoesNotContain(Constants.RoleCustomer, authorize.Roles);
        }
    }
}
