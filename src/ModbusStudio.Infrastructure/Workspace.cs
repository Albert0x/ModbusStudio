using Serilog;

namespace ModbusStudio.Infrastructure;

public sealed class Workspace : IDisposable
{
    public string Folder { get; }
    public EventJournal Journal {get;}
    public string Layout => Path.Combine(Folder,"layout.xml");
    public string Settings => Path.Combine(Folder,"settings.json");
    readonly Serilog.Core.Logger logger;
    public Workspace(string folder)
    {
        Directory.CreateDirectory(folder);
        Folder = folder;
        Journal=new(folder);
        logger = new LoggerConfiguration().WriteTo.File(Path.Combine(folder,"studio-.log"),
            rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, shared: true).CreateLogger();
    }
    public void Log(string text) => logger.Information("{Message}", text);
    public void Dispose()
    {
        Journal.Dispose();
        if(Journal.Failure!=null) logger.Error("事件日志未完整保存 · {Reason}",Journal.Failure);
        logger.Dispose();
    }
}
