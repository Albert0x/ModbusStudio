using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

public partial class StationView
{
    TrendWindow? trend;
    RegisterRow[] watched=[];

    void ShowTrend(object sender,RoutedEventArgs e)
    {
        if(trend!=null) { trend.Activate(); return; }
        if(!Online || stopping || InvalidScale)
        {
            MessageBox.Show(owner,"请先连接、启动任务或启动监听，并检查倍率。");
            return;
        }
        var selection=Table.SelectedItems.Cast<RegisterRow>().OrderBy(r=>r.Address).ToArray();
        if(selection.Length is <1 or >6 || selection.Any(r=>!r.Slot.Complete))
        {
            MessageBox.Show(owner,"请用 Ctrl 或 Shift 选择 1–6 个完整点位。");
            return;
        }
        watched=selection;
        var header=new TraceHeader($"{Label} · {Endpoint} · 站号 {range.Unit} · FC{ReadCode:D2}",
            watched.Select(r=>$"{r.Address:D5}  {r.Slot.Point?.Name} {r.Slot.Point?.UnitLabel}".TrimEnd()).ToArray());
        trend=new TrendWindow(header,Error){Owner=owner};
        trend.Closed+= (s,_)=>{ if(s==trend) { trend=null; watched=[]; } };
        trend.Show();
    }

    void CaptureTrend() => trend?.Push(watched.Select(r=>r.Engineering).ToArray());

    void EndTrend(string reason)
    {
        trend?.Finish(reason);
        watched=[];
        trend=null;
    }

    async void OpenHistory(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog {Filter=TrendWindow.Filter,Title="打开历史记录"};
        if(dialog.ShowDialog(owner)!=true) return;
        try
        {
            var data=await Task.Run(()=>History.Load(dialog.FileName));
            if(!owner.IsClosing) new TrendWindow(data.Header,Error,data){Owner=owner}.Show();
        }
        catch(Exception ex) { if(!owner.IsClosing) FileError("历史回放失败",ex); }
    }
}

