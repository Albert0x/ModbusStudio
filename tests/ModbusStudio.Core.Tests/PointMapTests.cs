using ModbusStudio.Core;
using Xunit;

public class PointMapTests
{
    readonly PointMap map = new();
    readonly PointSpec point = new(1,Area.Holding,3,RegisterType.Float32,"CDAB","0.1");

    [Fact]
    public void SplitsDefaultWithoutCrossingCustomPoints()
    {
        map.Set(point);
        var slots = map.Layout(new(1,0,7),new(RegisterType.Int32,"ABCD")).ToArray();
        Assert.Equal(new ushort[]{0,2,3,5},slots.Select(s=>s.Address));
        Assert.False(slots[1].Complete);
        Assert.True(slots[2].Custom);
        Assert.Equal("12.5",slots[2].Format.Decode([0,0x42FA]));
        Assert.Equal(7,slots.Sum(s=>s.Count));
    }

    [Fact]
    public void IsolatesUnitAndAreaAndReset()
    {
        map.Set(point);
        map.Set(point with {Unit=2});
        map.Set(point with {Area=Area.Input});
        map.Reset(1,Area.Holding,3);
        Assert.Equal(2,map.Layout(new(1,3,2),new()).Count());
        Assert.True(map.Layout(new(2,3,2),new()).Single().Custom);
        Assert.True(map.Layout(new(1,3,2,Area.Input),new()).Single().Custom);
    }

    [Fact]
    public void RejectsOverlapFromBothSidesAndPreservesOldMap()
    {
        map.Set(point);
        Assert.Throws<ArgumentException>(()=>map.Set(point with {Address=2}));
        Assert.Throws<ArgumentException>(()=>map.Set(point with {Address=4}));
        Assert.Throws<ArgumentException>(()=>map.Set(point with {Address=65535}));
        Assert.Throws<ArgumentException>(()=>map.Set(point with {Area=Area.Coils}));
        Assert.Equal(point,Assert.Single(map.Items));
    }

    [Fact]
    public void TruncatedPointsAreNotWritable()
    {
        map.Set(point);
        Assert.False(map.Layout(new(1,4,1),new()).Single().Complete);
        Assert.False(map.Layout(new(1,3,1),new()).Single().Complete);
        map.Set(point with {Address=65534});
        Assert.True(map.Layout(new(1,65534,2),new()).Single().Complete);
    }
}
