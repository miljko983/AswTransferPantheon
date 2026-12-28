using AswTransferToPantheon.Infrastructure.Configuration;

namespace AswTransferToPantheon.Services.Implementation;

public partial class TaskSchedulerService
{
    internal static DateTime NextDailyReport(DateTime now, TimeSpan start, bool catchUp)
    {
        var due = now.Date.Add(start);
        return now <= due || catchUp ? due : due.AddDays(1);
    }

    private async Task ScheduleDailyReport(DailyReportConfiguration options)
    {
        if (!options.Enabled) return;
        var token = cancellationTokenSource.Token;
        if (options.Start < TimeSpan.Zero || options.Start >= TimeSpan.FromDays(1))
        {
            LogAction?.Invoke("DailyReport: neispravan termin u Scheduler konfiguraciji.");
            return;
        }

        var due = NextDailyReport(DateTime.Now, options.Start, options.ExecuteOnStartup);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.Now;
                if (now < due)
                {
                    var wait = due - now;
                    await Task.Delay(wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait, token);
                    continue;
                }
                var day = due.Date.AddDays(-1);
                if (await dailyReportService.SendOnceAsync(day, token))
                {
                    due = due.AddDays(1);
                    continue;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                transferFileLogger.Error("DailyReport","DailyReport","Dnevni izveštaj nije potvrđen.",ex);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), token);
        }
    }
}

