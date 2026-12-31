using System.IO.Ports;
using System.Net;
using ModbusStudio.Communication;
using ModbusStudio.Core;
using Xunit;

public class PacketTests
{
    [Theory]
    [InlineData("01 0000 0009",9)]
    [InlineData("02 0000 0008",8)]
    [InlineData("03 0000 000A",10)]
    [InlineData("04 0000 0004",4)]
    [InlineData("05 0000 FF00",1)]
    [InlineData("06 0000 FFFF",1)]
    [InlineData("0F 0000 0009 02 0101",9)]
    [InlineData("10 0000 0002 04 0001 0002",2)]
    public void DecodeRequestAndResponse(string hex,int count)
    {
        byte[] pdu=PduInfo.ParseHex(hex);
        var req=new Packet(true,true,"COM1",true,RtuFrame.Encode(1,pdu));
        var res=new Packet(true,true,"COM1",false,RtuFrame.Encode(1,new Registers().Respond(pdu)),req);
        foreach(var frame in new[]{req,res})
        {
            var row=FrameInfo.Decode(frame,"任务");
            Assert.Equal("正常",row.Status);
            Assert.Equal(count,(int)row.Info!.Count!);
            Assert.Equal<ushort?>(0,row.Info.Address);
            Assert.Equal(frame==res,row.Elapsed.HasValue);
        }
    }

    [Theory]
    [InlineData("03 0")]
    [InlineData("0 3 0000 0001")]
    [InlineData("03 00 00 00 GG")]
    [InlineData("03 FFFF 0002")]
    [InlineData("05 0000 0001")]
    [InlineData("10 0000 0001 02 FF")]
    [InlineData("83 02")]
    [InlineData("00")]
    public void RejectBadInput(string text)=>Assert.Throws<InvalidDataException>(()=>PduInfo.ParseHex(text));

    [Fact]
    public void DamagedAndIncompleteFrames()
    {
        foreach(bool rtu in new[]{false,true})
        for(int n=0;n<4;n++)
            Assert.Equal("错误",FrameInfo.Decode(new(true,rtu,"peer",false,new byte[n]),"x").Status);
        var bad=RtuFrame.Encode(1,[3,2,0,3]);
        bad[^1]^=1;
        Assert.Contains("CRC",FrameInfo.Decode(new(true,true,"port",false,bad),"x").Summary);
        var request=new Packet(true,false,"peer",true,[0,1,0,0,0,6,1,3,0,0,0,1]);
        var wrong=new Packet(true,false,"peer",false,[0,2,0,0,0,5,1,3,2,0,0],request);
        Assert.Contains("事务",FrameInfo.Decode(wrong,"x").Summary);
        Assert.Contains("MBAP",FrameInfo.Decode(wrong with {Data=[0,1,0,1,0,6]},"x").Summary);
    }

    [Fact]
    public void SnapshotBoundedButCountersPersist()
    {
        var capture=new FrameCapture(2);
        capture.Add(new(true,true,"COM",true,RtuFrame.Encode(1,[3,0,0,0,1])),"A");
        capture.Add(new(true,true,"COM",false,RtuFrame.Encode(1,[131,2])),"B");
        capture.Add(new(true,false,"peer",false,[1]),"A");
        capture.Timeout();
        var (v,t,data)=capture.Snapshot();
        Assert.Equal(2,data.Length);
        Assert.Equal(1,t.Tx);
        Assert.Equal(2,t.Rx);
        Assert.Equal(8,t.TxBytes);
        Assert.Equal(6,t.RxBytes);
        Assert.Equal(1,t.Exceptions);
        Assert.Equal(1,t.Errors);
        Assert.Equal(1,t.Timeouts);
        var match=Assert.Single(data,new FrameFilter("RTU","RX","异常",1,3,"非法数据地址").Matches);
        Assert.Equal("B",match.Label);
        Assert.Empty(capture.Snapshot(v).Frames);
    }

    [Fact]
    public async Task TcpCustomAndException()
    {
        var capture=new FrameCapture();
        await using var slave=new TcpSlave(new(),p=>capture.Add(p,"从站"),_=>{});
        using var master=new TcpMaster(p=>capture.Add(p,"主站"));
        using var ct=new CancellationTokenSource(5000);
        await master.Connect("127.0.0.1",slave.Start(IPAddress.Loopback,0,1),ct.Token);
        await master.Custom(1,[6,0,4,0,42],ct.Token);
        Assert.Equal(new byte[]{3,2,0,42},await master.Custom(1,[3,0,4,0,1],ct.Token));
        Assert.Equal(new byte[]{193,1},await master.Custom(1,[65],ct.Token));
        // 本机回环时，主站可能先于从站发送回调完成接收。
        while(capture.Snapshot().Totals.Tx<6) await Task.Delay(10,ct.Token);
        var result=capture.Snapshot();
        Assert.Equal(3,result.Totals.Timed);
        Assert.Equal(2,result.Totals.Exceptions);
        Assert.Equal(0,result.Totals.Errors);
    }

    [Fact]
    public async Task WrongTransactionClosesSharedTransport()
    {
        using var listener=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var master=new TcpMaster(_=>{});
        using var limit=new CancellationTokenSource(5000);
        var ct=limit.Token;
        await master.Connect("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,ct);
        using var peer=await listener.AcceptTcpClientAsync(ct);
        var wire=peer.GetStream();
        var reading=master.Read(new(1,0,1),ct);
        byte[] request=new byte[12];
        await wire.ReadExactlyAsync(request,ct);
        request[1]^=1;
        await wire.WriteAsync(new byte[]{request[0],request[1],0,0,0,5,1,3,2,0,1},ct);
        await Assert.ThrowsAsync<IOException>(()=>reading);
        Assert.Equal(0,await wire.ReadAsync(request,ct));
    }

    [Fact]
    public async Task RtuCustom()
    {
        var options=new SerialOptions("COM1",9600,Parity.None,StopBits.One);
        var (a,b)=LoopLine.Pair();
        await using var slave=new RtuSlave(b,options,1,new(),_=>{},s=>throw new Exception(s));
        using var master=new RtuMaster(a,options,_=>{});
        using var ct=new CancellationTokenSource(5000);
        await master.Custom(1,[5,0,1,255,0],ct.Token);
        Assert.Equal(new byte[]{1,1,1},await master.Custom(1,[1,0,1,0,1],ct.Token));
        await Assert.ThrowsAsync<ArgumentException>(()=>master.Custom(0,[3,0,0,0,1],ct.Token));
    }
}