public partial class TrendWindow : Window
{
    internal const string Filter="Modbus Studio 历史 (*.mbhist)|*.mbhist";
    readonly TraceHeader header;
    readonly History? replay;
    readonly Action<string> report;
    readonly Queue<Sample> buffer=new();
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(80)};
    readonly List<TextBlock> readings=[];
    HistoryWriter? writer;
    bool updating,dirty,finished,playing;
    long lastTick;
    double elapsed;
    int index;
    static readonly double[] Rates=[0.5,1,2,5,10];

    internal TrendWindow(TraceHeader header,Action<string> report,History? replay=null)
    {
        InitializeComponent();
        this.header=header;
        this.replay=replay;
        this.report=report;
        ModeLabel.Text=replay==null?"●  实时趋势":"▶  历史回放";
        Title=ModeLabel.Text+"   ·   "+header.Source;
        Origin.Text=header.Source;
        Origin.ToolTip=header.Source;
        Legend.Columns=Math.Min(3,header.Points.Length);
        for(int i=0;i<header.Points.Length;i++)
        {
            var panel=new DockPanel {Margin=new Thickness(0,0,8,8)};
            var value=new TextBlock {Text="—",FontFamily=new FontFamily("Consolas"),FontSize=17,
                MaxWidth=138,TextTrimming=TextTrimming.CharacterEllipsis};
            readings.Add(value);
            DockPanel.SetDock(value,Dock.Right);
            panel.Children.Add(value);
            panel.Children.Add(new TextBlock{Text=header.Points[i],ToolTip=header.Points[i],
                Margin=new Thickness(10,0,6,0),TextTrimming=TextTrimming.CharacterEllipsis});
            Legend.Children.Add(new Border{BorderBrush=TrendPlot.Colors[i],BorderThickness=new Thickness(4,0,0,0),
                Margin=new Thickness(0,0,8,8),Padding=new Thickness(0,8,0,0),Child=panel});
        }
        if(replay==null)
        {
            Controls.Visibility=Visibility.Collapsed;
            ExportButton.IsEnabled=false;
            Notice.Text="等待下一次采样   ·   窗口保留最近 1,200 帧，开始记录后写入磁盘";
        }
        else
        {
            RecordButton.Visibility=Visibility.Collapsed;
            Seek.Maximum=replay.Samples.Length-1;
            Notice.Text=$"共 {replay.Samples.Length:N0} 帧   ·   {replay.Samples[0].Time:HH:mm:ss.fff} — {replay.Samples[^1].Time:HH:mm:ss.fff}";
            Move(0);
        }
        timer.Tick+=Tick;
        timer.Start();
        Closed+=(_,_)=>{timer.Stop(); StopRecording();};
    }

    internal void Push(string[] values)
    {
        var frame=new Sample(DateTimeOffset.Now,clock.ElapsedMilliseconds,values);
        if(buffer.Count>=1200) buffer.Dequeue();
        buffer.Enqueue(frame);
        if(buffer.Count==1) ExportButton.IsEnabled=true;
        dirty=true;
        if(writer==null) return;
        try
        {
            writer.Append(frame);
            if(writer.Count==History.Limit) StopRecording("达到文件上限");
        }
        catch(Exception ex) { StopRecording(); Failure(ex); }
    }

    void Failure(Exception ex)
    {
        Notice.Text="记录失败 · "+ex.Message;
        Notice.ToolTip=Notice.Text;
        Notice.SetResourceReference(ForegroundProperty,"Red");
        report(Notice.Text);
    }

    internal void Finish(string reason)
    {
        finished=true;
        StopRecording(reason);
        RecordButton.IsEnabled=false;
        ModeLabel.Text="■  已停止";
        Title=ModeLabel.Text+"   ·   "+header.Source;
    }

    void Record(object sender,RoutedEventArgs e)
    {
        if(writer!=null) { StopRecording(); return; }
        var dialog=new SaveFileDialog{Filter=Filter,FileName=$"采集_{DateTime.Now:yyyyMMdd_HHmmss}",
            Title="新建历史记录（请使用新文件名）"};
        if(dialog.ShowDialog(this)!=true || finished) return;
        try { StartRecording(dialog.FileName); }
        catch(Exception ex) { Failure(ex); }
    }

    internal void StartRecording(string path)
    {
        writer=new HistoryWriter(path,header);
        RecordButton.Content="停止记录";
        Notice.ToolTip=path;
        Notice.SetResourceReference(ForegroundProperty,"Green");
        Notice.Text="●  记录中   ·   等待下一次采样";
    }

    internal void StopRecording(string reason="已停止记录")
    {
        var active=writer;
        if(active==null)
        {
            if(finished) Notice.Text=reason+"   ·   已保留窗口数据";
            return;
        }
        writer=null;
        RecordButton.Content="开始记录…";
        try
        {
            active.Dispose();
            Notice.SetResourceReference(ForegroundProperty,"Muted");
            Notice.Text=$"{reason}   ·   已写入 {active.Count:N0} 帧   ·   {Notice.ToolTip}";
        }
        catch(Exception ex) { Failure(ex); }
    }

    async void Export(object sender,RoutedEventArgs e)
    {
        var dialog=new SaveFileDialog {Filter="Excel 工作簿 (*.xlsx)|*.xlsx|CSV (*.csv)|*.csv",
            FileName=$"历史数据_{DateTime.Now:yyyyMMdd_HHmmss}",Title=replay==null?"导出最近 1,200 帧以内的缓存":"导出整个历史文件"};
        if(dialog.ShowDialog(this)!=true) return;
        var data=replay ?? new History(header,buffer.ToArray());
        ExportButton.IsEnabled=false;
        try { await Task.Run(()=>data.Export(dialog.FileName)); }
        catch(Exception ex) { if(IsVisible) MessageBox.Show(this,ex.Message,"数据导出失败"); else report(ex.Message); }
        finally { ExportButton.IsEnabled=true; }
    }

    void Tick(object? sender,EventArgs e)
    {
        if(writer?.Failed==true) StopRecording();
        if(dirty)
        {
            dirty=false;
            var snapshot=buffer.ToArray();
            Display(snapshot,snapshot.Length-1);
            if(writer!=null) Notice.Text=$"●  记录中   ·   {writer.Count:N0} / 100,000 帧   ·   {Notice.ToolTip}";
        }
        if(!playing || replay==null) return;
        long now=clock.ElapsedMilliseconds;
        elapsed+=(now-lastTick)*Rates[Math.Max(0,Speed.SelectedIndex)];
        lastTick=now;
        int pos=replay.Position(elapsed);
        if(pos!=index) Move(pos,false);
        if(pos==replay.Samples.Length-1) Pause();
    }

    void Display(Sample[] data,int position)
    {
        var sample=data[position];
        Stamp.Text=sample.Time.ToString("yyyy-MM-dd  HH:mm:ss.fff zzz");
        for(int i=0;i<readings.Count;i++)
        {
            readings[i].Text=sample.Values[i];
            readings[i].ToolTip=sample.Values[i];
        }
        Plot.Show(data,position);
    }

    void Move(int position,bool reset=true)
    {
        if(replay==null) return;
        index=Math.Clamp(position,0,replay.Samples.Length-1);
        if(reset) elapsed=replay.Samples[index].Milliseconds-replay.Samples[0].Milliseconds;
        updating=true;
        Seek.Value=index;
        updating=false;
        Counter.Text=$"{index+1:N0} / {replay.Samples.Length:N0}";
        Display(replay.Samples,index);
    }

    void Pause() { playing=false; PlayButton.Content="播放"; }
    void Previous(object sender,RoutedEventArgs e) { Pause(); Move(index-1); }
    void Next(object sender,RoutedEventArgs e) { Pause(); Move(index+1); }
    void SeekChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if(updating || replay==null) return;
        Pause();
        Move((int)e.NewValue);
    }
    void TogglePlay(object sender,RoutedEventArgs e)
    {
        if(playing) { Pause(); return; }
        if(index==replay!.Samples.Length-1) Move(0);
        lastTick=clock.ElapsedMilliseconds;
        playing=true;
        PlayButton.Content="暂停";
    }
}
