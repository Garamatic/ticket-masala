using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace TicketMasala.Web.Security;

/// <summary>
/// Whether strangers may create their own account (VULN-16). Off unless
/// <c>Registration:Enabled</c> is true: a confirmation mail is the only proof that the
/// address belongs to the registrant, and no <c>IEmailSender</c> is registered to send one.
/// Switch it on together with a real sender, or new accounts can never be confirmed.
/// </summary>
public static class SelfRegistration
{
    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue("Registration:Enabled", false);
}

/// <summary>Answers 404 for a page while self-registration is off.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RequiresSelfRegistrationAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var configuration = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        if (!SelfRegistration.IsEnabled(configuration))
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
