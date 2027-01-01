using AswTransferToPantheon.Infrastructure.Configuration;
using AswTransferToPantheon.Infrastructure.Models;
using AswTransferToPantheon.Services.Interfaces;
using Microsoft.Extensions.Options;
using Oracle.ManagedDataAccess.Client;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace AswTransferToPantheon.Services.Implementation
{
    public partial class KifTransferService : IKifTransferService
    {
        private readonly ConnectionStrings connectionStrings;
        public Action<string>? LogAction { get; set; }
        public Action<string, string, string, string, Exception>? BadRecordAction { get; set; }
        public KifTransferService(IOptions<ConnectionStrings> connectionStrings)
        {
            this.connectionStrings = connectionStrings.Value;
        }

        public async Task Transfer(int batchSize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (batchSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(batchSize));

            long lastId = 0;
            var totalKif = 0;
            var totalStavke = 0;
            var batchNumber = 0;
            var totalAktiviranihIdenata = 0;

            LogAction?.Invoke("KIF - početak prenosa i osvežavanja eOtpremnicaSEO...");
            var refreshed = await RefreshTransferredEOtpremniceSeo(token);
            long totalSeoInserted = refreshed.Inserted;
            long totalSeoUpdated = refreshed.Updated;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                batchNumber++;
                var kifovi = await ReadKifBatch(lastId, batchSize, token);
                if (kifovi.Count == 0)
                    break;

                lastId = kifovi.Max(x => x.Id);
                var noviKifovi = await FilterExistingKif(kifovi, token);
                if (noviKifovi.Count == 0)
                {
                    LogAction?.Invoke($"KIF paket {batchNumber}: nema novih KIF-ova.");
                    continue;
                }

                var kifIds = noviKifovi.Select(x => x.Id).ToList();
                var kifStavke = await ReadKifStavke(kifIds, token);
                var kifDatumValute = await ReadKifDatumValute(kifIds, token);
                var kifKomentari = await ReadKifKomentari(kifIds, token);
                var vlpZaglavlja = await ReadVlpZaglavlja(kifIds, token);
                var vlpIds = vlpZaglavlja.Select(x => x.Id).Distinct().ToList();
                var eOtpremniceSeo = await ReadEOtpremnicaSeo(vlpIds, token);

                var seoResult = await InsertKifPackage(
                    noviKifovi, kifStavke, kifDatumValute, kifKomentari,
                    vlpZaglavlja, eOtpremniceSeo, token);

                totalKif += noviKifovi.Count;
                totalStavke += seoResult.StavkeInserted;
                totalSeoInserted += seoResult.Inserted;
                totalSeoUpdated += seoResult.Updated;
                LogAction?.Invoke(
                    $"KIF paket {batchNumber}: ubačeno {noviKifovi.Count} KIF, " +
                    $"{seoResult.StavkeInserted} stavki (postojećih identičnih: {kifStavke.Count - seoResult.StavkeInserted}), {kifDatumValute.Count} datum valute, " +
                    $"{kifKomentari.Count} pročitanih komentara, {seoResult.VlpInserted} VLP zaglavlja. " +
                    $"eOtpremnicaSEO: novih {seoResult.Inserted}, osveženih {seoResult.Updated}.");

              //  var artikalIds = kifStavke
              //      .Select(x => Convert.ToInt64(x.Artikal)).Distinct().ToList();
              //  totalAktiviranihIdenata +=
              //      await AktivirajIdentePoKifStavkama(artikalIds, token);
            }

            // Kandidati se čitaju tek kada su svi redovni KIF paketi potvrđeni.
            // Dopuna se izvršava i kada u ovom prolazu nije bilo novih KIF-ova.
            var totalVlpDopuna = await TransferMissingVlpZaglavlja(batchSize, token);

            await TransferVlpZagSvojstvo(batchSize, token);

            LogAction?.Invoke(
                $"KIF završen. Ukupno ubačeno: {totalKif} KIF, {totalStavke} stavki. " +
                $"eOtpremnicaSEO: novih {totalSeoInserted}, osveženih {totalSeoUpdated}. " +
                $"VLP dopuna po VEZA: novih {totalVlpDopuna} zaglavlja.");
            LogAction?.Invoke(
                $"KIF aktivacija identa završena. Ukupno aktivirano: {totalAktiviranihIdenata}.");
        }



        private async Task<long> TransferMissingVlpZaglavlja(int batchSize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            LogAction?.Invoke("VLP dopuna po VEZA - provera brojeva posle redovnog KIF prenosa...");

            var references = await ReadVlpVezaBrojevi(token);
            var brojevi = new HashSet<long>();
            var invalidCount = 0;
            foreach (var reference in references)
            {
                token.ThrowIfCancellationRequested();
                if (TryParseVlpBroj(reference, out var broj))
                    brojevi.Add(broj);
                else
                {
                    invalidCount++;
                    ReportVlpVezaProblem(reference ?? "<NULL>",
                        "EKSTERNIBROJ nije ceo broj i ne može da se poveže sa Oracle poljem BROJ.");
                }
            }

            LogAction?.Invoke($"VLP dopuna po VEZA: brojeva za proveru {brojevi.Count}, " +
                $"neispravnih brojeva {invalidCount}.");
            long totalInserted = 0;
            long totalExisting = 0;
            var notFound = 0;
            var packageNumber = 0;
            foreach (var batch in brojevi.OrderBy(x => x).Chunk(Math.Min(batchSize, 500)))
            {
                token.ThrowIfCancellationRequested();
                packageNumber++;
                // Vraćaju se SVA Oracle zaglavlja za tražene brojeve, bez datumske granice.
                var headers = await ReadVlpZaglavljaBatch(batch.ToList(), byBroj: true, token);
                var foundBrojevi = headers.Where(x => x.Broj.HasValue)
                    .Select(x => x.Broj!.Value).ToHashSet();
                foreach (var broj in batch.Where(x => !foundBrojevi.Contains(x)))
                {
                    notFound++;
                    ReportVlpVezaProblem(broj.ToString(CultureInfo.InvariantCulture),
                        "U Oracle IIS.VLPZAGLAVLJA nije pronađeno zaglavlje sa ovim BROJ.");
                }

                token.ThrowIfCancellationRequested();
                // Sva zaglavlja ovih brojeva potvrđuju se zajedno. Delimičan upis za
                // isti BROJ sakrio bi preostale parove iz sledeće provere po BROJ-u.
                var inserted = headers.Count == 0
                    ? 0
                    : await InsertVlpZaglavljaPackage(headers, token);
                totalInserted += inserted;
                totalExisting += headers.Count - inserted;
                LogAction?.Invoke($"VLP dopuna po VEZA paket {packageNumber}: " +
                    $"Oracle zaglavlja {headers.Count}, novih parova ID/KIF {inserted}, " +
                    $"postojećih parova {headers.Count - inserted}.");
            }

            LogAction?.Invoke($"VLP dopuna po VEZA završena: novih zaglavlja {totalInserted}, " +
                $"postojećih parova {totalExisting}, brojeva bez Oracle zaglavlja {notFound}, " +
                $"neispravnih brojeva {invalidCount}.");
            return totalInserted;
        }

        private async Task<List<string?>> ReadVlpVezaBrojevi(CancellationToken token)
        {
            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);
            using var command = connection.CreateCommand();
            command.CommandTimeout = 120;
            // Datum važi samo za izbor KIF-ova u Transfer bazi.
            // NOT EXISTS ne gubi sve kandidate ako neki postojeći BROJ ima NULL.
            // TRY_CONVERT omogućava prijavu neispravnog EKSTERNIBROJ umesto prekida upita.
            command.CommandText = """
                SELECT DISTINCT x.EKSTERNIBROJ
                FROM dbo.KIF AS k
                INNER JOIN dbo.VLPZAGLAVLJA AS v
                    ON v.KIF = k.ID
                CROSS APPLY
                (
                    VALUES
                    (
                        REPLACE(
                            REPLACE(LTRIM(RTRIM(v.EKSTERNIBROJ)), '.', ''),
                            ',', ''
                        )
                    )
                ) AS x(EKSTERNIBROJ)
                WHERE k.DATUMRACUNA > CONVERT(datetime, '20260731', 112)
                  AND EXISTS
                  (
                      SELECT 1
                      FROM centrosinergija.dbo._tb_MapiranjeKIF_VLP_KUF AS m
                      WHERE m.acOrgJed = v.ORGJED
                        AND m.acDokument = v.DOKUMENT
                        AND m.acAcctKupac = 'VEZA'
                  )
                  AND NOT EXISTS
                  (
                      SELECT 1
                      FROM dbo.VLPZAGLAVLJA AS existing
                      WHERE existing.BROJ = TRY_CONVERT(
                          decimal(38, 10),
                          NULLIF(x.EKSTERNIBROJ, '')
                      )
                  );
                """;
            var result = new List<string?>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                result.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
            return result;
        }

        private static bool TryParseVlpBroj(string? value, out long broj)
        {
            broj = 0;
            if (!decimal.TryParse(value?.Trim(),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var number)
                || number != decimal.Truncate(number)
                || number < long.MinValue || number > long.MaxValue)
                return false;
            broj = (long)number;
            return true;
        }

        private void ReportVlpVezaProblem(string eksterniBroj, string message)
        {
            var key = $"EKSTERNIBROJ={eksterniBroj}";
            LogAction?.Invoke($"VLP dopuna po VEZA: {key}. {message}");
            BadRecordAction?.Invoke("VLPZAGLAVLJA", key, eksterniBroj, message,
                new InvalidOperationException(message));
        }

        private async Task<int> InsertVlpZaglavljaPackage(
            List<VlpZaglavlje> headers, CancellationToken token)
        {
            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);
            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(token);
            try
            {
                var inserted = await BulkInsertVlpZaglavlja(connection, transaction, headers, token);
                await transaction.CommitAsync(token);
                return inserted;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        private async Task<int> BulkInsertVlpZaglavlja(SqlConnection connection, SqlTransaction transaction, List<VlpZaglavlje> vlpZaglavlja, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (vlpZaglavlja.Count == 0)
            {
                return 0;
            }

            var duplicate = vlpZaglavlja.GroupBy(x => (x.Id, x.Kif))
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new InvalidOperationException(
                    $"Oracle VLPZAGLAVLJA sadrži dupli par ID={duplicate.Key.Id}, " +
                    $"KIF={duplicate.Key.Kif?.ToString() ?? "<NULL>"} u istom paketu.");

            using var table = CreateVlpZaglavljaDataTable(vlpZaglavlja);
            // Kolone su iz postojeće, fiksne mape celog zaglavlja.
            var columns = string.Join(", ", table.Columns.Cast<DataColumn>()
                .Select(column => $"[{column.ColumnName}]"));
            var sourceColumns = string.Join(", ", table.Columns.Cast<DataColumn>()
                .Select(column => $"s.[{column.ColumnName}]"));

            using (var createCommand = connection.CreateCommand())
            {
                createCommand.Transaction = transaction;
                createCommand.CommandTimeout = 60;
                createCommand.CommandText = $"""
                    SELECT TOP (0) {columns}
                    INTO #VlpZaglavljaInsert
                    FROM dbo.VLPZAGLAVLJA;

                    CREATE UNIQUE CLUSTERED INDEX IX_VlpZaglavljaInsert_ID_KIF
                        ON #VlpZaglavljaInsert (ID, KIF);
                    """;
                await createCommand.ExecuteNonQueryAsync(token);
            }

            using (var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.KeepNulls,
                transaction))
            {
                bulkCopy.DestinationTableName = "#VlpZaglavljaInsert";
                bulkCopy.BatchSize = Math.Min(vlpZaglavlja.Count, 1000);
                bulkCopy.BulkCopyTimeout = 60;
                foreach (DataColumn column in table.Columns)
                    bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                await bulkCopy.WriteToServerAsync(table, token);
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 120;
            command.CommandText = $"""
                INSERT INTO dbo.VLPZAGLAVLJA ({columns})
                SELECT {sourceColumns}
                FROM #VlpZaglavljaInsert AS s
                WHERE NOT EXISTS
                (
                    SELECT 1
                    FROM dbo.VLPZAGLAVLJA AS t WITH (UPDLOCK, HOLDLOCK)
                    WHERE t.ID = s.ID
                      AND (t.KIF = s.KIF OR (t.KIF IS NULL AND s.KIF IS NULL))
                );

                DECLARE @Inserted int = @@ROWCOUNT;
                DROP TABLE #VlpZaglavljaInsert;
                SELECT @Inserted;
                """;
            return Convert.ToInt32(await command.ExecuteScalarAsync(token));
        }

        private DataTable CreateVlpZaglavljaDataTable(List<VlpZaglavlje> vlpZaglavlja)
        {
            var table = new DataTable();

            table.Columns.Add("ID", typeof(decimal));
            table.Columns.Add("ORGJED", typeof(string));
            table.Columns.Add("DOKUMENT", typeof(decimal));
            table.Columns.Add("GODINA", typeof(decimal));
            table.Columns.Add("BROJ", typeof(decimal));
            table.Columns.Add("STORNO", typeof(string));
            table.Columns.Add("SKLADISTE", typeof(string));
            table.Columns.Add("KOMITENTTIP", typeof(string));
            table.Columns.Add("KOMITENT", typeof(decimal));
            table.Columns.Add("DATUM", typeof(DateTime));
            table.Columns.Add("VREME", typeof(DateTime));
            table.Columns.Add("VREMEKREIRANJA", typeof(DateTime));
            table.Columns.Add("DATUMVALUTE", typeof(DateTime));
            table.Columns.Add("DATUMDPO", typeof(DateTime));
            table.Columns.Add("EKSTERNIBROJ", typeof(string));
            table.Columns.Add("POREZ", typeof(string));
            table.Columns.Add("KORISNIK", typeof(string));
            table.Columns.Add("KOMENTAR", typeof(string));
            table.Columns.Add("RABAT", typeof(double));
            table.Columns.Add("VLPZAGLAVLJE", typeof(decimal));
            table.Columns.Add("KIF", typeof(decimal));
            table.Columns.Add("NALOG", typeof(decimal));
            table.Columns.Add("POTVRDJEN", typeof(string));
            table.Columns.Add("POTVRDIO", typeof(string));
            table.Columns.Add("VREMEPOTVRDE", typeof(DateTime));
            table.Columns.Add("BROJIZJAVE", typeof(string));
            table.Columns.Add("DATUMIZJAVE", typeof(DateTime));
            table.Columns.Add("TIPDOBAVLJACA", typeof(string));
            table.Columns.Add("TIPKUPCA", typeof(string));
            table.Columns.Add("ZAVRSEN", typeof(string));
            table.Columns.Add("PRODAVAC", typeof(string));
            table.Columns.Add("PRODAJNACENA", typeof(string));
            table.Columns.Add("KOMISIONAR", typeof(string));
            table.Columns.Add("TAKSA", typeof(string));
            table.Columns.Add("VALUTA", typeof(string));
            table.Columns.Add("KURS", typeof(double));
            table.Columns.Add("NADREDJENITIP", typeof(string));
            table.Columns.Add("NADREDJENIKOMITENT", typeof(decimal));
            table.Columns.Add("ARTIKAL", typeof(decimal));
            table.Columns.Add("DODATNITROSAK", typeof(decimal));
            table.Columns.Add("POREZNATROSAK", typeof(decimal));
            table.Columns.Add("AVANSBROJ", typeof(decimal));
            table.Columns.Add("AVANSIZNOS", typeof(decimal));
            table.Columns.Add("PORESKAKLAUZULA", typeof(string));
            table.Columns.Add("NACINISPORUKE", typeof(string));
            table.Columns.Add("CENEZAKALKULACIJU", typeof(string));
            table.Columns.Add("BROJPAKETA", typeof(decimal));
            table.Columns.Add("DATUMRACUNA", typeof(DateTime));
            table.Columns.Add("BROJRACUNA", typeof(string));
            table.Columns.Add("STORNIRAN", typeof(string));
            table.Columns.Add("VLPRAZLOGPOVRATA", typeof(string));
            table.Columns.Add("INCOTERMSKLAUZULA", typeof(string));

            foreach (var item in vlpZaglavlja)
            {
                table.Rows.Add(
                    item.Id,
                    DbValue(item.OrgJed),
                    DbValue(item.Dokument),
                    DbValue(item.Godina),
                    DbValue(item.Broj),
                    DbValue(item.Storno),
                    DbValue(item.Skladiste),
                    DbValue(item.KomitentTip),
                    DbValue(item.Komitent),
                    DbValue(item.Datum),
                    DbValue(item.Vreme),
                    DbValue(item.VremeKreiranja),
                    DbValue(item.DatumValute),
                    DbValue(item.DatumDpo),
                    DbValue(item.EksterniBroj),
                    DbValue(item.Porez),
                    DbValue(item.Korisnik),
                    DbValue(item.Komentar),
                    DbValue(item.Rabat),
                    DbValue(item.VlpZaglavljeId),
                    DbValue(item.Kif),
                    DbValue(item.Nalog),
                    DbValue(item.Potvrdjen),
                    DbValue(item.Potvrdio),
                    DbValue(item.VremePotvrde),
                    DbValue(item.BrojIzjave),
                    DbValue(item.DatumIzjave),
                    DbValue(item.TipDobavljaca),
                    DbValue(item.TipKupca),
                    DbValue(item.Zavrsen),
                    DbValue(item.Prodavac),
                    DbValue(item.ProdajnaCena),
                    DbValue(item.Komisionar),
                    DbValue(item.Taksa),
                    DbValue(item.Valuta),
                    DbValue(item.Kurs),
                    DbValue(item.NadredjeniTip),
                    DbValue(item.NadredjeniKomitent),
                    DbValue(item.Artikal),
                    DbValue(item.DodatniTrosak),
                    DbValue(item.PorezNaTrosak),
                    DbValue(item.AvansBroj),
                    DbValue(item.AvansIznos),
                    DbValue(item.PoreskaKlauzula),
                    DbValue(item.NacinIsporuke),
                    DbValue(item.CeneZaKalkulaciju),
                    DbValue(item.BrojPaketa),
                    DbValue(item.DatumRacuna),
                    DbValue(item.BrojRacuna),
                    DbValue(item.Storniran),
                    DbValue(item.VlpRazlogPovrata),
                    DbValue(item.IncotermsKlauzula));
            }

            return table;
        }

        private async Task<List<VlpZaglavlje>> ReadVlpZaglavlja(List<long> kifIds, CancellationToken token)
        {
            var result = new List<VlpZaglavlje>();
            foreach (var batch in kifIds.Distinct().Chunk(500))
            {
                token.ThrowIfCancellationRequested();
                result.AddRange(await ReadVlpZaglavljaBatch(batch.ToList(), byBroj: false, token));
            }
            return result;
        }

        private async Task<List<VlpZaglavlje>> ReadVlpZaglavljaBatch(
            List<long> values, bool byBroj, CancellationToken token)
        {
            if (values.Count == 0)
            {
                return [];
            }

            var parameterNames = values
                .Select((_, index) => $":value{index}")
                .ToList();
            // Isti skup kolona za redovni prenos po KIF-u i dopunu po BROJ-u.
            // Oracle dopuna nema uslov po datumu, godini ili statusu.
            var column = byBroj ? "BROJ" : "KIF";

            var sql = $"""
                        SELECT
                            ID,
                            ORGJED,
                            DOKUMENT,
                            GODINA,
                            BROJ,
                            STORNO,
                            SKLADISTE,
                            KOMITENTTIP,
                            KOMITENT,
                            DATUM,
                            VREME,
                            VREMEKREIRANJA,
                            DATUMVALUTE,
                            DATUMDPO,
                            EKSTERNIBROJ,
                            POREZ,
                            KORISNIK,
                            KOMENTAR,
                            RABAT,
                            VLPZAGLAVLJE,
                            KIF,
                            NALOG,
                            POTVRDJEN,
                            POTVRDIO,
                            VREMEPOTVRDE,
                            BROJIZJAVE,
                            DATUMIZJAVE,
                            TIPDOBAVLJACA,
                            TIPKUPCA,
                            ZAVRSEN,
                            PRODAVAC,
                            PRODAJNACENA,
                            KOMISIONAR,
                            TAKSA,
                            VALUTA,
                            KURS,
                            NADREDJENITIP,
                            NADREDJENIKOMITENT,
                            ARTIKAL,
                            DODATNITROSAK,
                            POREZNATROSAK,
                            AVANSBROJ,
                            AVANSIZNOS,
                            PORESKAKLAUZULA,
                            NACINISPORUKE,
                            CENEZAKALKULACIJU,
                            BROJPAKETA,
                            DATUMRACUNA,
                            BROJRACUNA,
                            STORNIRAN,
                            VLPRAZLOGPOVRATA,
                            INCOTERMSKLAUZULA
                        FROM IIS.VLPZAGLAVLJA
                        WHERE {column} IN ({string.Join(", ", parameterNames)})
                        ORDER BY KIF, ID
                        """;

            var result = new List<VlpZaglavlje>();

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.BindByName = true;
            command.CommandTimeout = 120;

            for (var i = 0; i < values.Count; i++)
            {
                command.Parameters.Add($"value{i}", OracleDbType.Int64).Value = values[i];
            }

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                result.Add(new VlpZaglavlje
                {
                    Id = GetInt64(reader, "ID"),
                    OrgJed = GetString(reader, "ORGJED"),
                    Dokument = GetNullableInt64(reader, "DOKUMENT"),
                    Godina = GetNullableInt64(reader, "GODINA"),
                    Broj = GetNullableInt64(reader, "BROJ"),
                    Storno = GetString(reader, "STORNO"),
                    Skladiste = GetString(reader, "SKLADISTE"),
                    KomitentTip = GetString(reader, "KOMITENTTIP"),
                    Komitent = GetNullableInt64(reader, "KOMITENT"),
                    Datum = GetDateTime(reader, "DATUM"),
                    Vreme = GetDateTime(reader, "VREME"),
                    VremeKreiranja = GetDateTime(reader, "VREMEKREIRANJA"),
                    DatumValute = GetDateTime(reader, "DATUMVALUTE"),
                    DatumDpo = GetDateTime(reader, "DATUMDPO"),
                    EksterniBroj = GetString(reader, "EKSTERNIBROJ"),
                    Porez = GetString(reader, "POREZ"),
                    Korisnik = GetString(reader, "KORISNIK"),
                    Komentar = GetString(reader, "KOMENTAR"),
                    Rabat = GetDecimal(reader, "RABAT"),
                    VlpZaglavljeId = GetNullableInt64(reader, "VLPZAGLAVLJE"),
                    Kif = GetNullableInt64(reader, "KIF"),
                    Nalog = GetNullableInt64(reader, "NALOG"),
                    Potvrdjen = GetString(reader, "POTVRDJEN"),
                    Potvrdio = GetString(reader, "POTVRDIO"),
                    VremePotvrde = GetDateTime(reader, "VREMEPOTVRDE"),
                    BrojIzjave = GetString(reader, "BROJIZJAVE"),
                    DatumIzjave = GetDateTime(reader, "DATUMIZJAVE"),
                    TipDobavljaca = GetString(reader, "TIPDOBAVLJACA"),
                    TipKupca = GetString(reader, "TIPKUPCA"),
                    Zavrsen = GetString(reader, "ZAVRSEN"),
                    Prodavac = GetString(reader, "PRODAVAC"),
                    ProdajnaCena = GetString(reader, "PRODAJNACENA"),
                    Komisionar = GetString(reader, "KOMISIONAR"),
                    Taksa = GetString(reader, "TAKSA"),
                    Valuta = GetString(reader, "VALUTA"),
                    Kurs = GetDecimal(reader, "KURS"),
                    NadredjeniTip = GetString(reader, "NADREDJENITIP"),
                    NadredjeniKomitent = GetNullableInt64(reader, "NADREDJENIKOMITENT"),
                    Artikal = GetNullableInt64(reader, "ARTIKAL"),
                    DodatniTrosak = GetDecimal(reader, "DODATNITROSAK"),
                    PorezNaTrosak = GetDecimal(reader, "POREZNATROSAK"),
                    AvansBroj = GetNullableInt64(reader, "AVANSBROJ"),
                    AvansIznos = GetDecimal(reader, "AVANSIZNOS"),
                    PoreskaKlauzula = GetString(reader, "PORESKAKLAUZULA"),
                    NacinIsporuke = GetString(reader, "NACINISPORUKE"),
                    CeneZaKalkulaciju = GetString(reader, "CENEZAKALKULACIJU"),
                    BrojPaketa = GetNullableInt64(reader, "BROJPAKETA"),
                    DatumRacuna = GetDateTime(reader, "DATUMRACUNA"),
                    BrojRacuna = GetString(reader, "BROJRACUNA"),
                    Storniran = GetString(reader, "STORNIRAN"),
                    VlpRazlogPovrata = GetString(reader, "VLPRAZLOGPOVRATA"),
                    IncotermsKlauzula = GetString(reader, "INCOTERMSKLAUZULA")
                });
            }

            return result;
        }

        private Task<List<EOtpremnicaSeo>> ReadEOtpremnicaSeo(
            List<long> vlpZaglavljaIds, CancellationToken token)
        {
            return ReadEOtpremnicaSeo(vlpZaglavljaIds, bySeoId: false, token);
        }

        private async Task<List<EOtpremnicaSeo>> ReadEOtpremnicaSeo(
            List<long> ids, bool bySeoId, CancellationToken token)
        {
            var result = new List<EOtpremnicaSeo>();
            if (ids.Count == 0)
                return result;

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync(token);

            // Postojeći SEO ID-evi osvežavaju se bez datumske granice.
            // Za otkrivanje zapisa po VLP-u zadržava se postojeći početni datum.
            var column = bySeoId ? "ID" : "VLPZAGLAVLJE";
            var dateFilter = bySeoId ? string.Empty : "AND VREME >= DATE '2026-09-01'";

            foreach (var chunk in ids.Distinct().OrderBy(x => x).Chunk(500))
            {
                token.ThrowIfCancellationRequested();
                var parameters = chunk.Select((_, i) => $":id{i}").ToArray();
                await using var command = connection.CreateCommand();
                command.BindByName = true;
                command.CommandTimeout = 120;
                command.CommandText = $"""
                    SELECT
                        ID, VLPZAGLAVLJE, STATUS, REQUESTID, EXTDOCUMENTID,
                        VREME, KORISNIK, REQUESTDATE, PVREQUESTID, PVREQUESTDATE,
                        PZREQUESTID, PZREQUESTDATE
                    FROM IIS.eOtpremnicaSEO
                    WHERE {column} IN ({string.Join(", ", parameters)})
                      {dateFilter}
                    ORDER BY ID
                    """;

                for (var i = 0; i < chunk.Length; i++)
                    command.Parameters.Add($"id{i}", OracleDbType.Int64).Value = chunk[i];

                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    result.Add(new EOtpremnicaSeo
                    {
                        Id = GetInt64(reader, "ID"),
                        VlpZaglavlje = GetInt64(reader, "VLPZAGLAVLJE"),
                        Status = GetString(reader, "STATUS") ?? string.Empty,
                        RequestId = GetString(reader, "REQUESTID"),
                        ExtDocumentId = GetString(reader, "EXTDOCUMENTID"),
                        Vreme = GetDateTime(reader, "VREME") ?? DateTime.MinValue,
                        Korisnik = GetString(reader, "KORISNIK") ?? string.Empty,
                        RequestDate = GetDateTime(reader, "REQUESTDATE") ?? DateTime.MinValue,
                        PvRequestId = GetString(reader, "PVREQUESTID"),
                        PvRequestDate = GetDateTime(reader, "PVREQUESTDATE"),
                        PzRequestId = GetString(reader, "PZREQUESTID"),
                        PzRequestDate = GetDateTime(reader, "PZREQUESTDATE")
                    });
                }
            }
            return result;
        }



        private async Task<List<KifKomentar>> ReadKifKomentari(List<long> kifIds, CancellationToken token)
        {
            if (kifIds.Count == 0)
            {
                return [];
            }

            var parameterNames = kifIds
                .Select((_, index) => $":kif{index}")
                .ToList();

            var sql = $"""
                        SELECT
                            KIF,
                            TIPKOMENTARA,
                            REDNIBROJ,
                            TEKST
                        FROM IIS.KIFKOMENTAR
                        WHERE KIF IN ({string.Join(", ", parameterNames)})
                        ORDER BY KIF, TIPKOMENTARA, REDNIBROJ
                        """;

            var result = new List<KifKomentar>();

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.BindByName = true;

            for (var i = 0; i < kifIds.Count; i++)
            {
                command.Parameters.Add($"kif{i}", OracleDbType.Int64).Value = kifIds[i];
            }

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                result.Add(new KifKomentar
                {
                    IdKifa = GetInt64(reader, "KIF"),
                    TipKomentara = GetString(reader, "TIPKOMENTARA"),
                    RedniBroj = GetInt64(reader, "REDNIBROJ"),
                    Tekst = GetString(reader, "TEKST")
                });
            }

            return result;
        }

        private async Task<List<KifDatumValute>> ReadKifDatumValute(List<long> kifIds, CancellationToken token)
        {
            if (kifIds.Count == 0)
            {
                return [];
            }

            var parameterNames = kifIds
                .Select((_, index) => $":kif{index}")
                .ToList();

            var sql = $"""
                    SELECT
                        ID,
                        KIF,
                        DATUMVALUTE,
                        IZNOS
                    FROM IIS.KIFDATUMVALUTE
                    WHERE KIF IN ({string.Join(", ", parameterNames)})
                    ORDER BY KIF, ID
                    """;

            var result = new List<KifDatumValute>();

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.BindByName = true;

            for (var i = 0; i < kifIds.Count; i++)
            {
                command.Parameters.Add($"kif{i}", OracleDbType.Int64).Value = kifIds[i];
            }

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                result.Add(new KifDatumValute
                {
                    Id = GetInt64(reader, "ID"),
                    IdKifa = GetInt64(reader, "KIF"),
                    DatumValute = GetDateTime(reader, "DATUMVALUTE")!.Value,
                    Iznos = GetDecimal(reader, "IZNOS")!.Value
                });
            }

            return result;
        }

        private async Task BulkInsertKifDatumValute(SqlConnection connection, SqlTransaction transaction, List<KifDatumValute> kifDatumValute, CancellationToken token)
        {
            if (kifDatumValute.Count == 0)
            {
                return;
            }

            var table = CreateKifDatumValuteDataTable(kifDatumValute);

            using var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints,
                transaction);

            bulkCopy.DestinationTableName = "dbo.KIFDATUMVALUTE";
            bulkCopy.BatchSize = kifDatumValute.Count;
            bulkCopy.BulkCopyTimeout = 60;

            foreach (DataColumn column in table.Columns)
            {
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulkCopy.WriteToServerAsync(table);
        }


        private DataTable CreateKifDatumValuteDataTable(List<KifDatumValute> kifDatumValute)
        {
            var table = new DataTable();

            table.Columns.Add("ID", typeof(decimal));
            table.Columns.Add("IDKIFA", typeof(decimal));
            table.Columns.Add("DATUMVALUTE", typeof(DateTime));
            table.Columns.Add("IZNOS", typeof(decimal));

            foreach (var item in kifDatumValute)
            {
                table.Rows.Add(
                    item.Id,
                    item.IdKifa,
                    item.DatumValute,
                    item.Iznos);
            }

            return table;
        }

        private async Task<List<Kif>> FilterExistingKif(List<Kif> kifovi, CancellationToken token)
        {
            if (kifovi.Count == 0)
            {
                return [];
            }

            var ids = kifovi.Select(x => x.Id).ToList();

            var parameterNames = ids
                .Select((_, index) => $"@id{index}")
                .ToList();

            var sql = $"""
                    SELECT ID
                    FROM dbo.KIF
                    WHERE ID IN ({string.Join(", ", parameterNames)})
                    """;

            var existingIds = new HashSet<long>();

            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            for (var i = 0; i < ids.Count; i++)
            {
                command.Parameters.AddWithValue($"@id{i}", ids[i]);
            }

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                existingIds.Add(Convert.ToInt64(reader["ID"]));
            }

            return kifovi
                .Where(x => !existingIds.Contains(x.Id))
                .ToList();
        }

        private async Task<(int Inserted, int Updated, int VlpInserted, int StavkeInserted)> InsertKifPackage(
            List<Kif> kifovi, List<KifStavka> kifStavke,
            List<KifDatumValute> kifDatumValute, List<KifKomentar> kifKomentari,
            List<VlpZaglavlje> vlpZaglavlja, List<EOtpremnicaSeo> eOtpremniceSeo,
            CancellationToken token)
        {
            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);
            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(token);
            try
            {
                await BulkInsertKif(connection, transaction, kifovi, token);
                var stavkeInserted = await BulkInsertKifStavke(connection, transaction, kifStavke, token);
                await BulkInsertKifDatumValute(connection, transaction, kifDatumValute, token);
                await BulkInsertKifKomentari(connection, transaction, kifKomentari, token);
                var vlpInserted = await BulkInsertVlpZaglavlja(connection, transaction, vlpZaglavlja, token);
                var result = await BulkInsertEOtpremnicaSeo(
                    connection, transaction, eOtpremniceSeo, token);
                await transaction.CommitAsync(token);
                return (result.Inserted, result.Updated, vlpInserted, stavkeInserted);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }



        private async Task BulkInsertKifKomentari(SqlConnection connection, SqlTransaction transaction, List<KifKomentar> kifKomentari, CancellationToken token)
        {
            if (kifKomentari.Count == 0)
            {
                return;
            }

            using var table = CreateKifKomentariDataTable(kifKomentari);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandTimeout = 120;
            cmd.CommandText = """
                SELECT TOP (0) IDKIFA, TIPKOMENTARA, REDNIBROJ, TEKST
                INTO #KifKomentariSync FROM dbo.KIFKOMENTAR;
                CREATE UNIQUE CLUSTERED INDEX IX_KifKomentariSync
                    ON #KifKomentariSync(IDKIFA, TIPKOMENTARA, REDNIBROJ);
                """;
            await cmd.ExecuteNonQueryAsync(token);

            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction)
            {
                DestinationTableName = "#KifKomentariSync",
                BatchSize = kifKomentari.Count,
                BulkCopyTimeout = 60
            };
            foreach (DataColumn column in table.Columns)
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            await bulkCopy.WriteToServerAsync(table, token);

            cmd.CommandText = """
                INSERT dbo.KIFKOMENTAR(IDKIFA, TIPKOMENTARA, REDNIBROJ, TEKST)
                SELECT s.IDKIFA, s.TIPKOMENTARA, s.REDNIBROJ, s.TEKST
                FROM #KifKomentariSync s
                WHERE NOT EXISTS (SELECT 1 FROM dbo.KIFKOMENTAR d WITH (UPDLOCK, HOLDLOCK)
                    WHERE d.IDKIFA = s.IDKIFA AND d.TIPKOMENTARA = s.TIPKOMENTARA AND d.REDNIBROJ = s.REDNIBROJ);
                """;
            await cmd.ExecuteNonQueryAsync(token);
        }

        private DataTable CreateKifKomentariDataTable(List<KifKomentar> kifKomentari)
        {
            var table = new DataTable();

            table.Columns.Add("IDKIFA", typeof(decimal));
            table.Columns.Add("TIPKOMENTARA", typeof(string));
            table.Columns.Add("REDNIBROJ", typeof(decimal));
            table.Columns.Add("TEKST", typeof(string));

            foreach (var item in kifKomentari)
            {
                table.Rows.Add(
                    item.IdKifa,
                    DbValue(item.TipKomentara),
                    item.RedniBroj,
                    DbValue(item.Tekst));
            }

            return table;
        }

        private async Task<int> BulkInsertKifStavke(SqlConnection connection, SqlTransaction transaction, List<KifStavka> kifStavke, CancellationToken token)
        {
            if (kifStavke.Count == 0)
            {
                return 0;
            }

            var duplicate = kifStavke.GroupBy(x => (x.IdKifa, x.BrojStavke))
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate is not null)
                throw new InvalidOperationException(
                    $"ASW KIF paket sadrži ponovljen ključ: IDKIFA={duplicate.Key.IdKifa}; " +
                    $"BROJSTAVKE={duplicate.Key.BrojStavke}. Paket nije upisan; proverite izvorne stavke.");

            var table = CreateKifStavkeDataTable(kifStavke);

            table.Columns.Add("INSERTUPDATE", typeof(string));

            foreach (DataRow row in table.Rows)
            {
                row["INSERTUPDATE"] = "I";
            }

            var columns = string.Join(", ", table.Columns.Cast<DataColumn>()
                .Select(column => $"[{column.ColumnName}]"));
            using (var createCommand = connection.CreateCommand())
            {
                createCommand.Transaction = transaction;
                createCommand.CommandTimeout = 60;
                createCommand.CommandText = $"""
                    SELECT TOP (0) {columns}
                    INTO #KifStavkeSync FROM dbo.KIFSTAVKE;
                    CREATE UNIQUE CLUSTERED INDEX IX_KifStavkeSync_Key
                        ON #KifStavkeSync (IDKIFA, BROJSTAVKE);
                    """;
                await createCommand.ExecuteNonQueryAsync(token);
            }

            using (var bulkCopy = new SqlBulkCopy(
                connection, SqlBulkCopyOptions.CheckConstraints, transaction))
            {
                bulkCopy.DestinationTableName = "#KifStavkeSync";
                bulkCopy.BatchSize = kifStavke.Count;
                bulkCopy.BulkCopyTimeout = 60;
                foreach (DataColumn column in table.Columns)
                    bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                await bulkCopy.WriteToServerAsync(table, token);
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 120;
            command.CommandText = BuildKifStavkeInsertSql(table);
            var inserted = await command.ExecuteScalarAsync(token);
            if (inserted is not int count || count < 0 || count > kifStavke.Count)
                throw new InvalidOperationException("Nedostaje ispravan broj upisanih KIF stavki.");
            return count;
        }

        private static string BuildKifStavkeInsertSql(DataTable table)
        {
            var columns = table.Columns.Cast<DataColumn>().ToArray();
            var targetColumns = string.Join(", ", columns.Select(c => $"[{c.ColumnName}]"));
            var sourceColumns = string.Join(", ", columns.Select(c => $"s.[{c.ColumnName}]"));
            // INSERTUPDATE je oznaka prenosa; ne odredjuje jednakost poslovnih podataka.
            var businessColumns = columns.Where(c => c.ColumnName != "INSERTUPDATE").ToArray();
            string CompareColumns(string alias) => string.Join(", ", businessColumns.Select(c =>
                c.DataType == typeof(string)
                    ? $"CONVERT(varbinary(max), {alias}.[{c.ColumnName}])"
                    : $"{alias}.[{c.ColumnName}]"));
            return $"""
                DECLARE @ConflictKif decimal(38,0), @ConflictBroj decimal(38,0);
                DECLARE @Message nvarchar(2048), @Inserted int;

                SELECT TOP (1) @ConflictKif = s.IDKIFA, @ConflictBroj = s.BROJSTAVKE
                FROM #KifStavkeSync AS s
                INNER JOIN dbo.KIFSTAVKE AS t WITH (UPDLOCK, HOLDLOCK)
                    ON t.IDKIFA = s.IDKIFA AND t.BROJSTAVKE = s.BROJSTAVKE
                GROUP BY s.IDKIFA, s.BROJSTAVKE
                HAVING COUNT_BIG(*) > 1;
                IF @ConflictKif IS NOT NULL
                BEGIN
                    SET @Message = CONCAT(N'KIFSTAVKE vec sadrzi duplikate. IDKIFA=',
                        @ConflictKif, N'; BROJSTAVKE=', @ConflictBroj,
                        N'. Paket nije upisan; prvo razresite postojece duplikate.');
                    THROW 51730, @Message, 1;
                END;

                SELECT TOP (1) @ConflictKif = s.IDKIFA, @ConflictBroj = s.BROJSTAVKE
                FROM #KifStavkeSync AS s
                INNER JOIN dbo.KIFSTAVKE AS t WITH (UPDLOCK, HOLDLOCK)
                    ON t.IDKIFA = s.IDKIFA AND t.BROJSTAVKE = s.BROJSTAVKE
                WHERE EXISTS
                (
                    SELECT {CompareColumns("t")}
                    EXCEPT
                    SELECT {CompareColumns("s")}
                );
                IF @ConflictKif IS NOT NULL
                BEGIN
                    SET @Message = CONCAT(N'Postojeca KIF stavka ima drugacije podatke. IDKIFA=',
                        @ConflictKif, N'; BROJSTAVKE=', @ConflictBroj,
                        N'. Paket nije upisan; postojeca stavka nije automatski menjana.');
                    THROW 51731, @Message, 1;
                END;

                INSERT INTO dbo.KIFSTAVKE ({targetColumns})
                SELECT {sourceColumns}
                FROM #KifStavkeSync AS s
                WHERE NOT EXISTS
                (
                    SELECT 1 FROM dbo.KIFSTAVKE AS t WITH (UPDLOCK, HOLDLOCK)
                    WHERE t.IDKIFA = s.IDKIFA AND t.BROJSTAVKE = s.BROJSTAVKE
                );
                SET @Inserted = @@ROWCOUNT;
                DROP TABLE #KifStavkeSync;
                SELECT @Inserted;
                """;
        }


        private async Task BulkInsertKif(SqlConnection connection, SqlTransaction transaction, List<Kif> kifovi, CancellationToken token)
        {
            if (kifovi.Count == 0)
            {
                return;
            }

            var table = CreateKifDataTable(kifovi);

            table.Columns.Add("INSERTUPDATE", typeof(string));

            foreach (DataRow row in table.Rows)
            {
                row["INSERTUPDATE"] = "I";
            }

            using var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints,
                transaction);

            bulkCopy.DestinationTableName = "dbo.KIF";
            bulkCopy.BatchSize = kifovi.Count;
            bulkCopy.BulkCopyTimeout = 60;

            foreach (DataColumn column in table.Columns)
            {
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulkCopy.WriteToServerAsync(table);
        }

        private async Task SaveKifPackage(List<Kif> kifovi, List<KifStavka> kifStavke, CancellationToken token)
        {
            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);

            await using var transaction = await connection.BeginTransactionAsync(token);

            try
            {
                await ClearKifTmp(connection, (SqlTransaction)transaction, token);
                await ClearKifStavkeTmp(connection, (SqlTransaction)transaction, token);

                await BulkInsertKifTmp(connection, (SqlTransaction)transaction, kifovi, token);
                await BulkInsertKifStavkeTmp(connection, (SqlTransaction)transaction, kifStavke, token);

                await MergeKif(connection, (SqlTransaction)transaction, token);
                await MergeKifStavke(connection, (SqlTransaction)transaction, token);

                await transaction.CommitAsync(token);
            }
            catch
            {
                await transaction.RollbackAsync(token);
                throw;
            }
        }

        private async Task MergeKifStavke(SqlConnection connection, SqlTransaction transaction, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "dbo._pr_MergeKifStavke";
            command.CommandType = CommandType.StoredProcedure;

            await command.ExecuteNonQueryAsync(token);
        }

        private async Task MergeKif(SqlConnection connection, SqlTransaction transaction, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "dbo._pr_MergeKif";
            command.CommandType = CommandType.StoredProcedure;

            await command.ExecuteNonQueryAsync(token);
        }

        private async Task<List<KifStavka>> ReadKifStavke(List<long> kifIds, CancellationToken token)
        {
            if (kifIds.Count == 0)
            {
                return [];
            }

            var parameterNames = kifIds
                .Select((_, index) => $":kif{index}")
                .ToList();

            var sql = $"""
                    SELECT
                        CAST(KIF AS NUMBER(18,0)) AS KIF,
                        CAST(BROJSTAVKE AS NUMBER(18,0)) AS BROJSTAVKE,
                        CAST(ARTIKAL AS NUMBER(18,0)) AS ARTIKAL,
                        OPIS,
                        CAST(KOLICINA AS NUMBER(18,4)) AS KOLICINA,
                        CAST(CENA AS NUMBER(18,4)) AS CENA,
                        CAST(POPUST AS NUMBER(18,4)) AS POPUST,
                        CAST(NABAVNA AS NUMBER(18,4)) AS NABAVNA,
                        CAST(IZNOS AS NUMBER(18,4)) AS IZNOS,
                        CAST(IZNOSSAPOREZOM AS NUMBER(18,4)) AS IZNOSSAPOREZOM,
                        CAST(IZNOSBEZPOPUSTA AS NUMBER(18,4)) AS IZNOSBEZPOPUSTA,
                        TARIFNAGRUPA,
                        TAKSA,
                        CAST(TAKSAIZNOS AS NUMBER(18,4)) AS TAKSAIZNOS,
                        CAST(IZNOSSAPOPUSTOM AS NUMBER(18,4)) AS IZNOSSAPOPUSTOM,
                        ORGJED,
                        CAST(EFPDVIZUZECEVRSTA AS NUMBER(18,0)) AS EFPDVIZUZECEVRSTA
                    FROM IIS.KIFSTAVKE
                    WHERE KIF IN ({string.Join(", ", parameterNames)})
                    ORDER BY KIF, BROJSTAVKE
                    """;

            var result = new List<KifStavka>();

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.BindByName = true;

            for (var i = 0; i < kifIds.Count; i++)
            {
                command.Parameters.Add($"kif{i}", OracleDbType.Int64).Value = kifIds[i];
            }

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                result.Add(new KifStavka
                {
                    IdKifa = GetInt64(reader, "KIF"),
                    BrojStavke = GetInt64(reader, "BROJSTAVKE"),
                    Artikal = GetInt64(reader, "ARTIKAL"),
                    Opis = GetString(reader, "OPIS"),
                    Kolicina = GetDecimal(reader, "KOLICINA"),
                    Cena = GetDecimal(reader, "CENA"),
                    Popust = GetDecimal(reader, "POPUST"),
                    Nabavna = GetDecimal(reader, "NABAVNA"),
                    Iznos = GetDecimal(reader, "IZNOS"),
                    IznosSaPorezom = GetDecimal(reader, "IZNOSSAPOREZOM"),
                    IznosBezPopusta = GetDecimal(reader, "IZNOSBEZPOPUSTA"),
                    TarifnaGrupa = GetString(reader, "TARIFNAGRUPA"),
                    Taksa = GetString(reader, "TAKSA"),
                    TaksaIznos = GetDecimal(reader, "TAKSAIZNOS"),
                    IznosSaPopustom = GetDecimal(reader, "IZNOSSAPOPUSTOM"),
                    OrgJed = GetString(reader, "ORGJED"),
                    EfPdvIzuzeceVrsta = GetNullableInt64(reader, "EFPDVIZUZECEVRSTA")
                });
            }

            return result;
        }
        private async Task BulkInsertKifStavkeTmp(
            SqlConnection connection,
            SqlTransaction transaction,
            List<KifStavka> kifStavke,
            CancellationToken token)
        {
            if (kifStavke.Count == 0)
            {
                return;
            }

            var table = CreateKifStavkeDataTable(kifStavke);

            using var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints,
                transaction);

            bulkCopy.DestinationTableName = "dbo._tb_KIFSTAVKE_TMP";
            bulkCopy.BatchSize = kifStavke.Count;
            bulkCopy.BulkCopyTimeout = 60;

            foreach (DataColumn column in table.Columns)
            {
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulkCopy.WriteToServerAsync(table);
        }

        private DataTable CreateKifStavkeDataTable(List<KifStavka> kifStavke)
        {
            var table = new DataTable();

            table.Columns.Add("IDKIFA", typeof(decimal));
            table.Columns.Add("BROJSTAVKE", typeof(decimal));
            table.Columns.Add("ARTIKAL", typeof(decimal));
            table.Columns.Add("OPIS", typeof(string));
            table.Columns.Add("KOLICINA", typeof(double));
            table.Columns.Add("CENA", typeof(double));
            table.Columns.Add("POPUST", typeof(double));
            table.Columns.Add("NABAVNA", typeof(double));
            table.Columns.Add("IZNOS", typeof(double));
            table.Columns.Add("IZNOSSAPOREZOM", typeof(double));
            table.Columns.Add("IZNOSBEZPOPUSTA", typeof(double));
            table.Columns.Add("TARIFNAGRUPA", typeof(string));
            table.Columns.Add("TAKSA", typeof(string));
            table.Columns.Add("TAKSAIZNOS", typeof(double));
            table.Columns.Add("IZNOSSAPOPUSTOM", typeof(double));
            table.Columns.Add("ORGJED", typeof(string));
            table.Columns.Add("EFPDVIZUZECEVRSTA", typeof(decimal));

            foreach (var stavka in kifStavke)
            {
                table.Rows.Add(
                    stavka.IdKifa,
                    stavka.BrojStavke,
                    stavka.Artikal,
                    DbValue(stavka.Opis),
                    DbValue(stavka.Kolicina),
                    DbValue(stavka.Cena),
                    DbValue(stavka.Popust),
                    DbValue(stavka.Nabavna),
                    DbValue(stavka.Iznos),
                    DbValue(stavka.IznosSaPorezom),
                    DbValue(stavka.IznosBezPopusta),
                    DbValue(stavka.TarifnaGrupa),
                    DbValue(stavka.Taksa),
                    DbValue(stavka.TaksaIznos),
                    DbValue(stavka.IznosSaPopustom),
                    DbValue(stavka.OrgJed),
                    DbValue(stavka.EfPdvIzuzeceVrsta));
            }

            return table;
        }

        private async Task ClearKifStavkeTmp(
            SqlConnection connection,
            SqlTransaction transaction,
            CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "TRUNCATE TABLE dbo._tb_KIFSTAVKE_TMP;";

            await command.ExecuteNonQueryAsync(token);
        }


        private async Task BulkInsertKifTmp(SqlConnection connection, SqlTransaction transaction, List<Kif> kifovi, CancellationToken token)
        {
            var table = CreateKifDataTable(kifovi);

            using var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints,
                transaction);

            bulkCopy.DestinationTableName = "dbo._tb_KIF_TMP";
            bulkCopy.BatchSize = kifovi.Count;
            bulkCopy.BulkCopyTimeout = 60;

            foreach (DataColumn column in table.Columns)
            {
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulkCopy.WriteToServerAsync(table);
        }

        private DataTable CreateKifDataTable(List<Kif> kifovi)
        {
            var table = new DataTable();

            table.Columns.Add("ID", typeof(decimal));
            table.Columns.Add("FIRMA", typeof(string));
            table.Columns.Add("DOKUMENT", typeof(decimal));
            table.Columns.Add("GODINA", typeof(decimal));
            table.Columns.Add("BROJ", typeof(decimal));
            table.Columns.Add("STORNO", typeof(string));
            table.Columns.Add("KOMITENTTIP", typeof(string));
            table.Columns.Add("KOMITENT", typeof(decimal));
            table.Columns.Add("DATUMDOKUMENTA", typeof(DateTime));
            table.Columns.Add("DATUMVALUTE", typeof(DateTime));
            table.Columns.Add("DATUMRACUNA", typeof(DateTime));
            table.Columns.Add("VALUTA", typeof(string));
            table.Columns.Add("ODNOS", typeof(double));
            table.Columns.Add("POPUST", typeof(double));
            table.Columns.Add("POREZ", typeof(string));
            table.Columns.Add("TIPKUPCA", typeof(string));
            table.Columns.Add("TIPIZLAZNOGRACUNA", typeof(string));
            table.Columns.Add("KORISNIK", typeof(string));
            table.Columns.Add("VREMEKREIRANJA", typeof(DateTime));
            table.Columns.Add("LIKVIDIRAN", typeof(string));
            table.Columns.Add("LIKVIDIRAO", typeof(string));
            table.Columns.Add("BROJIZJAVE", typeof(string));
            table.Columns.Add("DATUMIZJAVE", typeof(DateTime));
            table.Columns.Add("NALOG", typeof(decimal));
            table.Columns.Add("EKSTERNIBROJ", typeof(string));
            table.Columns.Add("NACINPLACANJA", typeof(decimal));
            table.Columns.Add("DATUMZAPOREZ", typeof(DateTime));
            table.Columns.Add("TAKSA", typeof(string));
            table.Columns.Add("DATUMPROMETADOBARAOD", typeof(DateTime));
            table.Columns.Add("DATUMPROMETADOBARADO", typeof(DateTime));
            table.Columns.Add("PORESKAKLAUZULA", typeof(string));
            table.Columns.Add("POZIVNABROJMALI", typeof(string));
            table.Columns.Add("POZIVNABROJ", typeof(string));
            table.Columns.Add("PORESKIOBVEZNIK", typeof(string));
            table.Columns.Add("AVANSBROJ", typeof(decimal));
            table.Columns.Add("AVANSIZNOS", typeof(decimal));
            table.Columns.Add("INCOTERMSKLAUZULA", typeof(string));

            foreach (var kif in kifovi)
            {
                table.Rows.Add(
                    kif.Id,
                    DbValue(kif.Firma),
                    DbValue(kif.Dokument),
                    DbValue(kif.Godina),
                    DbValue(kif.Broj),
                    DbValue(kif.Storno),
                    DbValue(kif.KomitentTip),
                    DbValue(kif.Komitent),
                    DbValue(kif.DatumDokumenta),
                    DbValue(kif.DatumValute),
                    DbValue(kif.DatumRacuna),
                    DbValue(kif.Valuta),
                    DbValue(kif.Odnos),
                    DbValue(kif.Popust),
                    DbValue(kif.Porez),
                    DbValue(kif.TipKupca),
                    DbValue(kif.TipIzlaznogRacuna),
                    DbValue(kif.Korisnik),
                    DbValue(kif.VremeKreiranja),
                    DbValue(kif.Likvidiran),
                    DbValue(kif.Likvidirao),
                    DbValue(kif.BrojIzjave),
                    DbValue(kif.DatumIzjave),
                    DbValue(kif.Nalog),
                    DbValue(kif.EksterniBroj),
                    DbValue(kif.NacinPlacanja),
                    DbValue(kif.DatumZaPorez),
                    DbValue(kif.Taksa),
                    DbValue(kif.DatumPrometaDobaraOd),
                    DbValue(kif.DatumPrometaDobaraDo),
                    DbValue(kif.PoreskaKlauzula),
                    DbValue(kif.PozivNaBrojMali),
                    DbValue(kif.PozivNaBroj),
                    DbValue(kif.PoreskiObveznik),
                    DbValue(kif.AvansBroj),
                    DbValue(kif.AvansIznos),
                    DbValue(kif.IncotermsKlauzula));
            }

            return table;
        }

        private static object DbValue<T>(T? value)
        {
            return value is null ? DBNull.Value : value;
        }

        private async Task ClearKifTmp(SqlConnection connection, SqlTransaction transaction, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "TRUNCATE TABLE dbo._tb_KIF_TMP;";

            await command.ExecuteNonQueryAsync(token);
        }

        private async Task<List<Kif>> ReadKifBatch(long lastId, int batchSize, CancellationToken token)
        {
            const string sql = """
                SELECT
                    ID,
                    FIRMA,
                    DOKUMENT,
                    GODINA,
                    BROJ,
                    STORNO,
                    KOMITENTTIP,
                    KOMITENT,
                    DATUMDOKUMENTA,
                    DATUMVALUTE,
                    DATUMRACUNA,
                    VALUTA,
                    ODNOS,
                    POPUST,
                    POREZ,
                    TIPKUPCA,
                    TIPIZLAZNOGRACUNA,
                    KORISNIK,
                    VREMEKREIRANJA,
                    LIKVIDIRAN,
                    LIKVIDIRAO,
                    BROJIZJAVE,
                    DATUMIZJAVE,
                    NALOG,
                    EKSTERNIBROJ,
                    NACINPLACANJA,
                    DATUMZAPOREZ,
                    TAKSA,
                    DATUMPROMETADOBARAOD,
                    DATUMPROMETADOBARADO,
                    PORESKAKLAUZULA,
                    POZIVNABROJMALI,
                    POZIVNABROJ,
                    PORESKIOBVEZNIK,
                    AVANSBROJ,
                    AVANSIZNOS,
                    INCOTERMSKLAUZULA
                FROM IIS.KIF
                WHERE ID > :lastId
                  AND LIKVIDIRAN = 'D'
                  AND DATUMRACUNA >= SYSDATE - 50
                ORDER BY ID
                FETCH NEXT :batchSize ROWS ONLY
                """;

            var result = new List<Kif>(batchSize);

            await using var connection = new OracleConnection(BuildOracleConnectionString());
            await connection.OpenAsync();

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.BindByName = true;

            command.Parameters.Add("lastId", OracleDbType.Int64).Value = lastId;
            command.Parameters.Add("batchSize", OracleDbType.Int32).Value = batchSize;

            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                result.Add(new Kif
                {
                    Id = GetInt64(reader, "ID"),
                    Firma = GetString(reader, "FIRMA"),
                    Dokument = GetNullableInt64(reader, "DOKUMENT"),
                    Godina = GetNullableInt64(reader, "GODINA"),
                    Broj = GetNullableInt64(reader, "BROJ"),
                    Storno = GetString(reader, "STORNO"),
                    KomitentTip = GetString(reader, "KOMITENTTIP"),
                    Komitent = GetNullableInt64(reader, "KOMITENT"),
                    DatumDokumenta = GetDateTime(reader, "DATUMDOKUMENTA"),
                    DatumValute = GetDateTime(reader, "DATUMVALUTE"),
                    DatumRacuna = GetDateTime(reader, "DATUMRACUNA"),
                    Valuta = GetString(reader, "VALUTA"),
                    Odnos = GetDecimal(reader, "ODNOS"),
                    Popust = GetDecimal(reader, "POPUST"),
                    Porez = GetString(reader, "POREZ"),
                    TipKupca = GetString(reader, "TIPKUPCA"),
                    TipIzlaznogRacuna = GetString(reader, "TIPIZLAZNOGRACUNA"),
                    Korisnik = GetString(reader, "KORISNIK"),
                    VremeKreiranja = GetDateTime(reader, "VREMEKREIRANJA"),
                    Likvidiran = GetString(reader, "LIKVIDIRAN"),
                    Likvidirao = GetString(reader, "LIKVIDIRAO"),
                    BrojIzjave = GetString(reader, "BROJIZJAVE"),
                    DatumIzjave = GetDateTime(reader, "DATUMIZJAVE"),
                    Nalog = GetNullableInt64(reader, "NALOG"),
                    EksterniBroj = GetString(reader, "EKSTERNIBROJ"),
                    NacinPlacanja = GetNullableInt64(reader, "NACINPLACANJA"),
                    DatumZaPorez = GetDateTime(reader, "DATUMZAPOREZ"),
                    Taksa = GetString(reader, "TAKSA"),
                    DatumPrometaDobaraOd = GetDateTime(reader, "DATUMPROMETADOBARAOD"),
                    DatumPrometaDobaraDo = GetDateTime(reader, "DATUMPROMETADOBARADO"),
                    PoreskaKlauzula = GetString(reader, "PORESKAKLAUZULA"),
                    PozivNaBrojMali = GetString(reader, "POZIVNABROJMALI"),
                    PozivNaBroj = GetString(reader, "POZIVNABROJ"),
                    PoreskiObveznik = GetString(reader, "PORESKIOBVEZNIK"),
                    AvansBroj = GetNullableInt64(reader, "AVANSBROJ"),
                    AvansIznos = GetDecimal(reader, "AVANSIZNOS"),
                    IncotermsKlauzula = GetString(reader, "INCOTERMSKLAUZULA")
                });
            }

            return result;
        }

        private string BuildOracleConnectionString()
        {
            var builder = new OracleConnectionStringBuilder
            {
                UserID = connectionStrings.AswUser,
                Password = connectionStrings.AswPassword,
                DataSource = connectionStrings.AswDataSource
            };

            return builder.ConnectionString;
        }

        private static string? GetString(OracleDataReader reader, string columnName)
        {
            var ordinal = reader.GetOrdinal(columnName);
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }

        private static long GetInt64(OracleDataReader reader, string columnName)
        {
            var ordinal = reader.GetOrdinal(columnName);
            return Convert.ToInt64(reader.GetValue(ordinal));
        }

        private static long? GetNullableInt64(OracleDataReader reader, string columnName)
        {
            var ordinal = reader.GetOrdinal(columnName);
            return reader.IsDBNull(ordinal) ? null : Convert.ToInt64(reader.GetValue(ordinal));
        }

        private static DateTime? GetDateTime(OracleDataReader reader, string columnName)
        {
            var ordinal = reader.GetOrdinal(columnName);
            return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
        }

        private static decimal? GetDecimal(OracleDataReader reader, string columnName)
        {
            var ordinal = reader.GetOrdinal(columnName);
            return reader.IsDBNull(ordinal) ? null : Convert.ToDecimal(reader.GetValue(ordinal));
        }

        private async Task<(int Inserted, int Updated)> BulkInsertEOtpremnicaSeo(
            SqlConnection connection, SqlTransaction transaction,
            List<EOtpremnicaSeo> eOtpremniceSeo, CancellationToken token)
        {
            if (eOtpremniceSeo.Count == 0)
                return (0, 0);

            var duplicate = eOtpremniceSeo.GroupBy(x => x.Id)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new InvalidOperationException(
                    $"ASW eOtpremnicaSEO sadrži više redova sa istim ID={duplicate.Key}. " +
                    "Paket nije sinhronizovan; potrebno je proveriti izvorne podatke.");

            var table = CreateEOtpremnicaSeoDataTable(eOtpremniceSeo);
            using (var createCommand = connection.CreateCommand())
            {
                createCommand.Transaction = transaction;
                createCommand.CommandTimeout = 60;
                createCommand.CommandText = """
                    SELECT TOP (0)
                        ID, VLPZAGLAVLJE, STATUS, REQUESTID, EXTDOCUMENTID,
                        VREME, KORISNIK, REQUESTDATE, PVREQUESTID, PVREQUESTDATE,
                        PZREQUESTID, PZREQUESTDATE
                    INTO #EOtpremnicaSeoSync
                    FROM dbo._tb_EotpremnicaSeo;

                    CREATE UNIQUE CLUSTERED INDEX IX_EOtpremnicaSeoSync_ID
                        ON #EOtpremnicaSeoSync (ID);
                    """;
                await createCommand.ExecuteNonQueryAsync(token);
            }

            using (var bulkCopy = new SqlBulkCopy(
                connection,
                SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.KeepIdentity,
                transaction))
            {
                bulkCopy.DestinationTableName = "#EOtpremnicaSeoSync";
                bulkCopy.BatchSize = eOtpremniceSeo.Count;
                bulkCopy.BulkCopyTimeout = 60;
                foreach (DataColumn column in table.Columns)
                    bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                await bulkCopy.WriteToServerAsync(table, token);
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 120;
            command.CommandText = """
                DECLARE @Updated int, @Inserted int;

                UPDATE t
                SET STATUS = s.STATUS
                FROM dbo._tb_EotpremnicaSeo AS t WITH (UPDLOCK, HOLDLOCK)
                INNER JOIN #EOtpremnicaSeoSync AS s
                    ON s.ID = t.ID
                WHERE EXISTS
                (
                    SELECT t.STATUS
                    EXCEPT
                    SELECT s.STATUS
                );

                SET @Updated = @@ROWCOUNT;

                INSERT INTO dbo._tb_EotpremnicaSeo
                (
                    ID, VLPZAGLAVLJE, STATUS, REQUESTID, EXTDOCUMENTID,
                    VREME, KORISNIK, REQUESTDATE, PVREQUESTID, PVREQUESTDATE,
                    PZREQUESTID, PZREQUESTDATE
                )
                SELECT
                    s.ID, s.VLPZAGLAVLJE, s.STATUS, s.REQUESTID, s.EXTDOCUMENTID,
                    s.VREME, s.KORISNIK, s.REQUESTDATE, s.PVREQUESTID, s.PVREQUESTDATE,
                    s.PZREQUESTID, s.PZREQUESTDATE
                FROM #EOtpremnicaSeoSync AS s
                WHERE NOT EXISTS
                (
                    SELECT 1
                    FROM dbo._tb_EotpremnicaSeo AS t WITH (UPDLOCK, HOLDLOCK)
                    WHERE t.ID = s.ID
                );
                SET @Inserted = @@ROWCOUNT;

                DROP TABLE #EOtpremnicaSeoSync;
                SELECT @Inserted AS Inserted, @Updated AS Updated;
                """;

            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new InvalidOperationException("Nedostaje rezultat sinhronizacije eOtpremnicaSEO.");
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        private async Task<(long Inserted, long Updated)> RefreshTransferredEOtpremniceSeo(
            CancellationToken token)
        {
            long totalInserted = 0;
            long totalUpdated = 0;
            await using var connection = new SqlConnection(connectionStrings.Transfer);
            await connection.OpenAsync(token);

            // Prvo svi postojeći SEO ID-evi, čak i ako se promenila VLP veza.
            // Zatim naknadno nastali SEO zapisi uz već preneta VLP zaglavlja.
            foreach (var bySeoId in new[] { true, false })
            {
                var sourceTable = bySeoId ? "dbo._tb_EotpremnicaSeo" : "dbo.VLPZAGLAVLJA";
                var phase = bySeoId ? "postojeći SEO ID-evi" : "preneta VLP zaglavlja";
                long upperId;
                using (var maxCommand = connection.CreateCommand())
                {
                    maxCommand.CommandTimeout = 120;
                    maxCommand.CommandText = $"SELECT COALESCE(MAX(ID), 0) FROM {sourceTable};";
                    upperId = Convert.ToInt64(await maxCommand.ExecuteScalarAsync(token));
                }

                long lastId = 0;
                var batchNumber = 0;
                while (lastId < upperId)
                {
                    token.ThrowIfCancellationRequested();
                    var ids = new List<long>();
                    using (var idCommand = connection.CreateCommand())
                    {
                        idCommand.CommandTimeout = 120;
                        idCommand.CommandText = $"""
                            SELECT DISTINCT TOP (500) ID
                            FROM {sourceTable}
                            WHERE ID > @LastId AND ID <= @UpperId
                            ORDER BY ID;
                            """;
                        idCommand.Parameters.Add("@LastId", SqlDbType.BigInt).Value = lastId;
                        idCommand.Parameters.Add("@UpperId", SqlDbType.BigInt).Value = upperId;
                        await using var reader = await idCommand.ExecuteReaderAsync(token);
                        while (await reader.ReadAsync(token))
                            ids.Add(Convert.ToInt64(reader["ID"]));
                    }

                    if (ids.Count == 0)
                        break;
                    lastId = ids[^1];
                    batchNumber++;
                    var items = await ReadEOtpremnicaSeo(ids, bySeoId, token);
                    if (items.Count == 0)
                    {
                        LogAction?.Invoke($"eOtpremnicaSEO - {phase}, paket {batchNumber}: nema izvornih zapisa.");
                        continue;
                    }

                    await using var transaction =
                        (SqlTransaction)await connection.BeginTransactionAsync(token);
                    (int Inserted, int Updated) result;
                    try
                    {
                        result = await BulkInsertEOtpremnicaSeo(connection, transaction, items, token);
                        await transaction.CommitAsync(token);
                    }
                    catch
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        throw;
                    }

                    totalInserted += result.Inserted;
                    totalUpdated += result.Updated;
                    LogAction?.Invoke(
                        $"eOtpremnicaSEO - {phase}, paket {batchNumber}: " +
                        $"pročitano {items.Count}, novih {result.Inserted}, osveženih {result.Updated}.");
                }
            }

            LogAction?.Invoke(
                $"Osvežavanje prenetih eOtpremnicaSEO završeno: " +
                $"novih {totalInserted}, osveženih {totalUpdated}.");
            return (totalInserted, totalUpdated);
        }



        private DataTable CreateEOtpremnicaSeoDataTable(List<EOtpremnicaSeo> eOtpremniceSeo)
        {
            var table = new DataTable();

            table.Columns.Add("ID", typeof(decimal));
            table.Columns.Add("VLPZAGLAVLJE", typeof(decimal));
            table.Columns.Add("STATUS", typeof(string));
            table.Columns.Add("REQUESTID", typeof(string));
            table.Columns.Add("EXTDOCUMENTID", typeof(string));
            table.Columns.Add("VREME", typeof(DateTime));
            table.Columns.Add("KORISNIK", typeof(string));
            table.Columns.Add("REQUESTDATE", typeof(DateTime));
            table.Columns.Add("PVREQUESTID", typeof(string));
            table.Columns.Add("PVREQUESTDATE", typeof(DateTime));
            table.Columns.Add("PZREQUESTID", typeof(string));
            table.Columns.Add("PZREQUESTDATE", typeof(DateTime));

            foreach (var item in eOtpremniceSeo)
            {
                table.Rows.Add(
                    item.Id,
                    item.VlpZaglavlje,
                    item.Status,
                    DbValue(item.RequestId),
                    DbValue(item.ExtDocumentId),
                    item.Vreme,
                    item.Korisnik,
                    item.RequestDate,
                    DbValue(item.PvRequestId),
                    DbValue(item.PvRequestDate),
                    DbValue(item.PzRequestId),
                    DbValue(item.PzRequestDate));
            }

            return table;
        }

        private async Task<int> AktivirajIdentePoKifStavkama(IReadOnlyCollection<long> artikalIds, CancellationToken token)
        {
            if (artikalIds.Count == 0)
            {
                return 0;
            }

            var tabela = new DataTable();

            tabela.Columns.Add("ArtikalID", typeof(long));

            foreach (var artikalId in artikalIds.Distinct())
            {
                tabela.Rows.Add(artikalId);
            }

            await using var connection = new SqlConnection(connectionStrings.Transfer);

            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();

            command.CommandText = "dbo._pr_AktivirajIdentePoKifStavkama";

            command.CommandType = CommandType.StoredProcedure;

            command.CommandTimeout = 600;

            var parameter = command.Parameters.Add("@ArtikalIds", SqlDbType.Structured);

            parameter.TypeName = "dbo._tt_ArtikalIds";

            parameter.Value = tabela;

            var rezultat = await command.ExecuteScalarAsync(token);

            var brojAktiviranih =
                rezultat == null || rezultat == DBNull.Value
                    ? 0
                    : Convert.ToInt32(rezultat);

            LogAction?.Invoke(
                $"CENTROSINERGIJA: aktivirano " +
                $"{brojAktiviranih} identa iz KIF paketa.");

            return brojAktiviranih;
        }

    }
}
