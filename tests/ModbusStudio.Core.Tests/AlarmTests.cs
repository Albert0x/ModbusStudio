using ModbusStudio.Core;
using Xunit;

public class AlarmTests
{
    static PointSpec Rule(string? low,string? high)=>new(1,Area.Holding,10,RegisterType.UInt16,"AB","1",Low:low,High:high);

    [Theory]
    [InlineData("0","0")]
    [InlineData("1.1","1.01")]
    [InlineData("NaN",null)]
    [InlineData(null,"Infinity")]
    [InlineData("1e1000","1")]
    [InlineData(null,"=5")]
    public void InvalidThresholds(string? low,string? high)=>
        Assert.Throws<ArgumentException>(()=>new PointMap().Set(Rule(low,high)));

    [Fact]
    public void DistinctEpisodesRequireFreshAcknowledgment()
    {
        var monitor=new AlarmMonitor(Rule("-1","2.5"));
        var events=new List<AlarmChange>();
        monitor.Changed+=events.Add;
        monitor.Observe("-1.00");
        monitor.Observe("25e-1");
        Assert.Empty(events);
        monitor.Observe("2.5001");
        monitor.Observe("3");
        var id=monitor.Active!.Id;
        Assert.True(monitor.Acknowledge(id));
        Assert.False(monitor.Acknowledge(id));
        monitor.Observe("NaN");
        Assert.True(monitor.Active!.Confirmed);
        monitor.Observe("4");
        monitor.Observe("-2");
        Assert.False(monitor.Active!.Confirmed);
        Assert.False(monitor.Acknowledge(id));
        monitor.Observe("-1");
        Assert.Null(monitor.Active);
        Assert.Equal(new[]{AlarmAction.Raised,AlarmAction.Acknowledged,AlarmAction.Recovered,
            AlarmAction.Raised,AlarmAction.Recovered},events.Select(a=>a.Action));
        Assert.Equal(AlarmState.Low,events[3].State);
    }

    [Fact]
    public void IndependentTasksAndExactScaledValues()
    {
        var point=Rule(null,"18446744073709551614.999999999999");
        var a=new AlarmMonitor(point);
        var b=new AlarmMonitor(point);
        a.Observe("18446744073709551615");
        b.Observe("-5");
        Assert.NotNull(a.Active);
        Assert.Null(b.Active);
        b.Observe("18446744073709551615");
        Assert.False(b.Acknowledge(a.Active!.Id));
        var events=new List<AlarmChange>();
        a.Changed+=events.Add;
        a.End("断线");
        a.End("重复停止");
        Assert.Equal(AlarmAction.Ended,Assert.Single(events).Action);
        Assert.NotNull(b.Active);
    }

    [Fact]
    public void SingleSidedBitAlarm()
    {
        var a=new AlarmMonitor(Rule("1",null) with {Area=Area.Coils});
        a.Observe("0");
        Assert.Equal(AlarmState.Low,a.State);
        a.Observe("1");
        Assert.Null(a.Active);
    }
}
