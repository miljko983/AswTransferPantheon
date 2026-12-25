namespace AswTransferToPantheon.Infrastructure.Configuration;

public sealed class SchedulerConfiguration
{
    public int ClWmsCommandTimeoutSeconds { get; set; } = 3600;

    public List<DailyTask> DailyTasks { get; set; } = [];

    public List<PeriodicTask> PeriodicTasks { get; set; } = [];

    public List<NaloziTaskConfiguration> NaloziTasks { get; set; } = [];
    public List<BoDocumentTaskConfiguration> BODocumentTasks { get; set; } = [];
    public KifDocumentProcessingConfiguration KIFDocumentProcessing { get; set; } = new();
    public WmsDocumentProcessingConfiguration KUFDocumentProcessing { get; set; } = new();

    public WmsDocumentProcessingConfiguration VLPDocumentProcessing { get; set; } = new();
}