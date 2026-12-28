namespace AswTransferToPantheon.Infrastructure.Models;

public sealed record DailyReport(DateTime Day)
{
    public List<DailyRange> Documents { get; } = [];
    public List<DailyRange> Journals { get; } = [];
    public List<DailyItem> Items { get; } = [];
    public List<DailyItem> UnconfirmedItems { get; } = [];
    public List<DailyOpen> Open { get; } = [];
}

public sealed record DailyRange(string Source, string Type, string First, string Last, long Count, string Name,
    decimal Debit = 0, decimal Credit = 0, decimal Receivable = 0);
public sealed record DailyItem(string Database, string Code, string Name);
public sealed record DailyOpen(string Source, string Key, string Document, string Receiver, DateTime? Created, string Type);

