using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ModbusStudio.Infrastructure;

public sealed record JournalEntry(DateTimeOffset Time,string Category,string Project,string Message,
    Guid? Incident=null,string Source="",string Point="",string Direction="",string Value="",string Limit="",
    string Operator="",DateTimeOffset? Started=null)
{
    public string Timestamp=>Time.ToString("yyyy-MM-dd HH:mm:ss.fff");
    public string StartTime=>Started?.ToString("MM-dd HH:mm:ss.fff")??"";
}

public sealed record JournalPage(JournalEntry[] Rows,int Matches,int Damaged);

// 每个进程单独追加文件，项目切换共享同一个队列。查询前等待之前提交的事件写入。
public sealed class EventJournal : IDisposable
{
    readonly string folder;
    readonly string session=Guid.NewGuid().ToString("N");
    readonly Channel<(JournalEntry? Entry,TaskCompletionSource? Barrier)> queue=
        Channel.CreateBounded<(JournalEntry?,TaskCompletionSource?)>(8192);
    readonly Task worker;
    volatile string? failure;
    public string? Failure=>failure;

    public EventJournal(string folder)
    {
        this.folder=Path.Combine(folder,"events");
        worker=Task.Run(WriteLoop);
    }

    public void Append(JournalEntry entry)
    {
        if(!queue.Writer.TryWrite((entry,null))) failure="写入队列已满或关闭，部分事件未保存。";
    }

    async Task WriteLoop()
    {
        await foreach(var item in queue.Reader.ReadAllAsync())
        {
            if(item.Barrier!=null) { item.Barrier.SetResult(); continue; }
            try
            {
                var entry=item.Entry!;
                Directory.CreateDirectory(folder);
                var path=Path.Combine(folder,$"{entry.Time:yyyyMMdd}-{session}.jsonl");
                File.AppendAllText(path,JsonSerializer.Serialize(entry)+"\n",Encoding.UTF8);
            }
            catch(Exception ex) { failure=ex.Message; }
        }
    }

    public async Task<JournalPage> Read(DateTime day,bool alarmsOnly,string query)
    {
        var barrier=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.Writer.WriteAsync((null,barrier));
        await barrier.Task.ConfigureAwait(false);
        return await Task.Run(()=>ReadFiles(day,alarmsOnly,query)).ConfigureAwait(false);
    }

    JournalPage ReadFiles(DateTime day,bool alarmsOnly,string query)
    {
        var latest=new PriorityQueue<JournalEntry,(long,int)>();
        int count=0,damaged=0;
        if(Directory.Exists(folder))
        foreach(string file in Directory.EnumerateFiles(folder,$"{day:yyyyMMdd}-*.jsonl"))
        {
            using var input=new StreamReader(new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite));
            while(input.ReadLine() is string line)
            {
                JournalEntry? entry;
                try { entry=JsonSerializer.Deserialize<JournalEntry>(line); }
                catch(JsonException) { damaged++; continue; }
                if(entry?.Category==null || entry.Message==null) { damaged++; continue; }
                if(alarmsOnly && entry.Incident==null) continue;
                if(query.Length>0 && !($"{entry.Category} {entry.Project} {entry.Message} {entry.Source} {entry.Point} {entry.Direction} {entry.Operator} {entry.Incident}")
                    .Contains(query,StringComparison.OrdinalIgnoreCase)) continue;
                latest.Enqueue(entry,(entry.Time.UtcTicks,++count));
                if(latest.Count>5000) latest.Dequeue();
            }
        }
        var rows=new JournalEntry[latest.Count];
        for(int i=rows.Length-1;i>=0;i--) rows[i]=latest.Dequeue();
        return new(rows,count,damaged);
    }

    public void Dispose()
    {
        queue.Writer.TryComplete();
        worker.GetAwaiter().GetResult();
    }
}
