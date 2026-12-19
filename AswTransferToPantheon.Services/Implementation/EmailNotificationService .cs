using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Encodings.Web;
using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Infrastructure.Models;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace AswTransferToPantheon.Services.Implementation;

public sealed partial class EmailNotificationService : IEmailNotificationService
{
    private readonly EmailConfiguration configuration;
    private readonly EmailRecipientCache emailRecipientCache;
    private readonly EmailErrorHistoryService emailErrorHistory;
    private readonly ITransferFileLogger emailHistoryLogger;

    public EmailNotificationService(
        IOptions<EmailConfiguration> configuration,
        EmailRecipientCache emailRecipientCache,
        EmailErrorHistoryService emailErrorHistory,
        ITransferFileLogger emailHistoryLogger,
        TransferJournal? journal = null)
    {
        this.journal = journal;
        this.configuration = configuration.Value;
        this.emailRecipientCache = emailRecipientCache;
        this.emailErrorHistory = emailErrorHistory;
        this.emailHistoryLogger = emailHistoryLogger;
    }

    private Task SendTestEmailCore(CancellationToken token)
    {
        if (!TryGetNotification(
                "Startup.Test",
                out var notification))
        {
            return Task.CompletedTask;
        }

        var body = BuildBody(
            "Startup test",
            "-",
            "-",
            "ASW Transfer aplikacija je pokrenuta.",
            "-",
            "-");

        return SendEmail(notification.Subject, body, "Startup", token);
    }

    private Task SendBadRecordsSummaryEmailCore(string groupName, string taskName, List<BadRecordInfo> badRecords, CancellationToken token)
    {
        if (badRecords.Count == 0)
        {
            return Task.CompletedTask;
        }

        var notificationKey =
            $"{taskName}.BadRecords";

        if (!TryGetNotification(
                notificationKey,
                out var notification))
        {
            return Task.CompletedTask;
        }

        var subject = notification.Subject;

        if (string.Equals(notificationKey, KifBadRecordsNotification, StringComparison.OrdinalIgnoreCase))
        {
            return SendKifBadRecordsWithHistoryAsync(
                groupName, taskName, subject, badRecords, token);
        }

        var body = BuildBadRecordsSummaryBody(groupName, taskName, badRecords);

        return SendEmail(subject, body, taskName, token);
    }

    private Task SendTaskErrorEmailCore(string groupName, string taskName, string message, Exception exception, CancellationToken token, string notificationKey = "Task.Error")
    {
        if (!TryGetNotification(
                notificationKey,
                out var notification))
        {
            return Task.CompletedTask;
        }

        var body = BuildBody(
            taskName,
            "-",
            "-",
            message,
            exception.ToString(),
            "-");

        return SendEmail(notification.Subject, body, "Task", token);
    }

    private async Task<bool> SendEmail(string subject, string body, string oblast, CancellationToken token)
    {
        if (!configuration.Enabled)
        {
            return false;
        }

        var recipients = emailRecipientCache.GetRecipients(oblast);

        if (recipients is null ||
            recipients.To.Count == 0)
        {
            SetDelivery("NEMA_PRIMALACA");
            return false;
        }

        SetDelivery("GRESKA_SLANJA");
        using var mailMessage = new MailMessage
        {
            From = new MailAddress(configuration.From),
            Subject = subject,
            Body = body,
            IsBodyHtml = true
        };

        foreach (var to in recipients.To)
        {
            mailMessage.To.Add(to);
        }

        foreach (var cc in recipients.Cc)
        {
            mailMessage.CC.Add(cc);
        }

        using var smtpClient = new SmtpClient(
            configuration.SmtpHost,
            configuration.SmtpPort)
        {
            EnableSsl = configuration.EnableSsl,
            Credentials = new NetworkCredential(
                configuration.UserName,
                configuration.Password)
        };

        await smtpClient.SendMailAsync(
            mailMessage,
            token);
        SetDelivery("SMTP_PRIHVATIO");

        return true;
    }

