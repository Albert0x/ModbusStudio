using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace ModbusStudio.Infrastructure;

// 只交换点表的单元格文本，不计算公式或解析外部链接。
internal static class Workbook
{
    static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";
    static readonly XNamespace C = "http://schemas.openxmlformats.org/package/2006/content-types";
    const string Mime = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    public static IEnumerable<string[]> Read(Stream input)
    {
        using var zip = new ZipArchive(input,ZipArchiveMode.Read,true);
        XElement Load(string path)
        {
            var entry = zip.GetEntry(path) ?? throw new InvalidDataException($"缺少 Excel 部件 {path}");
            if (entry.Length > 64*1024*1024) throw new InvalidDataException("工作表解压后过大。");
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream,new XmlReaderSettings {
                DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=64000000 });
            return XElement.Load(reader,LoadOptions.PreserveWhitespace);
        }
        var sheet = Load("xl/workbook.xml").Descendants(S+"sheet").FirstOrDefault();
        string? id = (string?)sheet?.Attribute(R+"id");
        var link = Load("xl/_rels/workbook.xml.rels").Elements(P+"Relationship")
            .FirstOrDefault(x=>(string?)x.Attribute("Id")==id && (string?)x.Attribute("Type")==R.NamespaceName+"/worksheet");
        string target = (string?)link?.Attribute("Target") ?? throw new InvalidDataException("找不到第一个工作表。");
        static string Text(XElement cell) => string.Concat(cell.Descendants(S+"t").Select(t=>t.Value));
        var strings = zip.GetEntry("xl/sharedStrings.xml") == null ? [] :
            Load("xl/sharedStrings.xml").Elements(S+"si").Select(Text).ToArray();
        var data = Load(target.StartsWith('/') ? target[1..] : "xl/"+target).Element(S+"sheetData")
            ?? throw new InvalidDataException("工作表为空。");
        foreach (var row in data.Elements(S+"row"))
        {
            var values = new string[64];
            Array.Fill(values,"");
            int col = 0;
            foreach (var cell in row.Elements(S+"c"))
            {
                if (cell.Attribute("r") is { } address)
                {
                    col=0;
                    foreach (char c in address.Value.TakeWhile(char.IsAsciiLetterUpper))
                        col=checked(col*26 + c-'A'+1);
                    col--;
                }
                if (col is <0 or >=64) throw new InvalidDataException("点表列号无效或超过 64 列。");
                if (cell.Element(S+"f")!=null || (string?)cell.Attribute("t")=="e")
                    throw new InvalidDataException($"单元格 {(string?)cell.Attribute("r")} 含公式或错误，请先粘贴为值。");
                string raw = cell.Element(S+"v")?.Value ?? "";
                values[col++] = (string?)cell.Attribute("t") switch
                {
                    "inlineStr" => Text(cell),
                    "s" => int.TryParse(raw,out var index) && index>=0 && index<strings.Length ?
                        strings[index] : throw new InvalidDataException("共享文本索引无效。"),
                    _ => raw
                };
            }
            yield return values;
        }
    }

    public static void Write(Stream output,IEnumerable<string[]> rows,int historyColumns=0,int[]? packetWidths=null)
    {
        using var zip = new ZipArchive(output,ZipArchiveMode.Create,true);
        void Part(string path,XElement xml)
        {
            using var stream=zip.CreateEntry(path).Open();
            xml.Save(stream,SaveOptions.DisableFormatting);
        }
        XElement Link(string id,string type,string target) => new(P+"Relationship",
            new XAttribute("Id",id),new XAttribute("Type",R.NamespaceName+"/"+type),new XAttribute("Target",target));
        XElement Override(string name,string type) => new(C+"Override",
            new XAttribute("PartName","/xl/"+name),new XAttribute("ContentType",Mime+type+"+xml"));
        Part("[Content_Types].xml",new XElement(C+"Types",
            new XElement(C+"Default",new XAttribute("Extension","rels"),new XAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(C+"Default",new XAttribute("Extension","xml"),new XAttribute("ContentType","application/xml")),
            Override("workbook.xml","sheet.main"),Override("worksheets/sheet1.xml","worksheet"),Override("styles.xml","styles")));
        Part("_rels/.rels",new XElement(P+"Relationships",Link("rId1","officeDocument","xl/workbook.xml")));
        Part("xl/workbook.xml",new XElement(S+"workbook",new XAttribute(XNamespace.Xmlns+"r",R),
            new XElement(S+"sheets",new XElement(S+"sheet",new XAttribute("name",packetWidths!=null?"通信报文":historyColumns>0?"历史数据":"点表"),new XAttribute("sheetId",1),new XAttribute(R+"id","rId1")))));
        Part("xl/_rels/workbook.xml.rels",new XElement(P+"Relationships",
            Link("rId1","worksheet","worksheets/sheet1.xml"),Link("rId2","styles","styles.xml")));
        Part("xl/styles.xml",XElement.Parse($"""
            <styleSheet xmlns="{S}">
              <fonts count="2"><font><sz val="11"/><name val="Microsoft YaHei"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Microsoft YaHei"/></font></fonts>
              <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF165E98"/></patternFill></fill></fills>
              <borders count="1"><border/></borders>
              <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
              <cellXfs count="3"><xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="49" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/></cellXfs>
              <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """));
        using var handle = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
        using var writer = XmlWriter.Create(handle,new XmlWriterSettings {NewLineHandling=NewLineHandling.Entitize});
        writer.WriteStartElement("worksheet",S.NamespaceName);
        writer.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
        int[] widths=[10,18,12,26,14,46,16,18,16,20,20];
        if(historyColumns>0) widths=[36,16,44,..Enumerable.Repeat(28,historyColumns)];
        if(packetWidths!=null) widths=packetWidths;
        writer.WriteStartElement("cols");
        for(int i=0;i<widths.Length;i++)
            writer.WriteRaw($"<col min=\"{i+1}\" max=\"{i+1}\" width=\"{widths[i]}\" customWidth=\"1\"/>");
        writer.WriteEndElement();
        writer.WriteStartElement("sheetData");
        int n=0;
        foreach(var row in rows)
        {
            n++;
            writer.WriteStartElement("row");
            writer.WriteAttributeString("r",n.ToString());
            for(int i=0;i<row.Length;i++)
            {
                writer.WriteStartElement("c");
                writer.WriteAttributeString("r",$"{(char)('A'+i)}{n}");
                if (historyColumns>0 && n>1 && (i==1 || i>=3) && History.NumericCell(row[i]))
                {
                    writer.WriteAttributeString("s","2");
                    writer.WriteElementString("v",S.NamespaceName,row[i]);
                    writer.WriteEndElement();
                    continue;
                }
                writer.WriteAttributeString("t","inlineStr");
                if (n==1) writer.WriteAttributeString("s","1");
                writer.WriteStartElement("is");
                writer.WriteStartElement("t");
                writer.WriteAttributeString("xml","space",XNamespace.Xml.NamespaceName,"preserve");
                writer.WriteString(row[i]);
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteRaw($"<autoFilter ref=\"A1:{(char)('A'+widths.Length-1)}{n}\"/>");
        writer.WriteEndElement();
    }
}
