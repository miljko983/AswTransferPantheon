using System.Net;
using System.Net.Mail;
using AswTransferToPantheon.Infrastructure.Configuration;
using MailKit.Security;
using Microsoft.Identity.Client;
using MimeKit;

namespace AswTransferToPantheon.Services.Implementation;

internal sealed class SmtpDelivery
{
    private readonly EmailConfiguration settings;
    private readonly Lazy<IConfidentialClientApplication> client;
    private const string Scope = "https://outlook.office365.com/.default";

    public SmtpDelivery(EmailConfiguration settings)
    {
        this.settings = settings;
        client = new Lazy<IConfidentialClientApplication>(CreateClient);
    }

    private bool UseMicrosoft365 => settings.Provider?.Trim().ToUpperInvariant() switch
    {
        "MICROSOFT365" or "OUTLOOK" => true,
        "GMAIL" or "PASSWORD" => false,
        _ => throw new InvalidOperationException("Email.Provider mora biti Gmail, Password ili Microsoft365.")
    };

    public string From => UseMicrosoft365 ? settings.Microsoft365.Mailbox : settings.From;

    private IConfidentialClientApplication CreateClient()
    {
        var options = settings.Microsoft365;
        var secret = Environment.GetEnvironmentVariable("ASW_TRANSFER_M365_CLIENT_SECRET");
        if (string.IsNullOrWhiteSpace(secret)) secret = options.ClientSecret;
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Nedostaje ASW_TRANSFER_M365_CLIENT_SECRET ili Email.Microsoft365.ClientSecret.");
        if (!Guid.TryParse(options.TenantId, out var tenant) || !Guid.TryParse(options.ClientId, out var id))
            throw new InvalidOperationException("Proverite Email.Microsoft365.TenantId i ClientId.");

        return ConfidentialClientApplicationBuilder.Create(id.ToString())
            .WithAuthority(AzureCloudInstance.AzurePublic, tenant.ToString())
            .WithClientSecret(secret)
            .Build();
    }

    public async Task SendAsync(MailMessage message, CancellationToken cancellation)
    {
        if (!UseMicrosoft365)
        {
            using var legacy = new System.Net.Mail.SmtpClient(settings.SmtpHost, settings.SmtpPort)
            {
                EnableSsl = settings.EnableSsl,
                Credentials = new NetworkCredential(settings.UserName, settings.Password)
            };
            await legacy.SendMailAsync(message, cancellation);
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        AuthenticationResult auth;
        try
        {
            auth = await client.Value.AcquireTokenForClient(new[] { Scope }).ExecuteAsync(token);
        }
        catch (MsalException ex)
        {
            throw new InvalidOperationException($"Microsoft 365 OAuth2 ({ex.ErrorCode}). Proverite TenantId, ClientId i važenje ClientSecret.");
        }

        using var mime = MimeMessage.CreateFromMailMessage(message);
        using var smtp = new MailKit.Net.Smtp.SmtpClient();
        await smtp.ConnectAsync("smtp.office365.com", 587, SecureSocketOptions.StartTls, token);
        await smtp.AuthenticateAsync(new SaslMechanismOAuth2(From, auth.AccessToken), token);
        await smtp.SendAsync(mime, token);
        // Once accepted, a failed QUIT must not trigger a duplicate notification.
        try { await smtp.DisconnectAsync(true, token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or MailKit.ProtocolException or MailKit.CommandException) { }
    }
}
