using ModbusStudio.Core;
using static ModbusStudio.Core.Registers;

namespace ModbusStudio.Communication;

public sealed class RtuMaster(ISerialLine line, SerialOptions options, Action<Packet> trace) : MasterBase
{
    readonly RtuWire wire = new(line,options,true,trace);
    readonly SemaphoreSlim queue = new(1);
    readonly CancellationTokenSource stop = new();
    int disposed;
    public bool Faulted { get; private set; }

    protected override async Task<byte[]> Exchange(byte unit, byte[] pdu, CancellationToken token)
    {
        RtuFrame.ValidateUnit(unit);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token,token);
        var ct = timeout.Token;
        await queue.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Faulted) throw new IOException("串口请求已中断，请重新连接后再读取。");
            return await Task.Run(() =>
            {
                var request = RtuFrame.Encode(unit,pdu);
                wire.Send(request,ct);
                var reply = wire.Receive(ct);
                if (reply[0] != unit) throw new InvalidDataException($"RTU 站号不匹配，收到 {reply[0]}");
                return reply[1..^2];
            },ct).ConfigureAwait(false);
        }
        catch
        {
            // RTU 没有事务号。传输失败后不允许排队请求复用可能带有迟到响应的串口。
            Faulted = true;
            throw;
        }
        finally { queue.Release(); }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed,1)!=0) return;
        stop.Cancel();
        queue.Wait();
        try { line.Dispose(); }
        finally { queue.Release(); stop.Dispose(); }
    }
}

public sealed class RtuSlave : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    public Task Completion { get; }

    public RtuSlave(ISerialLine line, SerialOptions options, byte unit, Registers bank,
        Action<Packet> trace, Action<string> error)
    {
        RtuFrame.ValidateUnit(unit);
        Completion = Task.Run(() =>
        {
            using (line)
            {
                var wire = new RtuWire(line,options,false,trace);
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        var frame = wire.Receive(stop.Token);
                        if (frame[0] == 0)
                        {
                            // 广播写入不回复。
                            if (frame[1] is 5 or 6 or 15 or 16) bank.Respond(frame[1..^2]);
                            continue;
                        }
                        if (frame[0] != unit) continue;
                        wire.Send(RtuFrame.Encode(unit,bank.Respond(frame[1..^2])),stop.Token);
                    }
                    catch (InvalidDataException ex) { error($"{options.Port} · {ex.Message}"); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
