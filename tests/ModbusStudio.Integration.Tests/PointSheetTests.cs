using ModbusStudio.Core;
using ModbusStudio.Infrastructure;
using System.IO.Compression;
using System.Xml.Linq;
using Xunit;

public class PointSheetTests
{
    readonly PointSpec[] points = [
        new(1,Area.Holding,0,RegisterType.Float32,"CDAB","0.01","温度, \"A\"","℃","第一行\r\n第二行"),
        new(1,Area.Holding,2,RegisterType.Int16,"BA","-0.1","=1+1","%","'文字"),
        new(2,Area.Coils,65535,RegisterType.UInt16,"AB","1","启停","","")];

    static string FileName(string extension) => Path.Combine(AppContext.BaseDirectory,"point-test-"+Guid.NewGuid()+extension);

    [Theory]
    [InlineData(".csv")]
    [InlineData(".xlsx")]
    public void RoundTrip(string extension)
    {
        string file=FileName(extension);
        PointSheet.Write(file,points);
        if (extension==".csv") Assert.Contains("'=1+1",File.ReadAllText(file));
        Assert.Equal(points,PointSheet.Read(file));
    }

    [Fact]
    public void SharedStringsAndFormulaProtection()
    {
        string file=FileName(".xlsx");
        PointSheet.Write(file,points);
        using (var zip=ZipFile.Open(file,ZipArchiveMode.Update))
        {
            XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            using var sheet=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var doc=XDocument.Load(sheet);
            var cell=doc.Descendants(ns+"c").Single(c=>(string?)c.Attribute("r")=="D2");
            cell.SetAttributeValue("t","s");
            cell.ReplaceNodes(new XElement(ns+"v",0));
            sheet.SetLength(0);
            doc.Save(sheet);
            using var strings=zip.CreateEntry("xl/sharedStrings.xml").Open();
            new XElement(ns+"sst",new XElement(ns+"si",new XElement(ns+"t","共享名称"))).Save(strings);
        }
        Assert.Equal("共享名称",PointSheet.Read(file)[0].Name);
        using (var zip=ZipFile.Open(file,ZipArchiveMode.Update))
        {
            using var sheet=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var doc=XDocument.Load(sheet);
            doc.Descendants(ns+"c").First().Add(new XElement(ns+"f","1+1"));
            sheet.SetLength(0);
            doc.Save(sheet);
        }
        Assert.Throws<InvalidDataException>(()=>PointSheet.Read(file));
    }

    [Fact]
    public void NoPartialMerge()
    {
        var map = new PointMap().Merge(points);
        Assert.Throws<ArgumentException>(()=>map.Merge([points[0] with {Address=1}]));
        Assert.Throws<ArgumentException>(()=>map.Merge([points[0],points[0]]));
        Assert.Equal(points,map.Items);
    }

    [Theory]
    [InlineData("1,03,1,名称,,,Float32,AB,1")]
    [InlineData("1,03,65535,名称,,,Float32,ABCD,1")]
    [InlineData("1,03,2,名称,,,UInt16,AB,0")]
    [InlineData("1,03,2,名称,,,UInt16,AB,1\n1,03,2,名称,,,UInt16,AB,1")]
    public void RejectsInvalidRows(string data)
    {
        string file=FileName(".csv");
        File.WriteAllText(file,"站号,数据区,地址,名称,单位,描述,数据类型,字节序,倍率\n"+data);
        Assert.Throws<InvalidDataException>(()=>PointSheet.Read(file));
    }
}
