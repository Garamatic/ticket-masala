// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#nullable disable

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TicketMasala.Web.Areas.Identity.Pages.Account;

/// <summary>
/// Tells the visitor to check their mail. The scaffolded page also printed the
/// confirmation link, for any address anyone asked about, which made confirming
/// prove nothing; and it answered 404 for unknown addresses (VULN-16).
/// </summary>
[AllowAnonymous]
[TicketMasala.Web.Security.RequiresSelfRegistration]
public class RegisterConfirmationModel : PageModel
{
    public IActionResult OnGet(string email) =>
        string.IsNullOrEmpty(email) ? RedirectToPage("./Login") : Page();
}
