using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace TicketMasala.Web.Controllers.Api.V1;

/// <summary>
/// Who is the delegation token acting for?
///
/// The agent forwards a signed token it cannot read or verify — it holds no
/// signing key, by design — so it cannot attribute a conversation to a person on
/// its own. This endpoint is the issuer answering that question: the API-key
/// handler has already verified the token's signature and expiry, so whatever
/// principal reaches the action is the one the token named.
///
/// Requires a staff role, which is the second half of the check: a caller holding
/// only the shared key is a <c>Service</c> principal and gets 403, so the key can
/// never be exchanged for an identity (AI-04).
/// </summary>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/agent")]
[ApiController]
public class AgentIdentityController : ControllerBase
{
    /// <summary>The staff member this request is made for.</summary>
    [HttpGet("identity")]
    [Authorize(AuthenticationSchemes = "Identity.Application,ApiKey", Roles = "Admin,Employee")]
    public IActionResult WhoAmI()
    {
        var subject = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(subject))
        {
            return Unauthorized();
        }

        return Ok(new
        {
            subject,
            name = User.Identity?.Name,
            roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray(),
        });
    }
}
