using ModbusStudio.Core;
using Xunit;

internal static class Interop
{
    public static void ExternalMaster(NModbus.IModbusMaster master)
    {
        master.WriteSingleCoil(1,8,true);
        Assert.True(master.ReadCoils(1,8,1)[0]);
        bool[] bits = [true,false,true,false,false,true,false,true,true];
        master.WriteMultipleCoils(1,8,bits);
        Assert.Equal(bits,master.ReadCoils(1,8,9));
        Assert.All(master.ReadInputs(1,8,9),bit=>Assert.False(bit));
        master.WriteMultipleRegisters(1,8,[100,200,300]);
        Assert.Equal(new ushort[]{100,200,300},master.ReadHoldingRegisters(1,8,3));
        Assert.Equal(new ushort[3],master.ReadInputRegisters(1,8,3));
    }

    public static async Task ExternalSlave(IMaster master,CancellationToken ct)
    {
        await master.WriteValues(new(1,8,1,Area.Coils),[1],false,ct);
        Assert.Equal(1,(await master.Read(new(1,8,1,Area.Coils),ct))[0]);
        var bits = Enumerable.Range(0,1968).Select(i=>(ushort)(i%2)).ToArray();
        await master.WriteValues(new(1,8,1968,Area.Coils),bits,true,ct);
        Assert.Equal(bits,(await master.Read(new(1,8,2000,Area.Coils),ct))[..1968]);
        Assert.Equal(new ushort[9],await master.Read(new(1,8,9,Area.Discrete),ct));
        var words = Enumerable.Range(0,123).Select(i=>(ushort)(i+500)).ToArray();
        await master.WriteValues(new(1,8,123),words,true,ct);
        Assert.Equal(words,await master.Read(new(1,8,123),ct));
        Assert.Equal(new ushort[3],await master.Read(new(1,8,3,Area.Input),ct));
    }
}
