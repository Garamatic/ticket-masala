using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TicketMasala.Domain.Entities;
using TicketMasala.Domain.Tenancy;
using TicketMasala.Web.Data;
using TicketMasala.Web.Data.Seeding;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.Enrichment;
using TicketMasala.Web.Engine.GERDA.Sentiment;
using TicketMasala.Web.Engine.Ingestion;
using TicketMasala.Web.Engine.Projects;
using TicketMasala.Web.Engine.Security;
using TicketMasala.Web.Infrastructure.DomainEvents;
using TicketMasala.Web.Modules.Tickets;
using TicketMasala.Web.Observers;
using RabbitMQ.Client;
using TicketMasala.Web.Repositories;
using TicketMasala.Web.Services;
using TicketMasala.Web.Tenancy;

namespace TicketMasala.Web.Extensions;

/// <summary>
/// Extension methods to configure Ticket Masala core services.
/// Use these in your application's Program.cs to add all required services.
/// </summary>
public static class WebApplicationBuilderExtensions
{
    /// <summary>
    /// Adds all Ticket Masala core services to the application.
    /// Composes smaller, focused extension methods for better maintainability.
    /// </summary>
    public static WebApplicationBuilder AddMasalaCore(this WebApplicationBuilder builder)
    {
        builder
            .AddMasalaIdentity()
            .AddMasalaModules()
            .AddMasalaCrossCutting()
            .AddMasalaInfrastructure()
            .AddMasalaMessaging()
            .AddMasalaSecurity();

        return builder;
    }

    /// <summary>
    /// Adds Identity, Authentication, and Authorization services.
    /// </summary>
    private static WebApplicationBuilder AddMasalaIdentity(this WebApplicationBuilder builder)
    {
        // Identity configuration
        builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
        {
            options.Password.RequireDigit = true;
            options.Password.RequiredLength = 8;
            options.Password.RequireNonAlphanumeric = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireLowercase = true;
            options.Password.RequiredUniqueChars = 2;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.AllowedForNewUsers = true;
            options.User.RequireUniqueEmail = true;
            options.SignIn.RequireConfirmedEmail = true;
            // The register and external-login pages test this one, not the line above,
            // before signing a new account in (VULN-16).
            options.SignIn.RequireConfirmedAccount = true;
        })
            .AddEntityFrameworkStores<MasalaDbContext>()
            .AddDefaultTokenProviders()
            .AddDefaultUI();

        builder.Services.AddAuthentication()
            .AddScheme<TicketMasala.Web.Security.ApiKeyAuthenticationSchemeOptions, TicketMasala.Web.Security.ApiKeyAuthenticationHandler>(
                "ApiKey", options => { });

        // Who an agent tool call is made for (AI-03). Singleton: it only holds the
        // signing key, and the handler resolves it per request.
        builder.Services.AddSingleton<TicketMasala.Web.Security.IAgentDelegationService,
            TicketMasala.Web.Security.AgentDelegationService>();


        // Authorization
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("AllowAnonymous", policy => policy.RequireAssertion(_ => true));

            // Secure by default in *every* environment. The fallback used to be
            // skipped in Development and Testing, which made the demo deployment
            // (ASPNETCORE_ENVIRONMENT=Development) serve every controller that
            // lacked an attribute anonymously — including full CRUD on
            // /api/v1/work-containers. Endpoints that are genuinely public now say
            // so with [AllowAnonymous] (PortalsApiController, CultureController),
            // so the default protects the rest wherever it runs.
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        var absoluteSessionLifetime =
            TicketMasala.Web.Security.AbsoluteSessionPolicy.LifetimeFrom(builder.Configuration);

        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.HttpOnly = true;
            // Strict, because nothing signs staff in from another site: there is no
            // registered external identity provider, the login is a same-site form
            // POST, and the mailed magic link issues the *portal* cookie, not this
            // one. The record claimed Lax was required by that link — it governs a
            // different cookie (T-31, VULN-61). The cost is real and small: a deep
            // link followed from an external site arrives with no cookie, so the
            // first request shows the login page.
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = builder.Environment.IsProduction()
                ? CookieSecurePolicy.Always
                : CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.LoginPath = "/Identity/Account/Login";
            options.AccessDeniedPath = "/Identity/Account/AccessDenied";
            options.SlidingExpiration = true;

