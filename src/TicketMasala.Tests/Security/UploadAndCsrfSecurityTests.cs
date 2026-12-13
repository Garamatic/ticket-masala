using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Data;
using TicketMasala.Domain.Entities;
using TicketMasala.Web.Abstractions;
using TicketMasala.Web.Controllers;
using TicketMasala.Web.Data;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Utilities;
using TicketMasala.Web.ViewModels.Portal;
using Xunit;

namespace TicketMasala.Tests.Security;

public class UploadAndCsrfSecurityTests
{
    [Theory]
    [InlineData("payload.html")]
    [InlineData("xss.svg")]
    [InlineData("script.js")]
    [InlineData("malware.exe")]
    [InlineData("../../etc/passwd")]
    [InlineData("noextension")]
    public void SafeFileUpload_RejectsDisallowedExtensions(string fileName)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("data"));
        var file = new FormFile(stream, 0, stream.Length, "file", fileName);

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("photo.png")]
    [InlineData("invoice.pdf")]
    [InlineData("notes.txt")]
    [InlineData("report.docx")]
    public void SafeFileUpload_AcceptsAllowedExtensions(string fileName)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("data"));
        var file = new FormFile(stream, 0, stream.Length, "file", fileName);

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.Null(error);
    }

    [Fact]
    public void SafeFileUpload_RejectsOversizedFile()
    {
        var elevenMb = 11L * 1024 * 1024;
        var file = new FormFile(Stream.Null, 0, elevenMb, "file", "large.pdf");

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
        Assert.Contains("10 MB", error);
    }

    [Fact]
    public void PortalSubmissionViewModel_AttachmentHasSafeFileUploadAttribute()
    {
        var prop = typeof(PortalSubmissionViewModel).GetProperty(nameof(PortalSubmissionViewModel.Attachment));
        Assert.NotNull(prop);
        var attr = prop!.GetCustomAttribute<SafeFileUploadAttribute>();
        Assert.NotNull(attr);
    }

    [Fact]
    public async Task TicketAttachmentsController_Upload_RejectsHtmlFile()
    {
        var options = new DbContextOptionsBuilder<MasalaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new MasalaDbContext(options);

        var ticket = new Ticket
        {
            Guid = Guid.NewGuid(),
            Title = "Test",
            Description = "Desc",
            CustomerId = "cust-1"
        };
        context.Tickets.Add(ticket);
        await context.SaveChangesAsync();

        var storage = new Mock<IFileStorageService>();
        var controller = new TicketAttachmentsController(
            storage.Object,
            context,
            Mock.Of<ILogger<TicketAttachmentsController>>(),
            Mock.Of<ISystemClock>());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "cust-1"),
                    new Claim(ClaimTypes.Role, Constants.RoleCustomer)
                }, "mock"))
            }
        };
        controller.TempData = new TempDataDictionary(new DefaultHttpContext(), Mock.Of<ITempDataProvider>());

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("<script>alert(1)</script>"));
        var file = new FormFile(stream, 0, stream.Length, "file", "xss.html")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/html"
        };

        var result = await controller.Upload(ticket.Guid, file, true);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Contains("not allowed", controller.TempData["Error"]?.ToString());
        storage.Verify(s => s.StoreFileAsync(It.IsAny<Stream>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TicketAttachmentsController_Preview_ForcesDownloadForHtmlContentType()
    {
        var options = new DbContextOptionsBuilder<MasalaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new MasalaDbContext(options);

        var ticket = new Ticket
        {
            Guid = Guid.NewGuid(),
            Title = "Test",
            Description = "Desc",
            CustomerId = "cust-1"
        };
        var doc = new Document
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Guid,
            FileName = "evil.html",
            StoredFileName = "stored.html",
            ContentType = "text/html",
            IsPublic = true
        };
        context.Tickets.Add(ticket);
        context.Documents.Add(doc);
        await context.SaveChangesAsync();

        var storage = new Mock<IFileStorageService>();
        storage.Setup(s => s.RetrieveFileAsync("stored.html"))
            .ReturnsAsync(new MemoryStream(Encoding.UTF8.GetBytes("<script>alert(1)</script>")));

        var controller = new TicketAttachmentsController(
            storage.Object,
            context,
            Mock.Of<ILogger<TicketAttachmentsController>>(),
            Mock.Of<ISystemClock>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "cust-1"),
                    new Claim(ClaimTypes.Role, Constants.RoleCustomer)
                }, "mock"))
            }
        };

        var result = await controller.Preview(doc.Id);

        var fileResult = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/octet-stream", fileResult.ContentType);
        Assert.Equal("evil.html", fileResult.FileDownloadName);
    }

    [Fact]
    public void AllMvcPostActions_CarryValidateAntiForgeryToken()
    {
        var webAssembly = typeof(TicketController).Assembly;
        var mvcControllers = webAssembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(Controller).IsAssignableFrom(t))
            .Where(t => t.GetCustomAttribute<ApiControllerAttribute>() == null)
            .Where(t => t != typeof(AgentProxyController))
            .ToList();

        var missing = new List<string>();
        foreach (var ctrl in mvcControllers)
        {
            var hasClassAttr = ctrl.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null
                || ctrl.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>() != null;

            foreach (var method in ctrl.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<HttpPostAttribute>() == null)
                    continue;

                var hasMethodAttr = method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null
                    || method.GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>() != null;

                if (!hasClassAttr && !hasMethodAttr)
                {
                    missing.Add($"{ctrl.Name}.{method.Name}");
                }
            }
        }

        Assert.Empty(missing);
    }
}
