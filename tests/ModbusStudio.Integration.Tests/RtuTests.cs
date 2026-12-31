using System.IO.Ports;
using ModbusStudio.Communication;
using ModbusStudio.Core;
using NModbus;
using Xunit;

public class RtuTests
{
    static readonly SerialOptions Options = new("COM12",9600,Parity.Even,StopBits.One);

    [Fact]
    public void KnownFrame()
    {
        Assert.Equal("01030000000AC5CD",Convert.ToHexString(RtuFrame.Encode(1,[3,0,0,0,10])));
        Assert.Equal(5,Options.GapMs);
        Assert.Equal(2,(Options with {Baud=115200}).GapMs);
        Assert.Throws<ArgumentException>(() => RtuFrame.ValidateUnit(0));
        Assert.Throws<ArgumentException>(() => RtuFrame.ValidateUnit(248));
    }

    [Fact]
    public async Task RoundTrip()
    {
        var (a,b) = LoopLine.Pair();
        using var ct = new CancellationTokenSource(5000);
        await using (var server = new RtuSlave(b,Options,247,new(),_=>{},msg=>throw new Exception(msg)))
        using (var client = new RtuMaster(a,Options,_=>{}))
        {
            await client.Write(247,65535,0xabcd,ct.Token);
            var values = await client.Read(new(247,65411,125),ct.Token);
            Assert.Equal(0xabcd,values[^1]);
            await Task.WhenAll(Enumerable.Range(0,6).Select(i=>client.Write(247,(ushort)i,(ushort)i,ct.Token)));
            Assert.Equal(new ushort[]{0,1,2,3,4,5},await client.Read(new(247,0,6),ct.Token));
        }
        Assert.True(a.Closed && b.Closed);
    }

