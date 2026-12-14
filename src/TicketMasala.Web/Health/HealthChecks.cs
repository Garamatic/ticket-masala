using Microsoft.Extensions.Diagnostics.HealthChecks;
using TicketMasala.Web.Engine.Core;
using TicketMasala.Web.Engine.GERDA.Models;
using TicketMasala.Web.Engine.GERDA.Tickets;
using TicketMasala.Web.Engine.Ingestion;
using TicketMasala.Web.Engine.Ingestion.Background;
using TicketMasala.Web.Engine.Projects;

namespace TicketMasala.Web.Health;

/// <summary>
/// Health check for GERDA AI services.
/// Verifies that GERDA configuration is loaded and services are operational.
/// </summary>
public class GerdaHealthCheck : IHealthCheck
{
    private readonly GerdaConfig? _config;

    public GerdaHealthCheck(IServiceProvider serviceProvider)
    {
        _config = serviceProvider.GetService<GerdaConfig>();
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_config == null)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "GERDA configuration not loaded - AI features disabled"));
        }

        if (!_config.GerdaAI.IsEnabled)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "GERDA is disabled in configuration"));
        }

        var data = new Dictionary<string, object>
        {
            { "SpamDetection", _config.GerdaAI.SpamDetection?.IsEnabled ?? false },
            { "ComplexityEstimation", _config.GerdaAI.ComplexityEstimation?.IsEnabled ?? false },
            { "Ranking", _config.GerdaAI.Ranking?.IsEnabled ?? false },
            { "Dispatching", _config.GerdaAI.Dispatching?.IsEnabled ?? false },
            { "Anticipation", _config.GerdaAI.Anticipation?.IsEnabled ?? false }
        };

        return Task.FromResult(HealthCheckResult.Healthy(
            "GERDA AI services operational",
            data));
    }
}

/// <summary>
/// Health check for email ingestion service.
/// </summary>
public class EmailIngestionHealthCheck : IHealthCheck
{
    private readonly IConfiguration _configuration;

    public EmailIngestionHealthCheck(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        // This read `EmailIngestion:ImapServer`, a key nothing in this application
        // writes, and the class was registered nowhere — a health check that could
        // only ever report on a section that does not exist (T-05).
        var settings = _configuration.GetSection(Configuration.EmailSettings.SectionName)
            .Get<Configuration.EmailSettings>();

        if (settings is not { Enabled: true })
        {
            // Healthy, not Degraded: polling no mailbox is the shipped
            // configuration, and a check that always reports Degraded tells nobody
            // anything. Degraded is reserved for "enabled and misconfigured".
            return Task.FromResult(HealthCheckResult.Healthy(
                "Email ingestion is disabled (EmailSettings:Enabled is not true)"));
        }

        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Email ingestion is enabled but EmailSettings:Host is empty"));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            "Email ingestion is enabled and polls a configured mailbox",
            new Dictionary<string, object>
            {
                { "Host", settings.Host },
                { "RequireSenderAuthentication", settings.RequireSenderAuthentication },
                { "AllowedSenderDomains", string.Join(",", settings.AllowedSenderDomains) }
            }));
    }
}

/// <summary>
/// Health check for background task queue.
/// </summary>
public class BackgroundQueueHealthCheck : IHealthCheck
{
    private readonly IBackgroundTaskQueue _queue;

    public BackgroundQueueHealthCheck(IBackgroundTaskQueue queue)
    {
        _queue = queue;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var count = _queue.QueuedCount;
        var dropped = _queue.DroppedCount;
        var data = new Dictionary<string, object>
        {
            { "QueuedCount", count },
            { "DroppedCount", dropped }
        };

        // Queue capacity is 100; degrade when >80% full or items have been dropped
        if (count > 80 || dropped > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Background queue backlog high ({count} queued, {dropped} dropped)", null, data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            "Background task queue operational", data));
    }
}
