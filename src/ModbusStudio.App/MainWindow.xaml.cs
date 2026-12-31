using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock.Layout;
using AvalonDock.Serializer.Xml;
using AvalonDock.Themes;
using ModbusStudio.Core;
using ModbusStudio.Communication;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

public partial class MainWindow : Window
{
    record Settings(bool Light, string[] Master, string[] Slave, Page[]? Pages = null);
    record Line(string Text, Brush Color);
    readonly Workspace storage;
    readonly Channel<(string Text,string Color)> incoming = Channel.CreateBounded<(string,string)>(
        new BoundedChannelOptions(2000) { FullMode=BoundedChannelFullMode.DropOldest });
    readonly ObservableCollection<Line> packets = [], events = [];
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly byte[] initial;
    bool light, paused, closing, closed;
    long tx, rx, errors;
    readonly FrameCapture capture=new();
    FrameWindow? analyzer;

    void Analyze(object sender,RoutedEventArgs e)
    {
        if(analyzer!=null) { analyzer.Activate(); return; }
        analyzer=new(capture){Owner=this};
        analyzer.Closed+=(_,_)=>analyzer=null;
        analyzer.Show();
    }
    public Registers Bank { get; }
    public Func<SerialOptions,ISerialLine> OpenSerial { get; }
    public bool IsClosing => closing;

    public MainWindow(Workspace workspace, Registers bank, Func<SerialOptions,ISerialLine> open)
        : this(workspace,bank,open,null,null) { }

