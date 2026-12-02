using System.Net.Mail;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace TalentFlow.Infrastructure.Email;

public enum EmailProviderKind { Smtp, Sink, Fake }

/// <summary>SMTP connection. The password lives only here, never in <see cref="ToString"/>, logs or exceptions.</summary>
public sealed record SmtpSettings(string Host, int Port, string? Username, string? Password, bool UseStartTls)
{
    public override string ToString() => $"Smtp({Host}:{Port}, startTls={UseStartTls})";
}

/// <summary>
/// E-mail configuration, validated once at startup. Staging/Production: an SMTP provider with credentials, a sender address and a canonical HTTPS
/// origin are mandatory (the application refuses to start otherwise: there is no silent fallback to a log, a console or a fake that "succeeds"),
/// and the confirmation of the e-mail address cannot be turned off. Development may use an explicit sink (or a local SMTP such as Mailpit);
/// Testing uses an in-memory fake and, unless a test asks for it, accounts that are created already confirmed.
/// </summary>
public sealed record EmailSettings(EmailProviderKind Provider, bool RequireConfirmation, Uri? PublicBaseUrl, string? From, SmtpSettings? Smtp)
{
    public static EmailSettings Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var testing = environment.IsEnvironment("Testing");
        var relaxed = environment.IsDevelopment() || testing;

        var providerText = configuration["Email:Provider"]?.Trim();
        EmailProviderKind provider;
        if (string.IsNullOrEmpty(providerText))
        {
            if (!relaxed) throw new InvalidOperationException("Configure Email:Provider (Smtp) outside Development and Testing.");
            provider = testing ? EmailProviderKind.Fake : EmailProviderKind.Sink;
        }
        else if (!Enum.TryParse(providerText, ignoreCase: true, out provider) || !Enum.IsDefined(provider))
            throw new InvalidOperationException("Email:Provider must be Smtp, Sink or Fake.");
        if (!relaxed && provider != EmailProviderKind.Smtp)
            throw new InvalidOperationException("Email:Provider must be Smtp outside Development and Testing; the sink and the fake are not providers.");
        if (provider == EmailProviderKind.Sink && !environment.IsDevelopment())
            throw new InvalidOperationException("Email:Provider Sink is only for Development.");
        if (provider == EmailProviderKind.Fake && !testing)
            throw new InvalidOperationException("Email:Provider Fake is only for Testing.");

        var requireConfirmation = bool.TryParse(configuration["Email:RequireConfirmation"], out var configured) ? configured : !relaxed;
        if (!relaxed && !requireConfirmation)
            throw new InvalidOperationException("Email:RequireConfirmation cannot be disabled outside Development and Testing.");

        var from = configuration["Email:From"]?.Trim();
        var baseText = configuration["Email:PublicBaseUrl"]?.Trim();
        var needsMail = provider == EmailProviderKind.Smtp || !relaxed;
        if (string.IsNullOrEmpty(from)) { if (needsMail) throw new InvalidOperationException("Configure Email:From."); from = "no-reply@talentflow.test"; }
        else if (!IsMailbox(from)) throw new InvalidOperationException("Email:From must be a single e-mail address.");

        Uri? baseUrl = null;
        if (string.IsNullOrEmpty(baseText))
        {
            if (needsMail) throw new InvalidOperationException("Configure Email:PublicBaseUrl.");
            baseUrl = new Uri(testing ? "https://app.talentflow.test" : "http://localhost:5173");
        }
        else baseUrl = ParseOrigin(baseText, relaxed);

        SmtpSettings? smtp = null;
        if (provider == EmailProviderKind.Smtp)
        {
            var host = configuration["Email:Smtp:Host"]?.Trim();
            if (string.IsNullOrEmpty(host) || host.Contains('*') || host.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("Configure Email:Smtp:Host.");
            var port = 587;
            var portText = configuration["Email:Smtp:Port"];
            if (!string.IsNullOrWhiteSpace(portText) && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
                throw new InvalidOperationException("Email:Smtp:Port must be between 1 and 65535.");
            var user = configuration["Email:Smtp:Username"];
            var password = configuration["Email:Smtp:Password"];
            if (string.IsNullOrWhiteSpace(user)) user = null;
            if (string.IsNullOrWhiteSpace(password)) password = null;
            if (!relaxed)
            {
                if (user is null) throw new InvalidOperationException("Configure Email:Smtp:Username.");
                if (password is null) throw new InvalidOperationException("Configure Email:Smtp:Password.");
            }
            else if ((user is null) != (password is null))
                throw new InvalidOperationException("Email:Smtp:Username and Email:Smtp:Password must be configured together.");
            var loopback = host is "localhost" or "127.0.0.1" or "::1";
            var startTls = bool.TryParse(configuration["Email:Smtp:StartTls"], out var tls) ? tls : !(relaxed && loopback);
            if (!relaxed && !startTls) throw new InvalidOperationException("Email:Smtp:StartTls cannot be disabled outside Development and Testing.");
            smtp = new SmtpSettings(host, port, user, password, startTls);
        }
        return new EmailSettings(provider, requireConfirmation, baseUrl, from, smtp);
    }

    private static bool IsMailbox(string text) => IsBareMailbox(text);

    /// <summary>A canonical bare address: no display name, angle brackets, whitespace or control characters.</summary>
    public static bool IsBareMailbox(string? text) =>
        !string.IsNullOrEmpty(text) && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '"' or ',' or ';' or '\u2028' or '\u2029')
        && MailAddress.TryCreate(text, out var address) && string.Equals(address.Address, text, StringComparison.Ordinal);

    private static Uri ParseOrigin(string text, bool relaxed)
    {
        if (text.Contains('*') || text.Contains('@') || text.Contains('\\') || text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(relaxed && uri.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || (uri.AbsolutePath != "/") || text.Contains('#') || text.Contains('?'))
            throw new InvalidOperationException("Email:PublicBaseUrl must be an absolute https origin without path, query, fragment, userinfo or wildcard.");
        return uri;
    }
}
