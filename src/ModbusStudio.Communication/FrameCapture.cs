using System.Diagnostics;
using ModbusStudio.Core;
using static ModbusStudio.Core.Registers;

namespace ModbusStudio.Communication;

// 每条连接对应一个实例。主站请求已串行化，从站在同一连接内依次应答。
internal sealed class FrameTrace(bool master,bool rtu,string peer,Action<Packet> trace)
{
    Packet? pending;
    public void Add(bool tx,byte[] data)
    {
        bool request=master==tx;
        var packet=new Packet(master,rtu,peer,tx,data,request?null:pending);
        pending=request?packet:null;
        trace(packet);
    }
}

public sealed record FrameInfo(Packet Packet,string Label,string Header,PduInfo? Info,string? Error,double? Elapsed)
{
    public string Time=>Packet.Time.ToString("HH:mm:ss.fff");
    public string Protocol=>Packet.Rtu?"RTU":"TCP";
    public string Direction=>Packet.Tx?"TX":"RX";
    public string Kind=>Packet.IsRequest?"请求":"响应";
    public int Length=>Packet.Data.Length;
    public string Hex {get;}=PduInfo.Hex(Packet.Data);
    public byte? Unit=>Length>(Packet.Rtu?0:6)?Packet.Data[Packet.Rtu?0:6]:null;
    public byte? Function=>Length>(Packet.Rtu?1:7)?(byte)(Packet.Data[Packet.Rtu?1:7]&127):null;
    public string Code=>Function?.ToString("X2")??"—";
    public string Status=>Error!=null?"错误":Info?.ExceptionCode!=null?"异常":"正常";
    public string Duration=>Elapsed?.ToString("F2",System.Globalization.CultureInfo.InvariantCulture)??"";
    public string Summary=>Error??Info!.Summary;
    public string Details=>$"{Packet.Time:yyyy-MM-dd HH:mm:ss.fff}   {Label} · {Packet.Role} · {Packet.Peer}   {Direction} {Kind} · {Length} B\n"+
        $"{Header}   站号 {Unit}   FC {Code} {Info?.Name}   {Status}"+(Elapsed!=null?$"   往返 {Duration} ms":"")+
        $"\n{Summary}\nHEX   {Hex}";

    public static FrameInfo Decode(Packet packet,string label)
    {
        var data=packet.Data;
        var original=packet.Request?.Data;
        string header=packet.Rtu?"RTU":"MBAP";
        try
        {
            if(packet.Rtu)
            {
                if(data.Length is <4 or >256) throw new InvalidDataException("RTU 残帧或超长");
                ushort expected=RtuFrame.Crc(data.AsSpan(0,data.Length-2));
                header+=$" · CRC 0x{data[^1]:X2}{data[^2]:X2}";
                if(RtuFrame.Crc(data)!=0) throw new InvalidDataException($"CRC 错误，应为 0x{expected:X4}");
                header+=" 正确";
                if(data[0]>247 || !packet.IsRequest && data[0]==0) throw new InvalidDataException("RTU 站号无效");
                if(original!=null && (original.Length<4 || data[0]!=original[0]))
                    throw new InvalidDataException("响应站号不匹配");
            }
            else
            {
                if(data.Length<6) throw new InvalidDataException("MBAP 头不完整");
                header+=$" · 事务 {Word(data,0)} · 协议 {Word(data,2)} · 长度 {Word(data,4)}";
                if(Word(data,2)!=0 || data.Length is <8 or >260 || Word(data,4)!=data.Length-6)
                    throw new InvalidDataException("MBAP 协议标识、长度或帧完整性错误");
                if(original!=null && (original.Length<8 || Word(original,0)!=Word(data,0) || data[6]!=original[6]))
                    throw new InvalidDataException("响应事务号或站号不匹配");
            }
            byte[] Extract(byte[] bytes)=>packet.Rtu?bytes[1..^2]:bytes[7..];
            var info=PduInfo.Decode(Extract(data),packet.IsRequest,original==null?null:Extract(original));
            double? elapsed=packet.Master && packet.Request!=null ?
                Stopwatch.GetElapsedTime(packet.Request.Tick,packet.Tick).TotalMilliseconds:null;
            return new(packet,label,header,info,null,elapsed);
        }
        catch(InvalidDataException ex) { return new(packet,label,header,null,ex.Message,null); }
    }
}

public sealed record FrameFilter(string Protocol="",string Direction="",string Status="",byte? Unit=null,
    byte? Function=null,string Keyword="")
{
    public bool Matches(FrameInfo f)=>
        (Protocol=="" || Protocol==f.Protocol) && (Direction=="" || Direction==f.Direction) &&
        (Status=="" || Status==f.Status) && (Unit==null || f.Unit==Unit) && (Function==null || f.Function==Function) &&
        (Keyword=="" || f.Details.Contains(Keyword,StringComparison.OrdinalIgnoreCase));
}

public sealed record Traffic(long Tx,long Rx,long TxBytes,long RxBytes,long Exceptions,long Errors,long Timeouts,
    long Timed,double TotalMs,double MaxMs)
{
    public double AverageMs=>Timed==0?0:TotalMs/Timed;
    public static Traffic Empty=>new(0,0,0,0,0,0,0,0,0,0);
    public Traffic Add(FrameInfo frame)
    {
        bool tx=frame.Packet.Tx;
        return new(Tx+(tx?1:0),Rx+(tx?0:1),TxBytes+(tx?frame.Length:0),RxBytes+(tx?0:frame.Length),
            Exceptions+(frame.Status=="异常"?1:0),Errors+(frame.Error!=null?1:0),Timeouts,
            Timed+(frame.Elapsed.HasValue?1:0),TotalMs+(frame.Elapsed??0),Math.Max(MaxMs,frame.Elapsed??0));
    }
}

public sealed class FrameCapture(int capacity=5000)
{
    readonly Queue<FrameInfo> frames=capacity>0?new():throw new ArgumentOutOfRangeException(nameof(capacity));
    readonly object gate=new();
    Traffic totals=Traffic.Empty;
    long revision;

    public void Add(Packet packet,string label)
    {
        var frame=FrameInfo.Decode(packet,label);
        lock(gate)
        {
            if(frames.Count>=capacity) frames.Dequeue();
            frames.Enqueue(frame);
            totals=totals.Add(frame);
            revision++;
        }
    }

    public void Timeout()
    {
        lock(gate) { totals=totals with {Timeouts=totals.Timeouts+1}; revision++; }
    }

    public (long Revision,Traffic Totals,FrameInfo[] Frames) Snapshot(long previous=-1)
    {
        lock(gate) return (revision,totals,revision==previous?[]:frames.ToArray());
    }
}
