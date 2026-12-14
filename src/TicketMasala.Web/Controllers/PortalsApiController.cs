using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TicketMasala.Domain.Common; // Added
using TicketMasala.Domain.Entities;
using TicketMasala.Web.Abstractions;
using TicketMasala.Web.Configuration;
using TicketMasala.Web.Data;
using TicketMasala.Web.Engine.GERDA.Configuration;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Repositories;
using TicketMasala.Web.Security;
using TicketMasala.Web.Utilities;
using TicketMasala.Web.ViewModels.Portal;

namespace TicketMasala.Web.Controllers;

/// <summary>
/// API controller for handling public portal submissions from customer-facing portals.
/// Supports anonymous ticket creation for demo purposes.
/// </summary>
[ApiController]
[Route("api/portal")]
[AllowAnonymous]
public class PortalsApiController : ControllerBase
{
    /// <summary>Priority a citizen submission is filed at; never client-supplied (VULN-43).</summary>
    private const int DefaultPortalPriorityScore = 5;


    private readonly ITicketRepository _ticketRepository;
    private readonly IUserRepository _userRepository;
    private readonly IProjectRepository _projectRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IDomainConfigurationService _domainConfig;
    private readonly ILogger<PortalsApiController> _logger;
    private readonly IWebHostEnvironment _environment;
    private readonly ISystemClock _clock;
    private readonly IConfiguration _configuration;
    private readonly IPortalSessionService _portalSessions;
    private readonly IEmailService _emailService;

    /// <summary>Cookie holding the signed portal session. HttpOnly: script cannot read it.</summary>
    public const string SessionCookieName = "portal_session";

    private static readonly TimeSpan LoginTokenLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(2);

    public PortalsApiController(
        ITicketRepository ticketRepository,
        IUserRepository userRepository,
        IProjectRepository projectRepository,
        IUnitOfWork unitOfWork,
        IDomainConfigurationService domainConfig,
        ILogger<PortalsApiController> logger,
        IWebHostEnvironment environment,
        ISystemClock clock,
        IConfiguration configuration,
        IPortalSessionService portalSessions,
        IEmailService emailService)
    {
        _ticketRepository = ticketRepository;
        _userRepository = userRepository;
        _projectRepository = projectRepository;
        _unitOfWork = unitOfWork;
        _domainConfig = domainConfig;
        _logger = logger;
        _environment = environment;
        _clock = clock;
        _configuration = configuration;
        _portalSessions = portalSessions;
        _emailService = emailService;
    }

