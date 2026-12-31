using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ModbusStudio.Infrastructure;

public sealed record TraceHeader(string Source,string[] Points,int Version=1);
public sealed record Sample(DateTimeOffset Time,long Milliseconds,string[] Values);

public sealed record History(TraceHeader Header,Sample[] Samples)
{
    public const int Limit=100_000;
    public static double Number(string value) =>
        double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double x) && double.IsFinite(x)
            ? x : double.NaN;

    // Excel 仅保证 15 位有效数字，超长整数保留为文本。
    internal static bool NumericCell(string value) => double.IsFinite(Number(value))
        && value.Count(char.IsAsciiDigit)<=15 && Math.Abs(Number(value))<=9.99e307
        && !double.IsSubnormal(Number(value));

    public static History Load(string path)
    {
        using var stream=File.OpenRead(path);
        if(stream.Length>128L*1024*1024) throw new InvalidDataException("历史文件超过 128 MB。");
        using var reader=new StreamReader(stream,new UTF8Encoding(false,true));
        var header=JsonSerializer.Deserialize<TraceHeader>(reader.ReadLine() ?? "null");
        if(header is not {Version:1,Source.Length: >0 and <=1024,Points.Length: >=1 and <=6}
            || header.Points.Any(s=>s is not {Length: >0 and <=512}))
            throw new InvalidDataException("历史文件头或版本无效。");
        var frames=new List<Sample>();
        while(reader.ReadLine() is string line)
        {
            var frame=JsonSerializer.Deserialize<Sample>(line);
            if(frames.Count>=Limit || frame?.Values==null || frame.Values.Length!=header.Points.Length ||
                frame.Milliseconds < (frames.Count==0 ? 0 : frames[^1].Milliseconds) ||
                frame.Milliseconds>TimeSpan.MaxValue.Ticks/TimeSpan.TicksPerMillisecond ||
                frame.Values.Any(s=>s is not {Length: >0 and <=128} ||
                    !(double.IsFinite(Number(s)) || s is "NaN" or "Infinity" or "-Infinity" or "超出范围")))
                throw new InvalidDataException($"第 {frames.Count+2} 行采样无效或超出记录上限。");
            frames.Add(frame);
        }
        if(frames.Count==0) throw new InvalidDataException("记录中没有采样。");
        return new(header,frames.ToArray());
    }

    // 以单调时钟定位，系统时间调整不会改变播放顺序。
    public int Position(double elapsed)
    {
        int lo=0,hi=Samples.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(Samples[mid].Milliseconds-Samples[0].Milliseconds<=elapsed) lo=mid+1;
            else hi=mid;
        }
        return Math.Max(0,lo-1);
    }

    public void Export(string path)
    {
        if(Samples.Length==0) throw new InvalidDataException("没有采样。");
        IEnumerable<string[]> Rows()
        {
            yield return ["采样时间","相对时间 (ms)","来源",..Header.Points];
            foreach(var f in Samples)
                yield return [f.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz",CultureInfo.InvariantCulture),
                    (f.Milliseconds-Samples[0].Milliseconds).ToString(CultureInfo.InvariantCulture),Header.Source,..f.Values];
        }
        StudioFile.Write(path,stream=>{
            switch(Path.GetExtension(path).ToLowerInvariant())
            {
                case ".xlsx": Workbook.Write(stream,Rows(),Header.Points.Length); break;
                case ".csv":
                    using(var writer=new StreamWriter(stream,new UTF8Encoding(true),leaveOpen:true))
                    {
                        bool first=true;
                        foreach(var row in Rows())
                        {
                            writer.WriteLine(string.Join(",",row.Select((s,i)=>PointSheet.Quote(
                                first || i==2 || (i>=3 && !double.IsFinite(Number(s))) ? PointSheet.Protect(s) : s))));
                            first=false;
                        }
                    }
                    break;
                default: throw new InvalidDataException("请选择 .xlsx 或 .csv。");
            }
        });
    }
}

// 单一 UI 生产者。队列满时明确停止，避免磁盘阻塞拖慢轮询或静默丢样。
public sealed class HistoryWriter : IDisposable
{
    readonly Channel<Sample> queue=Channel.CreateBounded<Sample>(512);
    readonly Task worker;
    public int Count {get; private set;}
    public bool Failed => worker.IsFaulted;

    public HistoryWriter(string path,TraceHeader header)
    {
        var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
        worker=Task.Run(async ()=>{
            using(file)
            using(var output=new StreamWriter(file,new UTF8Encoding(false)){AutoFlush=true})
            {
                output.WriteLine(JsonSerializer.Serialize(header));
                await foreach(var sample in queue.Reader.ReadAllAsync())
                    output.WriteLine(JsonSerializer.Serialize(sample));
            }
        });
    }

    public void Append(Sample frame)
    {
        if(Failed) worker.GetAwaiter().GetResult();
        if(Count>=History.Limit || !queue.Writer.TryWrite(frame))
            throw new IOException("记录达到上限或磁盘写入积压，请另建历史文件。");
        Count++;
    }

    public void Dispose()
    {
        queue.Writer.TryComplete();
        worker.GetAwaiter().GetResult();
    }
}
