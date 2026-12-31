using System.Diagnostics;
using System.Net;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ModbusStudio.Communication;
using ModbusStudio.Core;

namespace ModbusStudio.App;

public partial class RegisterRow(PointSlot slot) : ObservableObject
{
    public ushort Address => slot.Address;
    public PointSlot Slot => slot;
    public string Description => $"{(slot.Custom ? "◆ " : "")}{slot.Format.Type} {slot.Format.Order} ×{slot.Format.Factor}";
    [ObservableProperty] private ushort? value;
    [ObservableProperty] private string hex = "—";
    [ObservableProperty] private string raw = "—";
    [ObservableProperty] private string engineering = "—";
    [ObservableProperty] private string alarmText = "";
    [ObservableProperty] private bool alarmActive;
}

public partial class StationView : UserControl
{
    readonly DispatcherTimer timer = new();
    RegisterRow[] rows = [];
    RangeSpec range;
    ushort[]? latest;
    readonly ValueFormat bitFormat = new();
    ValueFormat format = new();
    internal string Id { get; set; } = "";
    internal string Label { get; set; } = "";
    internal StationView? Source { get; set; }
    internal PointMap Points { get; private set; } = new();
    internal bool IsMaster => master;
    internal bool Occupied => Online || busy || stopping;
    internal bool InvalidScale => ReadCode>=3 && !validFactor;
    internal bool Running => master && ready && Online && !paused;
    internal Registers Bank { get; private set; } = null!;
    readonly SemaphoreSlim gate = new(1);
    volatile string? requestLabel;
    bool ready;
    internal void RefreshSource()
    {
        if (Source == null) return;
        SourceLabel.Text = $"{Source.Label} · {Source.Endpoint}";
        Toggle.IsEnabled = !stopping && !busy && (Online || Source.ready);
    }
    bool validFactor = true;
    public int ReadCode => Function.SelectedIndex + 1;
    Area CurrentArea => (Area)ReadCode;
    string WriteCode(bool multiple,RegisterRow row) => range.Bits ? multiple ? "0F" : "05" : multiple || row.Slot.Count > 1 ? "10" : "06";
    bool master, busy, paused, stopping;
    MainWindow owner = null!;
    TcpSlave? server;
    RtuSlave? rtu;
    public bool IsRtu => Source?.IsRtu ?? Mode.SelectedIndex == 1;
    public string Endpoint => Source != null ? Source.Endpoint : IsRtu ? Com.Text.Trim().ToUpperInvariant() : $"{Host.Text.Trim()}:{Port.Text}";
    SerialOptions SerialConfig()
    {
        if (!int.TryParse(Baud.Text,out int rate)) throw new ArgumentException("请输入有效的波特率。");
        var parity = Check.SelectedIndex switch { 1 => Parity.Even, 2 => Parity.Odd, _ => Parity.None };
        return new(Endpoint,rate,parity,StopBitsBox.SelectedIndex == 0 ? StopBits.One : StopBits.Two);
    }

    void RefreshPorts(object? sender,RoutedEventArgs? e)
    {
        var text = Com.Text;
        var names = SerialPort.GetPortNames().OrderBy(n=>n.Length).ThenBy(n=>n).ToArray();
        Com.ItemsSource = names;
        Com.Text = text;
        if (sender != null) Hint.Text = names.Length == 0 ? "未检测到串口，可手动输入 COM 号" : string.Join("  ",names);
    }

    void ModeChanged()
    {
        if (Source != null)
        {
            Mode.Visibility = HostBox.Visibility = PortBox.Visibility = SerialFields.Visibility = Visibility.Collapsed;
            SourceLabel.Visibility = Visibility.Visible;
            RefreshSource();
            Hint.Text = "先连接所属主站，再启动此任务。";
            return;
        }
        HostBox.Visibility = PortBox.Visibility = IsRtu ? Visibility.Collapsed : Visibility.Visible;
        SerialFields.Visibility = IsRtu ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = IsRtu ? "8 位数据 · 站号 1–247 · 主从站请使用不同的串口"
            : master ? "连接后自动轮询，双击行可写入" : "默认仅监听本机，双击行可修改";
    }
    IMaster? client;
    CancellationTokenSource? session;
    public int Clients => server?.Clients ?? 0;
    public bool Online => session != null || server != null || rtu != null;
    public string[] Options => [Host.Text,Port.Text,Unit.Text,Start.Text,Count.Text,Period.Text,
        IsRtu ? "RTU" : "TCP",Com.Text,Baud.Text,Check.Text,StopBitsBox.Text,ReadCode.ToString(),
        format.Type.ToString(),format.Order,format.Factor];

