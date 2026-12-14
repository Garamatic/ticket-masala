using MimeKit;
using TicketMasala.Web.Configuration;
using TicketMasala.Web.Engine.Ingestion;
using TicketMasala.Web.Infrastructure.Email;
using Xunit;

namespace TicketMasala.Tests.Security;

/// <summary>
/// T-05. The application never talks SMTP to the sender, so the only evidence it
/// can have is what the receiver wrote into <c>Authentication-Results</c>. That
/// makes the decision a pure function over strings, and the case that matters — a
/// forged <c>From:</c> with no header at all — a plain unit test.
/// </summary>
public class EmailSenderAuthenticationTests
{
    private static readonly string[] NoResults = [];

    [Fact]
    public void A_forged_from_with_no_authentication_results_is_refused()
    {
        var verdict = SenderAuthentication.Evaluate(
            "chef@mairie-de-lyon.fr", NoResults, requireAuthentication: true);

        Assert.False(verdict.Accepted);
        Assert.False(verdict.Verified);
        Assert.Equal("none", verdict.Mechanism);
        Assert.Contains("unauthenticated", verdict.Reason);
        Assert.Contains("spf=none", verdict.Reason);
    }

    [Fact]
    public void An_aligned_dmarc_pass_is_accepted()
    {
        var verdict = SenderAuthentication.Evaluate(
            "citoyen@desgoffe.be",
            ["mx.desgoffe.be; spf=pass smtp.mailfrom=citoyen@desgoffe.be; dmarc=pass header.from=desgoffe.be"],
            requireAuthentication: true);

        Assert.True(verdict.Accepted);
        Assert.True(verdict.Verified);
        Assert.Equal("dmarc", verdict.Mechanism);
    }

    [Fact]
    public void A_dmarc_pass_for_another_domain_does_not_vouch_for_this_sender()
    {
        // The receiver authenticated attacker.example; the From: claims desgoffe.be.
        var verdict = SenderAuthentication.Evaluate(
            "citoyen@desgoffe.be",
            ["mx; spf=fail; dmarc=pass header.from=attacker.example"],
            requireAuthentication: true);

        Assert.False(verdict.Accepted);
        Assert.Contains("header.from=attacker.example", verdict.Reason);
    }

    [Fact]
    public void Spf_and_dkim_together_are_accepted_without_dmarc()
    {
        var verdict = SenderAuthentication.Evaluate(
            "citoyen@desgoffe.be",
            ["mx; spf=pass smtp.mailfrom=bounce@desgoffe.be; dkim=pass header.d=desgoffe.be"],
            requireAuthentication: true);

        Assert.True(verdict.Accepted);
        Assert.True(verdict.Verified);
        Assert.Equal("spf+dkim", verdict.Mechanism);
    }

    [Theory]
    [InlineData("mx; spf=pass")]                 // SPF alone authenticates the envelope, not the From:
    [InlineData("mx; dkim=pass header.d=x.example")] // DKIM alone can be a third party's signature
    [InlineData("mx; spf=softfail; dkim=none; dmarc=fail")]
    public void A_single_weak_result_is_refused(string results)
    {
        var verdict = SenderAuthentication.Evaluate(
            "citoyen@desgoffe.be", [results], requireAuthentication: true);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void An_allow_listed_domain_still_needs_authentication()
    {
        var verdict = SenderAuthentication.Evaluate(
            "chef@desgoffe.be",
            NoResults,
            requireAuthentication: true,
            allowedDomains: ["desgoffe.be"]);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void A_domain_outside_the_allow_list_is_refused_even_when_authenticated()
    {
        var verdict = SenderAuthentication.Evaluate(
            "someone@partner.example",
            ["mx; dmarc=pass header.from=partner.example"],
            requireAuthentication: true,
            allowedDomains: ["desgoffe.be"]);

        Assert.False(verdict.Accepted);
        Assert.Equal("domain-not-allowed:partner.example", verdict.Reason);
    }

    [Fact]
    public void Verification_can_be_waived_explicitly_and_the_decision_says_so()
    {
        var verdict = SenderAuthentication.Evaluate(
            "citoyen@desgoffe.be", NoResults, requireAuthentication: false);

        Assert.True(verdict.Accepted);
        Assert.False(verdict.Verified);
        Assert.Equal("unverified", verdict.Mechanism);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-at-sign")]
    public void A_message_without_a_usable_from_address_is_refused(string? address)
    {
        var verdict = SenderAuthentication.Evaluate(address, NoResults, requireAuthentication: false);

        Assert.False(verdict.Accepted);
        Assert.Equal("from-address-missing-or-unparseable", verdict.Reason);
    }

    [Theory]
    [InlineData("Citoyen <citoyen@Desgoffe.BE>", "desgoffe.be")]
    [InlineData("citoyen@desgoffe.be", "desgoffe.be")]
    public void The_domain_is_read_from_a_display_name_form(string address, string expected)
    {
        Assert.Equal(expected, SenderAuthentication.DomainOf(address));
    }

    [Fact]
    public void Classify_refuses_a_mime_message_with_a_forged_from()
    {
        var message = BuildMessage("chef@mairie-de-lyon.fr", authenticationResults: null);

        var (content, verdict) = EmailIngestionService.Classify(message, Settings());

        Assert.Null(content);
        Assert.False(verdict.Accepted);
        Assert.Contains("unauthenticated", verdict.Reason);
    }

    [Fact]
    public void Classify_accepts_an_authenticated_message_and_keeps_the_bare_address()
    {
        var message = BuildMessage(
            "citoyen@desgoffe.be",
            "mx.desgoffe.be; dmarc=pass header.from=desgoffe.be");

        var (content, verdict) = EmailIngestionService.Classify(message, Settings());

        Assert.NotNull(content);
        Assert.True(verdict.Accepted);
        Assert.True(verdict.Verified);
        Assert.Equal("citoyen@desgoffe.be", content!.From);
        Assert.Equal("Problème de collecte", content.Subject);
        Assert.Equal("Le camion n'est pas passé.", content.Body);
    }

    private static EmailSettings Settings(params string[] allowed) => new()
    {
        Enabled = true,
        Host = "imap.test",
        Username = "u",
        Password = "p",
        RequireSenderAuthentication = true,
        AllowedSenderDomains = allowed
    };

    private static MimeMessage BuildMessage(string from, string? authenticationResults)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse("tickets@desgoffe.be"));
        message.Subject = "Problème de collecte";
        message.Body = new TextPart("plain") { Text = "Le camion n'est pas passé." };

        if (authenticationResults is not null)
        {
            message.Headers.Add("Authentication-Results", authenticationResults);
        }

        return message;
    }
}
