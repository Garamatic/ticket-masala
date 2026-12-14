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
    [InlineData("photo.png", "\u0089PNG\u000D\u000A\u001A\u000A")]
    [InlineData("invoice.pdf", "%PDF-1.7")]
    [InlineData("scan.jpg", "\u00FF\u00D8\u00FF\u00E0\u0000\u0010JFIF")]
    [InlineData("animation.gif", "GIF89a")]
    [InlineData("notes.txt", "plain notes")]
    public void SafeFileUpload_AcceptsMatchingContent(string fileName, string header)
    {
        var file = MakeFile(fileName, Encoding.Latin1.GetBytes(header));

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.Null(error);
    }

    [Fact]
    public void SafeFileUpload_AcceptsOoxmlPackage()
    {
        // .docx and .xlsx are zip containers: PK\x03\x04.
        var file = MakeFile("report.docx", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 });

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.Null(error);
    }

    // The previous version of the accept-case above sent the literal text "data"
    // under every allowed extension and asserted it passed. That is what the
    // validator did — it checked the name and nothing else — so the test asserted
    // the defect was present, the same shape as VULN-33.
    [Theory]
    [InlineData("photo.png")]
    [InlineData("invoice.pdf")]
    [InlineData("report.docx")]
    [InlineData("scan.jpg")]
    public void SafeFileUpload_RejectsTextContentUnderBinaryExtension(string fileName)
    {
        var file = MakeFile(fileName, Encoding.UTF8.GetBytes("<script>alert(1)</script>"));

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("notes.txt", new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03 })]
    [InlineData("invoice.pdf", new byte[] { 0x7F, 0x45, 0x4C, 0x46 })]
    [InlineData("scan.jpg", new byte[] { 0xCF, 0xFA, 0xED, 0xFE })]
    [InlineData("data.csv", new byte[] { 0xFE, 0xED, 0xFA, 0xCE })]
    public void SafeFileUpload_RejectsExecutableContent(string fileName, byte[] header)
    {
        var file = MakeFile(fileName, header);

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
        Assert.Contains("Executable content", error);
    }

    [Fact]
    public void SafeFileUpload_RejectsBinaryContentUnderTextExtension()
    {
        var file = MakeFile("notes.txt", new byte[] { 0x41, 0x42, 0x00, 0x43 });

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
        Assert.Contains("binary", error);
    }

    [Theory]
    [InlineData("disguised.pdf", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "PNG")]
    [InlineData("report.docx", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "PNG")]
    [InlineData("photo.png", new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37 }, "PDF")]
    public void SafeFileUpload_RejectsContentThatContradictsTheExtension(string fileName, byte[] header, string describedAs)
    {
        var file = MakeFile(fileName, header);

        var error = SafeFileUploadAttribute.ValidateFile(file);

        Assert.NotNull(error);
        Assert.Contains(describedAs, error);
    }

    [Fact]
    public void DetectContentType_IgnoresTheClientSuppliedType()
    {
        // The uploader says text/html; the bytes say PNG.
        var file = MakeFile("photo.png",
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
            declaredContentType: "text/html");

        Assert.Equal("image/png", FileContentInspector.DetectContentType(file));
    }

    private async Task<(TicketAttachmentsController ctrl, MasalaDbContext ctx, Guid docId)> SeedDocumentAsync(
        byte[] storedBytes, string storedContentType, string fileName)
    {
        var options = new DbContextOptionsBuilder<MasalaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new MasalaDbContext(options);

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
            FileName = fileName,
            StoredFileName = "stored.bin",
            ContentType = storedContentType,
            IsPublic = true
        };
        context.Tickets.Add(ticket);
        context.Documents.Add(doc);
        await context.SaveChangesAsync();

        var storage = new Mock<IFileStorageService>();
        storage.Setup(s => s.RetrieveFileAsync("stored.bin"))
            .ReturnsAsync(() => new MemoryStream(storedBytes));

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

        return (controller, context, doc.Id);
    }

    [Fact]
    public async Task Preview_TrustsTheBytes_WhenTheStoredRowSaysImagePngButHoldsHtml()
    {
        // A row written before content inspection carries whatever the uploader
        // sent. Preview must not render it inline on the strength of the column.
        var (ctrl, ctx, docId) = await SeedDocumentAsync(
            Encoding.UTF8.GetBytes("<script>alert(1)</script>"), "image/png", "photo.png");
        using var _ = ctx;

        var result = await ctrl.Preview(docId);

        var file = Assert.IsType<FileStreamResult>(result);
        // Served as visible text, not as image/png (the column) and not as HTML.
        Assert.Equal("text/plain", file.ContentType);
    }

    [Fact]
    public async Task Preview_SniffsAPngThatTheStoredRowUnderstates()
    {
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52 };
        var (ctrl, ctx, docId) = await SeedDocumentAsync(pngBytes, "text/html", "photo.png");
        using var _ = ctx;

        var result = await ctrl.Preview(docId);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("image/png", file.ContentType);
    }

    [Fact]
    public async Task Download_UsesTheSniffedTypeAndStripsHeaderBreakingCharacters()
    {
        // Stored type deliberately wrong: only sniffing the file yields text/plain.
        var (ctrl, ctx, docId) = await SeedDocumentAsync(
            Encoding.UTF8.GetBytes("plain notes"), "image/png", "notes\"\r\nX-Injected: 1.txt");
        using var _ = ctx;

        var result = await ctrl.Download(docId);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("text/plain", file.ContentType);
        Assert.DoesNotContain("\r", file.FileDownloadName);
        Assert.DoesNotContain("\n", file.FileDownloadName);
        Assert.DoesNotContain("\"", file.FileDownloadName);
    }

    [Fact]
    public async Task TicketAttachmentsController_StoresTheSniffedTypeNotTheClientClaim()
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
        storage.Setup(s => s.StoreFileAsync(It.IsAny<Stream>(), It.IsAny<string>()))
            .ReturnsAsync("stored.png");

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

        // Real PNG bytes; the uploader claims the part is HTML.
        var file = MakeFile("photo.png",
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01 },
            declaredContentType: "text/html");

        await controller.Upload(ticket.Guid, file, true);

        var doc = await context.Documents.FirstAsync(d => d.TicketId == ticket.Guid);
        Assert.Equal("image/png", doc.ContentType);
    }

    private static FormFile MakeFile(string fileName, byte[] content, string declaredContentType = "application/octet-stream")
    {
        var stream = new MemoryStream(content);
        return new FormFile(stream, 0, stream.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = declaredContentType
        };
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
