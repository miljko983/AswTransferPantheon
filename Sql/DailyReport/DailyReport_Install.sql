USE [TRANSFER]
GO
IF OBJECT_ID('dbo._tb_TransferDailyMail','U') IS NULL
CREATE TABLE dbo._tb_TransferDailyMail(
    ReportDate date NOT NULL PRIMARY KEY,
    State varchar(16) NOT NULL CHECK(State IN ('Sending','Sent','Unknown')),
    StartedUtc datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    AcceptedUtc datetime2 NULL
);
GO
CREATE OR ALTER PROCEDURE dbo._pr_TransferDailyReport @Day date
AS
BEGIN
SET NOCOUNT ON;
IF @Day IS NULL THROW 51001,'Nedostaje datum izvestaja.',1;
DECLARE @Next date=DATEADD(day,1,@Day);
SELECT m.acKey COLLATE DATABASE_DEFAULT K,m.acDocType COLLATE DATABASE_DEFAULT T,
 m.adTimeIns Created,m.acDoc1 COLLATE DATABASE_DEFAULT Doc,m.acReceiver COLLATE DATABASE_DEFAULT Receiver,
 m.acVerifyStatus COLLATE DATABASE_DEFAULT St
INTO #drM FROM CENTROSINERGIJA.dbo.tHE_Move m
WHERE (m.adTimeIns>=@Day AND m.adTimeIns<@Next) OR m.acVerifyStatus='O' OPTION(RECOMPILE);
CREATE UNIQUE CLUSTERED INDEX ix ON #drM(K);

-- CS Move
SELECT acKey K INTO #drK FROM dbo.KIF WHERE acKey<>'' GROUP BY acKey;
CREATE UNIQUE CLUSTERED INDEX ix ON #drK(K);
SELECT acKey K INTO #drB FROM dbo._tb_BOImportDokumenti WHERE acKey<>'' GROUP BY acKey;
CREATE UNIQUE CLUSTERED INDEX ix ON #drB(K);
SELECT acKey K INTO #drKO FROM dbo._tb_knjizna_odobrenja WHERE acKey<>'' AND requestId IS NOT NULL GROUP BY acKey;
CREATE UNIQUE CLUSTERED INDEX ix ON #drKO(K);
SELECT CAST(CASE WHEN ko.K IS NOT NULL THEN 'KO API' WHEN b.K IS NOT NULL THEN 'BO' ELSE 'KIF' END AS varchar(10)) Src,m.*
INTO #drD FROM #drM m LEFT JOIN #drKO ko ON ko.K=m.K AND m.T='3F00' LEFT JOIN #drB b ON b.K=m.K LEFT JOIN #drK k ON k.K=m.K
WHERE ko.K IS NOT NULL OR b.K IS NOT NULL OR k.K IS NOT NULL OPTION(HASH JOIN,RECOMPILE);

-- KIF BO
SELECT ACKey K INTO #drC FROM dbo._tb_KreiranaDokumenta_CLWMS WHERE ACKey<>'' GROUP BY ACKey;
CREATE UNIQUE CLUSTERED INDEX ix ON #drC(K);
INSERT #drD
SELECT 'CL_WMS',m.acKey,m.acDocType,m.adTimeIns,m.acDoc1,m.acReceiver,m.acVerifyStatus
FROM CL_WMS.dbo.tHE_Move m JOIN #drC c ON c.K=m.acKey COLLATE DATABASE_DEFAULT
WHERE (m.adTimeIns>=@Day AND m.adTimeIns<@Next) OR m.acVerifyStatus='O' OPTION(HASH JOIN,RECOMPILE);

-- CL_WMS
 SELECT Src AS Obrada,T AS Vrsta,MIN(K) AS OdBroja,MAX(K) AS DoBroja,COUNT_BIG(*) AS Broj,CASE WHEN Src='CL_WMS' THEN
 (SELECT MAX(acName COLLATE DATABASE_DEFAULT) FROM CL_WMS.dbo.tPA_SetDocType WHERE acDocType COLLATE DATABASE_DEFAULT=d.T)
 ELSE (SELECT MAX(acName COLLATE DATABASE_DEFAULT) FROM CENTROSINERGIJA.dbo.tPA_SetDocType WHERE acDocType COLLATE DATABASE_DEFAULT=d.T) END AS Naziv FROM #drD d
 WHERE Created>=@Day AND Created<@Next GROUP BY Src,T ORDER BY Src,T;


SELECT h.acKey COLLATE DATABASE_DEFAULT K,h.acDocType T,h.anDebit D,h.anCredit C,
 CAST(CASE WHEN CONVERT(nvarchar(max),h.acNote) LIKE 'KIF | Move=%' THEN 'KIF' END AS varchar(10)) Src
INTO #drH FROM CENTROSINERGIJA.dbo.tHE_AcctTrans h
WHERE h.adTimeIns>=@Day AND h.adTimeIns<@Next OPTION(RECOMPILE);
CREATE UNIQUE CLUSTERED INDEX ix ON #drH(K);
UPDATE h SET Src='BO' FROM #drH h JOIN dbo._tb_BOImportKontrola b ON b.Nalog=h.K;

