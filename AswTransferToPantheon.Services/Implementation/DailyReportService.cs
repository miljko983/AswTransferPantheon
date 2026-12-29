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
        var reports = new[] { new DailyReport(day.Date, false), new DailyReport(day.Date, true) };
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
            DailyReport? Target() => reports.FirstOrDefault(x => x.Includes(Text(0)));
            while (await r.ReadAsync(token))
                Target()?.Documents.Add(new(Text(0),Text(1),Text(2),Text(3),r.GetInt64(4),Text(5)));
            await Next();
            while (await r.ReadAsync(token))
                Target()?.Journals.Add(new(Text(0),Text(1),Text(2),Text(3),r.GetInt64(4),Text(8),
                    Convert.ToDecimal(r[5]),Convert.ToDecimal(r[6]),Convert.ToDecimal(r[7])));
            await Next(); // Artikli i identi nisu deo ovih izveštaja.
            await Next();
            while (await r.ReadAsync(token))
                Target()?.Open.Add(new(Text(0),Text(1),Text(2),Text(3),r.IsDBNull(4) ? null : r.GetDateTime(4),
                    r.FieldCount > 5 ? Text(5) : Text(1).Length >= 6 ? Text(1).Substring(2,4) : "–"));
            while (await r.NextResultAsync(token)) { }
        }

        var done = true;
        foreach (var report in reports)
        {
            try { done &= await SendAreaAsync(report, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                done = false;
                log.Error("DailyReport",report.Area,$"Slanje za {day:d} nije potvrđeno.",ex);
            }
        }
        return done;
    }

    private async Task<bool> SendAreaAsync(DailyReport report, CancellationToken token)
    {
        var day = report.Day;
        await using var db = new SqlConnection(settings.Value.Transfer);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.Parameters.Add("@Day",SqlDbType.Date).Value = day;
        cmd.Parameters.Add("@Area",SqlDbType.VarChar,40).Value = report.Area;
        cmd.CommandText = "SELECT State FROM dbo._tb_TransferDailyMailPoOblasti WHERE ReportDate=@Day AND Oblast=@Area";
        if (await cmd.ExecuteScalarAsync(token) is string state)
        {
            log.Info("DailyReport",report.Area,$"{day:d} već evidentiran ({state}).");
            return true;
        }
        cmd.CommandType = CommandType.Text;
        cmd.CommandText = "INSERT dbo._tb_TransferDailyMailPoOblasti(ReportDate,Oblast,State) VALUES(@Day,@Area,'Sending')";
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { return true; }

        bool sent;
        try { sent = await mail.SendDailyReportAsync(report, token); }
        catch
        {
            // Kod prekida posle SMTP prihvatanja ne ponavljati slanje naslepo.
            cmd.CommandText = "UPDATE dbo._tb_TransferDailyMailPoOblasti SET State='Unknown' WHERE ReportDate=@Day AND Oblast=@Area";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
            throw;
        }

        cmd.CommandText = sent
            ? "UPDATE dbo._tb_TransferDailyMailPoOblasti SET State='Sent',AcceptedUtc=SYSUTCDATETIME() WHERE ReportDate=@Day AND Oblast=@Area"
            : "DELETE dbo._tb_TransferDailyMailPoOblasti WHERE ReportDate=@Day AND Oblast=@Area AND State='Sending'";
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        log.Info("DailyReport",report.Area, sent ? $"Poslat izveštaj za {day:d}."
            : "Proverite DailyReport primaoce i podešavanja mejla.");
        return sent;
    }
}

