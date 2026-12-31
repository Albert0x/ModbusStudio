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
                if (package==null) { status.Text="当前已是最新可用版本。"; return; }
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
                var progress=new Progress<int>(p=>{bar.Value=p; status.Text=$"正在下载 v{package.Version}  ·  {p}%";});
                string prefix=program+"."+Guid.NewGuid().ToString("N");
                await using var zip=new FileStream(prefix+".zip",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                    81920,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                await package.Download(client,zip,progress,cancel.Token);
                pending=prefix+".new.exe";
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
                status.Text="更新失败，请检查 GitHub 网络连接和程序目录写入权限。\n"+ex.Message;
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