    public StationView()
    {
        InitializeComponent();
        Table.Columns[5].DisplayIndex=1;
        Table.Columns[6].DisplayIndex=3;
        Table.Columns[8].DisplayIndex=4;
        Table.FrozenColumnCount=1;
        SizeChanged += (_,_) =>
        {
            Tools.MaxHeight = Math.Max(88,ActualHeight - 155);
            TypeLabel.Visibility = Narrow ? Visibility.Collapsed : Visibility.Visible;
            UpdateParameters();
            UpdateSummary();
        };
        PreviewKeyDown += StationKey;
    }

    void MoreActions(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        var menu=button.ContextMenu;
        menu.PlacementTarget=button;
        menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen=true;
    }

    bool Narrow => ActualWidth < 400;
    bool showParameters;
    void ShowParameters(object sender,RoutedEventArgs e)
    {
        showParameters=!showParameters;
        UpdateParameters();
    }

    void UpdateParameters()
    {
        bool compact=ActualHeight is >0 and <340;
        if (!Online && !compact) showParameters=false;
        ConnectionBar.Visibility=Online || compact ? Visibility.Visible : Visibility.Collapsed;
        Parameters.Visibility=(!Online && !compact) || showParameters ? Visibility.Visible : Visibility.Collapsed;
        Details.Content=showParameters ? "收起 ▴" : "参数 ▾";
        if (!Online)
        {
            ConnectionText.Text=$"{(IsRtu ? "RTU" : "TCP")}  {Endpoint}  ·  站 {Unit.Text}";
            return;
        }
        string protocol=IsRtu ? "RTU" : "TCP";
        string target=$"{protocol}  {Endpoint}  ·  站 {range.Unit}" + (master ? $"  ·  {Period.Text} ms" : "");
        ConnectionText.Text=Narrow ? target : $"{target}  ·  {range.Start}–{range.Start+range.Count-1}";
    }

    void ShowAddress(object sender,RoutedEventArgs e)
    {
        JumpBar.Visibility=Visibility.Visible;
        AddressHint.Text=rows.Length==0 ? "暂无点位" : $"{range.Start}–{range.Start+range.Count-1}";
        AddressInput.Text=(Table.SelectedItem as RegisterRow)?.Address.ToString() ?? "";
        AddressInput.Focus();
        AddressInput.SelectAll();
    }

    void CloseAddress(object sender,RoutedEventArgs e)
    {
        JumpBar.Visibility=Visibility.Collapsed;
        Table.Focus();
    }

    void GoAddress(object sender,RoutedEventArgs e)
    {
        var match=ushort.TryParse(AddressInput.Text,out var address)
            ? Array.Find(rows,r=>address>=r.Address && address<r.Address+r.Slot.Count) : null;
        if (match==null)
        {
            AddressHint.Text="地址不在当前点表";
            AddressInput.Focus();
            AddressInput.SelectAll();
            return;
        }
        Table.SelectedItems.Clear();
        Table.SelectedItem=match;
        Table.CurrentCell=new DataGridCellInfo(match,Table.Columns[0]);
        Table.ScrollIntoView(match);
        CloseAddress(sender,e);
    }

    async void StationKey(object sender,KeyEventArgs e)
    {
        if (e.Key==Key.G && Keyboard.Modifiers==ModifierKeys.Control)
        {
            e.Handled=true;
            ShowAddress(sender,e);
            return;
        }
        if (Keyboard.Modifiers!=ModifierKeys.None) return;
        if (JumpBar.IsKeyboardFocusWithin && e.Key==Key.Escape) CloseAddress(sender,e);
        else if (AddressInput.IsKeyboardFocused && e.Key==Key.Enter) GoAddress(sender,e);
        else if (master && e.Key is Key.F5 or Key.F6)
        {
            e.Handled=true;
            if (e.IsRepeat || !ready || stopping) return;
            if (e.Key==Key.F6) TogglePolling();
            else if (Once.IsEnabled) await Execute(false);
            return;
        }
        else return;
        e.Handled=true;
    }

    void TogglePolling() { paused=!paused; Update(); }

