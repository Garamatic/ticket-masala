using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;

namespace TicketMasala.Web.Controllers;

[Route("[controller]/[action]")]
[AllowAnonymous]
public class CultureController : Controller
{
    // Mirrors RequestLocalizationOptions in Program.cs. An unknown value is
    // ignored rather than stored: the cookie is user-writable via the query
    // string, and a locale the app cannot render is a bug, not a preference.
    private static readonly string[] SupportedCultures = ["en", "nl", "fr"];

    public IActionResult SetCulture(string culture, string returnUrl)
    {
        // Accept "fr" or "fr-BE" style tags; only the language subtag is matched.
        var language = culture?.Split('-')[0].ToLowerInvariant();

        if (!string.IsNullOrEmpty(language) && SupportedCultures.Contains(language))
        {
            Response.Cookies.Append(
                CookieRequestCultureProvider.DefaultCookieName,
                CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(language)),
                new CookieOptions
                {
                    Expires = DateTimeOffset.UtcNow.AddYears(1),
                    // The value is never read by script, so keep it away from JS.
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = Request.IsHttps
                }
            );
        }

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction("Index", "Home");
    }
}
