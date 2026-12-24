using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TicketMasala.Tests.IntegrationTests;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// Every route the application serves, and who the authorization layer lets in.
///
/// <c>access-matrix.tsv</c> is the declaration; the running application's own endpoint
/// metadata and policies are the measurement. A new action, or one whose attribute
/// changes, fails here until the file says so, which makes the decision visible in review.
///
/// A role says nothing about *whose* row is touched, so every action a customer or an
/// anonymous visitor can reach must also say why that is safe. Those statements are
/// reviewed, not proven here: see TicketObjectAuthorizationTests for the behaviour.
///
/// Not covered: Swagger and tenant plug-ins, which the Testing environment does not load.
/// To see the current state after a change, read the assertion message.
/// </summary>
public class AccessMatrixTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly string[] Callers = ["Anonymous", "Customer", "Employee", "Admin", "Service"];

    private static string FilePath([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "access-matrix.tsv");

    private static Dictionary<string, (string Access, string Why)> Declared() =>
        File.ReadAllLines(FilePath())
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('\t'))
            .ToDictionary(c => $"{c[0]}\t{c[1]}", c => (c[2], c.Length > 3 ? c[3].Trim() : string.Empty));

    private async Task<Dictionary<string, string>> MeasuredAsync()
    {
        using var scope = factory.Services.CreateScope();
        var policies = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var measured = new Dictionary<string, string>();

        foreach (var endpoint in factory.Services.GetServices<EndpointDataSource>()
                     .SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            var page = endpoint.Metadata.GetMetadata<PageActionDescriptor>();
            var raw = endpoint.RoutePattern.RawText ?? string.Empty;
            // The conventional route templates themselves only match; their actions are listed.
            if (action == null && page == null && raw.Contains("{controller"))
                continue;

            var name = action != null ? $"{action.ControllerName}.{action.ActionName}"
                : page != null ? page.ViewEnginePath
                : "/" + raw.TrimStart('/');
            var allowed = await AllowedAsync(endpoint, policies, authorization);
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
            {
                var key = $"{method}\t{name}";
                // One action can have several routes; they must all agree.
                if (measured.TryGetValue(key, out var other) && other != allowed)
                    allowed = $"INCONSISTENT({other}/{allowed})";
                measured[key] = allowed;
            }
        }

        return measured;
    }

    private static async Task<string> AllowedAsync(
        RouteEndpoint endpoint, IAuthorizationPolicyProvider policies, IAuthorizationService authorization)
    {
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null)
            return "Anonymous";

        var policy = await AuthorizationPolicy.CombineAsync(policies,
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>())
            ?? await policies.GetFallbackPolicyAsync();
        if (policy == null)
            return "Anonymous";

        var allowed = new List<string>();
        foreach (var caller in Callers)
        {
            // The API key is only read where the scheme is named.
            if (caller == "Service" && !policy.AuthenticationSchemes.Contains("ApiKey"))
                continue;
            var user = caller == "Anonymous"
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "x"), new Claim(ClaimTypes.Role, caller)], "test"));
            if ((await authorization.AuthorizeAsync(user, null, policy)).Succeeded)
                allowed.Add(caller);
        }

        return allowed.Count == 0 ? "Nobody" : string.Join(",", allowed);
    }

    [Fact]
    public async Task Every_route_is_declared_with_the_access_it_really_has()
    {
        var declared = Declared();
        var measured = await MeasuredAsync();
        Assert.True(measured.Count > 100, $"only {measured.Count} actions found; the inventory is not reading the app");

        var problems = measured
            .Where(m => !declared.TryGetValue(m.Key, out var d) || d.Access != m.Value)
            .Select(m => $"{m.Key}\t{m.Value}" + (declared.TryGetValue(m.Key, out var d) ? $"  (declared {d.Access})" : "  (not declared)"))
            .Concat(declared.Keys.Except(measured.Keys).Select(k => $"{k}  (declared, but no such route)"))
            .Order(StringComparer.Ordinal).ToList();

        Assert.True(problems.Count == 0, "access-matrix.tsv does not match the application:\n" + string.Join("\n", problems));
    }

    [Fact]
    public void Every_route_open_to_customers_or_anonymous_says_why()
    {
        var silent = Declared()
            .Where(d => d.Value.Access.Split(',').Any(a => a is "Anonymous" or "Customer"))
            .Where(d => d.Value.Why.Length < 10)
            .Select(d => d.Key).ToList();

        Assert.True(silent.Count == 0, "no reason given for:\n" + string.Join("\n", silent));
    }
}
