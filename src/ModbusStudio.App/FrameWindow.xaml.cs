using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using ModbusStudio.Communication;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

public partial class FrameWindow : Window
{
    readonly FrameCapture capture;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(350)};
    readonly ObservableCollection<FrameInfo> visible=[];
    FrameInfo[] snapshot=[];
    FrameFilter filter=new();
    long revision=-1;
    bool paused;
    string? warning;

    internal FrameWindow(FrameCapture capture)
    {
        InitializeComponent();
        this.capture=capture;
        Protocol.ItemsSource=new[]{"全部协议","TCP","RTU"};
        Direction.ItemsSource=new[]{"全部方向","TX","RX"};
        Result.ItemsSource=new[]{"全部状态","正常","异常","错误"};
        Frames.ItemsSource=visible;
        Reset(this,new());
        timer.Tick+=(_,_)=>RefreshCapture();
        Closed+=(_,_)=>timer.Stop();
        timer.Start();
    }

    void TogglePause(object sender,RoutedEventArgs e)
    {
        paused=!paused;
        Freeze.Content=paused?"继续显示":"暂停显示";
        if(!paused) RefreshCapture();
        ShowCount();
    }

    void Reset(object sender,RoutedEventArgs e)
    {
        Protocol.SelectedIndex=Direction.SelectedIndex=Result.SelectedIndex=0;
        Unit.Text=Function.Text=Keyword.Text="";
        Apply(sender,e);
    }

    void Apply(object sender,RoutedEventArgs e)
    {
        static string Choice(ComboBox box)=>box.SelectedIndex==0?"":(string)box.SelectedItem;
        byte? unit=null,fc=null;
        warning=null;
        if(Unit.Text.Trim().Length>0)
        {
            if(byte.TryParse(Unit.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var id)) unit=id;
            else warning="站号请输入 0–255 的十进制数。";
        }
        if(Function.Text.Trim().Length>0)
        {
            if(byte.TryParse(Function.Text.Trim(),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var value)
                && value is >0 and <128) fc=value;
            else warning="FC 请输入 01–7F 的十六进制功能码。";
        }
        if(warning!=null) { ShowCount(); return; }
        filter=new(Choice(Protocol),Choice(Direction),Choice(Result),unit,fc,Keyword.Text.Trim());
        if(!paused) RefreshCapture();
        visible.Clear();
        foreach(var f in snapshot.Where(filter.Matches)) visible.Add(f);
        Frames.SelectedItem=visible.LastOrDefault();
        if(Frames.SelectedItem!=null) Frames.ScrollIntoView(Frames.SelectedItem);
        ShowCount();
    }

    void ShowCount()
    {
        Status.SetResourceReference(ForegroundProperty,warning==null?"Muted":"Red");
        Status.Text=warning!=null?warning+"  仍显示上次筛选结果。":
            $"{(paused?"显示已暂停，后台继续采集":"实时采集")}    ·    匹配 {visible.Count:N0} / {snapshot.Length:N0} 帧    ·    最近 5,000 帧    ·    选中报文查看字段与原始字节";
    }

    internal void RefreshCapture()
    {
        if(paused) return;
        var (version,t,data)=capture.Snapshot(revision);
        if(revision==version) return;
        revision=version;
        Total.Text=$"工作台累计     TX  {t.Tx:N0} 帧  /  {t.TxBytes:N0} B       RX  {t.Rx:N0} 帧  /  {t.RxBytes:N0} B       异常响应  {t.Exceptions:N0}      帧错误  {t.Errors:N0}      请求超时  {t.Timeouts:N0}";
        Timing.Text=t.Timed==0?"主站往返时间   ·   等待匹配响应":
            $"主站往返时间    平均 {t.AverageMs:F2} ms     最大 {t.MaxMs:F2} ms     匹配响应 {t.Timed:N0} 帧";
        bool follow=Frames.SelectedItem==null || ReferenceEquals(Frames.SelectedItem,visible.LastOrDefault());
        int last=snapshot.Length==0?-1:Array.FindLastIndex(data,f=>ReferenceEquals(f,snapshot[^1]));
        if(last<0) visible.Clear();
        else
        {
            int removed=snapshot.Length-last-1;
            for(int i=0;i<removed && visible.Count>0;i++)
                if(ReferenceEquals(visible[0],snapshot[i])) visible.RemoveAt(0);
        }
        snapshot=data;
        for(int i=last+1;i<data.Length;i++) if(filter.Matches(data[i])) visible.Add(data[i]);
        if((follow || Frames.SelectedItem==null) && visible.Count>0)
        {
            Frames.SelectedItem=visible[^1];
            Frames.ScrollIntoView(visible[^1]);
        }
        ShowCount();
    }

    void SelectFrame(object sender,SelectionChangedEventArgs e)
    {
        Detail.Text=(Frames.SelectedItem as FrameInfo)?.Details??"";
        Detail.ScrollToHome();
    }

    void CopyHex(object sender,RoutedEventArgs e)
    {
        if(Frames.SelectedItem is not FrameInfo frame) return;
        try { Clipboard.SetText(frame.Hex); }
        catch(Exception ex) { MessageBox.Show(this,ex.Message,"复制失败"); }
    }

    internal static void Write(string path,FrameInfo[] rows)
    {
        PacketSheet.Write(path,rows.Select(f=>new string[]{
            f.Packet.Time.ToString("yyyy-MM-dd HH:mm:ss.fff"),f.Label,f.Packet.Role,f.Packet.Peer,
            f.Protocol,f.Direction,f.Kind,f.Unit?.ToString()??"",f.Code,f.Info?.Name??"",
            f.Info?.Address?.ToString()??"",f.Info?.Count?.ToString()??"",f.Status,f.Length.ToString(),
            f.Duration,f.Header,f.Summary,f.Hex}));
    }

    async void Export(object sender,RoutedEventArgs e)
    {
        if(warning!=null) { MessageBox.Show(this,warning); return; }
        if(visible.Count==0) { MessageBox.Show(this,"没有匹配的报文。"); return; }
        var rows=visible.ToArray();
        var dialog=new SaveFileDialog {FileName=$"通信报文_{DateTime.Now:yyyyMMdd_HHmmss}",
            Filter="Excel 工作簿 (*.xlsx)|*.xlsx|CSV (*.csv)|*.csv",Title=$"导出点击时的 {rows.Length} 帧"};
        if(dialog.ShowDialog(this)!=true) return;
        Save.IsEnabled=false;
        try { await Task.Run(()=>Write(dialog.FileName,rows)); }
        catch(Exception ex) { MessageBox.Show(ex.Message,"报文导出失败"); }
        finally { Save.IsEnabled=true; }
    }
}
