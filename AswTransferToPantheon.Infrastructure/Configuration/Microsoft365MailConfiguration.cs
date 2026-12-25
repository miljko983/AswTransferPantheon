namespace AswTransferToPantheon.Infrastructure.Configuration;

public sealed class Microsoft365MailConfiguration
{
    public string Mailbox { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
}