            // Sliding expiration alone renews the cookie for as long as it is used,
            // so a stolen one never dies. Stamp the sign-in instant into the ticket
            // (items survive sliding renewal and the security-stamp refresh) and
            // refuse anything past the absolute cap (T-31).
            options.Events.OnSigningIn = context =>
            {
                context.Properties.Items[TicketMasala.Web.Security.AbsoluteSessionPolicy.StartedAtItemKey] =
                    DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                return Task.CompletedTask;
            };

            options.Events.OnValidatePrincipal = async context =>
            {
                var startedAt = context.Properties.Items.TryGetValue(
                        TicketMasala.Web.Security.AbsoluteSessionPolicy.StartedAtItemKey, out var value)
                    ? value
                    : null;

                if (!TicketMasala.Web.Security.AbsoluteSessionPolicy.HasExpired(
                        startedAt, DateTimeOffset.UtcNow, absoluteSessionLifetime))
                {
                    return;
                }

                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            };
        });

        return builder;
    }

    /// <summary>
    /// Adds all feature modules (Tickets, Projects, Knowledge, Ingestion, Enrichment).
    /// </summary>
    private static WebApplicationBuilder AddMasalaModules(this WebApplicationBuilder builder)
    {
        // Core domain modules
        builder.Services.AddTicketModule();
        builder.Services.AddProjectModule();
        builder.Services.AddKnowledgeModule();
        builder.Services.AddIngestionModule();
        builder.Services.AddEnrichmentModule();

        // Remaining repositories
        builder.Services.AddScoped<IUserRepository, EfCoreUserRepository>();

        // Observers
        builder.Services.AddScoped<ICommentObserver, LoggingCommentObserver>();
        builder.Services.AddScoped<ICommentObserver, NotificationCommentObserver>();

        return builder;
    }

    /// <summary>
    /// Adds cross-cutting services (Clock, JSON, File, Email, Notifications, etc).
    /// </summary>
    private static WebApplicationBuilder AddMasalaCrossCutting(this WebApplicationBuilder builder)
    {
        // System abstractions
        builder.Services.AddSingleton<TicketMasala.Web.Abstractions.ISystemClock, TicketMasala.Web.Services.SystemClock>();
        builder.Services.AddScoped<TicketMasala.Web.Services.IJsonParsingService, TicketMasala.Web.Services.JsonParsingService>();

        // Tenancy
        builder.Services.AddScoped<ITenantContext, DefaultTenantContext>();

        // Core services
        builder.Services.AddScoped<IFileStorageService, DiskFileStorageService>();
        builder.Services.AddScoped<IEmailService, EmailService>();
        builder.Services.AddScoped<INotificationService, NotificationService>();
        builder.Services.AddScoped<ISavedFilterService, SavedFilterService>();
        builder.Services.AddScoped<IAuditService, AuditService>();
        builder.Services.AddScoped<IMetricsService, MetricsService>();

        // Security module
        builder.Services.AddSecurityModule();

        // GERDA Configuration
        builder.Services.AddSingleton<TicketMasala.Web.Engine.GERDA.Configuration.IDomainConfigurationService,
            TicketMasala.Web.Engine.GERDA.Configuration.DomainConfigurationService>();
        builder.Services.AddScoped<TicketMasala.Web.Engine.GERDA.Configuration.IDomainUiService,
            TicketMasala.Web.Engine.GERDA.Configuration.DomainUiService>();

        // Sentiment Analysis
        builder.Services.AddScoped<ISentimentAnalyzer, SimpleSentimentAnalyzer>();

        // Data Seeding
        builder.Services.AddDataSeeding();

        return builder;
    }

    /// <summary>
    /// Adds infrastructure services (Domain Events, CORS, Health Checks, Swagger, Forwarded Headers).
    /// </summary>
    private static WebApplicationBuilder AddMasalaInfrastructure(this WebApplicationBuilder builder)
    {
        // Portal sessions: HMAC-signed login links + HttpOnly session cookie.
        builder.Services.AddSingleton<TicketMasala.Web.Security.IPortalSessionService,
            TicketMasala.Web.Security.PortalSessionService>();

        // Domain Events Infrastructure
        builder.Services.AddDomainEvents();

        // CORS — restrict to configured origins (no wildcard origin)
        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? ["http://localhost:8093", "http://localhost:5000", "https://localhost:5001"];
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AllowAll", b => b
                .WithOrigins(allowedOrigins)
                .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
                .WithHeaders("Content-Type", "Authorization", "X-Api-Key", "X-Requested-With"));
        });

        // Health Checks
        // One check is registered, so /health reports something: email ingestion
        // used to be represented by a class nobody registered reading a key nobody
        // writes (T-05).
        builder.Services.AddHealthChecks()
            .AddCheck<Health.EmailIngestionHealthCheck>("email-ingestion");

        // Swagger
        builder.Services.AddEndpointsApiExplorer();

        // Forwarded Headers
        //
        // The trust list is empty by default and that is deliberate: these headers
        // decide the client address, and the rate limiters partition on it. Trusting
        // every proxy (or the implicit loopback default) would let any caller set
        // X-Forwarded-For and pick its own partition, which is a bypass wearing a
        // configuration's clothes (VULN-44 residual).
        //
        // Behind the demo tunnel the operator names the proxy in
        // `ForwardedHeaders:KnownProxies`; until then the header is ignored and every
        // caller behind the tunnel shares the proxy's partition.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                                       Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();

        });

        // Read at options-resolution time rather than here, so configuration that
        // arrives later (test hosts, environment overrides) is honoured.
        //
        // VULN-62: an empty trust list is not "trust nobody". With KnownProxies and
        // KnownIPNetworks both empty the middleware applies the headers from any
        // peer, so a caller picks its own client address — and the rate limiters
        // partition on it. Measured: an unnamed peer sending X-Forwarded-For made
        // the app see that address. With no proxy named, the feature is off.
        builder.Services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                var proxies = TicketMasala.Web.Security.ForwardedHeaderTrust.ParseProxies(
                    configuration.GetSection(TicketMasala.Web.Security.ForwardedHeaderTrust.ConfigurationSection)
                        .Get<string[]>());

                foreach (var proxy in proxies)
                {
                    options.KnownProxies.Add(proxy);
                }

                if (!TicketMasala.Web.Security.ForwardedHeaderTrust.IsEnabled(proxies))
                {
                    options.ForwardedHeaders =
                        Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.None;
                }
            });

        // View Location Expander for multi-tenancy
        builder.Services.Configure<RazorViewEngineOptions>(options =>
        {
            options.ViewLocationExpanders.Add(new TenantViewLocationExpander());
        });

        return builder;
    }

    /// <summary>
    /// Adds messaging infrastructure (RabbitMQ, Outbox, Background Services).
    /// </summary>
    private static WebApplicationBuilder AddMasalaMessaging(this WebApplicationBuilder builder)
    {
        // RabbitMQ connection factory (shared for publisher + consumers)
        builder.Services.AddSingleton<IConnectionFactory>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var host = config["RabbitMQ:HostName"] ?? config["RabbitMq:HostName"] ?? "localhost";
            var port = int.TryParse(config["RabbitMQ:Port"] ?? config["RabbitMq:Port"], out var p) ? p : 5672;
            var username = config["RabbitMQ:UserName"] ?? config["RabbitMq:UserName"] ?? "guest";
            var password = config["RabbitMQ:Password"] ?? config["RabbitMq:Password"] ?? "guest";
            var virtualHost = config["RabbitMQ:VirtualHost"] ?? config["RabbitMq:VirtualHost"] ?? "/";

            return new ConnectionFactory
            {
                HostName = host,
                Port = port,
                UserName = username,
                Password = password,
                VirtualHost = virtualHost,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true
            };
        });

        // RabbitMQ Publisher (outbound events) - lazy connection, shared library
        builder.Services.AddSingleton<RabbitMqConnector.IRabbitMqPublisher, RabbitMqConnector.RabbitMqPublisher>();

        // Inbound RabbitMQ consumer: creates tickets from event.ticket.created
        builder.Services.AddHostedService<TicketMasala.Web.Infrastructure.RabbitMq.TicketCreatedEventConsumer>();

        // Outbox Publisher (Background Service)
        builder.Services.AddSingleton<OutboxPublisherOptions>(sp =>
            builder.Configuration.GetSection("OutboxPublisher").Get<OutboxPublisherOptions>() ?? new OutboxPublisherOptions());
        builder.Services.AddHostedService<OutboxPublisher>();

        return builder;
    }

    /// <summary>
    /// Adds security services (Rate Limiting, Data Protection, Caching).
    /// </summary>
    private static WebApplicationBuilder AddMasalaSecurity(this WebApplicationBuilder builder)
    {
        // Rate Limiting
        //
        // The budgets are read from configuration so a test environment can run a
        // realistic suite without draining a bucket meant for human traffic
        // (VULN-44 made the limits effective; before that they were inert and
        // nothing depended on the numbers). Defaults are the values the demo and
        // production run with.
        var loginPermitLimit = builder.Configuration.GetValue("RateLimit:Login:PermitLimit", 5);
        var aiPermitLimit = builder.Configuration.GetValue("RateLimit:Ai:PermitLimit", 10);
        var externalSubmissionPermitLimit =
            builder.Configuration.GetValue("RateLimit:ExternalSubmission:PermitLimit", 3);
        var writePermitLimit = builder.Configuration.GetValue("RateLimit:Write:PermitLimit", 30);
        var generalTokenLimit = builder.Configuration.GetValue("RateLimit:General:TokenLimit", 50);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status429TooManyRequests;

            // Login attempts, partitioned per client address. A named limiter with
            // no partition shares one bucket between every caller, so five failed
            // logins anywhere would lock the login page for everyone — a denial of
            // service wearing a control's clothes. Partitioning keeps the cap on
            // the attacker.
            // Page loads and login attempts get separate budgets: see
            // LoginRateLimitPolicy for why one shared bucket locked the sign-in
            // page out after a handful of reloads.
            options.AddPolicy(
                Infrastructure.RateLimiting.LoginRateLimitPolicy.Name,
                context => Infrastructure.RateLimiting.LoginRateLimitPolicy.Partition(context, loginPermitLimit));

            // Every request, whether or not its action carries an attribute. The
            // named "api" and "general" limiters this replaces were defined and
            // never referenced by a single action, which is the same decorative
            // budget VULN-44 found. A global limiter cannot be forgotten.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                context => Infrastructure.RateLimiting.GlobalRateLimitPolicy.Partition(
                    context, generalTokenLimit));

            // AI generation (AI-07). Each click on "Generate summary" or
            // "Generate roadmap" is one model call that costs money, so the cap is
            // on total calls rather than on requests in general. Fixed window, no
            // queue: a caller over the limit gets 429 and can retry later, which is
            // the correct answer for a spend ceiling.
            options.AddFixedWindowLimiter("ai", opt =>
            {
                opt.PermitLimit = aiPermitLimit;
                opt.Window = TimeSpan.FromMinutes(10);
                opt.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
                opt.QueueLimit = 0;
            });

            // Flood-prone writes (T-41): portal submission, attachment upload and
            // ticket creation. Partitioned by the signed-in user, falling back to
            // the client address for the unauthenticated portal path — a single
            // bucket for everyone would let one caller deny the rest.
            options.AddPolicy("write", context =>
            {
                var subject = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var partition = string.IsNullOrEmpty(subject)
                    ? context.Connection.RemoteIpAddress?.ToString() ?? "unknown"
                    : "user:" + subject;

                return RateLimitPartition.GetFixedWindowLimiter(partition, _ =>
                    new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = writePermitLimit,
                        Window = TimeSpan.FromMinutes(5),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    });
            });

            // Strict limiter for external ticket submissions (anti-spam)
            options.AddFixedWindowLimiter("ExternalSubmission", opt =>
            {
                opt.PermitLimit = externalSubmissionPermitLimit;
                opt.Window = TimeSpan.FromMinutes(5);
                opt.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
                opt.QueueLimit = 0;
            });
        });

        // Memory Cache
        builder.Services.AddMemoryCache();
        builder.Services.AddDistributedMemoryCache();

        // Data Protection
        if (builder.Environment.IsProduction())
        {
            var keyPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "keys");
            Directory.CreateDirectory(keyPath);
            builder.Services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(keyPath))
                .SetApplicationName("ticket-masala");
        }
        else
        {
            builder.Services.AddDataProtection()
                .SetApplicationName("ticket-masala");
        }

        return builder;
    }
}
