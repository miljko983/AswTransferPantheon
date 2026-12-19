using AswTransferToPantheon.Infrastructure.Models;

namespace AswTransferToPantheon.Services.Implementation;

public sealed partial class EmailNotificationService
{
    private readonly TransferJournal? journal;
    // Parallel schedules share the service, but not the outcome of their SMTP calls.
    private readonly AsyncLocal<MailAttempt?> currentAttempt = new();

    private void SetDelivery(string status)
    {
        if (currentAttempt.Value is not { } attempt) return;
        attempt.Status = status;
        if (status == "SMTP_PRIHVATIO") attempt.Accepted = DateTime.UtcNow;
    }

    private async Task Record(string group, string task, string kind, string template,
        Func<IEnumerable<JournalRow>> rows, Func<Task> send, CancellationToken token)
    {
        if (journal == null) { await send(); return; }
        var attempt = new MailAttempt();
        var saved = false;
        var closing = template == "Task.ApplicationClosing";
        using var closeBudget = closing ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        closeBudget?.CancelAfter(650);
        try
        {
            using var table = TransferJournal.BuildBatch(attempt.Id, group, task, kind, template, rows());
            if (table.Rows.Count > 0)
            {
                await journal.Insert(table, closeBudget?.Token ?? token);
                saved = true;
            }
        }
        catch (Exception ex) { journal.Report(ex); }

        var previous = currentAttempt.Value;
        currentAttempt.Value = attempt;
        try
        {
            if (!TryGetNotification(template, out _)) attempt.Status = "ISKLJUCENO";
            await send();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (attempt.Accepted == null) attempt.Status = "NEPOZNATO";
            throw;
        }
        catch (Exception ex)
        {
            if (attempt.Status == "PRESKOCENO") attempt.Status = "GRESKA_SLANJA";
            // Keep the next notification independent of a failed SMTP operation.
            try { emailHistoryLogger.Error(group, task, $"Slanje {template} nije uspelo.", ex); }
            catch { System.Diagnostics.Trace.TraceError("Slanje obaveštenja nije uspelo."); }
            if (closing || template == "Startup.Test") throw;
        }
        finally
        {
            currentAttempt.Value = previous;
            if (saved)
            {
                try { await journal.Finish(attempt, closing ? token : CancellationToken.None); }
                catch (Exception ex) { journal.Report(ex); }
            }
        }
    }

    private static string Kind(string task) => task.ToUpperInvariant() switch
    {
        "KIF" or "KIFOBRADA" => "KIF",
        "KUF" or "KUFOBRADA" => "KUF",
        "VLPIZVSVE" or "VLPOBRADA" => "VLP",
        "BODOKUMENTI" => "BO",
        "ARTIKLI" => "ARTIKLI",
        "KREIRANJEIDENATA" => "IDENTI",
        "KREIRANJEDOKUMENATA_CL_WMS" => "CL_WMS",
        "NALOZI" => "NALOZI",
        _ => "SISTEM"
    };

    public Task SendTestEmail(CancellationToken token) =>
        Record("Application","Startup","SISTEM","Startup.Test",
            () => [new("INFO","Aplikacija pokrenuta.")], () => SendTestEmailCore(token),token);

    public Task SendApplicationClosingEmail(string reason, CancellationToken token) =>
        Record("Application","Shutdown","SISTEM","Task.ApplicationClosing",
            () => [new("INFO",reason)], () => SendApplicationClosingEmailCore(reason,token),token);

    public Task SendTaskErrorEmail(string group, string task, string message, Exception exception,
        CancellationToken token, string notificationKey = "Task.Error") =>
        Record(group,task,Kind(task),notificationKey,
            () => [new(notificationKey == "Task.CriticalError" ? "KRITICNO" : "GRESKA",message,"Obrada")],
            () => SendTaskErrorEmailCore(group,task,message,exception,token,notificationKey),token);

    private static IEnumerable<JournalRow> BadRows(IEnumerable<BadRecordInfo> records,string phase) =>
        records.Select(x => new JournalRow("GRESKA",x.Message,phase,Source:x.TableName,SourceKey:x.Key));

