using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using ModbusStudio.Core;
using ModbusStudio.Infrastructure;
using ModbusStudio.Communication;

namespace ModbusStudio.App;

public partial class App : Application
{
    ServiceProvider? services;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModbusStudio");
        Func<SerialOptions,ISerialLine> open = options => options.Open();
#if DEBUG
        if (e.Args.Contains("--smoke"))
        {
            folder = System.IO.Path.GetFullPath($"artifacts/smoke-{UpdatePackage.Current}");
            if (e.Args.Contains("--fresh")) folder=System.IO.Path.Combine(folder,Guid.NewGuid().ToString("N"));
            var pair = LoopLine.Pair();
            open = options =>
            {
                if(pair.A.Closed && pair.B.Closed) pair=LoopLine.Pair();
                return options.Port=="COM71" ? pair.A : pair.B;
            };
        }
#endif
        services = new ServiceCollection().AddSingleton(new Workspace(folder))
            .AddSingleton(open)
            .AddTransient<MainWindow>().BuildServiceProvider();
        var window = services.GetRequiredService<MainWindow>();
#if DEBUG
        if (e.Args.Contains("--smoke")) window.ContentRendered += window.Smoke;
#endif
        window.Show();
#if DEBUG
        if (e.Args.Contains("--smoke")) return;
#endif
        window.StartUpdateCheck();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        services?.GetRequiredService<Workspace>().Dispose();
        services?.Dispose();
        base.OnExit(e);
    }
}
