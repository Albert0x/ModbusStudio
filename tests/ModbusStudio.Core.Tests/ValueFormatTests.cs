using ModbusStudio.Core;
using Xunit;

public class ValueFormatTests
{
    [Theory]
    [InlineData("ABCD",0x1234,0x5678)]
    [InlineData("BADC",0x3412,0x7856)]
    [InlineData("CDAB",0x5678,0x1234)]
    [InlineData("DCBA",0x7856,0x3412)]
    public void WordOrder(string order,int a,int b)
    {
        var format = new ValueFormat(RegisterType.UInt32,order);
        Assert.Equal("305419896",format.Decode([(ushort)a,(ushort)b]));
    }

    [Theory]
    [InlineData(RegisterType.UInt16,"65535")]
    [InlineData(RegisterType.Int16,"-32768")]
    [InlineData(RegisterType.UInt32,"4294967295")]
    [InlineData(RegisterType.Int32,"-2147483648")]
    [InlineData(RegisterType.UInt64,"18446744073709551615")]
    [InlineData(RegisterType.Int64,"-9223372036854775808")]
    [InlineData(RegisterType.Float32,"-2.5")]
    [InlineData(RegisterType.Float64,"123.125")]
    public void RoundTrip(RegisterType type,string value)
    {
        foreach (var order in ValueFormat.Orders(type))
        {
            var codec = new ValueFormat(type,order);
            var words = new ushort[codec.Width];
            Assert.True(codec.TryEncode(value,words));
            Assert.Equal(value,codec.Decode(words));
        }
    }

    [Fact]
    public void ScaleAndLimits()
    {
        var codec = new ValueFormat(RegisterType.UInt64,"GHEFCDAB","-0.01");
        ushort[] words = [65535,65535,65535,65535];
        Assert.Equal("-184467440737095516.15",codec.Decode(words));
        Assert.True(codec.TryEncode("-184467440737095516.15",words));
        Assert.False(codec.TryEncode("-184467440737095516.16",words));
        Assert.False(codec.TryEncode("-0.001",words));
        Assert.False(codec.TryEncode("0.01",words));
        Assert.False(codec.TryEncode(".-1",words));
        Assert.Equal("不完整",codec.Decode([1,2,3]));
        Assert.Throws<ArgumentException>(()=>new ValueFormat(factor:"0"));
        Assert.Throws<ArgumentException>(()=>new ValueFormat(order:"ABCD"));
    }

    [Fact]
    public void FloatLimits()
    {
        var codec = new ValueFormat(RegisterType.Float32,"CDAB","0.1");
        foreach (string bad in new[]{"NaN","Infinity","1e-55","1e-400","1e40"})
            Assert.False(codec.TryEncode(bad,new ushort[2]));
        Assert.Equal("12.5",codec.Decode([0,0x42FA]));
        Assert.False(codec.TryEncode("12.5",new ushort[1]));
    }
}