    public Task SendBadRecordsSummaryEmail(string group,string task,List<BadRecordInfo> records,CancellationToken token) =>
        Record(group,task,Kind(task),task+".BadRecords",() => BadRows(records,"Prenos"),
            () => SendBadRecordsSummaryEmailCore(group,task,records,token),token);

    public Task SendDocumentCreationErrorsSummaryEmail(string group,string task,List<BadRecordInfo> errors,CancellationToken token) =>
        Record(group,task,"CL_WMS","Dokumenti.CreationErrors",() => BadRows(errors,"Kreiranje"),
            () => SendDocumentCreationErrorsSummaryEmailCore(group,task,errors,token),token);

    public Task SendCreatedDocumentsSummaryEmail(string group,string task,List<CreatedDocumentInfo> docs,CancellationToken token) =>
        Record(group,task,"CL_WMS","Dokumenti.Created",
            () => docs.Select(x => new JournalRow("USPEH","Kreirani dokumenti " + x.DocumentName,
                "Kreiranje",x.AcDocType,From:x.NumberFrom,To:x.NumberTo)),
            () => SendCreatedDocumentsSummaryEmailCore(group,task,docs,token),token);

    public Task SendCreatedArticlesSummaryEmail(string group,string task,List<CreatedArticleInfo> articles,CancellationToken token) =>
        Record(group,task,"ARTIKLI","Artikli.Created",
            () => articles.Select(x => new JournalRow("USPEH","Kreiran artikal " + x.AcName,"Kreiranje",SourceKey:x.AcIdent)),
            () => SendCreatedArticlesSummaryEmailCore(group,task,articles,token),token);

    public Task SendCreatedIdentiCentrosinergijaSummaryEmail(string group,string task,List<CreatedIdentCentrosinergijaInfo> items,CancellationToken token) =>
        Record(group,task,"IDENTI","KreiranjeIdenata.Created",
            () => items.Select(x => new JournalRow("USPEH","Kreiran ident " + x.SifraIdenta,"Kreiranje",
                SourceKey:x.SifraIdenta,Date:x.DatumKreiranja)),
            () => SendCreatedIdentiCentrosinergijaSummaryEmailCore(group,task,items,token),token);

    internal static IEnumerable<JournalRow> Ranges(IEnumerable<(string Type,string Key)> docs, DateTime? date, string? import = null)
    {
        foreach (var group in docs.GroupBy(x => x.Type))
        {
            var keys = group.Select(x => x.Key).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            yield return new("USPEH","Kreirani dokumenti","Kreiranje",group.Key,From:keys.FirstOrDefault(),
                To:keys.LastOrDefault(),Count:keys.Length > 0 ? keys.Length : null,Date:date,Import:import);
        }
    }

    internal static IEnumerable<JournalRow> KifRows(KifDocumentRunResult result, bool errors)
    {
        if (errors)
        {
            if (!result.HasErrors) yield break;
            foreach (var x in GetKifEmailErrors(result))
                yield return new("GRESKA",x.Poruka,x.Faza,x.AcDocType,x.AcKey,Source:x.Procedura,
                    SourceKey:x.KifId?.ToString(),Error:x.BrojGreske,Date:result.Datum,Check:result.SamoProvera);
            yield break;
        }
        if (!result.HasNewWork) yield break;
        foreach (var row in Ranges(result.Documents.Where(x => x.Status == "Kreiran")
            .Select(x => (x.AcDocType,x.AcKey)),result.Datum)) yield return row;
        foreach (var x in result.Postings.Where(x => x.Status == "Knjizen")
            .DistinctBy(x => (x.VrstaRoba,x.VrstaNaloga,x.Nalog)))
            yield return new("USPEH","Proknjiženo na nalog " + x.VrstaNaloga,"Knjiženje",x.VrstaRoba,
                Journal:x.Nalog,Date:x.Datum);
    }

