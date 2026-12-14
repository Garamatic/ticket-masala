namespace TicketMasala.Web.Configuration;

public class EmailSettings
{
    public const string SectionName = "EmailSettings";

    /// <summary>
    /// Whether to poll the mailbox at all. Off by default: the hosted service used
    /// to start unconditionally and try to connect to the shipped placeholder
    /// host, logging a stack trace every five minutes (T-05).
    /// </summary>
    public bool Enabled { get; set; } = false;

    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 993;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool DeleteProcessed { get; set; } = false;

    /// <summary>Seconds between mailbox polls.</summary>
    public int PollIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// Refuse a message whose sender no receiver vouched for. Default true: the
    /// forged-<c>From:</c> case (T-05) is exactly a message with no SPF, DKIM or
    /// DMARC result, so the default has to fail closed.
    /// </summary>
    public bool RequireSenderAuthentication { get; set; } = true;

    /// <summary>
    /// Domains whose mail may become tickets. Empty means "any domain, as long as
    /// the sender is authenticated"; a ticket inbox normally lists the handful of
    /// domains it serves.
    /// </summary>
    public string[] AllowedSenderDomains { get; set; } = [];
}