    public void Setup(MainWindow window, bool isMaster, string[]? options)
    {
        owner = window;
        master = isMaster;
        if (!master) Bank = new Registers();
        RefreshPorts(null,null);
        Baud.ItemsSource = new string[]{"1200","2400","4800","9600","19200","38400","57600","115200"};
        Check.ItemsSource = new string[]{"无 N","偶 E","奇 O"};
        StopBitsBox.ItemsSource = new string[]{"1","2"};
        Baud.Text = "9600";
        Check.SelectedIndex = StopBitsBox.SelectedIndex = 0;
        if (options is {Length: >=11})
        {
            Mode.SelectedIndex = options[6] == "RTU" ? 1 : 0;
            Com.Text = options[7];
            Baud.Text = options[8];
            if (Check.Items.Contains(options[9])) Check.SelectedItem = options[9];
            StopBitsBox.SelectedIndex = options[10] == "2" ? 1 : 0;
        }
        Mode.SelectionChanged += (_,_) => ModeChanged();
        if (options is {Length: >=6})
            (Host.Text, Port.Text, Unit.Text, Start.Text, Count.Text, Period.Text) =
                (options[0],options[1],options[2],options[3],options[4],options[5]);
        if (!master) PeriodBox.Visibility = Poll.Visibility = Once.Visibility = Visibility.Collapsed;
        Function.ItemsSource = new string[]{"01  线圈","02  离散输入","03  保持寄存器","04  输入寄存器"};
        Function.SelectedIndex = options is {Length: >=12} && int.TryParse(options[11],out var code)
            && code is >=1 and <=4 ? code-1 : 2;
        Function.SelectionChanged += async (_,_) =>
        {
            if (Online && ReadCode != (int)range.Area)
            {
                if (ReadCode >= 3 && range.Count > 125)
                {
                    Function.SelectedIndex = (int)range.Area-1;
                    Hint.Text = "寄存器最多读取 125 个，请先停止并调小数量。";
                    return;
                }
                Prepare();
                if (master && !paused) await Execute(false);
            }
            else if (!Online)
            {
                try { Prepare(); }
                catch (ArgumentException ex) { Hint.Text = ex.Message; }
            }
            Update();
        };
        DataType.ItemsSource = Enum.GetValues<RegisterType>();
        DataType.SelectedItem = options is {Length: >=15} && Enum.TryParse<RegisterType>(options[12],out var type)
            && Enum.IsDefined(type) ? type : RegisterType.UInt16;
        ByteOrder.ItemsSource = ValueFormat.Orders((RegisterType)DataType.SelectedItem);
        ByteOrder.SelectedIndex = options is {Length: >=15} && ByteOrder.Items.Contains(options[13])
            ? ByteOrder.Items.IndexOf(options[13]) : 0;
        Factor.Text = options is {Length: >=15} ? options[14] : "1";
        ChangeFormat();
        DataType.SelectionChanged += (_,_) =>
        {
            int previous = ByteOrder.SelectedIndex;
            ByteOrder.ItemsSource = ValueFormat.Orders((RegisterType)DataType.SelectedItem);
            ByteOrder.SelectedIndex = previous >= 0 && previous < ByteOrder.Items.Count ? previous : 0;
        };
        ByteOrder.SelectionChanged += (_,_) => ChangeFormat();
        Factor.TextChanged += (_,_) => ChangeFormat();
        Table.SelectionChanged += (_,_) => UpdateEditTitle();
        Batch.Click += async (_,_) => await EditSelected(true);
        ModeChanged();
        Toggle.Click += async (_,_) => await ToggleAsync();
        Poll.Click += (_,_) => TogglePolling();
        Once.Click += async (_,_) => await Execute(false);
        Edit.Click += async (_,_) => await EditSelected();
        Table.MouseDoubleClick += async (_,e) =>
        {
            if (ItemsControl.ContainerFromElement(Table, e.OriginalSource as DependencyObject) is DataGridRow)
                await EditSelected();
        };
        timer.Tick += async (_,_) =>
        {
            if (master) { if (!paused) await Execute(false); }
            else RefreshLocal();
        };
        try { Prepare(); }
        catch (Exception ex) { Hint.Text = ex.Message; }
        Update();
    }

    void Prepare()
    {
        if (!byte.TryParse(Unit.Text,out var unit) || !ushort.TryParse(Start.Text,out var start)
            || !ushort.TryParse(Count.Text,out var count)) throw new ArgumentException("请核对站号、地址和数量。");
        var next = new RangeSpec(unit,start,count,CurrentArea);
        next.Validate();
        range = next;
        latest = null;
        Rebuild();
        if (!master) RefreshLocal();
    }

    void ChangeFormat()
    {
        if (ByteOrder.SelectedItem is not string order) return;
        try
        {
            format = new ValueFormat((RegisterType)DataType.SelectedItem,order,Factor.Text.Trim());
            validFactor = true;
        }
        catch (ArgumentException)
        {
            format = new ValueFormat((RegisterType)DataType.SelectedItem,order,format.Factor);
            validFactor = false;
        }
        if (rows.Length == 0 || range.Bits) return;
        var address = (Table.SelectedItem as RegisterRow)?.Address;
        Rebuild();
        if (address != null)
        {
            Table.SelectedIndex = Array.FindLastIndex(rows,r=>r.Address<=address.Value);
            Table.ScrollIntoView(Table.SelectedItem);
        }
        Update();
    }

