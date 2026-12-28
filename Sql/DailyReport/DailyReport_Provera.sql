USE [TRANSFER]
GO
-- Pregled rezultata bez slanja i bez menjanja podataka.
DECLARE @Dan date = DATEADD(day,-1,GETDATE());
EXEC dbo._pr_TransferDailyReport @Day=@Dan;
SELECT Mail,Oblast FROM CENTROSINERGIJA.dbo._tb_OblastMail
WHERE NazivAplikacije='Transfer' AND Oblast='DailyReport';
SELECT TOP(14) ReportDate,State,StartedUtc,AcceptedUtc
FROM dbo._tb_TransferDailyMail ORDER BY ReportDate DESC;
