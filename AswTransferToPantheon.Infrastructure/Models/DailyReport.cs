namespace AswTransferToPantheon.Infrastructure.Models;

public sealed record DailyReport(DateTime Day, bool IsBo)
{
    public string Area => IsBo ? "DailyReportBO" : "DailyReportKifKufVlp";
    public string Label => IsBo ? "BO" : "KIF / KUF / VLP";

    public bool Includes(string source) => IsBo ? source == "BO" : source is "KIF" or "KUF" or "VLP";
    public List<DailyRange> Documents { get; } = [];
    public List<DailyRange> Journals { get; } = [];
    public List<DailyOpen> Open { get; } = [];
}

public sealed record DailyRange(string Source, string Type, string First, string Last, long Count, string Name,
    decimal Debit = 0, decimal Credit = 0, decimal Receivable = 0);
public sealed record DailyOpen(string Source, string Key, string Document, string Receiver, DateTime? Created, string Type);