    void Rebuild()
    {
        EndTrend("点表或格式已更改");
        rows = Points.Layout(range,range.Bits ? bitFormat : format).Select(s=>new RegisterRow(s)).ToArray();
        BindAlarms();
        Table.Columns[4].Visibility = !range.Bits && rows.Any(r=>r.Slot.Custom) ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[5].Visibility = rows.Any(r=>!string.IsNullOrEmpty(r.Slot.Point?.Name)) ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[6].Visibility = rows.Any(r=>!string.IsNullOrEmpty(r.Slot.Point?.UnitLabel)) ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[7].Visibility = rows.Any(r=>!string.IsNullOrEmpty(r.Slot.Point?.Description)) ? Visibility.Visible : Visibility.Collapsed;
        Table.ItemsSource = rows;
        Table.SelectedIndex = 0;
        if (latest != null) Apply(latest);
    }

    void RefreshLocal()
    {
        Apply(Bank.Read(range.Start,range.Count,range.Area));
        if(Online) EvaluateAlarms();
        CaptureTrend();
    }

    void Apply(ushort[] data)
    {
        latest = data;
        foreach (var row in rows)
        {
            int offset = row.Address-range.Start;
            row.Value = data[offset];
            if (range.Bits) { row.Engineering = data[offset].ToString(); continue; }
            var words = data.AsSpan(offset,row.Slot.Count);
            row.Hex = HexWords(words);
            row.Raw = row.Slot.Format.Decode(words,false);
            row.Engineering = validFactor ? row.Slot.Format.Decode(words) : "倍率无效";
        }
    }

    static string HexWords(ReadOnlySpan<ushort> words) =>
        string.Join(" ",words.ToArray().Select(word=>$"0x{word:X4}"));

    void Trace(Packet packet) => owner.Trace(packet,requestLabel ?? Label);
    void Info(string message) => owner.Info($"[{Label}] {message}");
    void Error(string message) => owner.Error($"[{Label}] {message}");
    void UpdateEditTitle()
    {
        Edit.Content = !master ? "修改数值" : ReadCode <= 2 ? "单写 05" :
            Table.SelectedItem is RegisterRow row && row.Slot.Count > 1 ? "单写 10" : "单写 06";
    }

    void Update()
    {
        UpdateParameters();
        Mode.IsEnabled = SerialFields.IsEnabled = Fields.IsEnabled = !Online && !busy && !stopping;
        Toggle.Content = master ? Online ? "断开" : "▶  连接" : Online ? "停止监听" : "▶  启动监听";
        Toggle.IsEnabled = !stopping && (!busy || (master && Online));
        Poll.Content = paused ? "继续轮询" : "暂停轮询";
        Poll.IsEnabled = Online && !stopping;
        Once.IsEnabled = Online && !busy;
        CustomButton.Visibility=master?Visibility.Visible:Visibility.Collapsed;
        CustomButton.IsEnabled=ready && Online && !busy && !stopping;
        Function.IsEnabled = !busy && !stopping;
        bool bits = CurrentArea is Area.Coils or Area.Discrete;
        bool readOnly = master && CurrentArea is Area.Discrete or Area.Input;
        Edit.Visibility = Batch.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        Edit.IsEnabled = Batch.IsEnabled = Online && !busy && !stopping && (bits || validFactor);
        Formats.Visibility = bits ? Visibility.Collapsed : Visibility.Visible;
        Formats.IsEnabled = !busy && !stopping;
        PointButton.IsEnabled = !busy && !stopping;
        UpdateEditTitle();
        if (Source != null) Toggle.Content = Online ? "停止任务" : "启动任务";
        RefreshSource();
        Batch.Content = master ? bits ? "批量写 0F" : "批量写 10" : "批量修改";
        UpdateSummary();
        Table.Columns[1].Header = bits ? "状态" : "工程值";
        bool wide = !bits && rows.Any(r=>r.Slot.Format.Width == 4);
        bool single = !bits && rows.All(r=>r.Slot.Format.Width==1);
        Table.Columns[0].MinWidth = 72;
        Table.Columns[1].MinWidth = wide ? 210 : single && rows.All(r=>r.Slot.Format.Factor=="1") ? 84 : 118;
        Table.Columns[2].MinWidth = wide ? 210 : single ? 70 : 102;
        Table.Columns[3].MinWidth = wide ? 226 : single ? 76 : 134;
        Table.Columns[3].Header = single ? "HEX" : "寄存器 HEX";
        Table.Columns[2].Visibility = Table.Columns[3].Visibility = bits ? Visibility.Collapsed : Visibility.Visible;
        State.Text = Online ? master ? paused ? "●  已暂停" : "●  已连接" : "●  监听中" : "○  离线";
        State.SetResourceReference(ForegroundProperty, Online ? master && paused ? "Blue" : "Green" : "Muted");
    }

