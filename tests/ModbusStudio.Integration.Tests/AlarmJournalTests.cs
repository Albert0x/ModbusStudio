using ModbusStudio.Core;
using ModbusStudio.Infrastructure;
using Xunit;

public class AlarmJournalTests
{
    static string Unique()=>Path.Combine(AppContext.BaseDirectory,"journal-"+Guid.NewGuid());
    static readonly PointSpec Point=new(1,Area.Holding,2,RegisterType.Int16,"AB","0.1",Low:"-0.1",High:"1.5");

    [Fact]
    public async Task RestartFilterAndCorruptRow()
    {
        var folder=Unique();
        var time=new DateTimeOffset(2026,8,2,10,15,1,TimeSpan.FromHours(8));
        var id=Guid.NewGuid();
        using(var writer=new EventJournal(folder))
        {
            writer.Append(new(time,"触发","项目A","温度过高",id));
            writer.Append(new(time,"确认","项目A","已确认",id,Operator:"operator"));
            writer.Append(new(time,"信息","项目B","连接成功"));
            writer.Append(new(time.AddDays(1),"错误","项目B","通信失败"));
        }
        File.AppendAllText(Directory.GetFiles(Path.Combine(folder,"events"),"20260802-*.jsonl").Single(),"{");
        using var reader=new EventJournal(folder);
        var page=await reader.Read(time.Date,true,"");
        Assert.Equal(1,page.Damaged);
        Assert.Equal(2,page.Rows.Length);
        Assert.Equal("确认",page.Rows[0].Category);
        Assert.Equal(id,Assert.Single((await reader.Read(time.Date,false,"OPERATOR")).Rows).Incident);
        Assert.Equal(3,(await reader.Read(time.Date,false,"")).Matches);
        Assert.Equal(1,(await reader.Read(time.Date.AddDays(1),false,"")).Matches);
    }

    [Theory]
    [InlineData(".xlsx")]
    [InlineData(".csv")]
    public void SheetIncludesLimits(string ext)
    {
        string file=Unique()+ext;
        PointSheet.Write(file,[Point]);
        Assert.Equal(Point,Assert.Single(PointSheet.Read(file)));
        PointSheet.Write(file,[Point with {High=null}]);
        Assert.Null(Assert.Single(PointSheet.Read(file,[Point])).High);
    }

    [Fact]
    public void LegacySheetDoesNotClearExistingLimits()
    {
        string file=Unique()+".csv";
        File.WriteAllText(file,"站号,数据区,地址,名称,单位,描述,数据类型,字节序,倍率\n1,03,2,,,,Int16,AB,0.1");
        Assert.Equal(Point,Assert.Single(PointSheet.Read(file,[Point])));
        Assert.Null(Assert.Single(PointSheet.Read(file)).High);
    }
}
