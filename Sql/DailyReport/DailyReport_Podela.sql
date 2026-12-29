USE [TRANSFER];
GO
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID('dbo._tb_TransferDailyMailPoOblasti','U') IS NULL
 CREATE TABLE dbo._tb_TransferDailyMailPoOblasti(
   ReportDate date NOT NULL, Oblast varchar(40) NOT NULL,
   State varchar(16) NOT NULL CHECK(State IN ('Sending','Sent','Unknown')),
   StartedUtc datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), AcceptedUtc datetime2 NULL,
   PRIMARY KEY(ReportDate,Oblast)
 );
 DECLARE @Lista TABLE (Oblast varchar(40), Mail varchar(100),PRIMARY KEY(Oblast,Mail));
 INSERT @Lista
 SELECT DISTINCT CASE WHEN m.Oblast IN ('BODokumenti','BODokumenti.Completed','BODokumenti.Errors','BO')
 THEN 'DailyReportBO' ELSE 'DailyReportKifKufVlp' END,LOWER(LTRIM(RTRIM(a.value))) COLLATE DATABASE_DEFAULT
 FROM CENTROSINERGIJA.dbo._tb_OblastMail m WITH (UPDLOCK,HOLDLOCK)
 CROSS APPLY STRING_SPLIT(m.Mail,';') a
 WHERE m.NazivAplikacije='Transfer' AND m.Oblast IN (
 'Kif','Kuf','VLP','VLPIzvSve','KifObrada.Completed','KifObrada.Errors','KufObrada.Completed','KufObrada.Errors',
 'VlpObrada.Completed','VlpObrada.Errors','BODokumenti','BODokumenti.Completed','BODokumenti.Errors','BO')
 AND LOWER(LTRIM(RTRIM(a.value))) NOT IN ('','test@gmail.com')
 UNION
 SELECT o.Oblast,u.Mail FROM (VALUES('DailyReportKifKufVlp'),('DailyReportBO')) o(Oblast)
 CROSS JOIN (VALUES('miljko983@gmail.com'),('sasa.todovic77@gmail.com')) u(Mail);

 IF EXISTS (SELECT 1 FROM CENTROSINERGIJA.dbo._tb_OblastMail WITH(UPDLOCK,HOLDLOCK)
 WHERE NazivAplikacije='Transfer' AND Oblast='DailyReport' AND
 (Mail IS NULL OR LOWER(LTRIM(RTRIM(Mail))) NOT IN (
 'biljana.krunic@centrosinergija.rs','marija.trajkovic@centrosinergija.rs','milica.vrljanjac@centrosinergija.rs',
 'sasa.todovic77@gmail.com','savka.lazarevic@centrosinergija.rs','snezana.mihajlov@centrosinergija.rs',
 'test@gmail.com','vkvcompany22@gmail.com')))
 THROW 51000,N'Stara lista je promenjena. Proverite nove adrese pre zamene.',1;
 IF EXISTS (SELECT 1 FROM CENTROSINERGIJA.dbo._tb_OblastMail m WHERE m.NazivAplikacije='Transfer'
 AND m.Oblast IN ('DailyReportBO','DailyReportKifKufVlp')
 AND NOT EXISTS(SELECT 1 FROM @Lista l WHERE l.Oblast=m.Oblast COLLATE DATABASE_DEFAULT AND l.Mail=LTRIM(RTRIM(m.Mail)) COLLATE DATABASE_DEFAULT))
 THROW 51001,N'Nova oblast vec ima dodatne primaoce. Proverite listu.',1;

 INSERT CENTROSINERGIJA.dbo._tb_OblastMail(Mail,NazivAplikacije,Oblast)
 SELECT l.Mail,'Transfer',l.Oblast FROM @Lista l WHERE NOT EXISTS(
 SELECT 1 FROM CENTROSINERGIJA.dbo._tb_OblastMail m WHERE m.NazivAplikacije='Transfer'
 AND l.Oblast=m.Oblast COLLATE DATABASE_DEFAULT AND l.Mail=LTRIM(RTRIM(m.Mail)) COLLATE DATABASE_DEFAULT);
 DELETE FROM CENTROSINERGIJA.dbo._tb_OblastMail
 WHERE NazivAplikacije='Transfer' AND Oblast='DailyReport';
 DECLARE @Obrisano int=@@ROWCOUNT;
 COMMIT;
 SELECT @Obrisano AS UklonjenoStarih;
 SELECT Oblast,Mail FROM CENTROSINERGIJA.dbo._tb_OblastMail WHERE NazivAplikacije='Transfer'
 AND Oblast IN ('DailyReport','DailyReportBO','DailyReportKifKufVlp') ORDER BY Oblast,Mail;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
GO
