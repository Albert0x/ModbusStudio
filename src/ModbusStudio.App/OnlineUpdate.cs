using ModbusStudio.Infrastructure;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace ModbusStudio.App;

public partial class MainWindow
{
    string? stagedUpdate;
    UpdatePackage? offeredUpdate;
    CancellationTokenSource? startupCheck;

    void ToggleVersion(object sender,RoutedEventArgs e)
    {
        VersionPanel.Visibility=VersionPanel.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    void OpenProgramFolder(object sender,RoutedEventArgs e)
    {
        var folder=Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        try { Process.Start(new ProcessStartInfo(folder) {UseShellExecute=true}); }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,"无法打开程序目录"); }
    }

    internal async void StartUpdateCheck()
    {
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(18));
        startupCheck=cancel;
        void StopCheck(object? sender,EventArgs e) => cancel.Cancel();
        Closed+=StopCheck;
        try
        {
            await Task.Delay(3000,cancel.Token);
            using var client=new HttpClient {MaxResponseContentBufferSize=2*1024*1024};
            await CheckInBackground(client,cancel.Token);
        }
        catch (OperationCanceledException)
        {
            if (!closing && startupCheck!=null) Info("启动检查更新超时，可稍后手动检查。");
        }
        catch (Exception ex)
        {
            if (!closing && !cancel.IsCancellationRequested) Info("启动检查更新未完成 · "+ex.Message);
        }
        finally
        {
            Closed-=StopCheck;
            startupCheck=null;
        }
    }

    async Task CheckInBackground(HttpClient client,CancellationToken token)
    {
        var package=await Task.Run(()=>UpdatePackage.Check(client,token,startup:true),token);
        if (closing || token.IsCancellationRequested || package==null) return;
        offeredUpdate=package;
        UpdateButton.Content=$"新版 v{package.Version}";
        UpdateButton.Background=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18,100,174));
        UpdateButton.Foreground=System.Windows.Media.Brushes.White;
        LaterButton.Visibility=Visibility.Visible;
        Info($"发现 v{package.Version}，点击顶部新版按钮查看，当前通信不受影响。");
    }

    void DismissUpdate(object sender,RoutedEventArgs e) => ResetUpdateNotice();

    void ResetUpdateNotice()
    {
        UpdateButton.Content="检查更新";
        UpdateButton.Background=System.Windows.Media.Brushes.Transparent;
        UpdateButton.ClearValue(ForegroundProperty);
        LaterButton.Visibility=Visibility.Collapsed;
        offeredUpdate=null;
    }

    static void OpenReleases(object sender,RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdatePackage.Releases) {UseShellExecute=true}); }
        catch (Exception ex) { MessageBox.Show(ex.Message,"无法打开 GitHub 发布页"); }
    }

    static void DisplayDownload(ProgressBar bar,TextBlock status,Version version,DownloadProgress p)
    {
        bar.IsIndeterminate=p.Total==0;
        bar.Value=p.Total>0 ? 100d*p.Bytes/p.Total : 0;
        string title=p.WaitSeconds>0 ? $"连接中断或服务繁忙，{p.WaitSeconds} 秒后重试 ({p.Retry}/{UpdatePackage.MaxRetries})"
            : $"正在下载 v{version}"+(p.Retry>0 ? $"  ·  重试 {p.Retry}/{UpdatePackage.MaxRetries}" : "");
        string amount=p.Total>0 ? $"{p.Bytes/1048576d:F1} / {p.Total/1048576d:F1} MiB  ·  {Math.Floor(bar.Value)}%"
            : $"已接收 {p.Bytes/1048576d:F1} MiB";
        status.Text=$"{title}\n{amount}  ·  取消后可继续下载";
    }

    void CheckUpdates(object sender,RoutedEventArgs e)
    {
        if (closing) return;
        startupCheck?.Cancel();
        startupCheck=null;
        string? program=Environment.ProcessPath;
        using var cancel=new CancellationTokenSource();
        using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(30)};
        var status=new TextBlock {Foreground=Foreground,Text="正在检查 GitHub 公开版本（含预发布版）…",TextWrapping=TextWrapping.Wrap};
        var bar=new ProgressBar {Height=12,Margin=new Thickness(0,15,0,14),IsIndeterminate=true};
        var action=new Button {Content="取消",MinWidth=84,HorizontalAlignment=HorizontalAlignment.Right};
        var releases=new Button {Content="打开发布页",Visibility=Visibility.Collapsed,Margin=new Thickness(0,0,10,0)};
        releases.Click+=OpenReleases;
        var buttons=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,
            Children={releases,action}};
        var dialog=new Window {Title=$"检查更新 · 当前 v{UpdatePackage.Current}",Owner=this,Width=430,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,Background=Background,Foreground=Foreground,
            Content=new StackPanel {Margin=new Thickness(20),Children={status,bar,buttons}}};
        bool busy=true;
        action.Click+=(_,_)=>dialog.Close();
        dialog.Closing+=(_,args)=>{
            if (!busy) return;
            args.Cancel=true;
            action.IsEnabled=false;
            cancel.Cancel();
            status.Text="正在取消…";
        };
        dialog.ContentRendered+=async (_,_)=>{
            string? pending=null;
            try
            {
                var package=offeredUpdate ?? await UpdatePackage.Check(client,cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                if (package==null) { status.Text=$"当前 v{UpdatePackage.Current} 已是最新可用版本。\n程序位置：{program}"; return; }
                if (views.Values.Any(v=>v.Occupied))
                {
                    status.Text=$"发现 v{package.Version}。请先断开所有主站、停止从站监听，再检查更新。";
                    return;
                }
                if (program==null || Path.GetFileName(program)!=UpdatePackage.ProgramName ||
                    File.Exists(Path.ChangeExtension(program,".runtimeconfig.json")))
                {
                    status.Text="请使用官方 Windows x64 单文件发布包进行在线更新。";
                    return;
                }
                string size=package.Size>0 ? $"（{package.Size/1048576d:F1} MiB）" : "";
                if (MessageBox.Show(dialog,$"发现 v{package.Version}{size}。下载并校验后将保存工作区、更新程序并重启。继续吗？",
                    "发现新版本",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                { busy=false; dialog.Close(); return; }

                status.Text="正在连接下载服务器…";
                var progress=new Progress<DownloadProgress>(p=>{
                    if (!busy || pending!=null || cancel.IsCancellationRequested) return;
                    DisplayDownload(bar,status,package.Version,p);
                });
                string cache=Path.Combine(storage.Folder,"Updates");
                Directory.CreateDirectory(cache);
                string part=Path.Combine(cache,package.CacheName);
                await using (var zip=new FileStream(part,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,
                    81920,FileOptions.Asynchronous))
                {
                    await package.Download(client,zip,progress,cancel.Token);
                    pending=program+"."+Guid.NewGuid().ToString("N")+".new.exe";
                    bar.IsIndeterminate=false;
                    bar.Value=100;
                    status.Text="SHA-256 校验通过，正在核对程序名称和版本…";
                    await Task.Run(()=>package.Stage(zip,pending),cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                }
                DiscardUpdate(part);
                stagedUpdate=pending;
                busy=false;
                dialog.DialogResult=true;
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested && !action.IsEnabled) { busy=false; dialog.Close(); }
                else { status.Text="检查或下载超时。请重新检查更新，未完成的下载可续传。"; releases.Visibility=Visibility.Visible; }
            }
            catch (Exception ex)
            {
                status.Text=ex switch
                {
                    InvalidDataException => ex.Message,
                    UnauthorizedAccessException => "程序目录不可写，请将完整程序包解压到当前用户可写的目录再试。",
                    HttpRequestException {StatusCode:System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.Forbidden}
                        => "GitHub 限制了本次请求，请稍后重试或检查网络访问权限。",
                    HttpRequestException => "网络请求失败。请检查网络后重试，未完成的下载可续传。\n"+ex.Message,
                    _ => "更新失败。\n"+ex.Message
                };
                releases.Visibility=Visibility.Visible;
                ResetUpdateNotice();
                Error(status.Text);
            }
            finally
            {
                if (pending!=null && stagedUpdate==null) DiscardUpdate(pending);
                busy=false;
                action.IsEnabled=true;
                action.Content="关闭";
                bar.Visibility=Visibility.Collapsed;
            }
        };
        if (dialog.ShowDialog()!=true) return;
        Close();
        if (!closing && stagedUpdate!=null) { DiscardUpdate(stagedUpdate); stagedUpdate=null; }
    }

    void DiscardUpdate(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Error("清理临时更新文件失败 · "+ex.Message); }
    }

    void InstallUpdate(string staged)
    {
        string program=Environment.ProcessPath!;
        string backup=program+$".v{UpdatePackage.Current}.{DateTime.Now:yyyyMMddHHmmss}.bak";
        UpdatePackage.Replace(program,staged,backup,path=>
        {
            using var process=Process.Start(new ProcessStartInfo(path) {UseShellExecute=false,
                WorkingDirectory=Path.GetDirectoryName(path)!}) ?? throw new IOException("未能启动新版程序。");
        });
    }
}
