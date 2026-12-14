using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;
using TicketMasala.Web.Abstractions;
using TicketMasala.Web.Data;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Utilities;

namespace TicketMasala.Web.Controllers;

[Authorize]
public class TicketAttachmentsController : Controller
{
    private static readonly HashSet<string> SafeInlineContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        "application/pdf",
        "text/plain"
    };
    private readonly IFileStorageService _fileStorage;
    private readonly MasalaDbContext _context;
    private readonly ILogger<TicketAttachmentsController> _logger;
    private readonly ISystemClock _clock;

    public TicketAttachmentsController(
        IFileStorageService fileStorage,
        MasalaDbContext context,
        ILogger<TicketAttachmentsController> logger,
        ISystemClock clock)
    {
        _fileStorage = fileStorage;
        _context = context;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>
    /// A display name is client-supplied. Strip the characters that could break
    /// out of a Content-Disposition value.
    /// </summary>
    private static string SafeDisplayName(string fileName) =>
        Path.GetFileName(fileName ?? string.Empty)
            .Replace("\"", string.Empty)
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty);

    private bool CanAccessTicket(Ticket ticket)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        return ticket.CanBeViewedBy(userId, roles);
    }

    private async Task<bool> CanAccessDocumentAsync(Document doc)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();

        if (roles.Contains(Constants.RoleAdmin))
            return true;

        var ticket = await _context.Tickets
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Guid == doc.TicketId);

        if (ticket == null)
            return roles.Contains(Constants.RoleEmployee);

        if (!ticket.CanBeViewedBy(userId, roles))
            return false;

        // Customers may only read public attachments (or files they uploaded themselves),
        // never internal staff-only attachments on their ticket.
        if (!roles.Contains(Constants.RoleEmployee))
            return doc.IsPublic || string.Equals(doc.UploaderId, userId, StringComparison.Ordinal);

        return true;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("write")]
    public async Task<IActionResult> Upload(Guid ticketId, IFormFile file, bool isPublic)
    {
        var ticket = await _context.Tickets
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Guid == ticketId);

        if (ticket == null)
            return NotFound();

        if (!CanAccessTicket(ticket))
            return Forbid();

        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "Please select a file to upload.";
            return RedirectToAction("Detail", "Ticket", new { id = ticketId });
        }

        var uploadError = SafeFileUploadAttribute.ValidateFile(file);
        if (uploadError != null)
        {
            TempData["Error"] = uploadError;
            return RedirectToAction("Detail", "Ticket", new { id = ticketId });
        }

        // Non-staff uploaders always create public attachments so they cannot create
        // hidden internal files on a ticket.
        var isStaff = User.IsInRole(Constants.RoleAdmin) || User.IsInRole(Constants.RoleEmployee);
        var effectiveIsPublic = isStaff ? isPublic : true;

        try
        {
            var storedFileName = await _fileStorage.StoreFileAsync(file.OpenReadStream(), file.FileName);

            var document = new Document
            {
                Id = Guid.NewGuid(),
                TicketId = ticketId,
                FileName = file.FileName,
                StoredFileName = storedFileName,
                // Derived from the bytes, not from the multipart Content-Type the
                // uploader chose: Preview decides inline rendering from this field.
                ContentType = FileContentInspector.DetectContentType(file),
                FileSize = file.Length,
                UploadDate = _clock.UtcNow,
                UploaderId = User.FindFirstValue(ClaimTypes.NameIdentifier),
                IsPublic = effectiveIsPublic
            };

            _context.Documents.Add(document);
            await _context.SaveChangesAsync();

            TempData["Success"] = "File uploaded successfully.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error uploading file for ticket {TicketId}", ticketId);
            TempData["Error"] = "An error occurred while uploading the file.";
        }

        return RedirectToAction("Detail", "Ticket", new { id = ticketId });
    }

    [HttpGet]
    public async Task<IActionResult> Download(Guid id)
    {
        var doc = await _context.Documents.FindAsync(id);
        if (doc == null)
            return NotFound();

        if (!await CanAccessDocumentAsync(doc))
            return Forbid();

        try
        {
            var stream = await _fileStorage.RetrieveFileAsync(doc.StoredFileName);

            // The stored column may predate content inspection (it was
            // attacker-chosen then), so the type is re-derived from the file.
            var servedType = FileContentInspector.DetectContentType(stream, doc.FileName);
            return File(stream, servedType, SafeDisplayName(doc.FileName));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpGet]
    public async Task<IActionResult> Preview(Guid id)
    {
        var doc = await _context.Documents.FindAsync(id);
        if (doc == null)
            return NotFound();

        if (!await CanAccessDocumentAsync(doc))
            return Forbid();

        try
        {
            var stream = await _fileStorage.RetrieveFileAsync(doc.StoredFileName);
            var safeFileName = SafeDisplayName(doc.FileName);

            // Base the decision on the bytes, not on the stored column: a row
            // written before content inspection carries the uploader's claim.
            var servedType = FileContentInspector.DetectContentType(stream, doc.FileName);

            // Two ways a file is not safe to render: the bytes are not a type we
            // render, or the name is an extension this application does not accept
            // at all (a .html attachment is a download, whatever it contains).
            var extensionAccepted = FileContentInspector.CanonicalContentType(doc.FileName) != null;
            if (!extensionAccepted || !SafeInlineContentTypes.Contains(servedType))
            {
                return File(stream, "application/octet-stream", safeFileName);
            }

            Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeFileName}\"");
            return File(stream, servedType);
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
    }
}
