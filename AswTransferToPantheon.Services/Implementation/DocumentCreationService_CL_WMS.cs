using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Infrastructure.Models;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Data;

namespace AswTransferToPantheon.Services.Implementation;

internal sealed class ClWmsTimeoutException(string message, SqlException cause)
    : TimeoutException(message, cause);

public sealed class DocumentCreationService_CL_WMS : IDocumentCreationService_CL_WMS
{
    private readonly ConnectionStrings connectionStrings;

    public Action<string>? LogAction { get; set; }
    public Action<CreatedDocumentInfo>? CreatedDocumentAction { get; set; }
    public Action<BadRecordInfo>? CreationErrorAction { get; set; }

    private readonly int timeoutSeconds;

    public DocumentCreationService_CL_WMS(IOptions<ConnectionStrings> connectionStrings,
        IOptions<SchedulerConfiguration> scheduler)
    {
        this.connectionStrings = connectionStrings.Value;
        var configured = scheduler.Value.ClWmsCommandTimeoutSeconds;
        timeoutSeconds = configured > 0 ? configured : 3600;
    }

    public async Task Execute(string? orgJedLike, bool usePriceCalculation, int? maxDocuments,
    CancellationToken token)
    {
        var runId = Guid.NewGuid();

        LogAction?.Invoke($"Kreiranje CL_WMS dokumenata. RunID={runId}, " +
            $"MaxDocuments={maxDocuments}, SQL timeout={timeoutSeconds} s.");

        await using var connection = new SqlConnection(connectionStrings.Transfer);

        await connection.OpenAsync(token);

        await using var command = connection.CreateCommand();

        command.CommandText = "dbo._pr_KreiranjeDokumenata_CL_WMS";

        command.CommandType = CommandType.StoredProcedure;

        command.CommandTimeout = timeoutSeconds;
        command.Parameters.Add("@RunID", SqlDbType.UniqueIdentifier).Value = runId;

        command.Parameters.Add("@OrgJedLike", SqlDbType.NVarChar, 20).Value = (object?)orgJedLike ?? DBNull.Value;

        command.Parameters.Add("@UsePriceCalculation", SqlDbType.Bit).Value = usePriceCalculation;

        command.Parameters.Add("@MaxDocuments", SqlDbType.Int).Value = (object?)maxDocuments ?? DBNull.Value;

        // Older versions return only the two final result sets.
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = """
                SELECT COUNT(*) FROM sys.parameters
                WHERE object_id=OBJECT_ID(N'dbo._pr_KreiranjeDokumenata_CL_WMS')
                  AND name=N'@ClWmsProgress';
                """;
            if (await probe.ExecuteScalarAsync(token) is 1)
                command.Parameters.Add("@ClWmsProgress", SqlDbType.Bit).Value = true;
        }

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await ReadResults(command, runId, token);
        }
        catch (SqlException ex) when (ex.Number == -2 && !token.IsCancellationRequested)
        {
            throw new ClWmsTimeoutException(
                $"SQL timeout pri kreiranju CL_WMS dokumenata posle {elapsed.Elapsed.TotalSeconds:F0} s. " +
                $"RunID={runId}. Moguće je da je deo dokumenata već potvrđen. " +
                "Proveriti _tb_KreiranaDokumenta_CLWMS i _tb_GreskeKreiranjaDokumenata_CLWMS pre ponavljanja.", ex);
        }

        LogAction?.Invoke($"CL_WMS RunID={runId}, trajanje SQL obrade {elapsed.Elapsed.TotalSeconds:F1} s.");
        await ReadCreationErrors(connection, runId, token);
    }

    private async Task ReadResults(SqlCommand command, Guid runId, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(token);

        while (reader.FieldCount == 3 && reader.GetName(0) == "ClWmsProgressRunID")
        {
            if (!await reader.ReadAsync(token) || reader.GetGuid(0) != runId)
                throw new InvalidOperationException($"CL_WMS neispravan izveštaj napretka. RunID={runId}.");
            var done = reader.GetInt32(1);
            var errors = reader.GetInt32(2);
            try
            {
                LogAction?.Invoke($"CL_WMS RunID={runId}, obrađeno {done + errors}, uspešno {done}, grešaka {errors}.");
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.Message); }
            if (!await reader.NextResultAsync(token))
                throw new InvalidOperationException($"CL_WMS nedostaje završni rezultat. RunID={runId}.");
        }

        if (await reader.ReadAsync(token))
        {
            var runIdOrdinal = reader.GetOrdinal("RunID");

            if (reader.IsDBNull(runIdOrdinal) || reader.GetGuid(runIdOrdinal) != runId)
                throw new InvalidOperationException($"CL_WMS nije potvrdio RunID={runId}.");

            var successful = reader.IsDBNull(reader.GetOrdinal("UspesnoKreirano")) ? 0 : reader.GetInt32(reader.GetOrdinal("UspesnoKreirano"));

            var failed = reader.IsDBNull(reader.GetOrdinal("NeuspesnoKreirano"))? 0 : reader.GetInt32(reader.GetOrdinal("NeuspesnoKreirano"));

            LogAction?.Invoke($"Kreiranje CL_WMS dokumenata - završeno. " + $"Uspešno: {successful}, neuspešno: {failed}.");
        }

        else
        {
            throw new InvalidOperationException($"CL_WMS nije vratio rezultat za RunID={runId}.");
        }

        if (await reader.NextResultAsync(token))
        {
            var docTypeOrdinal = reader.GetOrdinal("AcDocType");

            var documentNameOrdinal = reader.GetOrdinal("DocumentName");

            var numberFromOrdinal = reader.GetOrdinal("NumberFrom");

            var numberToOrdinal = reader.GetOrdinal("NumberTo");

            while (await reader.ReadAsync(token))
            {
                CreatedDocumentAction?.Invoke(new CreatedDocumentInfo
                    {
                        AcDocType = reader.IsDBNull(docTypeOrdinal) ? string.Empty : reader.GetValue(docTypeOrdinal) ?.ToString() ?? string.Empty,

                        DocumentName = reader.IsDBNull(documentNameOrdinal) ? string.Empty : reader.GetValue(documentNameOrdinal) ?.ToString() ?? string.Empty,

                        NumberFrom = reader.IsDBNull(numberFromOrdinal) ? string.Empty : reader.GetValue(numberFromOrdinal) ?.ToString() ?? string.Empty,

                        NumberTo = reader.IsDBNull(numberToOrdinal) ? string.Empty : reader.GetValue(numberToOrdinal) ?.ToString() ?? string.Empty
                    });
            }
        }


    }

    private async Task ReadCreationErrors(SqlConnection connection, Guid runId, CancellationToken token)
    {
        await using var command = connection.CreateCommand();

        command.CommandText = """
        SELECT
            VLPZaglavljeID,
            OrgJed,
            Dokument,
            Broj,
            DatumDokumenta,
            ACKey,
            Poruka,
            Detalji
        FROM dbo._tb_GreskeKreiranjaDokumenata_CLWMS
        WHERE RunID = @RunID
        ORDER BY VLPZaglavljeID;
        """;

        command.Parameters.Add(
            "@RunID",
            SqlDbType.UniqueIdentifier).Value = runId;

        await using var reader =
            await command.ExecuteReaderAsync(token);

        while (await reader.ReadAsync(token))
        {
            var vlpId = reader["VLPZaglavljeID"]?.ToString() ?? string.Empty;
            var orgJed = reader["OrgJed"]?.ToString() ?? string.Empty;
            var dokument = reader["Dokument"]?.ToString() ?? string.Empty;
            var broj = reader["Broj"]?.ToString() ?? string.Empty;
            var datum = reader["DatumDokumenta"]?.ToString() ?? string.Empty;
            var acKey = reader["ACKey"]?.ToString() ?? string.Empty;
            var poruka = reader["Poruka"]?.ToString() ?? string.Empty;
            var detalji = reader["Detalji"]?.ToString() ?? string.Empty;

            CreationErrorAction?.Invoke(
                new BadRecordInfo
                {
                    TableName = "KreiranjeDokumenata_CL_WMS",
                    Key = $"VLP ID={vlpId}; ACKey={acKey}",
                    Message = poruka,
                    Data =
                        $"OrgJed={orgJed}; " +
                        $"Dokument={dokument}; " +
                        $"Broj={broj}; " +
                        $"Datum={datum}",
                    Exception = detalji
                }
            );
        }
    }
}