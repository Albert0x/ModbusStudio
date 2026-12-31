using ModbusStudio.Infrastructure;
using System.IO.Compression;
using System.Xml.Linq;
using Xunit;

public class HistoryTests
{
    static string PathFor(string ext)=>Path.Combine(AppContext.BaseDirectory,Guid.NewGuid()+ext);
    static readonly TraceHeader Header=new("=站点",["00001 温度 ℃","00002 累计"]);
    static readonly DateTimeOffset First=new(2026,8,2,12,1,0,TimeSpan.FromHours(8));
    static readonly Sample[] Frames=[
        new(First,631,["-12.5","18446744073709551615"]),
        new(First.AddMilliseconds(-500),700,["NaN","0"]),
        new(First.AddSeconds(2),2700,["13.5","1"])];

    [Fact]
    public void FlushAndReplayWithClockAdjustment()
    {
        var file=PathFor(".mbhist");
        using(var log=new HistoryWriter(file,Header))
            foreach(var f in Frames) log.Append(f);
        Assert.Throws<IOException>(()=>new HistoryWriter(file,Header));
        var history=History.Load(file);
        Assert.Equal(Header.Points,history.Header.Points);
        Assert.Equal(First.Offset,history.Samples[0].Time.Offset);
        Assert.Equal(Frames[0].Values,history.Samples[0].Values);
        Assert.Equal(0,history.Position(68));
        Assert.Equal(1,history.Position(69));
        Assert.Equal(1,history.Position(2068));
        Assert.Equal(2,history.Position(2069));
    }

    [Theory]
    [InlineData("=1+2",900)]
    [InlineData("1",500)]
    [InlineData("倍率无效",1234)]
    public void RejectMalformedHistory(string value,long time)
    {
        var file=PathFor(".mbhist");
        using(var log=new HistoryWriter(file,Header))
        {
            log.Append(Frames[0]);
            log.Append(new(First,time,[value,"3"]));
        }
        Assert.Throws<InvalidDataException>(()=>History.Load(file));
    }

    [Fact]
    public void SpreadsheetNumbersAndExactIntegers()
    {
        var history=new History(Header,Frames);
        var file=PathFor(".xlsx");
        history.Export(file);
        using var zip=ZipFile.OpenRead(file);
        using var stream=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var doc=XDocument.Load(stream);
        XNamespace ns=doc.Root!.Name.Namespace;
        var cells=doc.Descendants(ns+"c").ToDictionary(c=>c.Attribute("r")!.Value);
        Assert.Equal("-12.5",cells["D2"].Element(ns+"v")!.Value);
        Assert.Equal("18446744073709551615",cells["E2"].Descendants(ns+"t").Single().Value);
        Assert.Equal("NaN",cells["D3"].Value);
        Assert.Equal("69",cells["B3"].Value);
        Assert.Equal("A1:E4",doc.Descendants(ns+"autoFilter").Single().Attribute("ref")!.Value);
        Assert.Empty(doc.Descendants(ns+"f"));
    }

    [Fact]
    public void CsvProtectsSourceAndKeepsNegativeNumbers()
    {
        var file=PathFor(".csv");
        new History(Header,Frames).Export(file);
        var rows=File.ReadAllLines(file);
        Assert.Equal(4,rows.Length);
        Assert.Contains("\"'=站点\",\"-12.5\",\"18446744073709551615\"",rows[1]);
    }
}
