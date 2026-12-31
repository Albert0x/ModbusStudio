using System.Net;
using System.Net.Sockets;
using ModbusStudio.Core;
using ModbusStudio.Communication;
using NModbus;
using Xunit;

public class TcpTests
{
    static readonly IPAddress Local = IPAddress.Loopback;

    [Fact]
    public async Task IndependentMasterAndReconnect()
    {
        await using var slave = new TcpSlave(new(), _ => {}, _ => {});
        int port = slave.Start(Local, 0, 1);
        using var token = new CancellationTokenSource(5000);
        using var app = new TcpMaster(_ => {});
        await app.Connect("127.0.0.1", port, token.Token);
        for (int i = 1; i <= 2; i++)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(Local, port, token.Token);
            using var external = new ModbusFactory().CreateMaster(tcp);
            external.Transport.ReadTimeout = 1000;
            external.Transport.Retries = 0;
            Interop.ExternalMaster(external);
            external.WriteSingleRegister(1, 42, (ushort)i);
            Assert.Equal(i, (await app.Read(new(1,42,1), token.Token))[0]);
            await app.Write(1,42,12345,token.Token);
            Assert.Equal(12345, external.ReadHoldingRegisters(1,42,1)[0]);
        }
    }

    [Fact]
    public async Task IndependentSlave()
    {
        using var listener = new TcpListener(Local, 0);
        listener.Start();
        var factory = new ModbusFactory();
        using var network = factory.CreateSlaveNetwork(listener);
        network.AddSlave(factory.CreateSlave(1));
        using var stop = new CancellationTokenSource(5000);
        var loop = network.ListenAsync(stop.Token);
        using var app = new TcpMaster(_ => {});
        await app.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        await app.Write(1,19,32769,stop.Token);
        Assert.Equal(32769, (await app.Read(new(1,18,2), stop.Token))[1]);
        await Interop.ExternalSlave(app,stop.Token);
        app.Dispose();
        await stop.CancelAsync();
        try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Assert.True(loop.IsCanceled); }
        catch (SocketException ex) when (stop.IsCancellationRequested)
        {
            Assert.Equal(SocketError.OperationAborted, ex.SocketErrorCode);
        }
    }

    [Fact]
    public async Task Disconnect()
    {
        var slave = new TcpSlave(new(), _ => {}, _ => {});
        using var stop = new CancellationTokenSource(5000);
        using var app = new TcpMaster(_ => {});
        await app.Connect("127.0.0.1", slave.Start(Local,0,1), stop.Token);
        await app.Read(new(1,0,1),stop.Token);
        await slave.DisposeAsync();
        await Assert.ThrowsAnyAsync<IOException>(() => app.Read(new(1,0,1),stop.Token));
    }

    [Fact]
    public async Task PartialReplyTimeout()
    {
        using var listener = new TcpListener(Local, 0);
        listener.Start();
        var logs = new List<Packet>();
        using var app = new TcpMaster(logs.Add);
        using var stop = new CancellationTokenSource(3000);
        await app.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using var remote = await listener.AcceptTcpClientAsync(stop.Token);
        await remote.GetStream().WriteAsync(new byte[]{0,1,0});
        stop.CancelAfter(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.Read(new(1,0,1),stop.Token));
        Assert.Equal("000100000006010300000001", Convert.ToHexString(logs[0].Data));
        Assert.Equal(3, logs[1].Data.Length);
    }
}