-- Zaglavlja naloga
SELECT n.ID,h.K INTO #drN FROM #drH h JOIN dbo.NALOZI n ON n.acKey=h.K WHERE h.Src IS NULL OPTION(RECOMPILE);
CREATE CLUSTERED INDEX ix ON #drN(ID);
IF EXISTS (SELECT 1 FROM #drN)
BEGIN
 SELECT n.K,MAX(CASE s.DOKUMENTVRSTA WHEN 'vlpzaglavlja' THEN 2 WHEN 'KUF' THEN 1 ELSE 0 END) tip
 INTO #drW FROM #drN n LEFT JOIN dbo.NALOZISTAVKE s ON s.NALOG=n.ID GROUP BY n.K OPTION(RECOMPILE);
 UPDATE h SET Src=CASE w.tip WHEN 2 THEN 'VLP' WHEN 1 THEN 'KUF' ELSE 'WMS' END
 FROM #drH h JOIN #drW w ON w.K=h.K;
END;

-- KUF VLP
SELECT h.K,i.acLnkKey COLLATE DATABASE_DEFAULT L,
 CASE WHEN h.Src='BO' AND i.acAcct LIKE '20%' THEN ISNULL(i.anDebit,0)-ISNULL(i.anCredit,0) ELSE 0 END Iznos
INTO #drI FROM #drH h JOIN CENTROSINERGIJA.dbo.tHE_AcctTransItem i ON i.acKey COLLATE DATABASE_DEFAULT=h.K
WHERE h.Src IS NULL OR h.Src='BO' OPTION(RECOMPILE);
SELECT i.K,MAX(CASE WHEN k.K IS NOT NULL THEN 1 ELSE 0 END) ImaKif,SUM(i.Iznos) Balance
INTO #drJ FROM #drI i LEFT JOIN #drK k ON k.K=i.L GROUP BY i.K OPTION(RECOMPILE);
UPDATE h SET Src='KIF' FROM #drH h JOIN #drJ j ON j.K=h.K WHERE h.Src IS NULL AND j.ImaKif=1;
SELECT h.Src AS Obrada,h.T AS Vrsta,MIN(h.K) AS OdBroja,MAX(h.K) AS DoBroja,COUNT_BIG(*) AS Broj,SUM(ISNULL(h.D,0)) AS Duguje,SUM(ISNULL(h.C,0)) AS Potrazuje,SUM(ISNULL(j.Balance,0)) AS Potrazivanja20,
 (SELECT MAX(acName) FROM CENTROSINERGIJA.dbo.tPA_SetDocType WHERE acDocType=h.T) AS Naziv
FROM #drH h LEFT JOIN #drJ j ON j.K=h.K WHERE h.Src IS NOT NULL GROUP BY h.Src,h.T ORDER BY h.Src,h.T;

-- Stavke i zbir naloga
-- Odvojiti potvrde kreiranja od poklapanja u sifarniku.
SELECT 'CL_WMS' AS Baza,s.acIdent COLLATE DATABASE_DEFAULT AS Ident,s.acName COLLATE DATABASE_DEFAULT AS Naziv,
 TRY_CONVERT(int,s.acFieldSB) AS AswId
INTO #drItems FROM CL_WMS.dbo.tHE_SetItem s WHERE s.adTimeIns>=@Day AND s.adTimeIns<@Next
UNION ALL
SELECT 'CENTROSINERGIJA',s.acIdent COLLATE DATABASE_DEFAULT,s.acName COLLATE DATABASE_DEFAULT,NULL
FROM CENTROSINERGIJA.dbo.tHE_SetItem s WHERE s.adTimeIns>=@Day AND s.adTimeIns<@Next;

SELECT i.Baza,i.Ident,i.Naziv,CASE
 WHEN i.Baza='CENTROSINERGIJA' AND EXISTS
 (SELECT 1 FROM dbo._tb_CENTROSINERGIJA_KreiraniIdenti_Log l WHERE l.AcIdent=i.Ident) THEN 'Log kreiranja'
 WHEN EXISTS (SELECT 1 FROM dbo._tb_TransferObavestenja j
 WHERE j.Vrsta=CASE WHEN i.Baza='CL_WMS' THEN 'ARTIKLI' ELSE 'IDENTI' END AND j.Ishod='USPEH'
 AND j.SamoProvera=0 AND j.IzvorniKljuc=i.Ident) THEN 'Transfer'
 WHEN i.Baza='CL_WMS' AND EXISTS(SELECT 1 FROM dbo.ARTIKLI a
 WHERE a.ID=i.AswId AND LEFT(a.SIFRA,16)=i.Ident) THEN 'ASW ID i sifra'
 ELSE 'Bez potvrde' END AS Izvor
INTO #drE FROM #drItems i OPTION(RECOMPILE);
SELECT Baza,Ident,Naziv,Izvor FROM #drE WHERE Izvor IN ('Transfer','Log kreiranja') ORDER BY Baza,Ident;
-- Otvoreni dokumenti bez ogranicenja datuma
SELECT Src AS Obrada,K AS Dokument,Doc AS IzvorniBroj,Receiver AS Primalac,Created AS Kreirano,T AS Vrsta FROM #drD WHERE St='O' ORDER BY Created,Src,K;
-- Peti rezultat: kreirano u Pantheonu, bez potvrde da je kreirao Transfer.
SELECT Baza,Ident,Naziv,Izvor FROM #drE WHERE Izvor IN ('Bez potvrde','ASW ID i sifra') ORDER BY Baza,Ident;
END
GO
-- Provera bez slanja: pokrenuti odvojeno
-- EXEC dbo._pr_TransferDailyReport @Day='20261223';