    public Task SendKifDocumentSuccessEmail(string group,string task,KifDocumentRunResult result,CancellationToken token) =>
        Record(group,task,"KIF","KifObrada.Completed",() => KifRows(result,false),
            () => SendKifDocumentSuccessEmailCore(group,task,result,token),token);
    public Task SendKifDocumentErrorsEmail(string group,string task,KifDocumentRunResult result,CancellationToken token) =>
        Record(group,task,"KIF","KifObrada.Errors",() => KifRows(result,true),
            () => SendKifDocumentErrorsEmailCore(group,task,result,token),token);

    internal static IEnumerable<JournalRow> WmsRows(WmsDocumentRunResult result,bool errors)
    {
        var import = result.ImportId?.ToString();
        if (errors)
        {
            if (!result.HasErrors) yield break;
            foreach (var x in GetWmsEmailErrors(result))
                yield return new("GRESKA",x.Poruka,x.Faza,x.AcDocType,x.AcKey,Journal:x.Broj,Source:x.Procedura,
                    SourceKey:x.NalogId,Error:x.BrojGreske,Date:x.Datum,Import:import,Check:result.SamoProvera || result.Summary?.SamoProvera == true);
            yield break;
        }
        if (!result.HasNewWork) yield break;
        foreach (var row in Ranges(result.Journals.Where(x => x.Status == "Kreiran" && !string.IsNullOrWhiteSpace(x.AcKey))
            .Select(x => (x.AcDocType,x.AcKey)),result.DatumOd == result.DatumDo ? result.DatumOd : null,import)) yield return row;
    }

    public Task SendWmsDocumentSuccessEmail(string group,string task,WmsDocumentRunResult result,CancellationToken token) =>
        Record(group,task,WmsKind(result),WmsKind(result) == "KUF" ? "KufObrada.Completed" : "VlpObrada.Completed",
            () => WmsRows(result,false),() => SendWmsDocumentSuccessEmailCore(group,task,result,token),token);
    public Task SendWmsDocumentErrorsEmail(string group,string task,WmsDocumentRunResult result,CancellationToken token) =>
        Record(group,task,WmsKind(result),WmsKind(result) == "KUF" ? "KufObrada.Errors" : "VlpObrada.Errors",
            () => WmsRows(result,true),() => SendWmsDocumentErrorsEmailCore(group,task,result,token),token);

    internal static IEnumerable<JournalRow> BoRows(BoDocumentRunResult result)
    {
        var import = result.ImportId?.ToString();
        foreach (var group in result.Documents.GroupBy(x => (Type:x.VrstaDokumenta?.Trim(),
            Journal:x.Nalog?.Trim(),JournalType:x.VrstaNaloga?.Trim())))
        {
            var keys = group.Select(x => x.RobniDokument?.Trim()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Order(StringComparer.Ordinal).ToArray();
            yield return new(result.SamoProvera ? "INFO" : "USPEH",result.SamoProvera ? "Provera dokumenata" : "Kreirani dokumenti",
                "Kreiranje",group.Key.Type,From:keys.FirstOrDefault(),To:keys.LastOrDefault(),Count:group.Count(),
                Journal:group.Key.Journal,Date:result.Datum,Import:import,Check:result.SamoProvera);
        }
        foreach (var x in result.Errors)
            yield return new("GRESKA",x.Poruka,x.Faza,Source:x.Procedura,SourceKey:string.IsNullOrWhiteSpace(x.IzvorniBroj) ? x.Dokument : x.IzvorniBroj,
                Error:x.BrojGreske,Date:result.Datum,Import:import,Check:result.SamoProvera);
        if (result.Errors.Count == 0 && (result.HasErrors || result.Documents.Count == 0))
            yield return new(result.HasErrors ? "GRESKA" : result.SamoProvera ? "INFO" : "USPEH",
                $"BO {result.Status}, knjiženo {result.Summary?.KnjizenoDokumenata}, preostalo {result.Summary?.PreostaloDokumenataZaDatum}",
                "Obrada",Journal:result.Summary?.Nalog,Date:result.Datum,Import:import,Check:result.SamoProvera);
    }
}
