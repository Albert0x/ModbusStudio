using System.Collections.Concurrent;

namespace ModbusStudio.Communication;

internal sealed class LoopLine : ISerialLine
{
    readonly BlockingCollection<byte> incoming = new();
    LoopLine peer = null!;
    public bool Closed { get; private set; }
    public static (LoopLine A, LoopLine B) Pair()
    {
        var a = new LoopLine();
        var b = new LoopLine { peer=a };
        a.peer = b;
        return (a,b);
    }

    public int Read(int timeout) => incoming.TryTake(out var b,timeout) ? b : -1;
    public void Send(byte[] frame)
    {
        foreach (byte b in frame) peer.incoming.Add(b);
    }
    public void Dispose() => Closed = true;
}