    /// <summary>
    /// Validates the X-Portal-Secret header against the configured secret.
    /// Fails closed: an unconfigured secret denies the lookup instead of
    /// allowing everyone, and the comparison is constant-time.
    /// </summary>
    private bool ValidatePortalSecret()
    {
        var configuredSecret = _configuration["Portal:Secret"];
        if (string.IsNullOrEmpty(configuredSecret))
        {
            _logger.LogError(
                "Portal:Secret is not configured; refusing portal ticket lookups. " +
                "Set Portal__Secret (see demo/docs/ADMIN-PASSWORDS.md).");
            return false;
        }

        if (!Request.Headers.TryGetValue("X-Portal-Secret", out var headerValue))
            return false;

        var presented = headerValue.ToString();
        if (string.IsNullOrEmpty(presented))
            return false;

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(presented),
            System.Text.Encoding.UTF8.GetBytes(configuredSecret));
    }

    /// <summary>
    /// Submit a new ticket from a customer portal.
    /// Supports file uploads, geolocation, and custom fields.
    /// </summary>
    [HttpPost("submit")]
    [Consumes("multipart/form-data")]
    [EnableRateLimiting("write")]
    public async Task<ActionResult<PortalSubmissionResponse>> Submit(
        [FromForm] PortalSubmissionViewModel model,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Portal submission received: {Description}", model.Description);

            // Find or create customer
            ApplicationUser? customer = null;
            if (!string.IsNullOrEmpty(model.CustomerEmail))
            {
                customer = await _userRepository.GetUserByEmailAsync(model.CustomerEmail);

                // Create customer if doesn't exist (for demo purposes)
                if (customer == null)
                {
                    customer = new ApplicationUser
                    {
                        UserName = model.CustomerEmail,
                        Email = model.CustomerEmail,
                        FirstName = model.CustomerName?.Split(' ').FirstOrDefault() ?? "Portal",
                        LastName = model.CustomerName?.Split(' ').Skip(1).FirstOrDefault() ?? "User",
                        PhoneNumber = model.CustomerPhone,
                        EmailConfirmed = true
                    };

                    // Random per-account password: nobody signs in with this account,
                    // and a fixed one would be one more published default credential.
                    var generatedPassword = Convert.ToBase64String(
                        System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                    var result = await _userRepository.CreateCustomerAsync(customer, generatedPassword);
                    if (!result)
                    {
                        return BadRequest(new PortalSubmissionResponse
                        {
                            Success = false,
                            Message = "Failed to create customer account"
                        });
                    }
                }
            }

            // Create the ticket using factory method
            var ticket = Ticket.CreateFromPortal(
                model.Description,
                customer?.Id,
                // VULN-43: fixed, not client-supplied. Priority above this is a
                // staff decision made after triage.
                priorityScore: DefaultPortalPriorityScore,
                tags: model.Tags,
                completionTarget: _clock.UtcNow.AddDays(7));

            // Keep the service the citizen chose. Without this the ticket was filed
            // with no type code, and GetTickets falls back to "DEMANDE", so every
            // portal demande reached the back office — and the citizen's own list —
            // as "Demande générale" whatever they had selected. The type drives
            // routing and the SLA display, so discarding it is a data-integrity
            // defect, not a cosmetic one.
            if (!string.IsNullOrWhiteSpace(model.WorkItemType))
            {
                var typeCode = model.WorkItemType.Trim().ToUpperInvariant();
                ticket.SetWorkItemTypeCode(typeCode.Length > 50 ? typeCode[..50] : typeCode);
            }

            // Handle geolocation
            if (model.Latitude.HasValue && model.Longitude.HasValue)
            {
                ticket.AddGerdaTag($"Geo:{model.Latitude},{model.Longitude}");
            }

            // Handle file upload (T-40 / VULN-48: validate extension/size, store outside
            // wwwroot under App_Data, and never incorporate the client filename into the path)
            if (model.Attachment != null && model.Attachment.Length > 0)
            {
                var uploadError = SafeFileUploadAttribute.ValidateFile(model.Attachment);
                if (uploadError != null)
                {
                    return BadRequest(new PortalSubmissionResponse
                    {
                        Success = false,
                        Message = uploadError
                    });
                }

                var uploadsFolder = Path.Combine(_environment.ContentRootPath, "App_Data", "Uploads", "portal");
                Directory.CreateDirectory(uploadsFolder);

                var extension = Path.GetExtension(Path.GetFileName(model.Attachment.FileName)).ToLowerInvariant();
                var uniqueFileName = $"{Guid.NewGuid()}{extension}";
                var filePath = Path.Combine(uploadsFolder, uniqueFileName);

                using (var fileStream = new FileStream(filePath, FileMode.Create))
                {
                    await model.Attachment.CopyToAsync(fileStream);
                }

                // Store file reference in tags
                ticket.AddGerdaTag($"Attachment:{uniqueFileName}");
            }

            // Save to database
            await _ticketRepository.AddAsync(ticket);
            await _unitOfWork.CommitAsync(cancellationToken);

            _logger.LogInformation("Portal ticket created: {TicketGuid}", ticket.Guid);

            return Ok(new PortalSubmissionResponse
            {
                Success = true,
                Message = "Your request has been submitted successfully",
                TicketGuid = ticket.Guid,
                TicketNumber = $"#{ticket.Guid}" // Using Guid instead of non-existent Id
            });
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Portal submission cancelled by client or timeout");
            return StatusCode(504, new PortalSubmissionResponse
            {
                Success = false,
                Message = "Request timed out. Please try again."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing portal submission");
            return StatusCode(500, new PortalSubmissionResponse
            {
                Success = false,
                Message = "An error occurred while processing your request. Please try again."
            });
        }
    }

    /// <summary>
    /// Starts a portal login: mails a short-lived link to the address, and always
    /// answers the same way so the endpoint cannot be used to discover which
    /// addresses have tickets.
    /// </summary>
    [HttpPost("session/request")]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> RequestSession([FromBody] PortalSessionRequest request)
    {
        if (!ValidatePortalSecret())
        {
            return Unauthorized(new { success = false, message = "Invalid or missing portal secret." });
        }

        if (!_portalSessions.IsConfigured)
        {
            return StatusCode(503, new { success = false, message = "Portal login is not configured." });
        }

        var email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (email.Length == 0 || email.Length > 254 || !email.Contains('@') || email.StartsWith('@') || email.EndsWith('@'))
        {
            // Same response as a valid address: no oracle for valid emails.
            _logger.LogInformation("Portal session requested with a malformed address");
            return Accepted(new { success = true, message = "If that address has requests, a link is on its way." });
        }

        var baseUrl = _configuration["Portal:PublicBaseUrl"]?.TrimEnd('/') ?? string.Empty;
        if (string.IsNullOrEmpty(baseUrl))
        {
            _logger.LogError("Portal:PublicBaseUrl is not configured; cannot mail a login link.");
            return StatusCode(503, new { success = false, message = "Portal login is not configured." });
        }

        var token = _portalSessions.CreateLoginToken(email, LoginTokenLifetime);
        var link = $"{baseUrl}/api/portal/session/verify?t={Uri.EscapeDataString(token)}";

        try
        {
            await _emailService.SendEmailAsync(
                email,
                "Votre lien de connexion — Guichet Citoyen",
                "<p>Bonjour,</p>" +
                "<p>Cliquez sur le lien ci-dessous pour consulter vos demandes. " +
                "Il est valable 15 minutes.</p>" +
                $"<p><a href=\"{link}\">Consulter mes demandes</a></p>" +
                "<p>Si vous n'avez pas demandé ce lien, ignorez cet email.</p>");
        }
        catch (Exception ex)
        {
            // Never report failure to the caller: that would be an oracle too.
            _logger.LogError(ex, "Failed to send portal login link");
        }

        return Accepted(new { success = true, message = "If that address has requests, a link is on its way." });
    }

    /// <summary>
    /// Consumes a login token, sets the HttpOnly session cookie and returns the
    /// citizen to the portal.
    /// </summary>
    [HttpGet("session/verify")]
    public IActionResult VerifySession([FromQuery] string? t)
    {
        var baseUrl = _configuration["Portal:PublicBaseUrl"]?.TrimEnd('/') ?? string.Empty;

        if (!_portalSessions.TryValidateLoginToken(t, out var email))
        {
            _logger.LogWarning("Rejected portal login token from {RemoteIp}", HttpContext.Connection.RemoteIpAddress);
            return Redirect($"{baseUrl}/login?error=lien-invalide");
        }

        var session = _portalSessions.CreateSessionToken(email, SessionLifetime);
        Response.Cookies.Append(SessionCookieName, session, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            // Lax here, and Strict for the staff cookie, is not an inconsistency.
            // The citizen's first request arrives by clicking a link in a mail
            // client, and the redirect that follows inherits that initiator, so a
            // Strict cookie would leave them appearing signed out on arrival. Lax
            // sends the cookie on exactly that top-level navigation and nowhere
            // else; the portal's state-changing calls are same-site POSTs.
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = SessionLifetime,
        });

        _logger.LogInformation("Portal session established for {Email}", email);
        return Redirect($"{baseUrl}/requests");
    }

    /// <summary>Returns the signed-in address, or 401. Used by the SPA header.</summary>
    [HttpGet("session")]
    public IActionResult GetSession()
    {
        if (!_portalSessions.TryValidateSessionToken(Request.Cookies[SessionCookieName], out var email))
        {
            return Unauthorized(new { success = false });
        }

        return Ok(new { email });
    }

    /// <summary>Signs the citizen out.</summary>
    [HttpDelete("session")]
    public IActionResult DeleteSession()
    {
        Response.Cookies.Delete(SessionCookieName, new CookieOptions { Path = "/" });
        return NoContent();
    }

    /// <summary>
    /// Get the signed-in customer's tickets.
    ///
    /// The identity comes from the HttpOnly session cookie, never from a query
    /// parameter: a caller can choose a header or a URL, but not a cookie the
    /// server signed.
    /// </summary>
    [HttpGet("tickets")]
    public async Task<ActionResult<IEnumerable<PortalTicketDto>>> GetTickets()
    {
        if (!ValidatePortalSecret())
        {
            _logger.LogWarning("Unauthorized portal ticket lookup attempt from {RemoteIp}", HttpContext.Connection.RemoteIpAddress);
            return Unauthorized(new { success = false, message = "Invalid or missing portal secret." });
        }

        if (!_portalSessions.TryValidateSessionToken(Request.Cookies[SessionCookieName], out var email))
        {
            return Unauthorized(new { success = false, message = "A verified session is required." });
        }

        try
        {
            // Find customer by email
            var customer = await _userRepository.GetUserByEmailAsync(email);
            if (customer == null)
            {
                // Return empty list for unknown customers — don’t leak whether email exists
                return Ok(new List<PortalTicketDto>());
            }

            // Get tickets for this customer
            var tickets = await _ticketRepository.GetByCustomerIdAsync(customer.Id);

            // Map to DTO
            var result = tickets.Select(t => new PortalTicketDto
            {
                Id = t.Guid.ToString(),
                Number = t.Guid.ToString().Substring(0, 8).ToUpper(),
                Type = t.WorkItemTypeCode ?? "DEMANDE",
                Title = t.Title ?? t.Description?.Substring(0, Math.Min(50, t.Description?.Length ?? 0)) + "..." ?? "Sans titre",
                Description = t.Description ?? string.Empty,
                Status = t.TicketStatus.ToString().ToLower(),
                Priority = ((int)t.PriorityScore).ToString(),
                Date = t.CreationDate.ToString("yyyy-MM-dd"),
                UpdatedAt = (t.CompletionDate ?? t.CreationDate).ToString("yyyy-MM-dd"),
                Tags = t.GerdaTags,
                HasAttachment = !string.IsNullOrEmpty(t.GerdaTags) && t.GerdaTags.Contains("Attachment:"),
            });

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching tickets for email {Email}", email);
            return StatusCode(500, new { success = false, message = "An error occurred while fetching tickets." });
        }
    }

    /// <summary>
    /// Health check endpoint for portals
    /// </summary>
    [HttpGet("health")]
    public IActionResult Health()
    {
        return Ok(new { status = "healthy", timestamp = _clock.UtcNow });
    }
}

/// <summary>
/// Body of a portal login request.
/// </summary>
public class PortalSessionRequest
{
    public string? Email { get; set; }
}

/// <summary>
/// Ticket data returned by the portal API
/// </summary>
public class PortalTicketDto
{
    public string Id { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Priority { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string? Tags { get; set; }
    public bool HasAttachment { get; set; }
}