    [Fact]
    public async Task IgnoreInvalidAndBroadcast()
    {
        var (a,b) = LoopLine.Pair();
        var bank = new Registers();
        var error = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RtuSlave(b,Options,1,bank,_=>{},s=>error.TrySetResult(s));
        a.Send([1,6,0,0,0,42,0,0]);
        Assert.Contains("CRC",await error.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        a.Send(RtuFrame.Encode(2,[6,0,0,0,42]));
        a.Send(RtuFrame.Encode(0,[6,0,1,0,43]));
        Assert.True(SpinWait.SpinUntil(()=>bank.Read(1,1)[0]==43,2000));
        Assert.Equal(0,bank.Read(0,1)[0]);
        Assert.Equal(-1,a.Read(60));
        a.Send(RtuFrame.Encode(1,[3,255,255,0,2]));
        Assert.Equal(RtuFrame.Encode(1,[131,2]),Enumerable.Range(0,5).Select(_=>checked((byte)a.Read(500))).ToArray());
    }

    [Fact]
    public async Task TimeoutAndCorruptResponse()
    {
        var (a,b) = LoopLine.Pair();
        using var client = new RtuMaster(a,Options,_=>{});
        using var ct = new CancellationTokenSource(2000);
        b.Send([1,3,2,0,1,0,0]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>client.Read(new(1,0,1),ct.Token));
        var (fresh,peer)=LoopLine.Pair();
        using var next=new RtuMaster(fresh,Options,_=>{});
        ct.CancelAfter(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>next.Read(new(1,0,1),ct.Token));
        // 超时后迟到的旧值不能作为下一次请求的结果。
        peer.Send(RtuFrame.Encode(1,[3,2,0,77]));
        using var limit=new CancellationTokenSource(2000);
        await Assert.ThrowsAsync<IOException>(()=>next.Read(new(1,0,1),limit.Token));
        Assert.Equal(8,Enumerable.Range(0,16).Count(_=>peer.Read(0)>=0));
    }

    sealed class SplitResponse : ISerialLine
    {
        readonly byte[] response=RtuFrame.Encode(1,[3,2,0,42]);
        int index;
        public int Read(int timeout)
        {
            // 模拟 USB 串口分包，首字节和数据段各有一次 16 ms 的交付延迟。
            if (index is 1 or 4 && timeout<16) return -1;
            return index<response.Length ? response[index++] : -1;
        }
        public void Send(byte[] frame) => Assert.Equal(RtuFrame.Encode(1,[3,0,0,0,1]),frame);
        public void Dispose() { }
    }

    [Fact]
    public async Task HighBaudSplitResponse()
    {
        using var limit=new CancellationTokenSource(2000);
        using var client=new RtuMaster(new SplitResponse(),Options with { Baud=115200 },_=>{});
        Assert.Equal(new ushort[]{42},await client.Read(new(1,0,1),limit.Token));
    }

    [Fact]
    public async Task ContinuousSharedPolling()
    {
        var capture=new FrameCapture();
        var bank=new Registers();
        bank.Set(0,123);
        bank.Set(1,456);
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var config=Options with { Baud=115200 };
        for(int cycle=0;cycle<4;cycle++)
        {
            var (a,b)=LoopLine.Pair();
            await using(var server=new RtuSlave(b,config,1,bank,_=>{},msg=>throw new Exception(msg)))
            using(var client=new RtuMaster(a,config,p=>capture.Add(p,"持续轮询")))
            {
                async Task Poll(ushort address,ushort value)
                {
                    for(int i=0;i<325;i++)
                        Assert.Equal(value,Assert.Single(await client.Read(new(1,address,1),limit.Token)));
                }
                await Task.WhenAll(Poll(0,123),Poll(1,456));
            }
            Assert.True(a.Closed && b.Closed);
        }
        var (_,totals,frames)=capture.Snapshot();
        Assert.Equal(5000,frames.Length);
        Assert.Equal(2600,totals.Tx);
        Assert.Equal(2600,totals.Rx);
        Assert.Equal(2600,totals.Timed);
        Assert.Equal(0,totals.Errors);
    }

    [Fact]
    public async Task NModbusMaster()
    {
        var (a,b) = LoopLine.Pair();
        await using var server = new RtuSlave(b,Options,1,new(),_=>{},msg=>throw new Exception(msg));
        using var external = new ModbusFactory().CreateRtuMaster(new Adapter(a));
        external.Transport.Retries = 0;
        Interop.ExternalMaster(external);
        external.WriteSingleRegister(1,16,34567);
        Assert.Equal(34567,external.ReadHoldingRegisters(1,16,1)[0]);
    }

    [Fact]
    public async Task NModbusSlave()
    {
        var (a,b) = LoopLine.Pair();
        var factory = new ModbusFactory();
        using var network = factory.CreateRtuSlaveNetwork(new Adapter(b) {ReadTimeout=200});
        network.AddSlave(factory.CreateSlave(1));
        using var stop = new CancellationTokenSource(5000);
        var loop = Task.Run(() => network.ListenAsync(stop.Token));
        using var client = new RtuMaster(a,Options,_=>{});
        try
        {
            await Interop.ExternalSlave(client,stop.Token);
            await client.Write(1,42,50000,stop.Token);
            Assert.Equal(50000,(await client.Read(new(1,42,1),stop.Token))[0]);
        }
        finally
        {
            await stop.CancelAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (loop.IsCanceled) { Assert.True(stop.IsCancellationRequested); }
        }
    }

    sealed class Adapter(LoopLine line) : NModbus.IO.IStreamResource
    {
        public int InfiniteTimeout => -1;
        public int ReadTimeout {get;set;} = 1500;
        public int WriteTimeout {get;set;} = 1500;
        public void DiscardInBuffer() { while (line.Read(0)>=0) continue; }
        public void Write(byte[] data,int offset,int count) => line.Send(data[offset..(offset+count)]);
        public int Read(byte[] data,int offset,int count)
        {
            for(int i=0;i<count;i++)
            {
                int b = line.Read(ReadTimeout);
                if (b<0) throw new TimeoutException();
                data[offset+i] = (byte)b;
            }
            return count;
        }
        public void Dispose() => line.Dispose();
    }
}
