using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using AswTransferToPantheon.Infrastructure.Models;

namespace AswTransferToPantheon.Services.Implementation;

internal static class DailyReportWorkbook
{
    private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static byte[] Create(IReadOnlyList<DailyOpen> rows)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Part(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
            Part("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Default Extension="xml" ContentType="application/xml"/>
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Part("_rels/.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="{Rel}/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Part("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="{Rel}/worksheet" Target="worksheets/sheet1.xml"/>
                <Relationship Id="rId2" Type="{Rel}/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Part("xl/workbook.xml", $"""
                <workbook xmlns="{Ns}" xmlns:r="{Rel}"><sheets>
                <sheet name="Za proveru" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            Part("xl/styles.xml", $"""
                <styleSheet xmlns="{Ns}">
                <numFmts count="1"><numFmt numFmtId="164" formatCode="dd.mm.yyyy hh:mm"/></numFmts>
                <fonts count="2"><font></font><font><b/><color rgb="FFFFFFFF"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF174565"/></patternFill></fill></fills>
                <borders count="1"><border/></borders>
                <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
                <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>
                <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
            using var stream = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
            using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            xml.WriteStartElement("worksheet",Ns);
            xml.WriteRaw("""
                <sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>
                <cols><col min="1" max="2" width="15" customWidth="1"/><col min="3" max="4" width="23" customWidth="1"/>
                <col min="5" max="6" width="30" customWidth="1"/><col min="7" max="7" width="13" customWidth="1"/></cols>
                """);
            xml.WriteStartElement("sheetData",Ns);
            void Cell(string value, bool title = false)
            {
                // Tekst ostaje tekst, uključujući vodeće nule i vrednosti koje počinju sa =.
                xml.WriteStartElement("c",Ns);
                xml.WriteAttributeString("t","inlineStr");
                if (title) xml.WriteAttributeString("s","1");
                xml.WriteStartElement("is",Ns);
                xml.WriteElementString("t",Ns,System.Text.RegularExpressions.Regex.Replace(value,@"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]",""));
                xml.WriteEndElement();
                xml.WriteEndElement();
            }
            xml.WriteStartElement("row",Ns);
            foreach (var name in new[]{"Obrada","Vrsta","Kreirano","Dokument","Izvorni broj","Primalac","Status"})
                Cell(name,true);
            xml.WriteEndElement();
            foreach (var row in rows)
            {
                xml.WriteStartElement("row",Ns);
                Cell(row.Source);
                Cell(row.Type);
                if (row.Created is DateTime date)
                    xml.WriteRaw($"<c s=\"2\"><v>{date.ToOADate().ToString(CultureInfo.InvariantCulture)}</v></c>");
                else Cell("");
                Cell(row.Key);
                Cell(row.Document);
                Cell(row.Receiver);
                Cell("O");
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteRaw($"<autoFilter ref=\"A1:G{rows.Count+1}\"/>");
            xml.WriteEndElement();
        }
        return output.ToArray();
    }
}