    void UpdateSummary()
    {
        bool bits=ReadCode<=2;
        Summary.Text = !bits && !validFactor ? "倍率须为非零数" :
            master && CurrentArea is Area.Discrete or Area.Input ? "只读" :
            Narrow ? "" : bits ? "0 / 1" : Table.Columns[4].Visibility == Visibility.Visible ? "混合格式" : $"{format.Width} 寄存器 / 值";
    }

    public async Task ToggleAsync()
    {
        if (stopping) return;
        if (Online) { await Stop(); return; }
        if (busy) return;
        try
        {
            Prepare();
            if (IsRtu) RtuFrame.ValidateUnit(range.Unit);
            if (Source != null && !Source.ready) throw new ArgumentException("请先连接所属主站。");
            if (Source == null && IsRtu && owner.PortBusy(this))
                throw new ArgumentException("串口已占用，请在同一主站下新增轮询任务。");
            int port = IsRtu || Source != null ? 0 : ushort.Parse(Port.Text);
            if (!IsRtu && Source == null && port == 0) throw new ArgumentException("端口须为 1–65535");
            if (master)
            {
                int period = int.Parse(Period.Text);
                if (period is < 50 or > 3600000) throw new ArgumentException("轮询周期须为 50–3600000 ms");
                timer.Interval = TimeSpan.FromMilliseconds(period);
                session = new();
                paused = false;
                client = Source?.client;
                await Execute(Source == null);
                ready = Online;
            }
            else if (IsRtu)
            {
                var config = SerialConfig();
                busy = true;
                Update();
                try
                {
                    var line = await Task.Run(() => owner.OpenSerial(config));
                    if (owner.IsClosing) { line.Dispose(); return; }
                    rtu = new(line,config,range.Unit,Bank,Trace,Error);
                    _ = MonitorSlave(rtu);
                    timer.Interval = TimeSpan.FromMilliseconds(150);
                    Hint.Text = $"监听 {Endpoint} · {config.Baud} · 站号 {range.Unit}";
                    Info(Hint.Text);
                }
                finally { busy = false; Update(); }
            }
            else
            {
                var ip = IPAddress.Parse(Host.Text);
                if (!IPAddress.IsLoopback(ip) && MessageBox.Show(owner,
                    $"监听 {ip}:{port} 将允许可达客户端读写模拟寄存器，是否继续？","开放监听",
                    MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes) return;
                server = new(Bank,Trace,Info);
                server.Start(ip,port,range.Unit);
                timer.Interval = TimeSpan.FromMilliseconds(150);
                Hint.Text = $"监听 {ip}:{port}   ·   站号 {range.Unit}";
                Info(Hint.Text);
            }
            if (Online) timer.Start();
        }
        catch (Exception ex) { await Fail(ex); }
        Update();
    }

    async Task MonitorSlave(RtuSlave active)
    {
        try { await active.Completion; }
        catch (Exception ex)
        {
            if (rtu == active) await Fail(ex);
        }
    }

    Task? pendingStop;
    public Task Stop() => stopping ? pendingStop ?? Task.CompletedTask : pendingStop = StopSession();

    async Task StopSession()
    {
        stopping = true;
        Update();
        try { await Release(); }
        catch (Exception ex) { Error($"释放 {Endpoint} 失败 · {ex.Message}"); }
        finally { stopping = false; Update(); }
    }

    async Task Release()
    {
        timer.Stop();
        EndTrend("连接已停止");
        EndAlarms();
        ready = false;
        if (master)
        {
            latest = null;
            foreach (var row in rows)
            {
                row.Value = null;
                row.Engineering = row.Raw = row.Hex = "—";
            }
        }
        if (Source == null && master)
            foreach (var task in owner.TasksFor(this).Where(t=>t.Online).ToArray()) await task.Stop();
        session?.Cancel();
        session?.Dispose();
        session = null;
        var previous = Source == null ? client : null;
        client = null;
        if (previous is RtuMaster) await Task.Run(previous.Dispose);
        else previous?.Dispose();
        if (rtu != null)
        {
            var active = rtu;
            rtu = null;
            busy = true;
            Update();
            try { await active.DisposeAsync(); }
            catch (Exception ex) { Info("串口已停止 · " + ex.Message); }
            finally { busy = false; }
        }
        if (server != null)
        {
            var old = server;
            server = null;
            busy = true;
            Update();
            await old.DisposeAsync();
            busy = false;
        }
        Hint.Text = Source != null ? "任务已停止" : master ? "主站已断开" : "监听已停止";
        Info(Hint.Text);
        Update();
    }

    async Task Fail(Exception ex, bool writePending = false, bool opening = false)
    {
        if (Online) await Stop();
        Hint.Text = ex switch
        {
            OperationCanceledException when opening => "连接超时（3 秒），请检查设备地址和端口。",
            OperationCanceledException => "请求超时（3 秒），连接已关闭",
            UnauthorizedAccessException when IsRtu => $"{Endpoint} 被占用或无权访问，请检查其他程序及主从站端口。",
            _ => ex.Message
        };
        if (writePending) Hint.Text = "写入结果未核实，请先回读再决定是否重发。 " + Hint.Text;
        Error((master ? "主站 · " : "从站 · ") + Hint.Text);
    }

    async Task Execute(bool connect, RegisterRow? edit = null, bool multiple = false,CustomMessage? custom=null)
    {
        if (busy || session == null) return;
        busy = true;
        Update();
        var current = session;
        var root = Source ?? this;
        var connection = root.session;
        bool acquired = false;
        bool requestStarted = false;
        bool writePending = false;
        try
        {
            await root.gate.WaitAsync(current.Token);
            acquired = true;
            if (session != current) return;
            root.requestLabel = custom==null ? Label : $"{Label} · 自定义";
            if (connect)
            {
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
                opening.CancelAfter(3000);
                State.Text = "连接中…";
                if (IsRtu)
                {
                    var config = SerialConfig();
                    var line = await Task.Run(() => owner.OpenSerial(config),opening.Token);
                    if (session != current || opening.IsCancellationRequested)
                    {
                        await Task.Run(line.Dispose);
                        opening.Token.ThrowIfCancellationRequested();
                        return;
                    }
                    client = new RtuMaster(line,config,Trace);
                }
                else
                {
                    var tcp = new TcpMaster(Trace);
                    client = tcp;
                    await tcp.Connect(Host.Text.Trim(),int.Parse(Port.Text),opening.Token);
                }
                Info($"主站连接 {Endpoint}");
            }
            if (client == null || session != current || connection == null || root.session != connection) return;
            requestStarted = true;
            // 子任务停止可取消排队，但已发出的请求要在共享连接中收完响应。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            timeout.CancelAfter(3000);
            if(custom!=null)
            {
                writePending = custom.Pdu[0] > 4;
                var reply=await client.Custom(custom.Unit,custom.Pdu,timeout.Token);
                if(session!=current) return;
                var result=PduInfo.Decode(reply,false,custom.Pdu);
                Hint.Text=$"自定义 FC{result.Function:X2} · {result.Summary} · RX {PduInfo.Hex(reply)}";
                if(result.ExceptionCode!=null) Error(Hint.Text);
                else Info($"自定义发送 · {Endpoint} · 站号 {custom.Unit} · FC{result.Function:X2} {result.Name} · 响应 {reply.Length} 字节");
                return;
            }
            ushort[]? written = null;
            ushort writeStart = 0;
            if (edit != null)
            {
                var currentData = await client.Read(range,timeout.Token);
                if (session != current) return;
                Apply(currentData);
                timeout.CancelAfter(Timeout.Infinite);
                // 等待用户确认时，允许同一连接的其他任务继续轮询。
                root.requestLabel = null;
                root.gate.Release();
                acquired = false;
                if (Prompt(edit,multiple,currentData) is not { } request || session != current) return;
                (writeStart,written) = request;
                await root.gate.WaitAsync(current.Token);
                acquired = true;
                if (session != current) return;
                root.requestLabel = Label;
                timeout.CancelAfter(3000);
                var target = range with {Start=writeStart,Count=(ushort)written.Length};
                writePending = true;
                await client.WriteValues(target,written,multiple || edit.Slot.Count > 1,timeout.Token);
                if (session != current) return;
                timeout.CancelAfter(3000);
                Info($"FC{WriteCode(multiple,edit)} 已响应 · 写入地址 {writeStart} · {written.Length} 项");
            }
            var watch = Stopwatch.StartNew();
            var actual = await client.Read(range,timeout.Token);
            if (session != current) return;
            Apply(actual);
            EvaluateAlarms();
            CaptureTrend();
            Hint.Text = $"FC{ReadCode:D2}  最近读取  {DateTime.Now:HH:mm:ss.fff}    ·    {range.Count} 项 · {watch.Elapsed.TotalMilliseconds:F1} ms";
            if (edit != null && written != null)
            {
                int offset = writeStart-range.Start;
                if (offset < 0 || offset+written.Length > actual.Length)
                {
                    Hint.Text = $"写入地址 {writeStart} 已响应 · 仍读取 {range.Start}–{range.Start+range.Count-1} · 未核实写入值";
                    Info(Hint.Text);
                }
                else if (!actual.AsSpan(offset,written.Length).SequenceEqual(written))
                {
                    Hint.Text = "回读值与写入值不一致，请检查设备。";
                    Error(Hint.Text);
                }
                else Info($"FC{WriteCode(multiple,edit)} 地址 {writeStart} 回读一致 · {written.Length} 项");
            }
        }
        catch (Exception ex)
        {
            bool failedConnection = root.client is RtuMaster { Faulted:true } ||
                ex is System.IO.IOException or System.Net.Sockets.SocketException
                or OperationCanceledException or ObjectDisposedException;
            if (requestStarted && ex is (OperationCanceledException or TimeoutException) && connection?.IsCancellationRequested == false)
                owner.RequestTimeout();
            if (session == current)
            {
                await Fail(ex,writePending,connect && !requestStarted);
                if (Source != null && failedConnection && root.session == connection)
                {
                    // 子任务已经记录了错误，主站只同步原因，避免同一故障重复计数。
                    await root.Stop();
                    root.Hint.Text=$"{Label} · {Hint.Text}";
                }
            }
            else if (requestStarted && Source != null && root.session == connection && failedConnection)
                await root.Fail(ex,writePending);
        }
        finally
        {
            if (acquired) { root.requestLabel = null; root.gate.Release(); }
            busy = false;
            Update();
        }
    }

    internal async Task EditSelected(bool multiple = false)
    {
        if (!Online || busy || stopping || (master && !range.Writable)) return;
        if (!range.Bits && !validFactor) { Hint.Text = "请修正倍率。"; return; }
        var selected = Table.SelectedItems.Cast<RegisterRow>().OrderBy(r=>r.Address).ToArray();
        if (selected.Length == 0) { Hint.Text = "请先选择起始行。"; return; }
        var first = selected[0];
        if (selected.Any(r=>!r.Slot.Complete))
        {
            Hint.Text = "寄存器不足，不能写入，请调整范围或默认类型。";
            return;
        }
        int count = selected.Sum(r=>r.Slot.Count);
        if (selected.Length > 1 && (!multiple || selected[^1].Address+selected[^1].Slot.Count-first.Address != count))
        {
            Hint.Text = "单写请选择一行，批量写请选择连续行。";
            return;
        }
        if (master && count > range.MaxWrite)
        {
            Hint.Text = $"本次最多写入 {range.MaxWrite} 个地址，请缩小选择范围。";
            return;
        }
        if (master)
        {
            Table.IsEnabled = false;
            try { await Execute(false,first,multiple); }
            finally { Table.IsEnabled = true; }
        }
        else
        {
            var before = Bank.Read(range.Start,range.Count,range.Area);
            if (Prompt(first,multiple,before) is not { } change || !Online) return;
            Bank.SetValues(range.Area,first.Address,change.Values);
            RefreshLocal();
            Info($"本地修改 · {Function.SelectedItem} · 地址 {first.Address} · {change.Values.Length} 项");
        }
    }

    (ushort Start,ushort[] Values)? Prompt(RegisterRow row,bool multiple,ushort[] before)
    {
        int index = row.Address-range.Start;
        int selected = Table.SelectedItems.Count;
        int limitAddress = row.Address + (master ? range.MaxWrite : range.Count);
        var targets = rows.SkipWhile(r=>r.Address < row.Address)
            .TakeWhile(r=>r.Slot.Complete && r.Address+r.Slot.Count <= limitAddress).ToArray();
        int max = targets.Length;
        string Old(int i) => targets[i].Slot.Format.Decode(before.AsSpan(targets[i].Address-range.Start,targets[i].Slot.Count));
        bool fixedSize = !multiple || selected > 1;
        string limit = fixedSize ? $"请填写 {selected} 项" : $"可填写 1–{max} 项";
        var box = new TextBox { Text = string.Join(", ",Enumerable.Range(0,selected).Select(Old)),
            AcceptsReturn=multiple, AcceptsTab=multiple, TextWrapping=TextWrapping.Wrap,
            Height=multiple ? 100 : 32, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            Margin = new Thickness(0,12,0,10) };
        var ok = new Button { Content = master ? $"确认写入 FC{WriteCode(multiple,row)}" : "保存修改",
            Background = Brushes.RoyalBlue, Foreground = Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(22) };
        string kind = range.Bits ? "0 或 1" : multiple ? "按各行格式反算" : row.Description;
        panel.Children.Add(new TextBlock { Text = $"{Label} · {Endpoint}   ·   站号 {range.Unit}   ·   {Function.SelectedItem}\n\n{(master ? "读取地址" : "起始地址")} {row.Address}   ·   {limit}   ·   {kind}" });
        var address = new TextBox { Text=row.Address.ToString(),Width=100,Margin=new Thickness(10,0,12,0) };
        if (master)
        {
            panel.Children.Add(new DockPanel { Margin=new Thickness(0,14,0,0),Children={
                new TextBlock {Text="写入地址"},address,
                new TextBlock {Text="十进制 0–65535，仅本次生效，不改变轮询地址。"} }});
            panel.Children.Add(new TextBlock { Text=multiple ? "写入值（按选中行格式）" : "写入值",Margin=new Thickness(0,12,0,-6) });
        }
        panel.Children.Add(box);
        var buttons = new StackPanel { Orientation=Orientation.Horizontal, Children={ok,new Button { Content="取消",IsCancel=true }} };
        var status = new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8) };
        var preview = new ListBox { Height=multiple ? 155 : 36,Background=Background,Foreground=Foreground,
            BorderThickness=new Thickness(0),Margin=new Thickness(0,0,0,12),FontFamily=new FontFamily("Consolas,Microsoft YaHei UI") };
        if (multiple) panel.Children.Add(new TextBlock { Text="按地址递增，支持逗号、空格或粘贴一列数据。",Margin=new Thickness(0,0,0,10) });
        panel.Children.Add(status);
        panel.Children.Add(preview);
        panel.Children.Add(buttons);
        var dialog = new Window { Owner=Window.GetWindow(this), Title=master ? "确认写入设备" : "修改模拟数据",
            WindowStartupLocation=WindowStartupLocation.CenterOwner, ResizeMode=ResizeMode.NoResize,
            Background=Background, Foreground=Foreground, Content=panel, Width=620, SizeToContent=SizeToContent.Height };
        (ushort Start,ushort[] Values)? result = null;
        void Validate()
        {
            result = null;
            ok.IsEnabled = false;
            preview.ItemsSource = null;
            if (!ushort.TryParse(address.Text.Trim(),System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out var start))
            {
                status.Text = "写入地址须为 0–65535 的十进制整数。";
                return;
            }
            var fields = box.Text.TrimEnd('\r','\n').Replace("\r\n","\n").Split([',','，','\t','\n','\r'])
                .SelectMany(part=>part.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries).DefaultIfEmpty("")).ToArray();
            if (fields.Length > max || fixedSize && fields.Length != selected)
            {
                status.Text = limit + "，请检查数量。";
                return;
            }
            var values = new ushort[targets[fields.Length-1].Address + targets[fields.Length-1].Slot.Count - row.Address];
            int end = start+values.Length-1;
            if (end > ushort.MaxValue)
            {
                status.Text = "写入结束地址超过 65535，请减小起始地址或写入数量。";
                return;
            }
            bool redirected = start != row.Address;
            var lines = new string[fields.Length];
            for (int i=0;i<fields.Length;i++)
            {
                var target = targets[i];
                var codec = target.Slot.Format;
                int offset = target.Address-row.Address;
                var words = values.AsSpan(offset,codec.Width);
                string old = Old(i);
                if (fields[i] == old && double.TryParse(old,System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,out var original) && double.IsFinite(original))
                    before.AsSpan(index+offset,codec.Width).CopyTo(words);
                else if (!codec.TryEncode(fields[i],words) || range.Bits && words[0] > 1)
                {
                    status.Text = range.Bits ? $"第 {i+1} 项须为 0 或 1。" : $"第 {i+1} 项无效，请检查范围、倍率及整数精度。";
                    return;
                }
                var point = target.Slot.Point;
                string source = redirected ? $"读 {target.Address:D5} → 写 {start+offset:D5}" : $"{target.Address:D5}";
                string previous = redirected ? "" : $"{old}  →  ";
                lines[i] = $"{source}  {point?.Name}  {previous}{codec.Decode(words)} {point?.UnitLabel}" +
                    (range.Bits ? "" : $"    {target.Description}    {HexWords(words)}");
            }
            string span = values.Length==1 ? $"{start}" : $"{start}–{end}";
            status.Text = redirected
                ? $"写入地址 {span}   ·   共 {fields.Length} 项   ·   按读取行格式写入，未预读目标值"
                : $"地址 {span}   ·   共 {fields.Length} 项   ·   当前值 → 新值";
            if (master) ok.Content=$"确认写入 FC{WriteCode(multiple,row)} · 地址 {span}";
            preview.ItemsSource = lines;
            result = (start,values);
            ok.IsEnabled = true;
        }
        address.TextChanged += (_,_) => Validate();
        box.TextChanged += (_,_) => Validate();
        Validate();
        ok.Click += (_,_) => { if (result != null) dialog.DialogResult = true; };
        dialog.Loaded += (_,_) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? result : null;
    }
}
