#if DEBUG
using System.IO;
using ModbusStudio.Core;
using ModbusStudio.Communication;
using ModbusStudio.Infrastructure;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;

namespace ModbusStudio.App;

public partial class MainWindow
{
    StationView Master => views["master"];
    StationView Slave => views["slave"];
    Registers Bank => Slave.Bank;

    void Split(string id,bool right)
    {
        var item=Dock.GetLayoutItemFromModel(Document(id)!);
        var command=right ? item.NewVerticalTabGroupCommand : item.NewHorizontalTabGroupCommand;
        if (!command.CanExecute(null)) throw new InvalidOperationException("无法拆分标签");
        command.Execute(null);
    }

    static readonly Version NextVersion=new(UpdatePackage.Current.Major,UpdatePackage.Current.Minor,UpdatePackage.Current.Build+1);

    sealed class UpdateFeed : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if (request.RequestUri!.AbsoluteUri!=UpdatePackage.Releases+".atom")
                throw new InvalidOperationException("启动检查不应调用 API 或下载程序");
            var xml=$"""
                <feed xmlns="http://www.w3.org/2005/Atom"><entry>
                <link href="{UpdatePackage.Releases}/tag/v{NextVersion}"/>
                <content>SHA-256 &lt;code&gt;{new string('a',64)}&lt;/code&gt;</content>
                </entry></feed>
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(xml)});
        }
    }

    internal async void Smoke(object? sender, EventArgs e)
    {
        ContentRendered -= Smoke;
        try
        {
            static async Task WaitIdle(StationView view)
            {
                for (int i=0;i<160 && view.Online && !view.Once.IsEnabled;i++) await Task.Delay(25);
                if (!view.Online || !view.Once.IsEnabled) throw new InvalidOperationException($"{view.Label} 仍忙或已离线");
            }
            void Capture(string name)
            {
                var image = new RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,PixelFormats.Pbgra32);
                image.Render(this);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(storage.Folder,name+".png"));
                encoder.Save(file);
            }
            var meter=new ProgressBar {Height=12,Margin=new Thickness(0,15,0,14),IsIndeterminate=true};
            var message=new TextBlock {Foreground=Foreground,TextWrapping=TextWrapping.Wrap};
            DisplayDownload(meter,message,NextVersion,new(18*1048576,60*1048576,1));
            if (meter.IsIndeterminate || meter.Value!=30 || !message.Text.Contains("30%"))
                throw new InvalidOperationException("续传进度未按真实字节计算");
            var preview=new StackPanel {Width=430,Background=Background,Children={
                new StackPanel {Margin=new Thickness(20),Children={message,meter}}}};
            preview.Measure(new Size(430,200));
            preview.Arrange(new Rect(preview.DesiredSize));
            preview.UpdateLayout();
            var frame=new RenderTargetBitmap(430,(int)Math.Ceiling(preview.ActualHeight),96,96,PixelFormats.Pbgra32);
            frame.Render(preview);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(frame));
            using (var file=File.Create(Path.Combine(storage.Folder,"download.png"))) png.Save(file);
            if (views.Count>2 && Document("master")?.Parent==Document("slave")?.Parent)
                throw new InvalidOperationException("重启后未恢复分屏或未保持离线");
            if (!views.ContainsKey("slave"))
            {
                if (views.Count!=1 || !Master.IsVisible) throw new InvalidOperationException("默认单主站失败");
                Validate(new("project",1,SavePages()),"project");
                Capture("single");
                Dock.GetLayoutItemFromModel(Document("master")!).CloseCommand.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Restore(Snapshot());
                if (Document("master")!=null) throw new InvalidOperationException("空工作区恢复失败");
                Activate("master");
                TogglePanel("monitor");
                Restore(Snapshot());
                TogglePanel("monitor");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!Output.IsVisible) throw new InvalidOperationException("通信监控未恢复");
                AddPage(false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (Document("master")!.Parent!=Document("slave")!.Parent) throw new InvalidOperationException("未合并到同一组");
                Split("slave",false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (Master.Parameters.IsVisible || Slave.Parameters.IsVisible) throw new InvalidOperationException("短面板参数未折叠");
                Capture("vertical");
                MergeTabs(this,new());
                Dock.GetLayoutItemFromModel(Document("slave")!).CloseCommand.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Restore(Snapshot());
                if (Document("slave")!=null || !views.ContainsKey("slave")) throw new InvalidOperationException("关闭状态恢复失败");
                Activate("slave");
            }
            MergeTabs(this,new());
            Activate("master");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture("tabs");
            Activate("slave");
            Split("slave",true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture("horizontal");
            var splitLayout=Snapshot();
            hiddenTabs.Add("slave");
            Restore(splitLayout);
            if (Document("slave")!=null) throw new InvalidOperationException("旧双窗升级后从站未隐藏");
            Activate("slave");
            Restore(splitLayout);
            if (Document("slave")!.Parent==Document("master")!.Parent) throw new InvalidOperationException("分屏还原失败");
            using var probe = new TcpListener(IPAddress.Loopback,0);
            if (views.Count > 2 && (views.Count != 5 || views.Values.Any(v=>v.Online) ||
                TasksFor(Master).Single().Points.Items.Count()!=2 || TasksFor(Master).Single().Period.Text!="210"))
                throw new InvalidOperationException("任务或点位配置恢复失败");
            probe.Start();
            Activate("master");
            Activate("slave");
            Master.Mode.SelectedIndex = Slave.Mode.SelectedIndex = 0;
            Master.Function.SelectedIndex = Slave.Function.SelectedIndex = 2;
            Master.DataType.SelectedIndex = Slave.DataType.SelectedIndex = 0;
            Master.ByteOrder.SelectedIndex = Slave.ByteOrder.SelectedIndex = 0;
            Master.Factor.Text = Slave.Factor.Text = "1";
            Master.Period.Text = "1000";
            Master.Port.Text = Slave.Port.Text = ((IPEndPoint)probe.LocalEndpoint).Port.ToString();
            probe.Stop();
            Master.Host.Text = Slave.Host.Text = "127.0.0.1";
            light = false; Palette(); SetTheme();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Bank.Set(0,2205);
            await Slave.ToggleAsync();
            await Master.ToggleAsync();
            await Task.Delay(1300);
            if (!Master.Online || Slave.Clients != 1 || ((RegisterRow)Master.Table.Items[0]).Value != 2205)
                throw new InvalidOperationException($"闭环失败，在线 {Master.Online}，连接数 {Slave.Clients}，{Master.Hint.Text}");
            using (var http=new HttpClient(new UpdateFeed()))
            {
                VersionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!VersionPanel.IsVisible || RunPath.Text!=Environment.ProcessPath ||
                    !RunDetails.Text.Contains($"v{UpdatePackage.Current} ") || !RunDetails.Text.Contains("启动时间"))
                    throw new InvalidOperationException("程序版本或运行路径显示错误");
                Capture("version");
                VersionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (VersionPanel.IsVisible) throw new InvalidOperationException("版本信息未收起");
                long received=rx;
                await CheckInBackground(http,CancellationToken.None);
                await Task.Delay(1200);
                if (!Master.Running || rx<=received || !LaterButton.IsVisible || stagedUpdate!=null ||
                    !Equals(UpdateButton.Content,$"新版 v{NextVersion}")) throw new InvalidOperationException("更新提示影响轮询");
                Capture("update-notice");
                LaterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (LaterButton.IsVisible || !Master.Running || offeredUpdate!=null)
                    throw new InvalidOperationException("忽略更新失败");
            }
            // 避免测试驱动在定时轮询占用连接时直接调用编辑。
            Master.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitIdle(Master);
            await CheckTrends(WaitIdle);
            await CheckPackets(WaitIdle);
            // 仅在本机临时端口验证确认框和 FC06 回读。
            string entry = "2206";
            string? destination = null;
            bool invalidAccepted = false;
            var input = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            input.Tick += (_,_) =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "确认写入设备");
                if (dialog?.Content is not StackPanel form) return;
                input.Stop();
                var box = form.Children.OfType<TextBox>().Single();
                var confirm = (Button)form.Children.OfType<StackPanel>().Single().Children[0];
                box.Text = "1,,3";
                invalidAccepted |= confirm.IsEnabled;
                box.Text = entry;
                var address=form.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single();
                string original=address.Text;
                if (destination!=null && original!="0") invalidAccepted=true;
                foreach (string bad in new[]{"","-1","65536","0x10"})
                {
                    address.Text=bad;
                    invalidAccepted |= confirm.IsEnabled;
                }
                if (destination!=null && entry.Contains(','))
                {
                    address.Text="65535";
                    invalidAccepted |= confirm.IsEnabled;
                }
                address.Text=destination ?? original;
                if (!confirm.IsEnabled) { dialog.DialogResult=false; return; }
                if (entry.Contains(',') || destination!=null)
                {
                    form.UpdateLayout();
                    var pic = new RenderTargetBitmap((int)dialog.ActualWidth,(int)dialog.ActualHeight,96,96,PixelFormats.Pbgra32);
                    pic.Render(dialog);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(pic));
                    using var file = File.Create(Path.Combine(storage.Folder,destination==null ? "preview.png" : $"write-{destination}.png"));
                    encoder.Save(file);
                }
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            input.Start();
            await Master.EditSelected();
            input.Stop();
            if (Bank.Read(0,1)[0] != 2206) throw new InvalidOperationException("确认写入失败");
            await Task.Delay(350);
            destination="4000";
            entry="1";
            input.Start();
            await Master.EditSelected();
            input.Stop();
            if (Bank.Read(4000,1)[0]!=1 || Bank.Read(0,1)[0]!=2206 ||
                ((RegisterRow)Master.Table.Items[0]).Value!=2206 || !Master.Hint.Text.Contains("未核实"))
                throw new InvalidOperationException("FC06 读 0 写 4000 失败");
            destination="4010";
            entry="12, 34";
            input.Start();
            await Master.EditSelected(true);
            input.Stop();
            if (!Bank.Read(4010,2).SequenceEqual(new ushort[]{12,34}) || Bank.Read(0,1)[0]!=2206)
                throw new InvalidOperationException("FC10 独立地址写入失败");
            destination=null;
            entry = "2206, 2197, 2210, 123, 45";
            input.Start();
            await Master.EditSelected(true);
            input.Stop();
            await Task.Delay(300);
            if (Bank.Read(4,1)[0]!=45) throw new InvalidOperationException("FC10 写入失败");
            Capture("dark");
            Master.DataType.SelectedItem = Slave.DataType.SelectedItem = ModbusStudio.Core.RegisterType.Float32;
            Master.ByteOrder.SelectedItem = Slave.ByteOrder.SelectedItem = "CDAB";
            Master.Factor.Text = Slave.Factor.Text = "0.1";
            entry = "12.5, -2.5";
            input.Start();
            await Master.EditSelected(true);
            input.Stop();
            await Task.Delay(450);
            if (!Bank.Read(0,4).SequenceEqual(new ushort[]{0,0x42FA,0,0xC1C8}) ||
                ((RegisterRow)Master.Table.Items[1]).Engineering != "-2.5" ||
                ((RegisterRow)Slave.Table.Items[0]).Engineering != "12.5")
                throw new InvalidOperationException("浮点倍率回读失败");
            Capture("typed");
            void Press(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Press(Master.Locate);
            Master.AddressInput.Text="65536";
            Press(Master.Go);
            if (!Master.JumpBar.IsVisible) throw new InvalidOperationException("定位未拦截无效地址");
            Master.AddressInput.Text="3";
            Press(Master.Go);
            if (Master.JumpBar.IsVisible || Master.Table.SelectedItems.Count!=1 ||
                Master.Table.SelectedItem is not RegisterRow { Address: 2 })
                throw new InvalidOperationException("跨寄存器定位失败");
            Press(Master.Details);
            if (!Master.Parameters.IsVisible || Master.Fields.IsEnabled) throw new InvalidOperationException("在线参数未锁定");
            Press(Master.Details);
            Master.DataType.SelectedItem = Slave.DataType.SelectedItem = ModbusStudio.Core.RegisterType.UInt16;
            Master.Factor.Text = Slave.Factor.Text = "1";
            var other = views.Values.FirstOrDefault(v=>v.IsMaster && v.Source==null && v!=Master) ?? AddPage(true);
            var second = views.Values.FirstOrDefault(v=>!v.IsMaster && v!=Slave) ?? AddPage(false);
            var child = TasksFor(Master).FirstOrDefault() ?? AddPage(true,Master);
            using var another = new TcpListener(IPAddress.Loopback,0);
            another.Start();
            other.Port.Text = second.Port.Text = ((IPEndPoint)another.LocalEndpoint).Port.ToString();
            another.Stop();
            second.Bank.Set(0,741);
            other.Period.Text="320";
            child.Period.Text="210";
            child.Points.Reset(1,Area.Holding,0);
            Activate(child.Id);
            var configure = new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(250)};
            configure.Tick += (_,_) =>
            {
                var popup = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title=="点位格式");
                if (popup?.Content is not StackPanel panel) return;
                configure.Stop();
                var fields = (StackPanel)panel.Children[1];
                Control Field(int i) => (Control)((StackPanel)fields.Children[i]).Children[1];
                ((TextBox)Field(0)).Text="0";
                ((ComboBox)Field(1)).SelectedItem=RegisterType.Float32;
                ((ComboBox)Field(2)).SelectedItem="CDAB";
                ((TextBox)Field(3)).Text="0.1";
                var metadata=(StackPanel)panel.Children[2];
                ((TextBox)((StackPanel)metadata.Children[0]).Children[1]).Text="供水温度";
                ((TextBox)((StackPanel)metadata.Children[1]).Children[1]).Text="℃";
                ((TextBox)panel.Children[4]).Text="一次侧供水温度";
                var limits=(StackPanel)panel.Children[5];
                ((TextBox)((StackPanel)limits.Children[0]).Children[1]).Text="0";
                ((TextBox)((StackPanel)limits.Children[1]).Children[1]).Text="10";
                var ok = (Button)((StackPanel)panel.Children[8]).Children[0];
                ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (popup.IsVisible) popup.DialogResult=false;
            };
            configure.Start();
            child.PointButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            configure.Stop();
            child.Points.Set(new(1,Area.Holding,2,RegisterType.Int16,"AB","0.01","回水温度","℃","一次侧回水温度","-2","30"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await second.ToggleAsync();
            await other.ToggleAsync();
            await child.ToggleAsync();
            child.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Activate(child.Id);
            Activate("slave");
            await Task.Delay(350);
            entry = "12.5, -2.5, 999";
            input.Start();
            await child.EditSelected(true);
            input.Stop();
            if (!Bank.Read(0,4).SequenceEqual(new ushort[]{0,0x42FA,65286,999}) || second.Bank.Read(0,1)[0]!=741)
                throw new InvalidOperationException("混合格式写入或连接隔离失败");
            await CheckAlarms(child,WaitIdle);
            child.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Bank.Set(3,713);
            second.Bank.Set(0,742);
            for(int retry=0;retry<80 && (((RegisterRow)child.Table.Items[2]).Value!=713 ||
                ((RegisterRow)other.Table.Items[0]).Value!=742);retry++) await Task.Delay(50);
            if (!child.Running || Master.Running || !other.Running || Slave.Clients!=1 || second.Clients!=1 ||
                ((RegisterRow)child.Table.Items[2]).Value!=713 || ((RegisterRow)other.Table.Items[0]).Value!=742)
                throw new InvalidOperationException($"独立轮询失败，运行状态 {child.Running}/{Master.Running}/{other.Running}，连接数 {Slave.Clients}/{second.Clients}，读值 {((RegisterRow)child.Table.Items[2]).Value}/{((RegisterRow)other.Table.Items[0]).Value}");
            Restore(Snapshot());
            Activate(child.Id);
            Activate("slave");
            await Task.Delay(450);
            await WaitIdle(child);
            Capture("workspace");
            child.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitIdle(child);
            await child.ToggleAsync();
            if (ActiveAlarms.Count!=0 || child.Online || !Master.Online || Slave.Clients!=1)
                throw new InvalidOperationException("子任务停止影响主连接");
            var ended=await storage.Journal.Read(DateTime.Today,true,"监测结束");
            if(!ended.Rows.Any(x=>x.Category=="监测结束" && x.Point.Contains("供水温度")))
                throw new InvalidOperationException("停止未保留监测结束事件");
            var sample=child.ExportPoints();
            if (sample.Single(p=>p.Address==0).Name!="供水温度") throw new InvalidOperationException("点位编辑失败");
            foreach (var ext in new[]{"xlsx","csv"})
            {
                string sheet=Path.Combine(storage.Folder,"points."+ext);
                PointSheet.Write(sheet,sample);
                if (!PointSheet.Read(sheet).SequenceEqual(sample.OrderBy(p=>p.Key)))
                    throw new InvalidOperationException("点表往返失败");
            }
            var projectFile=Path.Combine(storage.Folder,"demo.mbproj");
            var templateFile=Path.Combine(storage.Folder,"device.mbdev");
            var pages=SavePages();
            foreach (var page in pages) page.Options[1]=page.Id==other.Id || page.Id==second.Id ? "1503" : "1502";
            WriteDocument(projectFile,new("project",1,pages));
            WriteDocument(templateFile,Device(Master));
            var opened=CreateWorkspace(ReadDocument(projectFile,"project"),projectFile);
            try
            {
                opened.Show();
                var restored=opened.TasksFor(opened.Master).Single();
                if (opened.views.Count!=5 || opened.views.Values.Any(v=>v.Online) ||
                    restored.Points.Items.Single(p=>p.Address==0) is not {UnitLabel:"℃",High:"10"})
                    throw new InvalidOperationException("项目加载失败");
                var clone=opened.AddDevice(ReadDocument(templateFile,"device"));
                if (clone.Host.Text!="127.0.0.1" || clone.Online || clone.Com.Text!="" ||
                    opened.TasksFor(clone).Single().Points.Items.Count()!=2)
                    throw new InvalidOperationException("设备模板加载失败");
                var accept=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(400)};
                accept.Tick+=(_,_)=>{
                    var popup=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.Title=="导入点表预览");
                    if (popup?.Content is not DockPanel content) return;
                    accept.Stop();
                    var image=new RenderTargetBitmap((int)popup.ActualWidth,(int)popup.ActualHeight,96,96,PixelFormats.Pbgra32);
                    image.Render(popup);
                    var encoder=new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var file=File.Create(Path.Combine(storage.Folder,"import.png"));
                    encoder.Save(file);
                    ((Button)((WrapPanel)content.Children[1]).Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                accept.Start();
                clone.ImportPoints(PointSheet.Read(Path.Combine(storage.Folder,"points.xlsx")));
                accept.Stop();
                if (clone.Points.Items.Count()!=sample.Length) throw new InvalidOperationException("点表合并失败");
            }
            finally { opened.timer.Stop(); opened.closed=true; opened.Close(); }
            await child.ToggleAsync();
            await other.Stop();
            await second.Stop();
            Master.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Restore(initial);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Split("slave",true);
            Activate("master");
            Activate("slave");
            Theme(this,new());
            Width = 1100; Height = 740;
            Bank.Set(0,123);
            for(int retry=0;retry<80 && ((RegisterRow)Master.Table.Items[0]).Value!=123;retry++) await Task.Delay(50);
            if (!Master.IsVisible || !Slave.IsVisible || ((RegisterRow)Master.Table.Items[0]).Value != 123)
                throw new InvalidOperationException("布局恢复后轮询失败");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture("light");
            if (Master.Parameters.IsVisible || Master.Table.ActualHeight<150 || Slave.Table.ActualHeight<150)
                throw new InvalidOperationException($"小窗口点表高度不足 {Master.Table.ActualHeight} / {Slave.Table.ActualHeight}");
            Width=980; Height=650;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture("compact");
            if (Master.Table.ActualHeight<100 || Slave.Table.ActualHeight<100)
                throw new InvalidOperationException("最小窗口点表不可用");
            void StationKey(Key key)
            {
                var args=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(Master)!,Environment.TickCount,key)
                    {RoutedEvent=Keyboard.PreviewKeyDownEvent};
                Master.Table.RaiseEvent(args);
                if (!args.Handled) throw new InvalidOperationException($"快捷键未处理 {key}");
            }
            StationKey(Key.F6);
            await WaitIdle(Master);
            if (Master.Running) throw new InvalidOperationException("F6 暂停失败");
            Bank.Set(0,456);
            StationKey(Key.F5);
            await WaitIdle(Master);
            if (((RegisterRow)Master.Table.Items[0]).Value!=456 || Master.Running)
                throw new InvalidOperationException("F5 暂停期间单次读取失败");
            await Master.Stop();
            if (child.Online) throw new InvalidOperationException("共享任务未随连接停止");
            await Slave.Stop();
            await CheckReconnect(child);
            Width = 1380; Height = 870;
            Theme(this,new());
            Master.Mode.SelectedIndex = Slave.Mode.SelectedIndex = 1;
            entry = "2206";
            Master.Com.Text = "COM71";
            Slave.Com.Text = "COM72";
            await Slave.ToggleAsync();
            await Master.ToggleAsync();
            Master.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitIdle(Master);
            input.Start();
            await Master.EditSelected();
            input.Stop();
            await Task.Delay(550);
            if (!Master.Online || !Slave.Online || ((RegisterRow)Master.Table.Items[0]).Value != 2206 ||
                ((RegisterRow)Slave.Table.Items[0]).Value != 2206) throw new InvalidOperationException("RTU 闭环失败");
            await child.ToggleAsync();
            if (!child.Running || ((RegisterRow)child.Table.Items[0]).Value!=2206)
                throw new InvalidOperationException("RTU 共享任务读取失败");
            await child.ToggleAsync();
            await WaitIdle(Master);
            Master.DataType.SelectedItem = ModbusStudio.Core.RegisterType.Int64;
            Master.ByteOrder.SelectedItem = "HGFEDCBA";
            Master.Factor.Text = "-0.01";
            entry = "92233720368547758.08";
            input.Start();
            await Master.EditSelected();
            input.Stop();
            if (!Bank.Read(0,4).SequenceEqual(new ushort[]{0,0,0,128}) ||
                ((RegisterRow)Master.Table.Items[0]).Engineering != entry ||
                ((RegisterRow)Master.Table.Items[2]).Engineering != "不完整")
                throw new InvalidOperationException("RTU Int64 回读失败");
            Master.DataType.SelectedIndex = 0;
            Master.ByteOrder.SelectedIndex = 0;
            Master.Factor.Text = "1";
            Slave.Function.SelectedIndex = Master.Function.SelectedIndex = 0;
            Master.Once.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitIdle(Master);
            await Task.Delay(600);
            entry = "1\r\n0\r\n1\r\n1\r\n0\r\n1\r\n0\r\n0\r\n1\r\n";
            input.Start();
            await Master.EditSelected(true);
            input.Stop();
            await Task.Delay(350);
            if (invalidAccepted || ((RegisterRow)Master.Table.Items[8]).Value != 1 ||
                ((RegisterRow)Slave.Table.Items[3]).Value != 1) throw new InvalidOperationException("FC0F 回读失败");
            Capture("rtu");
            Master.Function.SelectedIndex = 1;
            await Task.Delay(450);
            if (!Master.Online || Master.Batch.IsVisible || Master.Edit.IsVisible)
                throw new InvalidOperationException("只读保护失败");
            // 主站暂停期间由共享任务触发超时，模拟串口对端停止响应。
            await Slave.Stop();
            long timeouts=capture.Snapshot().Totals.Timeouts;
            long previousErrors=Interlocked.Read(ref errors);
            await child.ToggleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if(Master.Occupied || child.Occupied || capture.Snapshot().Totals.Timeouts!=timeouts+1 ||
                Interlocked.Read(ref errors)!=previousErrors+1 || !Master.Hint.Text.Contains("超时") ||
                Master.Table.Items.Cast<RegisterRow>().Any(r=>r.Value!=null))
                throw new InvalidOperationException("RTU 超时后未释放共享连接或残留旧值");
            Master.Function.SelectedIndex=Slave.Function.SelectedIndex=2;
            // 用模拟串口响应首次读取，再破坏子任务响应的 CRC。
            using(var peer=OpenSerial(new("COM72",9600,System.IO.Ports.Parity.None,System.IO.Ports.StopBits.One)))
            {
                async Task Respond(StationView view,bool corrupt)
                {
                    var read=view.ToggleAsync();
                    var frame=await Task.Run(()=>Enumerable.Range(0,8).Select(_=>checked((byte)peer.Read(2000))).ToArray());
                    if(frame[1]!=3 || RtuFrame.Crc(frame)!=0) throw new InvalidOperationException("预期 RTU 读取请求");
                    var reply=RtuFrame.Encode(frame[0],Bank.Respond(frame[1..^2]));
                    if(corrupt) reply[^1]^=1;
                    peer.Send(reply);
                    await read;
                }
                await Respond(Master,false);
                Press(Master.Poll);
                await Respond(child,true);
                if(Master.Occupied || child.Occupied || !Master.Hint.Text.Contains("CRC") ||
                    Interlocked.Read(ref errors)!=previousErrors+2 || capture.Snapshot().Totals.Timeouts!=timeouts+1)
                    throw new InvalidOperationException("共享任务 CRC 故障处理失败");
            }
            Bank.Set(0,9876);
            await Slave.ToggleAsync();
            await Master.ToggleAsync();
            await child.ToggleAsync();
            if(!Master.Running || !child.Running || ((RegisterRow)Master.Table.Items[0]).Value!=9876 ||
                ((RegisterRow)child.Table.Items[0]).Value!=9876)
                throw new InvalidOperationException("RTU 重连未读到新值");
            Dock.GetLayoutItemFromModel(Document(child.Id)!).CloseCommand.Execute(null);
            await Task.Delay(250);
            if (child.Online || !Master.Online || Document(child.Id)!=null)
                throw new InvalidOperationException("关闭子任务影响主站或未停止任务");
            Activate(child.Id);
            if (child.Online || Document(child.Id)?.Content!=child) throw new InvalidOperationException("重新打开任务失败");
            File.WriteAllText(Path.Combine(storage.Folder,"result.txt"),"OK");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(storage.Folder,"result.txt"),ex.ToString()); }
        finally { Close(); }
    }

    async Task CheckReconnect(StationView child)
    {
        static void Offline(StationView view)
        {
            if(view.Online || view.Edit.IsEnabled || view.CustomButton.IsEnabled ||
                view.Table.Items.Cast<RegisterRow>().Any(r=>r.Value!=null || r.Engineering!="—" || r.Raw!="—" || r.Hex!="—"))
                throw new InvalidOperationException($"{view.Label} 离线后仍保留读数或写入入口");
        }
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        Master.Port.Text=((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        using var limit=new CancellationTokenSource(12000);
        var ct=limit.Token;
        async Task Answer(NetworkStream wire,Func<Task>? beforeReply=null)
        {
            byte[] request=new byte[12];
            await wire.ReadExactlyAsync(request,ct);
            if(request[7]!=3) throw new InvalidOperationException("重连测试收到非读取请求");
            if(beforeReply!=null) await beforeReply();
            var pdu=Bank.Respond(request[7..]);
            request[5]=(byte)(1+pdu.Length);
            await wire.WriteAsync(request[..7].Concat(pdu).ToArray(),ct);
        }
        async Task<TcpClient> Connect()
        {
            var opening=Master.ToggleAsync();
            var peer=await listener.AcceptTcpClientAsync(ct);
            await Answer(peer.GetStream());
            await opening;
            Master.Poll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return peer;
        }
        using(var peer=await Connect())
        {
            var reading=child.ToggleAsync();
            await Answer(peer.GetStream(),child.Stop);
            await reading;
            Offline(child);
            Master.Once.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Answer(peer.GetStream());
            while(Master.Online && !Master.Once.IsEnabled) await Task.Delay(10,ct);
            if(!Master.Online) throw new InvalidOperationException("停止子任务破坏共享连接");
        }
        Master.Once.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while(Master.Occupied) await Task.Delay(10,ct);
        Offline(Master);
        Bank.Set(0,4321);
        using var reopened=await Connect();
        if(!Master.Online || ((RegisterRow)Master.Table.Items[0]).Value!=4321 || !Master.CustomButton.IsEnabled)
            throw new InvalidOperationException("断线重连未刷新数据或发送入口");
        await Master.Stop();
        Master.Port.Text=Slave.Port.Text;
    }

    async Task CheckPackets(Func<StationView,Task> idle)
    {
        void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Picture(Window view,string name)
        {
            view.UpdateLayout();
            var image=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render(view);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.Combine(storage.Folder,name+".png"));
            encoder.Save(file);
        }
        bool invalidAccepted=false;
        var input=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(200)};
        input.Tick+=(_,_)=>{
            var dialog=OwnedWindows.OfType<Window>().FirstOrDefault(w=>w.Title=="自定义报文发送");
            if(dialog?.Content is not StackPanel panel) return;
            input.Stop();
            var text=panel.Children.OfType<TextBox>().Last();
            var ok=((StackPanel)panel.Children[^1]).Children.OfType<Button>().First();
            text.Text="06 00";
            invalidAccepted=ok.IsEnabled;
            text.Text="03 00 00 00 02";
            Picture(dialog,"custom");
            if(ok.IsEnabled) Click(ok); else dialog.DialogResult=false;
        };
        input.Start();
        Click(Master.CustomButton);
        input.Stop();
        await idle(Master);
        if(invalidAccepted || !Master.Hint.Text.Contains("RX 03 04"))
            throw new InvalidOperationException("自定义报文校验或响应失败 · "+Master.Hint.Text);
        Click(AnalyzeButton);
        var window=analyzer!;
        await Task.Delay(350);
        window.Function.Text="03";
        window.Unit.Text="1";
        window.Direction.SelectedIndex=2;
        window.Protocol.SelectedIndex=1;
        window.Keyword.Text="主站";
        Click(window.ApplyButton);
        Click(window.Freeze);
        var rows=window.Frames.Items.Cast<FrameInfo>().ToArray();
        if(rows.Length==0 || rows.Any(f=>f.Code!="03" || f.Direction!="RX" || f.Unit!=1 || f.Protocol!="TCP" || f.Elapsed==null)
            || !window.Detail.Text.Contains("数量 2")) throw new InvalidOperationException("报文筛选或详情失败");
        Click(Master.Once);
        await idle(Master);
        window.RefreshCapture();
        if(window.Frames.Items.Count!=rows.Length) throw new InvalidOperationException("暂停显示失败");
        await Task.Delay(200);
        Picture(window,"packets");
        foreach(var ext in new[]{"xlsx","csv"}) FrameWindow.Write(Path.Combine(storage.Folder,"packets."+ext),rows);
        Click(window.Freeze);
        if(window.Frames.Items.Count!=rows.Length+1) throw new InvalidOperationException("报文恢复失败");
        window.Close();
    }

    async Task CheckAlarms(StationView child,Func<StationView,Task> idle)
    {
        void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(AlarmButton);
        var window=alarmWindow!;
        void CaptureAlarm(string name)
        {
            window.UpdateLayout();
            var image=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render(window);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.Combine(storage.Folder,name+".png"));
            encoder.Save(file);
        }
        var high=ActiveAlarms.Single(a=>a.Value=="12.5" && a.Direction=="高报");
        var low=ActiveAlarms.Single(a=>a.Value=="-2.5" && a.Direction=="低报");
        window.Grid.SelectedItem=high;
        Click(window.Confirm);
        if(high.Category!="已确认" || low.Category!="待确认" || window.Confirm.IsEnabled)
            throw new InvalidOperationException("单条报警确认失败");
        await Task.Delay(250);
        CaptureAlarm("alarms");
        Bank.Set(2,0);
        Click(child.Once);
        await idle(child);
        if(ActiveAlarms.Single()!=high) throw new InvalidOperationException("低报未恢复");
        Click(window.HistoryTab);
        for(int i=0;i<80 && window.Grid.ItemsSource==null;i++) await Task.Delay(40);
        var log=window.Grid.Items.Cast<JournalEntry>().ToArray();
        if(log.Count(a=>a.Incident==high.Id)!=2 || !log.Any(a=>a.Incident==low.Id && a.Category=="恢复"))
            throw new InvalidOperationException("报警历史不一致");
        CaptureAlarm("alarm-history");
        Click(window.LogTab);
        for(int i=0;i<80 && window.Grid.ItemsSource==null;i++) await Task.Delay(40);
        if(!window.Grid.Items.Cast<JournalEntry>().Any(a=>a.Category=="信息"))
            throw new InvalidOperationException("事件日志未加载");
        CaptureAlarm("event-log");
        window.Close();
    }

    async Task CheckTrends(Func<StationView,Task> idle)
    {
        void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void SnapshotTrend(TrendWindow window,string name)
        {
            window.UpdateLayout();
            var image=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render(window);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.Combine(storage.Folder,name+".png"));
            encoder.Save(file);
        }
        Master.Table.SelectedIndex=0;
        Master.Table.SelectedItems.Add(Master.Table.Items[1]);
        Click(Master.TrendButton);
        var live=OwnedWindows.OfType<TrendWindow>().Single();
        string path=Path.Combine(storage.Folder,$"trend-{Guid.NewGuid():N}.mbhist");
        live.StartRecording(path);
        for(int i=0;i<48;i++)
        {
            Bank.Set(0,(ushort)(2205+Math.Round(35*Math.Sin(i*0.22))));
            Bank.Set(1,(ushort)(2170+Math.Round(28*Math.Cos(i*0.23))));
            Click(Master.Once);
            await idle(Master);
            await Task.Delay(55);
        }
        await Task.Delay(140);
        if(!live.ExportButton.IsEnabled) throw new InvalidOperationException("缓存不可导出");
        SnapshotTrend(live,"live");
        live.Close();
        var history=History.Load(path);
        if(history.Samples.Length!=48 || !history.Samples[0].Values.SequenceEqual(new[]{"2205","2198"}))
            throw new InvalidOperationException("历史采集校验失败");
        history.Export(Path.Combine(storage.Folder,"history.csv"));
        history.Export(Path.Combine(storage.Folder,"history.xlsx"));
        var replay=new TrendWindow(history.Header,Error,history){Owner=this};
        replay.Show();
        replay.Seek.Value=33;
        if(replay.Stamp.Text!=history.Samples[33].Time.ToString("yyyy-MM-dd  HH:mm:ss.fff zzz"))
            throw new InvalidOperationException("回放定位失败");
        SnapshotTrend(replay,"replay");
        replay.Speed.SelectedIndex=4;
        Click(replay.PlayButton);
        for(int i=0;i<60 && replay.Seek.Value<47;i++) await Task.Delay(50);
        if(replay.Seek.Value!=47 || !Equals(replay.PlayButton.Content,"播放"))
            throw new InvalidOperationException("倍速回放失败");
        replay.Close();
        Master.Table.SelectedItems.Clear();
        Master.Table.SelectedIndex=0;
        Bank.Set(0,2205);
        Bank.Set(1,0);
    }
}
#endif
