using System.Security.Claims;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;

namespace TicketMasala.Web.Security;

/// <summary>
/// Applies the ticket's own visibility rule to the signed-in user (VULN-81).
///
/// <c>[Authorize]</c> only says that somebody is signed in, and the ticket lifecycle
/// deliberately knows nothing about HTTP users, so every action that takes a ticket id
/// from a customer has to ask this question itself.
/// </summary>
public static class TicketAccess
{
    /// <summary>For <c>[Authorize(Roles = ...)]</c> on staff-only ticket actions.</summary>
    public const string StaffRoles = Constants.RoleAdmin + "," + Constants.RoleEmployee;

    public static bool IsStaff(this ClaimsPrincipal user) =>
        user.IsInRole(Constants.RoleAdmin) || user.IsInRole(Constants.RoleEmployee);

    public static bool CanViewTicket(this ClaimsPrincipal user, Ticket ticket)
    {
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrEmpty(userId)
            && ticket.CanBeViewedBy(userId, user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList());
    }
}
