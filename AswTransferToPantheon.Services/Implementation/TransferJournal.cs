using System.Data;
using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AswTransferToPantheon.Services.Implementation;

internal sealed record JournalRow(string Outcome, string Message, string? Phase = null,
    string? DocType = null, string? Key = null, string? From = null, string? To = null,
    int? Count = null, string? Journal = null, string? Source = null, string? SourceKey = null,
    int? Error = null, DateTime? Date = null, string? Import = null, bool Check = false);

internal sealed class MailAttempt
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Status { get; set; } = "PRESKOCENO";
    public DateTime? Accepted { get; set; }
    public HashSet<int> Skipped { get; } = new();
}

public sealed class TransferJournal : BackgroundService
{
    private readonly string connection;
    private readonly ITransferFileLogger log;

    public TransferJournal(IOptions<ConnectionStrings> settings, ITransferFileLogger log)
    {
        this.log = log;
        var builder = new SqlConnectionStringBuilder(settings.Value.Transfer)
        {
            ConnectTimeout = 4, ConnectRetryCount = 0, ApplicationName = "ASW Transfer Journal"
        };
        connection = builder.ConnectionString;
    }

    internal void Report(Exception error)
    {
        try { log.Error("Application", "TransferJournal", "Greška evidencije obaveštenja.", error); }
        catch { System.Diagnostics.Trace.TraceError("TransferJournal: " + error.GetType().Name); }
    }

    internal static DataTable BuildBatch(Guid id, string group, string task, string kind,
        string template, IEnumerable<JournalRow> rows)
    {
        var table = new DataTable();
        foreach (var column in new[] { "IzvrsenjeId", "PaketMailaId" })
            table.Columns.Add(column, typeof(Guid));
        foreach (var column in new[] { "Stavka", "BrojDokumenata", "BrojGreske" })
            table.Columns.Add(column, typeof(int));
        table.Columns.Add("PoslovniDatum", typeof(DateTime));
        table.Columns.Add("SamoProvera", typeof(bool));
        foreach (var column in new[] { "Aplikacija", "Grupa", "Zadatak", "Vrsta", "KljucObavestenja",
            "Ishod", "Faza", "Izvor", "IzvorniKljuc", "AcDocType", "AcKey", "AcKeyOd", "AcKeyDo",
            "Nalog", "Poruka", "ImportId", "MailStatus" })
            table.Columns.Add(column, typeof(string));

        static object Field(string? value, int size)
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text)) return DBNull.Value;
            if (text.Length <= size) return text;
            return text[..(char.IsHighSurrogate(text[size-1]) ? size-1 : size)];
        }

        foreach (var row in rows)
            table.Rows.Add(id, id, table.Rows.Count + 1, row.Count, row.Error, row.Date?.Date, row.Check,
                "AswTransferToPantheon", Field(group,256) is string g ? g : "Application",
                Field(task,128) is string t ? t : "Task", kind, Field(template,200), row.Outcome,
                Field(row.Phase,128), Field(row.Source,256), Field(row.SourceKey,512), Field(row.DocType,50),
                Field(row.Key,100), Field(row.From,100), Field(row.To,100), Field(row.Journal,100),
                Field(row.Message,2000) is string message ? message : "Bez opisa", Field(row.Import,64), "NA_CEKANJU");
        return table;
    }

    internal async Task Insert(DataTable table, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await using var db = new SqlConnection(connection);
        await db.OpenAsync(timeout.Token);
        using var bulk = new SqlBulkCopy(db, SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.UseInternalTransaction, null)
        {
            DestinationTableName = "dbo._tb_TransferObavestenja", BulkCopyTimeout = 7
        };
        foreach (DataColumn column in table.Columns)
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        await bulk.WriteToServerAsync(table, timeout.Token);
    }

    internal async Task Finish(MailAttempt attempt, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await using var db = new SqlConnection(connection);
        await db.OpenAsync(timeout.Token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE j SET MailStatus = CASE WHEN s.n IS NULL THEN @status ELSE 'PRESKOCENO' END,
                SmtpPrihvatioUtc = CASE WHEN s.n IS NULL THEN @accepted END
            FROM dbo._tb_TransferObavestenja j
            LEFT JOIN (SELECT v.value('(./text())[1]', 'int') AS n FROM @skip.nodes('/i') AS t(v)) s
                ON j.Stavka = s.n
            WHERE j.PaketMailaId = @id AND j.MailStatus = 'NA_CEKANJU';
            """;
        cmd.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = attempt.Id;
        cmd.Parameters.Add("@status", SqlDbType.VarChar,24).Value = attempt.Status;
        cmd.Parameters.Add("@accepted", SqlDbType.DateTime2).Value = (object?)attempt.Accepted ?? DBNull.Value;
        cmd.Parameters.Add("@skip", SqlDbType.Xml).Value = string.Concat(attempt.Skipped.Select(n => $"<i>{n}</i>"));
        await cmd.ExecuteNonQueryAsync(timeout.Token);
    }

    internal static DateTime NextCleanup(DateTime now)
    {
        var evening = now.Date.AddHours(23);
        return evening > now ? evening : evening.AddDays(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = new SqlConnection(connection);
                await db.OpenAsync(stoppingToken);
                using var cmd = db.CreateCommand();
                // At startup catch up only if there are expired rows. The time index covers this check.
                cmd.CommandText = """
                    IF EXISTS (SELECT 1 FROM dbo._tb_TransferObavestenja
                               WHERE DogadjajUtc < DATEADD(day, -7, SYSUTCDATETIME()))
                        EXEC dbo.usp_OcistiTransferObavestenja;
                    """;
                await cmd.ExecuteNonQueryAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Report(ex); }
            var now = DateTime.Now;
            await Task.Delay(NextCleanup(now).ToUniversalTime() - now.ToUniversalTime(), stoppingToken);
        }
    }
}
