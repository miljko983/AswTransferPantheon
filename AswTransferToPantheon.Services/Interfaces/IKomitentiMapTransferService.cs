namespace AswTransferToPantheon.Services.Interfaces;

public interface IKomitentiMapTransferService
{
    Task<(long Read, int Inserted, int Updated)> TransferAsync(int batchSize, CancellationToken token);
}
