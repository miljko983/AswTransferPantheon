using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Oracle.ManagedDataAccess.Client;

namespace AswTransferToPantheon.Services.Implementation;

public sealed class KomitentiMapTransferService(IOptions<ConnectionStrings> options) : IKomitentiMapTransferService
{
    public async Task<(long Read, int Inserted, int Updated)> TransferAsync(int batchSize, CancellationToken token)
    {
        var settings = options.Value;
        await using var sql = new SqlConnection(settings.Transfer);
        await sql.OpenAsync(token);
        await using var cmd = sql.CreateCommand();
        cmd.CommandTimeout = 600;
        // Required for the indexed view on KOMITENTIMAP. Stage before locking the target.
        cmd.CommandText = """
            SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;
            SET NUMERIC_ROUNDABORT OFF;
            SET XACT_ABORT ON;
            SELECT TOP (0) ID,KOMITENTTIP,KOMITENT,EXTERNALCODE,NAZIV,SVRHA
            INTO #Map FROM dbo.KOMITENTIMAP;
            """;
        await cmd.ExecuteNonQueryAsync(token);

        var source = new OracleConnectionStringBuilder
        {
            UserID = settings.AswUser, Password = settings.AswPassword, DataSource = settings.AswDataSource
        };
        await using (var oracle = new OracleConnection(source.ConnectionString))
        {
            await oracle.OpenAsync(token);
            await using var query = oracle.CreateCommand();
            query.CommandText = "SELECT ID,KOMITENTTIP,KOMITENT,EXTERNALCODE,NAZIV,SVRHA FROM IIS.KOMITENTIMAP";
            query.CommandTimeout = 600;
            await using var rows = await query.ExecuteReaderAsync(token);
            using var bulk = new SqlBulkCopy(sql)
            {
                DestinationTableName = "#Map", BatchSize = batchSize > 0 ? batchSize : 1000,
                BulkCopyTimeout = 600, EnableStreaming = true
            };
            foreach (var name in new[] { "ID", "KOMITENTTIP", "KOMITENT", "EXTERNALCODE", "NAZIV", "SVRHA" })
                bulk.ColumnMappings.Add(name, name);
            await bulk.WriteToServerAsync(rows, token);
        }

        cmd.CommandText = "CREATE UNIQUE CLUSTERED INDEX IX_Map ON #Map(ID);";
        await cmd.ExecuteNonQueryAsync(token);
        await using var tx = (SqlTransaction)await sql.BeginTransactionAsync(token);
        cmd.Transaction = tx;
        cmd.CommandText = """
            SET NOCOUNT ON;
            DECLARE @updated int, @inserted int;
            UPDATE d SET KOMITENTTIP=s.KOMITENTTIP,KOMITENT=s.KOMITENT,
                         EXTERNALCODE=s.EXTERNALCODE,NAZIV=s.NAZIV,SVRHA=s.SVRHA
            FROM dbo.KOMITENTIMAP d WITH (UPDLOCK,HOLDLOCK)
            JOIN #Map s ON s.ID=d.ID
            WHERE EXISTS (
                SELECT CONVERT(varbinary(2),s.KOMITENTTIP),s.KOMITENT,CONVERT(varbinary(100),s.EXTERNALCODE),
                       CONVERT(varbinary(300),s.NAZIV),CONVERT(varbinary(40),s.SVRHA)
                EXCEPT
                SELECT CONVERT(varbinary(2),d.KOMITENTTIP),d.KOMITENT,CONVERT(varbinary(100),d.EXTERNALCODE),
                       CONVERT(varbinary(300),d.NAZIV),CONVERT(varbinary(40),d.SVRHA)
            );
            SET @updated=@@ROWCOUNT;
            INSERT dbo.KOMITENTIMAP(ID,KOMITENTTIP,KOMITENT,EXTERNALCODE,NAZIV,SVRHA)
            SELECT ID,KOMITENTTIP,KOMITENT,EXTERNALCODE,NAZIV,SVRHA FROM #Map s
            WHERE NOT EXISTS (SELECT 1 FROM dbo.KOMITENTIMAP d WITH (UPDLOCK,HOLDLOCK) WHERE d.ID=s.ID);
            SET @inserted=@@ROWCOUNT;
            SELECT COUNT_BIG(*),@inserted,@updated FROM #Map;
            """;
        (long, int, int) result;
        await using (var counts = await cmd.ExecuteReaderAsync(token))
        {
            await counts.ReadAsync(token);
            result = (counts.GetInt64(0), counts.GetInt32(1), counts.GetInt32(2));
        }
        await tx.CommitAsync(token);
        return result;
    }
}
