using System.Net;
using System.Net.Sockets;
using ModbusStudio.Core;
using static ModbusStudio.Core.Registers;

namespace ModbusStudio.Communication;

internal sealed class Wire(TcpClient client, bool master, Action<Packet> log)
{
    readonly NetworkStream stream = client.GetStream();
    readonly FrameTrace frames=new(master,false,client.Client.RemoteEndPoint!.ToString()!,log);

    public async Task Send(byte[] data, CancellationToken token)
    {
        await stream.WriteAsync(data, token);
        frames.Add(true,data);
    }

    public async Task<byte[]> Receive(CancellationToken token)
    {
        byte[] frame = new byte[260];
        int used = 0;
        async Task Fill(int end)
        {
            while (used < end)
            {
                var n = await stream.ReadAsync(frame.AsMemory(used, end - used), token);
                if (n == 0) throw new EndOfStreamException("对端已关闭连接");
                used += n;
            }
        }
        try
        {
            await Fill(6);
            int length = Word(frame, 4);
            if (Word(frame, 2) != 0 || length is < 2 or > 254)
                throw new IOException("MBAP 协议标识或长度错误");
            await Fill(6 + length);
            return frame[..used];
        }
        finally
        {
            if (used > 0) frames.Add(false,frame[..used]);
        }
    }
}

public sealed class TcpMaster(Action<Packet> log) : MasterBase
{
    readonly TcpClient client = new();
    readonly SemaphoreSlim queue = new(1);
    Wire? wire;
    ushort sequence;

    public async Task Connect(string host, int port, CancellationToken token)
    {
        await client.ConnectAsync(host, port, token);
        wire = new(client, true, log);
    }

    protected override async Task<byte[]> Exchange(byte unit, byte[] pdu, CancellationToken token)
    {
        await queue.WaitAsync(token);
        try
        {
            if (wire is null) throw new InvalidOperationException("未连接");
            byte[] request = [0,0,0,0,0,0,unit,..pdu];
            Put(request,0,++sequence);
            Put(request,4,(ushort)(pdu.Length+1));
            await wire.Send(request, token);
            var reply = await wire.Receive(token);
            if (Word(reply, 0) != sequence || reply[6] != unit)
                throw new IOException("事务编号或站号不匹配");
            return reply[7..];
        }
        catch
        {
            client.Dispose(); // 超时后禁止迟到响应与下轮请求混用
            throw;
        }
        finally { queue.Release(); }
    }

    public override void Dispose() => client.Dispose();
}

public sealed class TcpSlave(Registers bank, Action<Packet> log, Action<string> info) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    TcpListener? listener;
    Task? loop;
    int clients;
    public int Clients => Volatile.Read(ref clients);

    public int Start(IPAddress ip, int port, byte unit)
    {
        listener = new(ip, port);
        listener.Start();
        loop = Accept(listener, unit, stop.Token);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    async Task Accept(TcpListener server, byte unit, CancellationToken token)
    {
        var sessions = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await server.AcceptTcpClientAsync(token).ConfigureAwait(false);
                sessions.RemoveAll(t => t.IsCompleted);
                sessions.Add(Serve(client, unit, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { info("监听停止 · " + ex.Message); stop.Cancel(); }
        finally { await Task.WhenAll(sessions); }
    }

    async Task Serve(TcpClient client, byte unit, CancellationToken token)
    {
        using var connection = client;
        Interlocked.Increment(ref clients);
        try
        {
            info("客户端接入 " + client.Client.RemoteEndPoint);
            var wire = new Wire(client, false, log);
            while (!token.IsCancellationRequested)
            {
                var frame = await wire.Receive(token);
                if (frame[6] != unit) continue;
                var pdu = bank.Respond(frame[7..]);
                byte[] reply = [..frame[..7], ..pdu];
                Put(reply, 4, (ushort)(1 + pdu.Length));
                await wire.Send(reply, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { info("客户端断开 · " + ex.Message); }
        finally { Interlocked.Decrement(ref clients); }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (loop != null) await loop;
        listener?.Stop();
        stop.Dispose();
    }
}