    private string BuildBadRecordsSummaryBody(string groupName, string taskName, List<BadRecordInfo> badRecords)
    {
        var builder = new StringBuilder();

        builder.AppendLine("<html><body>");
        builder.AppendLine("<h3>ASW Transfer - neispravni redovi</h3>");
        builder.AppendLine($"<p><b>Grupa:</b> {HtmlEncoder.Default.Encode(groupName)}</p>");
        builder.AppendLine($"<p><b>Task:</b> {HtmlEncoder.Default.Encode(taskName)}</p>");
        builder.AppendLine($"<p><b>Broj neispravnih redova:</b> {badRecords.Count}</p>");

        builder.AppendLine("<table border='1' cellpadding='5' cellspacing='0'>");
        builder.AppendLine("<tr>");
        builder.AppendLine("<th>Tabela</th>");
        builder.AppendLine("<th>Ključ</th>");
        builder.AppendLine("<th>Poruka</th>");
        builder.AppendLine("<th>Exception</th>");
        builder.AppendLine("</tr>");

        foreach (var badRecord in badRecords)
        {
            builder.AppendLine("<tr>");
            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(badRecord.TableName)}</td>");
            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(badRecord.Key)}</td>");
            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(badRecord.Message)}</td>");
            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(badRecord.Exception)}</td>");
            builder.AppendLine("</tr>");
        }

        builder.AppendLine("</table>");
        builder.AppendLine("</body></html>");

        return builder.ToString();
    }
    private string BuildBody(
        string transferName,
        string tableName,
        string key,
        string message,
        string exception,
        string data)
    {
        var template = configuration.BodyTemplate;

        if (string.IsNullOrWhiteSpace(template))
        {
            template = """
                <html>
                    <body>
                        <h3>ASW Transfer obaveštenje</h3>
                        <p><b>Transfer:</b> {{TransferName}}</p>
                        <p><b>Tabela:</b> {{TableName}}</p>
                        <p><b>Ključ:</b> {{Key}}</p>
                        <p><b>Poruka:</b> {{Message}}</p>
                        <h4>Podaci</h4>
                        <pre>{{Data}}</pre>
                        <h4>Exception</h4>
                        <pre>{{Exception}}</pre>
                    </body>
                </html>
                """;
        }

        return template
            .Replace("{{TransferName}}", HtmlEncoder.Default.Encode(transferName))
            .Replace("{{TableName}}", HtmlEncoder.Default.Encode(tableName))
            .Replace("{{Key}}", HtmlEncoder.Default.Encode(key))
            .Replace("{{Message}}", HtmlEncoder.Default.Encode(message))
            .Replace("{{Data}}", HtmlEncoder.Default.Encode(data))
            .Replace("{{Exception}}", HtmlEncoder.Default.Encode(exception));
    }

    private Task SendCreatedArticlesSummaryEmailCore(
    string groupName,
    string taskName,
    List<CreatedArticleInfo> articles,
    CancellationToken token)
    {
        if (articles.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (!TryGetNotification(
                "Artikli.Created",
                out var notification))
        {
            return Task.CompletedTask;
        }

        var subject = notification.Subject;

        var body = BuildCreatedArticlesSummaryBody(groupName, taskName, articles);

        return SendEmail(subject, body, "Artikli", token);
    }

    private bool TryGetNotification(string notificationKey, out TransferEmailConfiguration notification)
    {
        notification = null!;

        if (!configuration.Enabled)
        {
            return false;
        }

        if (!configuration.Notifications.TryGetValue(
                notificationKey,
                out var foundNotification))
        {
            return false;
        }

        if (!foundNotification.Enabled)
        {
            return false;
        }

        notification = foundNotification;
        return true;
    }
    private string BuildCreatedArticlesSummaryBody(string groupName, string taskName, List<CreatedArticleInfo> articles)
    {
        var builder = new StringBuilder();

        builder.AppendLine("<html><body>");
        builder.AppendLine("<h3>Kreirani su sledeći artikli u CL_WMS bazi:</h3>");

        builder.AppendLine(
            $"<p><b>Transfer:</b> " +
            $"{HtmlEncoder.Default.Encode(taskName)}</p>");

        builder.AppendLine(
            $"<p><b>Ukupno:</b> {articles.Count}</p>");

        builder.AppendLine(
            "<table border='1' cellpadding='5' cellspacing='0'>");

        builder.AppendLine(
            "<tr><th>Šifra</th><th>Naziv</th><th>Vrsta</th></tr>");

        foreach (var article in articles)
        {
            builder.AppendLine("<tr>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(article.AcIdent)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(article.AcName)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(article.AcClassif)}</td>");

            builder.AppendLine("</tr>");
        }

        builder.AppendLine("</table>");
        builder.AppendLine("</body></html>");

        return builder.ToString();
    }

    private Task SendCreatedDocumentsSummaryEmailCore(string groupName, string taskName, List<CreatedDocumentInfo> documents, CancellationToken token)
    {
        if (documents.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (!TryGetNotification("Dokumenti.Created", out var notification))
        {
            return Task.CompletedTask;
        }

        var subject = notification.Subject;

        var body = BuildCreatedDocumentsSummaryBody(groupName, taskName, documents);

        return SendEmail(notification.Subject, body, "Dokumenti", token);
    }

    private string BuildCreatedDocumentsSummaryBody(string groupName, string taskName, List<CreatedDocumentInfo> documents)
    {
        var builder = new StringBuilder();

        builder.AppendLine("<html><body>");
        builder.AppendLine("<h3>Kreirani su sledeći dokumenti:</h3>");

        builder.AppendLine($"<p><b>Transfer:</b> " + $"{HtmlEncoder.Default.Encode(taskName)}</p>");

        builder.AppendLine($"<p><b>Broj vrsta dokumenata:</b> " + $"{documents.Count}</p>");

        builder.AppendLine("<table border='1' cellpadding='5' cellspacing='0'>");

        builder.AppendLine(
            "<tr>" +
            "<th>Vrsta dokumenta</th>" +
            "<th>Naziv vrste</th>" +
            "<th>Broj od</th>" +
            "<th>Broj do</th>" +
            "</tr>");

        foreach (var document in documents)
        {
            builder.AppendLine("<tr>");

            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(document.AcDocType)}</td>");

            builder.AppendLine($"<td>{HtmlEncoder.Default.Encode(document.DocumentName)}</td>");

            builder.AppendLine($"<td>{document.NumberFrom}</td>");

            builder.AppendLine($"<td>{document.NumberTo}</td>");

            builder.AppendLine("</tr>");
        }

        builder.AppendLine("</table>");
        builder.AppendLine("</body></html>");

        return builder.ToString();
    }

    private Task SendDocumentCreationErrorsSummaryEmailCore(string groupName, string taskName, List<BadRecordInfo> errors, CancellationToken token)
    {
        if (errors.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (!TryGetNotification("Dokumenti.CreationErrors", out var notification))
        {
            return Task.CompletedTask;
        }

        var body = BuildBadRecordsSummaryBody(groupName, taskName, errors);

        return SendEmail(notification.Subject, body, "Dokumenti", token);
    }

    private Task SendCreatedIdentiCentrosinergijaSummaryEmailCore(string groupName, string taskName, List<CreatedIdentCentrosinergijaInfo> identi, CancellationToken token)
    {
        if (identi.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (!TryGetNotification("KreiranjeIdenata.Created", out var notification))
        {
            return Task.CompletedTask;
        }

        var body = BuildCreatedIdentiCentrosinergijaSummaryBody(groupName, taskName, identi);

        return SendEmail(notification.Subject, body, "KreiranjeIdenata", token);
    }

    private string BuildCreatedIdentiCentrosinergijaSummaryBody(string groupName, string taskName, List<CreatedIdentCentrosinergijaInfo> identi)
    {
        var builder = new StringBuilder();

        builder.AppendLine("<html><body>");

        builder.AppendLine(
            "<h3>Kreirani su sledeći identi u CENTROSINERGIJA bazi:</h3>");

        builder.AppendLine(
            $"<p><b>Transfer:</b> " +
            $"{HtmlEncoder.Default.Encode(taskName)}</p>");

        builder.AppendLine(
            $"<p><b>Ukupno kreiranih identa:</b> {identi.Count}</p>");

        builder.AppendLine(
            "<table border='1' cellpadding='5' cellspacing='0'>");

        builder.AppendLine(
            "<tr>" +
            "<th>Šifra identa</th>" +
            "<th>ID ASW</th>" +
            "<th>BAT šifra</th>" +
            "<th>Dobavljač</th>" +
            "<th>Naziv dobavljača</th>" +
            "<th>Grupa</th>" +
            "<th>Podgrupa</th>" +
            "<th>Vrsta</th>" +
            "<th>Odeljenje</th>" +
            "<th>Nosioc troška</th>" +
            "<th>Konto NV</th>" +
            "<th>Konto prihod</th>" +
            "<th>Datum kreiranja</th>" +
            "</tr>");

        foreach (var ident in identi)
        {
            builder.AppendLine("<tr>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.SifraIdenta)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.IdAsw)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.BatSifra)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.Dobavljac)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.NazivDobavljaca)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.Grupa)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.Podgrupa)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.Vrsta)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.Odeljenje)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.NosiocTroska)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.KontoNv)}</td>");

            builder.AppendLine(
                $"<td>{HtmlEncoder.Default.Encode(ident.KontoPrihod)}</td>");

            builder.AppendLine(
                $"<td>{ident.DatumKreiranja:dd.MM.yyyy HH:mm:ss}</td>");

            builder.AppendLine("</tr>");
        }

        builder.AppendLine("</table>");
        builder.AppendLine("</body></html>");

        return builder.ToString();
    }

    private Task SendApplicationClosingEmailCore(
    string reason,
    CancellationToken token)
    {
        if (!TryGetNotification("Task.ApplicationClosing", out var notification))
        {
            return Task.CompletedTask;
        }

        var windowsUser =
            $"{Environment.UserDomainName}\\{Environment.UserName}";

        var body = $"""
        <html>
        <body>
            <h3>ASW Transfer aplikacija se zatvara</h3>

            <p><b>Vreme:</b>
                {DateTimeOffset.Now:dd.MM.yyyy HH:mm:ss zzz}
            </p>

            <p><b>Računar:</b>
                {HtmlEncoder.Default.Encode(Environment.MachineName)}
            </p>

            <p><b>Windows korisnik:</b>
                {HtmlEncoder.Default.Encode(windowsUser)}
            </p>

            <p><b>Razlog:</b>
                {HtmlEncoder.Default.Encode(reason)}
            </p>
        </body>
        </html>
        """;

        return SendEmail(notification.Subject, body, "Task", token);
    }
}
