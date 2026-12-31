using System.IO.Ports;
using ModbusStudio.Core;

namespace ModbusStudio.Communication;

public sealed record SerialOptions(string Port, int Baud, Parity Parity, StopBits Stop)
{
    // 8 位数据，低速按字符时间计算，高速采用固定间隔，向上取整到毫秒。
    public int GapMs => Baud > 19200 ? 2 :
        (int)Math.Ceiling(3500.0 * (9 + (Parity == Parity.None ? 0 : 1) + (int)Stop) / Baud);

    public ISerialLine Open()
    {
        if (!Port.StartsWith("COM",StringComparison.OrdinalIgnoreCase) ||
            !ushort.TryParse(Port.AsSpan(3),out var number) || number == 0)
            throw new ArgumentException("请选择串口或输入 COM 号，例如 COM3。");
        if (Baud is < 1200 or > 921600 || Parity is not (Parity.None or Parity.Even or Parity.Odd)
            || Stop is not (StopBits.One or StopBits.Two))
            throw new ArgumentException("请核对波特率（1200–921600）、校验和停止位。");
        // 低速长帧在 1200 baud 下可能需要两秒以上。
        var port = new SerialPort($"COM{number}",Baud,Parity,8,Stop) { WriteTimeout=3000 };
        try
        {
            port.Open();
            port.DiscardInBuffer();
            return new ComLine(port);
        }
        catch { port.Dispose(); throw; }
    }

    sealed class ComLine(SerialPort port) : ISerialLine
    {
        public int Read(int timeout)
        {
            if (port.ReadTimeout != timeout) port.ReadTimeout = timeout;
            try { return port.ReadByte(); }
            catch (TimeoutException) { return -1; }
        }
        public void Send(byte[] frame) => port.Write(frame,0,frame.Length);
        public void Dispose() => port.Dispose();
    }
}

public interface ISerialLine : IDisposable
{
    // 超时返回 -1；设备错误向上传递。
    int Read(int timeout);
    void Send(byte[] frame);
}

public static class RtuFrame
{
    public static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xffff;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i=0; i<8; i++)
                crc = (ushort)(((crc & 1) == 0) ? crc >> 1 : (crc >> 1) ^ 0xa001);
        }
        return crc;
    }

    public static byte[] Encode(byte unit, byte[] pdu)
    {
        byte[] frame = [unit,..pdu,0,0];
        var crc = Crc(frame.AsSpan(0,frame.Length-2));
        frame[^2] = (byte)crc;
        frame[^1] = (byte)(crc >> 8);
        return frame;
    }

    public static void ValidateUnit(byte unit)
    {
        if (unit is 0 or > 247) throw new ArgumentException("RTU 站号须为 1–247。");
    }
}

internal sealed class RtuWire(ISerialLine line, SerialOptions options, bool master, Action<Packet> trace)
{
    readonly FrameTrace frames=new(master,true,options.Port,trace);

    public void Send(byte[] frame, CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(options.GapMs)) token.ThrowIfCancellationRequested();
        line.Send(frame);
        frames.Add(true,frame);
    }

    public byte[] Receive(CancellationToken token)
    {
        var data = new byte[256];
        int n = 0;
        try
        {
            while (n < data.Length)
            {
                token.ThrowIfCancellationRequested();
                // USB 转串口可能分批交付同一帧。主站已知长度的响应按长度收齐，
                // 未知功能和从站请求仍按帧间隔分隔，避免拼接不同请求。
                bool knownReply = master && n>0 && (n==1 || data[1] is >=1 and <=6 or 15 or 16 or >=128);
                int wait = n==0 ? 100 : knownReply ? Math.Max(50,options.GapMs) : options.GapMs;
                int b = line.Read(wait);
                token.ThrowIfCancellationRequested();
                if (b < 0)
                {
                    if (n == 0) continue;
                    break;
                }
                data[n++] = (byte)b;
                // 已知长度的帧不依赖 Windows 定时器判断结束。
                if (n < 3) continue;
                int size = (master,data[1]) switch
                {
                    (false,>=1 and <=6) or (true,5 or 6 or 15 or 16) => 8,
                    (false,15 or 16) when n >= 7 => 9 + data[6],
                    (true,>=1 and <=4) => 5 + data[2],
                    (true,>=128) => 5,
                    _ => 0
                };
                if (n == size) break;
            }
            if (n < 4) throw new InvalidDataException($"RTU 残帧（{n} 字节）");
            if (RtuFrame.Crc(data.AsSpan(0,n)) != 0) throw new InvalidDataException("RTU CRC 校验失败");
            return data[..n];
        }
        finally
        {
            if (n > 0) frames.Add(false,data[..n]);
        }
    }
}
