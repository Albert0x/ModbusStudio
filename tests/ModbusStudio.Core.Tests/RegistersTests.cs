using ModbusStudio.Core;
using Xunit;

public class RegistersTests
{
    [Theory]
    [InlineData("060001ABCD","060001ABCD")]
    [InlineData("0300000000","8303")]
    [InlineData("03FFFF0002","8302")]
    [InlineData("030000007E","8303")]
    [InlineData("06FF","8603")]
    [InlineData("0400000001","04020000")]
    [InlineData("0700000001","8701")]
    [InlineData("0500010001","8503")]
    [InlineData("0F0000000901FF","8F03")]
    [InlineData("1000000002040001","9003")]
    [InlineData("10FFFF00020400010002","9002")]
    [InlineData("01000007D1","8103")]
    [InlineData("0200000000","8203")]
    [InlineData("040000007E","8403")]
    public void Frames(string hex, string expected) =>
        Assert.Equal(expected, Convert.ToHexString(new Registers().Respond(Convert.FromHexString(hex))));

    [Fact]
    public void IndependentTablesAndBitOrder()
    {
        var bank = new Registers();
        bank.SetValues(Area.Discrete,0,[0,1]);
        bank.SetValues(Area.Input,0,[99]);
        Assert.Equal("0F00000009",Convert.ToHexString(bank.Respond([15,0,0,0,9,2,0x81,1])));
        Assert.Equal("01028101",Convert.ToHexString(bank.Respond([1,0,0,0,9])));
        Assert.Equal("020102",Convert.ToHexString(bank.Respond([2,0,0,0,2])));
        Assert.Equal("04020063",Convert.ToHexString(bank.Respond([4,0,0,0,1])));
        bank.Set(65535,42);
        bank.Respond([16,255,255,0,2,4,0,0,0,0]);
        Assert.Equal(42,bank.Read(65535,1)[0]);
    }

    [Fact]
    public void Boundary()
    {
        var bank = new Registers();
        bank.Respond([6,255,255,171,205]);
        Assert.Equal("0302ABCD", Convert.ToHexString(bank.Respond([3,255,255,0,1])));
        Assert.Throws<ArgumentException>(() => new RangeSpec(1,65535,2).Validate());
    }
}
