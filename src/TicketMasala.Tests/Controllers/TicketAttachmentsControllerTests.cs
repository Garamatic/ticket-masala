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
using Xunit;

namespace TicketMasala.Tests.Controllers;

public class TicketAttachmentsControllerTests : IDisposable
{
    private readonly Mock<IFileStorageService> _mockFileStorage;
    private readonly Mock<ILogger<TicketAttachmentsController>> _mockLogger;
    private readonly Mock<ISystemClock> _mockClock;
    private readonly MasalaDbContext _context;
    private readonly TicketAttachmentsController _controller;

    public TicketAttachmentsControllerTests()
    {
        _mockFileStorage = new Mock<IFileStorageService>();
        _mockLogger = new Mock<ILogger<TicketAttachmentsController>>();
        _mockClock = new Mock<ISystemClock>();

        var options = new DbContextOptionsBuilder<MasalaDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _context = new MasalaDbContext(options);

        _controller = new TicketAttachmentsController(
            _mockFileStorage.Object,
            _context,
            _mockLogger.Object,
            _mockClock.Object
        );

        SetUser("test-user-id", Constants.RoleCustomer);

        _controller.TempData = new TempDataDictionary(
            new DefaultHttpContext(), Mock.Of<ITempDataProvider>());
    }

    private void SetUser(string userId, string role)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Role, role)
        }, "mock"));

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };
    }

    private async Task<Ticket> SeedTicketAsync(string customerId, string? responsibleId = null)
    {
        var ticket = new Ticket
        {
            Guid = Guid.NewGuid(),
            Title = "Test Ticket",
            Description = "Test Description",
            CustomerId = customerId,
            ResponsibleId = responsibleId
        };
        _context.Tickets.Add(ticket);
        await _context.SaveChangesAsync();
        return ticket;
    }

    [Fact]
    public async Task Upload_ReturnsRedirect_WhenFileIsNull()
    {
        // Arrange
        var ticket = await SeedTicketAsync("test-user-id");

        // Act
        var result = await _controller.Upload(ticket.Guid, null!, false);

        // Assert
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Detail", redirect.ActionName);
        Assert.Equal("Ticket", redirect.ControllerName);
        Assert.Equal("Please select a file to upload.", _controller.TempData["Error"]);
    }

    [Fact]
    public async Task Upload_Success_SavesFileAndDocument()
    {
        // Arrange
        var ticket = await SeedTicketAsync("test-user-id");
        var fileName = "test.txt";
        var fileStream = new MemoryStream(Encoding.UTF8.GetBytes("test content"));
        var file = new FormFile(fileStream, 0, fileStream.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain"
        };

        _mockFileStorage.Setup(s => s.StoreFileAsync(It.IsAny<Stream>(), "test.txt"))
            .ReturnsAsync("stored_filename.txt");

        // Act
        var result = await _controller.Upload(ticket.Guid, file, true);

        // Assert
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Detail", redirect.ActionName);

        var doc = await _context.Documents.FirstOrDefaultAsync(d => d.TicketId == ticket.Guid);
        Assert.NotNull(doc);
        Assert.Equal("test.txt", doc.FileName);
        Assert.Equal("stored_filename.txt", doc.StoredFileName);
        Assert.True(doc.IsPublic);
        Assert.Equal("test-user-id", doc.UploaderId);
    }

    [Fact]
    public async Task Upload_ReturnsForbid_WhenCustomerUploadsToAnotherCustomersTicket()
    {
        // Arrange
        var otherTicket = await SeedTicketAsync("other-customer-id");
        var fileStream = new MemoryStream(Encoding.UTF8.GetBytes("intrusion"));
        var file = new FormFile(fileStream, 0, fileStream.Length, "file", "evil.txt")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain"
        };

        // Act
        var result = await _controller.Upload(otherTicket.Guid, file, true);

        // Assert
        Assert.IsType<ForbidResult>(result);
        _mockFileStorage.Verify(s => s.StoreFileAsync(It.IsAny<Stream>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Download_ReturnsNotFound_WhenDocumentDoesNotExist()
    {
        // Act
        var result = await _controller.Download(Guid.NewGuid());

        // Assert
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Download_ReturnsFile_WhenDocumentExistsAndCustomerOwnsTicket()
    {
        // Arrange
        var ticket = await SeedTicketAsync("test-user-id");
        var docId = Guid.NewGuid();
        var document = new Document
        {
            Id = docId,
            TicketId = ticket.Guid,
            FileName = "test.txt",
            StoredFileName = "stored.txt",
            ContentType = "text/plain",
            IsPublic = true,
            UploadDate = DateTime.UtcNow
        };
        _context.Documents.Add(document);
        await _context.SaveChangesAsync();

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("content"));
        _mockFileStorage.Setup(s => s.RetrieveFileAsync("stored.txt"))
            .ReturnsAsync(stream);

        // Act
        var result = await _controller.Download(docId);

        // Assert
        var fileResult = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("text/plain", fileResult.ContentType);
        Assert.Equal("test.txt", fileResult.FileDownloadName);
    }

    [Fact]
    public async Task Download_ReturnsForbid_WhenCustomerDownloadsAnotherCustomersAttachment()
    {
        // Arrange
        var otherTicket = await SeedTicketAsync("other-customer-id");
        var docId = Guid.NewGuid();
        _context.Documents.Add(new Document
        {
            Id = docId,
            TicketId = otherTicket.Guid,
            FileName = "secret.txt",
            StoredFileName = "stored-secret.txt",
            ContentType = "text/plain",
            IsPublic = true,
            UploadDate = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        // Act
        var result = await _controller.Download(docId);

        // Assert
        Assert.IsType<ForbidResult>(result);
        _mockFileStorage.Verify(s => s.RetrieveFileAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Download_ReturnsForbid_WhenCustomerDownloadsPrivateStaffAttachmentOnOwnTicket()
    {
        // Arrange
        var ownTicket = await SeedTicketAsync("test-user-id");
        var docId = Guid.NewGuid();
        _context.Documents.Add(new Document
        {
            Id = docId,
            TicketId = ownTicket.Guid,
            FileName = "internal-notes.txt",
            StoredFileName = "stored-internal.txt",
            ContentType = "text/plain",
            UploaderId = "staff-id",
            IsPublic = false,
            UploadDate = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        // Act
        var result = await _controller.Download(docId);

        // Assert
        Assert.IsType<ForbidResult>(result);
        _mockFileStorage.Verify(s => s.RetrieveFileAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Preview_ReturnsForbid_WhenCustomerPreviewsAnotherCustomersAttachment()
    {
        // Arrange
        var otherTicket = await SeedTicketAsync("other-customer-id");
        var docId = Guid.NewGuid();
        _context.Documents.Add(new Document
        {
            Id = docId,
            TicketId = otherTicket.Guid,
            FileName = "secret.png",
            StoredFileName = "stored-secret.png",
            ContentType = "image/png",
            IsPublic = true,
            UploadDate = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        // Act
        var result = await _controller.Preview(docId);

        // Assert
        Assert.IsType<ForbidResult>(result);
        _mockFileStorage.Verify(s => s.RetrieveFileAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Download_ReturnsFile_WhenAdminDownloadsPrivateAttachment()
    {
        // Arrange
        SetUser("admin-id", Constants.RoleAdmin);
        var ticket = await SeedTicketAsync("other-customer-id");
        var docId = Guid.NewGuid();
        _context.Documents.Add(new Document
        {
            Id = docId,
            TicketId = ticket.Guid,
            FileName = "internal.txt",
            StoredFileName = "stored-internal.txt",
            ContentType = "text/plain",
            UploaderId = "staff-id",
            IsPublic = false,
            UploadDate = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var stream = new MemoryStream(Encoding.UTF8.GetBytes("internal"));
        _mockFileStorage.Setup(s => s.RetrieveFileAsync("stored-internal.txt"))
            .ReturnsAsync(stream);

        // Act
        var result = await _controller.Download(docId);

        // Assert
        Assert.IsType<FileStreamResult>(result);
    }

    public void Dispose()
    {
        _context.Dispose();
    }
}
