using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Data;
using TicketMasala.Domain.Entities;
using TicketMasala.Tests.IntegrationTests;
using TicketMasala.Web.Engine.GERDA.Configuration;
using Xunit;
using PageHelpers = TicketMasala.Tests.IntegrationTests.TestHelpers;

namespace TicketMasala.Tests.Security;

/// <summary>
/// VULN-81: being signed in is not permission to act on somebody else's ticket.
///
/// The ticket API and the workflow controllers carried a bare <c>[Authorize]</c>,
/// so any customer account could read, resolve (with a billable amount), review and
/// reassign tickets belonging to another customer. These tests go through the real
/// HTTP pipeline and assert on the stored row, not only on the status code: a
/// redirect looks the same whether the write happened or not.
/// </summary>
public class TicketObjectAuthorizationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Attacker = "81000000-0000-0000-0000-00000000000a";
    private const string Victim = "81000000-0000-0000-0000-00000000000b";
    private const string Staff = "81000000-0000-0000-0000-00000000000c";

    private readonly CustomWebApplicationFactory _factory;

    public TicketObjectAuthorizationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        WithDb(db =>
        {
            AddUser(db, new ApplicationUser { Id = Attacker, FirstName = "Mallory", LastName = "Attacker", Phone = "1" });
            AddUser(db, new ApplicationUser { Id = Victim, FirstName = "Alice", LastName = "Victim", Phone = "2" });
            AddUser(db, new Employee
            {
                Id = Staff,
                FirstName = "Sam",
                LastName = "Staff",
                Phone = "3",
                Team = "Support",
                Level = EmployeeType.Support
            });
            db.SaveChanges();
        });
    }

    private static void AddUser(MasalaDbContext db, ApplicationUser user)
    {
        if (db.Users.Any(u => u.Id == user.Id))
            return;

        user.UserName = user.Email = $"{user.Id}@example.test";
        user.NormalizedUserName = user.NormalizedEmail = user.Email.ToUpperInvariant();
        db.Users.Add(user);
    }

    private void WithDb(Action<MasalaDbContext> action)
    {
        using var scope = _factory.Services.CreateScope();
        action(scope.ServiceProvider.GetRequiredService<MasalaDbContext>());
    }

    private Guid VictimTicket(out string marker)
    {
        var id = Guid.NewGuid();
        var text = marker = $"private-{id:N}";
        WithDb(db =>
        {
            db.Tickets.Add(new Ticket
            {
                Guid = id,
                Title = text,
                Description = text,
                CustomerId = Victim,
                TicketStatus = Status.InProgress
            });
            db.SaveChanges();
        });
        return id;
    }

    private Ticket Stored(Guid id)
    {
        Ticket? ticket = null;
        WithDb(db => ticket = db.Tickets.AsNoTracking().Single(t => t.Guid == id));
        return ticket!;
    }

    private List<TicketComment> StoredComments(Guid id)
    {
        List<TicketComment> comments = [];
        WithDb(db => comments = db.TicketComments.AsNoTracking().Where(c => c.TicketId == id).ToList());
        return comments;
    }

    private HttpClient ClientAs(string userId, string role) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "Test";
                options.DefaultChallengeScheme = "Test";
                options.DefaultForbidScheme = "Test";
            })
            .AddScheme<TestAuthOptions, TestAuthHandler>("Test", options =>
            {
                options.Role = role;
                options.NameIdentifier = userId;
            });

            var labels = new Mock<IDomainUiService>();
            labels.Setup(x => x.GetLabel(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string _) => k);
            labels.Setup(x => x.GetIcon(It.IsAny<string>(), It.IsAny<string>())).Returns("bi-box");
            labels.Setup(x => x.GetDomainCssClass(It.IsAny<string>())).Returns("theme-default");
            services.AddSingleton(labels.Object);
        }))
        .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string url, Dictionary<string, string> form, bool htmx = false)
    {
        var page = await client.GetAsync("/Ticket/Create");
        page.EnsureSuccessStatusCode();
        var token = PageHelpers.ExtractAntiforgeryToken(await page.Content.ReadAsStringAsync());
        // Without a token every POST is refused with 400 and the refusals below would
        // pass for the wrong reason.
        Assert.False(string.IsNullOrEmpty(token), "no antiforgery token; the request would not reach the action");
        form["__RequestVerificationToken"] = token!;

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        if (htmx)
            request.Headers.Add("HX-Request", "true");
        return await client.SendAsync(request);
    }

    // --- REST API ---------------------------------------------------------

    [Theory]
    [InlineData("/api/tickets")]
    [InlineData("/api/v1/tickets")]
    [InlineData("/api/v1/workitems")]
    public async Task Customer_cannot_read_another_customers_ticket_through_the_api(string route)
    {
        var id = VictimTicket(out var marker);
        using var client = ClientAs(Attacker, "Customer");

        var single = await client.GetAsync($"{route}/{id}");
        var list = await client.GetAsync(route);

        Assert.DoesNotContain(marker, await single.Content.ReadAsStringAsync());
        Assert.DoesNotContain(marker, await list.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, single.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
    }

    [Fact]
    public async Task Customer_cannot_resolve_and_bill_another_customers_ticket()
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Attacker, "Customer");

        var response = await client.PostAsJsonAsync($"/api/tickets/{id}/resolve",
            new { ResolutionNotes = "billed by a stranger", BillableAmount = 9999m });

        var ticket = Stored(id);
        Assert.Null(ticket.BillableAmount);
        Assert.Equal(Status.InProgress, ticket.TicketStatus);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Customer_cannot_create_a_work_item_in_another_customers_name()
    {
        using var client = ClientAs(Attacker, "Customer");
        var title = $"forged-{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/tickets/create",
            new { Title = title, Description = "x", DomainId = "IT", CustomerId = Victim });

        WithDb(db => Assert.False(db.Tickets.Any(t => t.Title == title || t.Description.Contains(title))));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Staff_can_still_read_and_resolve_through_the_api()
    {
        var id = VictimTicket(out var marker);
        using var client = ClientAs(Staff, "Employee");

        var read = await client.GetAsync($"/api/tickets/{id}");
        var resolve = await client.PostAsJsonAsync($"/api/tickets/{id}/resolve",
            new { ResolutionNotes = "done", BillableAmount = 150m });

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Contains(marker, await read.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
        Assert.Equal(150m, Stored(id).BillableAmount);
    }

    // --- MVC workflow -----------------------------------------------------

    [Fact]
    public async Task Customer_cannot_approve_a_quality_review()
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Attacker, "Customer");

        var response = await PostFormAsync(client, "/TicketWorkflow/SubmitReview", new()
        {
            ["id"] = id.ToString(),
            ["score"] = "5",
            ["feedback"] = "self-approved",
            ["approve"] = "true"
        });

        Assert.Equal(ReviewStatus.None, Stored(id).ReviewStatus);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Customer_cannot_reassign_a_ticket()
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Attacker, "Customer");

        var response = await PostFormAsync(client, "/TicketWorkflow/AssignToRecommended", new()
        {
            ["ticketGuid"] = id.ToString(),
            ["agentId"] = Staff
        });

        Assert.Null(Stored(id).ResponsibleId);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("TicketWorkflow")]
    [InlineData("TicketComments")]
    public async Task Customer_cannot_comment_on_or_request_review_of_another_customers_ticket(string controller)
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Attacker, "Customer");

        var comment = await PostFormAsync(client, $"/{controller}/AddComment", new()
        {
            ["id"] = id.ToString(),
            ["commentBody"] = "from a stranger",
            ["isInternal"] = "false"
        });
        var review = await PostFormAsync(client, $"/{controller}/RequestReview", new() { ["id"] = id.ToString() });

        Assert.Empty(StoredComments(id));
        Assert.Equal(ReviewStatus.None, Stored(id).ReviewStatus);
        Assert.Equal(HttpStatusCode.Forbidden, comment.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, review.StatusCode);
    }

    [Theory]
    [InlineData("TicketWorkflow")]
    [InlineData("TicketComments")]
    public async Task Owner_can_comment_but_not_as_an_internal_note(string controller)
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Victim, "Customer");

        await PostFormAsync(client, $"/{controller}/AddComment", new()
        {
            ["id"] = id.ToString(),
            ["commentBody"] = "my own ticket",
            ["isInternal"] = "true"
        });

        var stored = Assert.Single(StoredComments(id));
        Assert.Equal("my own ticket", stored.Body);
        Assert.False(stored.IsInternal);
    }

    [Theory]
    [InlineData("TicketWorkflow")]
    [InlineData("TicketComments")]
    public async Task Staff_can_still_leave_internal_notes(string controller)
    {
        var id = VictimTicket(out _);
        using var client = ClientAs(Staff, "Employee");

        await PostFormAsync(client, $"/{controller}/AddComment", new()
        {
            ["id"] = id.ToString(),
            ["commentBody"] = "staff only",
            ["isInternal"] = "true"
        });

        Assert.True(Assert.Single(StoredComments(id)).IsInternal);
    }

    [Fact]
    public async Task Owner_does_not_see_internal_notes()
    {
        var id = VictimTicket(out var marker);
        var secret = $"internal-{Guid.NewGuid():N}";
        WithDb(db =>
        {
            db.TicketComments.Add(new TicketComment
            {
                Id = Guid.NewGuid(),
                TicketId = id,
                AuthorId = Staff,
                Body = secret,
                IsInternal = true,
                CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        });
        using var owner = ClientAs(Victim, "Customer");
        using var staff = ClientAs(Staff, "Employee");

        var ownerPage = await (await owner.GetAsync($"/Ticket/Detail/{id}")).Content.ReadAsStringAsync();
        var staffPage = await (await staff.GetAsync($"/Ticket/Detail/{id}")).Content.ReadAsStringAsync();
        var ownerFragment = await (await PostFormAsync(owner, "/TicketWorkflow/AddComment", new()
        {
            ["id"] = id.ToString(),
            ["commentBody"] = "visible reply",
            ["isInternal"] = "false"
        }, htmx: true)).Content.ReadAsStringAsync();

        Assert.Contains(marker, ownerPage);
        Assert.Contains(secret, staffPage);
        Assert.DoesNotContain(secret, ownerPage);
        Assert.Contains("visible reply", ownerFragment);
        Assert.DoesNotContain(secret, ownerFragment);
    }

    // --- The ticket page itself -------------------------------------------

    [Fact]
    public async Task Owner_is_not_shown_internal_attachments_or_staff_workload()
    {
        var id = VictimTicket(out _);
        WithDb(db =>
        {
            db.Documents.Add(Attachment(id, "public-file.pdf", isPublic: true));
            db.Documents.Add(Attachment(id, "internal-file.pdf", isPublic: false));
            db.SaveChanges();
        });
        using var owner = ClientAs(Victim, "Customer");
        using var staff = ClientAs(Staff, "Employee");

        var ownerPage = await (await owner.GetAsync($"/Ticket/Detail/{id}")).Content.ReadAsStringAsync();
        var staffPage = await (await staff.GetAsync($"/Ticket/Detail/{id}")).Content.ReadAsStringAsync();

        Assert.Contains("public-file.pdf", ownerPage);
        Assert.DoesNotContain("internal-file.pdf", ownerPage);
        Assert.DoesNotContain("Recommended Agent", ownerPage);
        Assert.Contains("internal-file.pdf", staffPage);
    }

    private static Document Attachment(Guid ticketId, string name, bool isPublic) => new()
    {
        Id = Guid.NewGuid(),
        TicketId = ticketId,
        FileName = name,
        StoredFileName = name,
        ContentType = "application/pdf",
        FileSize = 10,
        UploadDate = DateTime.UtcNow,
        UploaderId = Staff,
        IsPublic = isPublic
    };

    [Fact]
    public async Task Forms_on_the_ticket_page_post_to_actions_that_exist()
    {
        var id = VictimTicket(out _);
        WithDb(db =>
        {
            db.Documents.Add(Attachment(id, "public-file.pdf", isPublic: true));
            db.SaveChanges();
        });
        using var owner = ClientAs(Victim, "Customer");

        var page = await (await owner.GetAsync($"/Ticket/Detail/{id}")).Content.ReadAsStringAsync();

        foreach (var target in new[]
        {
            "hx-post=\"/TicketWorkflow/AddComment",
            "hx-post=\"/TicketWorkflow/RequestReview",
            "action=\"/TicketAttachments/Upload",
            "href=\"/TicketAttachments/Download/",
            "href=\"/TicketAttachments/Preview/"
        })
        {
            Assert.Contains(target, page);
        }
    }

    // --- Other rows addressed by id ---------------------------------------

    [Fact]
    public async Task A_notification_can_only_be_marked_read_by_its_owner()
    {
        var id = Guid.NewGuid();
        WithDb(db =>
        {
            db.Notifications.Add(new Notification { Id = id, UserId = Victim, Message = "for Alice" });
            db.SaveChanges();
        });
        bool IsRead()
        {
            var read = false;
            WithDb(db => read = db.Notifications.AsNoTracking().Single(n => n.Id == id).IsRead);
            return read;
        }

        using var attacker = ClientAs(Attacker, "Customer");
        await attacker.GetAsync($"/Notification/Read/{id}");
        Assert.False(IsRead());

        using var owner = ClientAs(Victim, "Customer");
        await owner.GetAsync($"/Notification/Read/{id}");
        Assert.True(IsRead());
    }

    [Fact]
    public async Task A_saved_filter_can_only_be_loaded_by_its_owner()
    {
        var id = Guid.NewGuid();
        WithDb(db =>
        {
            db.SavedFilters.Add(new SavedFilter { Id = id, UserId = Victim, Name = "mine", SearchTerm = "secret-term" });
            db.SaveChanges();
        });
        using var attacker = ClientAs(Attacker, "Customer");
        using var owner = ClientAs(Victim, "Customer");

        var stolen = await attacker.GetAsync($"/TicketSearch/LoadFilter/{id}");
        var own = await owner.GetAsync($"/TicketSearch/LoadFilter/{id}");

        Assert.Equal(HttpStatusCode.NotFound, stolen.StatusCode);
        Assert.Contains("secret-term", own.Headers.Location?.OriginalString ?? string.Empty);
    }

    // --- Fields the form hides but the server must not trust (VULN-82) ----

    private Guid ProjectOf(string customerId, string name)
    {
        var id = Guid.NewGuid();
        WithDb(db =>
        {
            db.Projects.Add(new Project
            {
                Guid = id,
                Name = name,
                Description = name,
                Status = Status.InProgress,
                CustomerId = customerId,
                CustomerIds = []
            });
            db.SaveChanges();
        });
        return id;
    }

    [Fact]
    public async Task Customer_edit_changes_only_the_description()
    {
        var id = VictimTicket(out _);
        var project = ProjectOf(Victim, $"own-{id:N}");
        var foreign = ProjectOf(Attacker, $"foreign-{id:N}");
        WithDb(db =>
        {
            db.Tickets.Single(t => t.Guid == id).ProjectGuid = project;
            db.SaveChanges();
        });
        using var owner = ClientAs(Victim, "Customer");

        await PostFormAsync(owner, $"/Ticket/Edit/{id}", new()
        {
            ["Guid"] = id.ToString(),
            ["Description"] = "updated by its owner",
            ["TicketStatus"] = "Completed",
            ["CustomerId"] = Attacker,
            ["ProjectGuid"] = foreign.ToString()
        });

        var ticket = Stored(id);
        Assert.Equal("updated by its owner", ticket.Description);
        Assert.Equal(Status.InProgress, ticket.TicketStatus);
        Assert.Equal(Victim, ticket.CustomerId);
        Assert.Equal(project, ticket.ProjectGuid);
    }

    [Fact]
    public async Task Customer_edit_with_the_fields_the_page_sends_keeps_the_rest()
    {
        var id = VictimTicket(out _);
        using var owner = ClientAs(Victim, "Customer");

        await PostFormAsync(owner, $"/Ticket/Edit/{id}", new()
        {
            ["Guid"] = id.ToString(),
            ["Description"] = "typo fixed"
        });

        var ticket = Stored(id);
        Assert.Equal("typo fixed", ticket.Description);
        Assert.Equal(Victim, ticket.CustomerId);
        Assert.Equal(Status.InProgress, ticket.TicketStatus);
    }

    [Fact]
    public async Task Staff_edit_still_changes_status_and_project()
    {
        var id = VictimTicket(out _);
        var project = ProjectOf(Victim, $"staff-{id:N}");
        using var staff = ClientAs(Staff, "Employee");

        await PostFormAsync(staff, $"/Ticket/Edit/{id}", new()
        {
            ["Guid"] = id.ToString(),
            ["Description"] = "triaged",
            ["TicketStatus"] = "Completed",
            ["CustomerId"] = Victim,
            ["ProjectGuid"] = project.ToString()
        });

        var ticket = Stored(id);
        Assert.Equal(Status.Completed, ticket.TicketStatus);
        Assert.Equal(project, ticket.ProjectGuid);
    }

    [Fact]
    public async Task Customer_create_page_lists_only_their_own_projects_and_no_staff()
    {
        var tag = Guid.NewGuid().ToString("N");
        ProjectOf(Attacker, $"mine-{tag}");
        var foreign = ProjectOf(Victim, $"theirs-{tag}");
        using var client = ClientAs(Attacker, "Customer");

        var page = await (await client.GetAsync($"/Ticket/Create?projectGuid={foreign}")).Content.ReadAsStringAsync();

        Assert.Contains($"mine-{tag}", page);
        Assert.DoesNotContain($"theirs-{tag}", page);
        Assert.DoesNotContain("Sam Staff", page);
    }

    [Theory]
    [InlineData("/Ticket/Create")]
    [InlineData("/Portal/CreateTicket")]
    public async Task Customer_cannot_file_a_ticket_into_another_customers_project(string url)
    {
        var tag = $"planted-{Guid.NewGuid():N}";
        var foreign = ProjectOf(Victim, $"theirs-{tag}");
        using var client = ClientAs(Attacker, "Customer");

        await PostFormAsync(client, url, new()
        {
            ["Title"] = tag,
            ["Description"] = tag,
            ["ProjectGuid"] = foreign.ToString()
        });

        WithDb(db => Assert.False(db.Tickets.Any(t => t.ProjectGuid == foreign)));
    }

    [Theory]
    [InlineData("/Ticket/Create")]
    [InlineData("/Portal/CreateTicket")]
    public async Task Customer_can_file_a_ticket_into_their_own_project_but_not_pick_the_assignee(string url)
    {
        var tag = $"own-{Guid.NewGuid():N}";
        var own = ProjectOf(Attacker, tag);
        using var client = ClientAs(Attacker, "Customer");

        await PostFormAsync(client, url, new()
        {
            ["Title"] = tag,
            ["Description"] = tag,
            ["ProjectGuid"] = own.ToString(),
            ["ResponsibleId"] = Staff
        });

        WithDb(db =>
        {
            var ticket = Assert.Single(db.Tickets.Where(t => t.ProjectGuid == own).ToList());
            Assert.Equal(Attacker, ticket.CustomerId);
            Assert.Null(ticket.ResponsibleId);
        });
    }
}
