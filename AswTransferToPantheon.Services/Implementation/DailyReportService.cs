using System.Data;
using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Infrastructure.Models;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace AswTransferToPantheon.Services.Implementation;

public sealed class DailyReportService(IOptions<ConnectionStrings> settings,
    IEmailNotificationService mail, ITransferFileLogger log) : IDailyReportService
{
    public async Task<bool> SendOnceAsync(DateTime day, CancellationToken token)
    {
        await using var db = new SqlConnection(settings.Value.Transfer);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.Parameters.Add("@Day", SqlDbType.Date).Value = day.Date;
        cmd.CommandText = "SELECT State FROM dbo._tb_TransferDailyMail WHERE ReportDate=@Day";
        if (await cmd.ExecuteScalarAsync(token) is string state)
        {
            log.Info("DailyReport","DailyReport",$"{day:d} već evidentiran ({state}).");
            return true;
        }

        var report = new DailyReport(day.Date);
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandText = "dbo._pr_TransferDailyReport";
        cmd.CommandTimeout = 180;
        await using (var r = await cmd.ExecuteReaderAsync(token))
        {
            string Text(int i) => r[i].ToString()?.Trim() ?? "";
            async Task Next()
            {
                if (!await r.NextResultAsync(token))
                    throw new DataException("Nepotpun rezultat dnevnog izveštaja.");
            }
            while (await r.ReadAsync(token))
                report.Documents.Add(new(Text(0),Text(1),Text(2),Text(3),r.GetInt64(4),Text(5)));
            await Next();
            while (await r.ReadAsync(token))
                report.Journals.Add(new(Text(0),Text(1),Text(2),Text(3),r.GetInt64(4),Text(8),
                    Convert.ToDecimal(r[5]),Convert.ToDecimal(r[6]),Convert.ToDecimal(r[7])));
            await Next();
            while (await r.ReadAsync(token))
                report.Items.Add(new(Text(0),Text(1),Text(2)));
            await Next();
            while (await r.ReadAsync(token))
                report.Open.Add(new(Text(0),Text(1),Text(2),Text(3),r.IsDBNull(4) ? null : r.GetDateTime(4),
                    r.FieldCount > 5 ? Text(5) : Text(1).Length >= 6 ? Text(1).Substring(2,4) : "–"));
            if (await r.NextResultAsync(token))
                while (await r.ReadAsync(token))
                    report.UnconfirmedItems.Add(new(Text(0),Text(1),Text(3)));
        }

        // Jedinstven datum rezervišemo pre SMTP poziva, čak i ako rade dve instance.
        cmd.CommandType = CommandType.Text;
        cmd.CommandText = "INSERT dbo._tb_TransferDailyMail(ReportDate,State) VALUES(@Day,'Sending')";
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { return true; }

        bool sent;
        try { sent = await mail.SendDailyReportAsync(report, token); }
        catch
        {
            // Kod prekida posle SMTP prihvatanja ne ponavljati slanje naslepo.
            cmd.CommandText = "UPDATE dbo._tb_TransferDailyMail SET State='Unknown' WHERE ReportDate=@Day";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
            throw;
        }

        cmd.CommandText = sent
            ? "UPDATE dbo._tb_TransferDailyMail SET State='Sent',AcceptedUtc=SYSUTCDATETIME() WHERE ReportDate=@Day"
            : "DELETE dbo._tb_TransferDailyMail WHERE ReportDate=@Day AND State='Sending'";
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        log.Info("DailyReport","DailyReport", sent ? $"Poslat izveštaj za {day:d}."
            : "Proverite DailyReport primaoce i podešavanja mejla.");
        return sent;
    }
}

