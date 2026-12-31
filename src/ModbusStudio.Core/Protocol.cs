using System.Buffers.Binary;

namespace ModbusStudio.Core;

public enum Area : byte { Coils = 1, Discrete = 2, Holding = 3, Input = 4 }

public readonly record struct RangeSpec(byte Unit, ushort Start, ushort Count, Area Area = Area.Holding)
{
    public bool Bits => Area is Area.Coils or Area.Discrete;
    public bool Writable => Area is Area.Coils or Area.Holding;
    public int MaxWrite => Bits ? 1968 : 123;
    public int ByteCount => Bits ? (Count + 7) / 8 : Count * 2;

    public void Validate()
    {
        if (!Enum.IsDefined(Area)) throw new ArgumentException("无效数据区");
        int max = Bits ? 2000 : 125;
        if (Count < 1 || Count > max || Start + Count > 65536)
            throw new ArgumentException($"数量须为 1–{max}，结束地址不能超过 65535。");
    }
}

public record Packet(bool Master,bool Rtu,string Peer,bool Tx,byte[] Data,Packet? Request=null)
{
    public string Role => (Master?"主站":"从站")+(Rtu?" RTU":" TCP");
    public bool IsRequest=>Master==Tx;
    public long Tick {get;}=System.Diagnostics.Stopwatch.GetTimestamp();
    public DateTime Time { get; } = DateTime.Now;
    public string Line => $"{Time:HH:mm:ss.fff}  {Role}  {(Tx ? "TX" : "RX")}  {BitConverter.ToString(Data).Replace('-', ' ')}   · {Peer}";
}

public interface IMaster : IDisposable
{
    Task<byte[]> Custom(byte unit,byte[] pdu,CancellationToken token);
    Task<ushort[]> Read(RangeSpec spec, CancellationToken token);
    Task WriteValues(RangeSpec spec, ushort[] values, bool multiple, CancellationToken token);
    Task Write(byte unit, ushort address, ushort value, CancellationToken token);
}

public sealed class Registers
{
    readonly ushort[][] tables = [new ushort[65536],new ushort[65536],new ushort[65536],new ushort[65536]];
    readonly object gate = new();
    public ushort[] Read(ushort start, ushort count, Area area = Area.Holding)
    {
        lock (gate) return tables[(int)area-1][start..(start + count)];
    }

    public void Set(ushort address, ushort value) => SetValues(Area.Holding,address,[value]);

    public void SetValues(Area area, ushort start, ushort[] values)
    {
        if (area is Area.Coils or Area.Discrete && values.Any(v => v > 1))
            throw new ArgumentException("位数据必须为 0 或 1。");
        lock (gate) values.CopyTo(tables[(int)area-1],start);
    }

    public byte[] Respond(byte[] request)
    {
        if (request.Length == 0) throw new InvalidDataException("空 PDU");
        byte fc = request[0];
        byte[] Error(byte code) => [(byte)(fc | 128), code];
        if (fc is not (>= 1 and <= 6 or 15 or 16)) return Error(1);
        bool multiple = fc is 15 or 16;
        if (multiple ? request.Length < 6 : request.Length != 5) return Error(3);
        var address = Word(request,1);
        var arg = Word(request,3);
        var area = fc switch { 5 or 15 => Area.Coils, 6 or 16 => Area.Holding, _ => (Area)fc };
        var spec = new RangeSpec(0,address,arg,area);
        if (fc is 5 or 6)
        {
            if (fc == 5 && arg is not (0 or 0xff00)) return Error(3);
            SetValues(area,address,[fc == 5 ? (ushort)(arg >> 15) : arg]);
            return request;
        }
        if (arg == 0 || arg > (multiple ? spec.MaxWrite : spec.Bits ? 2000 : 125)) return Error(3);
        if (address + arg > 65536) return Error(2);
        if (multiple)
        {
            if (request[5] != spec.ByteCount || request.Length != 6 + spec.ByteCount) return Error(3);
            // 全部解码通过后一次更新，避免越界或残帧导致部分写入。
            SetValues(area,address,Pdu.Decode(spec,request,6));
            return request[..5];
        }
        return [fc,(byte)spec.ByteCount,..Pdu.Encode(spec,Read(address,arg,area))];
    }

    public static ushort Word(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));

    public static void Put(byte[] data, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), value);
}
