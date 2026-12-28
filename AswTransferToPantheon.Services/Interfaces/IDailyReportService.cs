namespace AswTransferToPantheon.Services.Interfaces;

public interface IDailyReportService
{
    Task<bool> SendOnceAsync(DateTime day, CancellationToken token);
}

