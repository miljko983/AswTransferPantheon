using System.Globalization;
using System.Net;
using System.Text;
using AswTransferToPantheon.Infrastructure.Models;

namespace AswTransferToPantheon.Services.Implementation;

public sealed partial class EmailNotificationService
{
    public Task<bool> SendDailyReportAsync(DailyReport report, CancellationToken token)
    {
        const string key = "DailyReport";
        if (!TryGetNotification(key, out var notification)) return Task.FromResult(false);
        var content = BuildDailyReport(report);
        var date = report.Day.ToString("dd.MM.yyyy");
        var html = notification.BodyTemplate?.Contains("{{Content}}") == true
            ? notification.BodyTemplate.Replace("{{Date}}", date).Replace("{{Content}}",content)
            : $"<html><body>{content}</body></html>";
        return SendEmail(notification.Subject.Replace("{{Date}}",date),html,key,token,
            report.Open.Count == 0 ? null : () => new System.Net.Mail.Attachment(
                new MemoryStream(DailyReportWorkbook.Create(report.Open), writable:false),
                $"Dokumenti_O_{report.Day:yyyy-MM-dd}.xlsx",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"));
    }

    internal static string BuildDailyReport(DailyReport r)
    {
        var b = new StringBuilder();
        var culture = CultureInfo.GetCultureInfo("sr-Latn-RS");
        string Money(decimal v) => v.ToString("N2", culture);
        void Row(params object[] values)
        {
            b.Append("<tr>");
            foreach (var value in values)
                b.Append("<td>").Append(WebUtility.HtmlEncode(value.ToString())).Append("</td>");
            b.Append("</tr>");
        }
        void Table(string title, string headers, bool alert = false)
        {
            var color = alert ? "#a22522" : "#174565";
            b.Append($"<h3 style='color:{color}'>{title}</h3><table border='1' cellpadding='6' cellspacing='0' style='border-collapse:collapse;border-color:#ccd6df'>");
            b.Append($"<tr style='background:{color};color:white'><th>{headers.Replace("|","</th><th>")}</th></tr>");
        }
        void End() => b.Append("</table>");
        b.Append($"<h2>ASW Transfer · Dnevni izveštaj za {r.Day:dd.MM.yyyy}.</h2>");
        Table("Pregled","Dokumenti|Nalozi|Artikli CL_WMS|Identi CENTROSINERGIJA|Ukupno za proveru (O)");
        Row(r.Documents.Sum(x=>x.Count),r.Journals.Sum(x=>x.Count),
            r.Items.Count(x=>x.Database=="CL_WMS"),r.Items.Count(x=>x.Database=="CENTROSINERGIJA"),r.Open.Count);
        End();
        const string columns = "Obrada|Vrsta|Naziv|Od|Do|Broj";
        if (r.Documents.Count > 0)
        {
            Table("Kreirani robni dokumenti", columns);
            foreach (var x in r.Documents) Row(x.Source,x.Type,x.Name,x.First,x.Last,x.Count);
            End();
        }
        if (r.Journals.Count > 0)
        {
            Table("Kreirani finansijski nalozi",columns+"|Duguje|Potražuje|Razlika|BO potraživanja (20%)");
            foreach (var x in r.Journals)
                Row(x.Source,x.Type,x.Name,x.First,x.Last,x.Count,Money(x.Debit),Money(x.Credit),
                    Money(x.Debit-x.Credit),x.Source=="BO" ? Money(x.Receivable) : "–");
            End();
        }
        if (r.Items.Count > 0)
        {
            Table("Novi artikli i identi","Baza|Šifra|Naziv");
            foreach (var x in r.Items) Row(x.Database,x.Code,x.Name);
            End();
        }
        if (r.UnconfirmedItems.Count > 0)
        {
            b.Append("<p>U Pantheonu postoje i novi zapisi bez potvrde da ih je kreirao Transfer. Nisu uključeni u zbir.</p>");
            Table("Provera porekla artikala i idenata","Baza|Evidencija|Broj");
            foreach (var g in r.UnconfirmedItems.GroupBy(x => (x.Database,x.Name)))
                Row(g.Key.Database,g.Key.Name,g.Count());
            End();
        }
        else if (r.Items.Count == 0)
            b.Append("<p>Nema evidentiranih novih artikala i idenata.</p>");

        if (r.Open.Count == 0) b.Append("<p>Nema dokumenata sa statusom O.</p>");
        else
        {
            Table($"Za proveru · svi dokumenti sa statusom O ({r.Open.Count})",
                "Datum kreiranja|Obrada|Vrsta|Broj",true);
            foreach (var g in r.Open.GroupBy(x => (Day:x.Created?.Date,x.Source,x.Type))
                         .OrderBy(x=>x.Key.Day).ThenBy(x=>x.Key.Source).ThenBy(x=>x.Key.Type))
                Row(g.Key.Day?.ToString("dd.MM.yyyy") ?? "–",g.Key.Source,g.Key.Type,g.Count());
            End();
            b.Append("<p>Kompletan spisak dokumenata sa statusom O nalazi se u Excel prilogu.</p>");
        }
        return b.ToString();
    }
}