    MainWindow(Workspace workspace, Registers bank, Func<SerialOptions,ISerialLine> open,Settings? project,string? path)
    {
        storage = workspace;
        Bank = bank;
        OpenSerial = open;
        Settings? saved = project;
        try
        {
            if (project == null && File.Exists(storage.Settings)) saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(storage.Settings));
        }
        catch (Exception ex) { Error("读取配置失败 · " + ex.Message); }
        light = saved?.Light ?? false;
        Palette();
        InitializeComponent();
        LoadPages(saved);
        SetProject(path);
        localWorkspace = project == null;
        SetTheme();
        initial = Snapshot();
        Loaded += (_,_) =>
        {
            try { if (project == null && File.Exists(storage.Layout)) Restore(File.ReadAllBytes(storage.Layout)); }
            catch (Exception ex) { Error("恢复布局失败 · " + ex.Message); Restore(initial); }
            Info("工作台就绪 · 先启动从站监听，再连接主站");
        };
        ShowLog(packets);
        timer.Tick += (_,_) => Flush();
        timer.Start();
        PreviewKeyDown += (_,e) =>
        {
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key==Key.S)
            { SaveProjectAs(this,e); e.Handled=true; return; }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.N) NewProject(this,e);
            else if (e.Key == Key.O) OpenProject(this,e);
            else if (e.Key == Key.S) SaveProject(this,e);
            else if (e.Key == Key.B) Activate("tree");
            else if (e.Key == Key.J) Activate("monitor");
            else if (e.Key == Key.C && Output.IsKeyboardFocusWithin) Copy(this,e);
            else return;
            e.Handled = true;
        };
        Closing += async (_,e) =>
        {
            if (closed) return;
            e.Cancel = true;
            if (closing) return;
            if (!localWorkspace && !CanLeave(false)) return;
            closing = true;
            timer.Stop();
            await Dispatcher.Yield();
            try
            {
                StudioFile.Write(storage.Settings,stream=>JsonSerializer.Serialize(stream,new Settings(light,Master.Options,Slave.Options,SavePages())));
                File.WriteAllBytes(storage.Layout,Snapshot());
            }
            catch (Exception ex) { Error(ex.Message); MessageBox.Show(this,ex.Message,"保存工作台失败"); }
            await Task.WhenAll(views.Values.Where(v=>v.Source == null).Select(v=>v.Stop()));
            closed = true;
            Close();
        };
    }

    byte[] Snapshot()
    {
        using var stream = new MemoryStream();
        new XmlLayoutSerializer(Dock).Serialize(stream);
        return stream.ToArray();
    }

    void Restore(byte[] bytes)
    {
        var contents = Dock.Layout.Descendents().OfType<LayoutContent>().ToDictionary(c=>c.ContentId,c=>c.Content);
        foreach (var (id,view) in views) contents[id] = view;
        var serializer = new XmlLayoutSerializer(Dock);
        serializer.LayoutSerializationCallback += (_,e) =>
        {
            if (contents.TryGetValue(e.Model.ContentId,out var content)) e.Content = content;
            else e.Cancel = true;
        };
        using var stream = new MemoryStream(bytes);
        serializer.Deserialize(stream);
        foreach (var view in views.Values) Attach(view,false);
    }

    void Activate(string id)
    {
        var item = Dock.Layout.Descendents().OfType<LayoutContent>().FirstOrDefault(c=>c.ContentId == id);
        if (item is LayoutAnchorable a && a.IsHidden) a.Show();
        if (item != null) item.IsActive = true;
    }

    void FocusPanel(object sender,RoutedEventArgs e) => Activate((string)((Button)sender).Tag);
    void Reset(object sender,RoutedEventArgs e) => Restore(initial);
    void Minimize(object sender,RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Maximize(object sender,RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Quit(object sender,RoutedEventArgs e) => Close();
    void Theme(object sender,RoutedEventArgs e) { light = !light; Palette(); SetTheme(); }
    void SetTheme() => Dock.Theme = light ? new Vs2013LightTheme() : new Vs2013DarkTheme();

    void Palette()
    {
        void Set(string key,string dark,string bright)
        {
            var color = (Color)ColorConverter.ConvertFromString(light ? bright : dark);
            if (Application.Current.Resources[key] is SolidColorBrush brush && !brush.IsFrozen)
                brush.Color = color;
            else Application.Current.Resources[key] = new SolidColorBrush(color);
        }
        Set("Ink","#E2E6EB","#232931");
        Set("Muted","#A0ABBA","#526171");
        Set("Base","#1C1F24","#FFFFFF");
        Set("Alternate","#20242A","#F7F9FC");
        Set("Rail","#15181C","#EAEEF3");
        Set("PanelBg","#24282E","#F2F4F8");
        Set("Rule","#343A43","#D7DEE8");
        Set("Field","#171A1F","#FFFFFF");
        Set("ControlBg","#323943","#E2E9F1");
        Set("Green","#51D8B1","#047255");
        Set("Blue","#79BEFF","#0062AE");
        Set("Red","#FF8989","#BB2935");
    }

    public void Trace(Packet packet,string label)
    {
        capture.Add(packet,label);
        if (packet.Tx) Interlocked.Increment(ref tx); else Interlocked.Increment(ref rx);
        incoming.Writer.TryWrite(($"[{label}] {packet.Line}",packet.Tx ? "Blue" : "Green"));
    }

    public void Info(string message)
    {
        storage.Journal.Append(new(DateTimeOffset.Now,"信息",JournalProject,message));
        storage.Log(message);
        incoming.Writer.TryWrite(($"{DateTime.Now:HH:mm:ss.fff}  {message}","Muted"));
    }

    public void Error(string message)
    {
        Interlocked.Increment(ref errors);
        storage.Journal.Append(new(DateTimeOffset.Now,"错误",JournalProject,message));
        storage.Log(message);
        incoming.Writer.TryWrite(($"{DateTime.Now:HH:mm:ss.fff}  {message}","Red"));
    }

    internal void RequestTimeout()=>capture.Timeout();

    void Flush()
    {
        RefreshNodes();
        if(storage.Journal.Failure is string failure)
        {
            JournalWarning.Text="  事件日志保存异常  ";
            JournalWarning.ToolTip=failure;
        }
        if (paused) return;
        bool updated = false;
        for (int i=0;i<250 && incoming.Reader.TryRead(out var item);i++)
        {
            var list = item.Color is "Blue" or "Green" ? packets : events;
            if (list == events)
            {
                Notice.Text = item.Text;
                Notice.ToolTip = item.Text;
                Notice.SetResourceReference(ForegroundProperty,item.Color);
            }
            list.Add(new(item.Text,(Brush)FindResource(item.Color)));
            if (list.Count>1500) list.RemoveAt(0);
            updated |= Output.ItemsSource == list;
        }
        if (updated && Output.Items.Count>0 && Output.SelectedIndex<0) Output.ScrollIntoView(Output.Items[^1]);
    }

    void ShowLog(ObservableCollection<Line> list)
    {
        Output.ItemsSource = list;
        PacketTab.SetResourceReference(BackgroundProperty,list==packets ? "ControlBg" : "Base");
        EventTab.SetResourceReference(BackgroundProperty,list==events ? "ControlBg" : "Base");
    }
    void Packets(object s,RoutedEventArgs e) => ShowLog(packets);
    void Events(object s,RoutedEventArgs e) => ShowLog(events);
    void Pause(object s,RoutedEventArgs e) { paused = !paused; PauseBtn.Content = paused ? "继续显示" : "暂停显示"; }
    void Clear(object s,RoutedEventArgs e) => ((ObservableCollection<Line>)Output.ItemsSource).Clear();
    void Copy(object s,RoutedEventArgs e)
    {
        if (Output.Items.Count == 0) return;
        var lines = Output.SelectedItems.Count>0 ? Output.SelectedItems.Cast<Line>() : Output.Items.Cast<Line>();
        try { Clipboard.SetText(string.Join(Environment.NewLine,lines.Select(l=>l.Text))); }
        catch (Exception ex) { Error("复制失败 · " + ex.Message); }
    }
}
