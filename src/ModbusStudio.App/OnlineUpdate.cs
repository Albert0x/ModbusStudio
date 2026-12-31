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

    void CheckUpdates(object sender,RoutedEventArgs e)
    {
        if (closing) return;
        string? program=Environment.ProcessPath;
        using var cancel=new CancellationTokenSource();
        using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(30)};
        var status=new TextBlock {Text="正在检查 GitHub 公开版本（含预发布版）…",TextWrapping=TextWrapping.Wrap};
        var bar=new ProgressBar {Height=6,Margin=new Thickness(0,15,0,14),IsIndeterminate=true};
        var action=new Button {Content="取消",MinWidth=84,HorizontalAlignment=HorizontalAlignment.Right};
        var dialog=new Window {Title=$"检查更新 · 当前 v{UpdatePackage.Current}",Owner=this,Width=430,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,Background=Background,Foreground=Foreground,
            Content=new StackPanel {Margin=new Thickness(20),Children={status,bar,action}}};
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
                var package=await UpdatePackage.Check(client,cancel.Token);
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
                if (MessageBox.Show(dialog,$"发现 v{package.Version}（{package.Size/1048576d:F1} MiB）。下载并校验后将保存工作区、更新程序并重启。继续吗？",
                    "发现新版本",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                { busy=false; dialog.Close(); return; }

                cancel.CancelAfter(TimeSpan.FromMinutes(15));
                status.Text="正在下载…";
                bar.IsIndeterminate=false;
                var progress=new Progress<long>(bytes=>{
                    if (!busy || pending!=null || cancel.IsCancellationRequested) return;
                    bar.Value=100d*bytes/package.Size;
                    status.Text=$"正在下载 v{package.Version}  ·  {Math.Floor(bar.Value)}%\n{bytes/1048576d:F1} / {package.Size/1048576d:F1} MiB";
                });
                string prefix=program+"."+Guid.NewGuid().ToString("N");
                await using var zip=new FileStream(prefix+".zip",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                    81920,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                await package.Download(client,zip,progress,cancel.Token);
                pending=prefix+".new.exe";
                bar.Value=100;
                status.Text="SHA-256 校验通过，正在核对程序名称和版本…";
                await Task.Run(()=>package.Stage(zip,pending),cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                stagedUpdate=pending;
                busy=false;
                dialog.DialogResult=true;
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested && !action.IsEnabled) { busy=false; dialog.Close(); }
                else status.Text="检查或下载超时，请检查网络后重试。";
            }
            catch (Exception ex)
            {
                status.Text=ex switch
                {
                    InvalidDataException => ex.Message,
                    UnauthorizedAccessException => "程序目录不可写，请将完整程序包解压到当前用户可写的目录再试。",
                    HttpRequestException {StatusCode:System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.Forbidden}
                        => "GitHub 限制了本次请求，请稍后重试或检查网络访问权限。",
                    HttpRequestException => "无法从 GitHub 获取更新，请检查网络后重试。\n"+ex.Message,
                    _ => "更新失败。\n"+ex.Message
                };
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
