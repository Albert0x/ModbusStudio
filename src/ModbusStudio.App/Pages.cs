using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvalonDock.Layout;
using ModbusStudio.Core;

namespace ModbusStudio.App;

public partial class MainWindow
{
    record Page(string Id,string Label,bool Master,string? Parent,string[] Options,PointSpec[] Points);
    readonly Dictionary<string,StationView> views = [];
    readonly Dictionary<StationView,TextBlock> labels = [];

    Page[] SavePages() => views.Values.Select(v=>new Page(v.Id,v.Label,v.IsMaster,v.Source?.Id,
        v.Options,v.Points.Items.ToArray())).ToArray();

    void LoadPages(Settings? settings)
    {
        var pages = settings?.Pages ?? [];
        if (pages.Length == 0)
        {
            Register(new(),new("master","主站 1",true,null,settings?.Master ?? [],[]),null);
            if (settings?.Slave is {Length: >0} options)
                Register(new(),new("slave","从站 1",false,null,options,[]),null);
        }
        foreach (var page in pages.OrderBy(p=>p.Parent != null))
        {
            StationView? parent = null;
            if (views.ContainsKey(page.Id) || page.Parent != null &&
                (!views.TryGetValue(page.Parent,out parent) || !parent.IsMaster || parent.Source != null))
            {
                Error($"无法还原标签 {page.Label}，请检查连接配置。");
                continue;
            }
            Register(new(),page,parent);
        }
        hiddenTabs.UnionWith((settings?.ClosedTabs ?? []).Where(views.ContainsKey));
        // 旧工作区的固定双窗保留配置，升级后按需重新打开从站。
        if (settings is {ClosedTabs:null} && views.Count==2 && views.ContainsKey("master") && views.ContainsKey("slave"))
            hiddenTabs.Add("slave");
        foreach (var v in views.Values)
            if (!hiddenTabs.Contains(v.Id)) Attach(v,false);
        BuildNodes();
    }

    void Register(StationView view,Page page,StationView? parent)
    {
        view.Id = page.Id;
        view.Label = page.Label;
        view.Source = parent;
        foreach (var point in page.Points ?? [])
        {
            try { view.Points.Set(point); }
            catch (ArgumentException ex) { Error($"{page.Label} 点位 {point.Address} · {ex.Message}"); }
        }
        views.Add(view.Id,view);
        view.Setup(this,page.Master,page.Options);
    }

    LayoutDocument? Document(string id) =>
        Dock.Layout.Descendents().OfType<LayoutDocument>().FirstOrDefault(d=>d.ContentId == id);

    void Attach(StationView view,bool activate)
    {
        var doc = Document(view.Id);
        if (doc == null)
        {
            hiddenTabs.Remove(view.Id);
            var anchor = view.Source == null ? Dock.Layout.ActiveContent : Document(view.Source.Id);
            var pane = anchor?.Parent as LayoutDocumentPane ??
                Dock.Layout.Descendents().OfType<LayoutDocumentPane>().First();
            doc = new LayoutDocument { ContentId=view.Id,Content=view };
            pane.Children.Add(doc);
        }
        doc.Title = view.Label;
        doc.CanClose = true;
        if (activate) doc.IsActive = true;
    }

    readonly HashSet<string> hiddenTabs = [];

    void BeforeClose(object? sender,AvalonDock.DocumentClosingEventArgs e)
    {
        if (e.Document.Content is not StationView view) return;
        if (view.Occupied && !view.Online)
        {
            e.Cancel=true;
            Info("正在打开或释放连接，请稍后再关闭标签。");
        }
        else if (TasksFor(view).Any(t=>t.Occupied))
            e.Cancel=MessageBox.Show(this,"关闭主站将同时停止其轮询任务。继续吗？","关闭主站",
                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes;
    }

    async void AfterClose(object? sender,AvalonDock.DocumentClosedEventArgs e)
    {
        if (!views.TryGetValue(e.Document.ContentId,out var view)) return;
        hiddenTabs.Add(view.Id);
        if (view.Occupied) await view.Stop();
        if (hiddenTabs.Count==views.Count) Info("点击资源管理器中的名称重新打开标签，或新建主站、从站。");
    }

    void MergeTabs(object sender,RoutedEventArgs e)
    {
        var active=Dock.Layout.ActiveContent;
        var target=Dock.Layout.RootPanel.Descendents().OfType<LayoutDocumentPane>().FirstOrDefault();
        if (target==null) return;
        foreach (var doc in Dock.Layout.Descendents().OfType<LayoutDocument>().ToArray())
        {
            if (doc.Parent==target || doc.Parent is not LayoutDocumentPane previous) continue;
            previous.Children.Remove(doc);
            target.Children.Add(doc);
        }
        Dock.Layout.CollectGarbage();
        if (active is LayoutDocument) active.IsActive=true;
    }

    void ToggleTree(object sender,RoutedEventArgs e) => TogglePanel("tree");
    void ToggleMonitor(object sender,RoutedEventArgs e) => TogglePanel("monitor");
    void TogglePanel(string id)
    {
        var panel=Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(a=>a.ContentId==id);
        if (panel is {IsHidden:false}) panel.Hide();
        else Activate(id);
    }

    void AddMaster(object sender,RoutedEventArgs e) => AddPage(true);
    void AddSlave(object sender,RoutedEventArgs e) => AddPage(false);

    StationView AddPage(bool master,StationView? parent = null)
    {
        if (views.Count>=128)
        {
            MessageBox.Show(this,"单个项目最多 128 个标签。");
            return parent ?? views.Values.First();
        }
        string prefix = parent != null ? "任务" : master ? "主站" : "从站";
        int n = 1;
        while (views.Values.Any(v=>v.Label == $"{prefix} {n}")) n++;
        var view = new StationView();
        string id = master ? "master" : "slave";
        if (parent != null || views.ContainsKey(id)) id=Guid.NewGuid().ToString("N");
        Register(view,new(id,$"{prefix} {n}",master,parent?.Id,
            parent?.Options ?? [],[]),parent);
        Attach(view,true);
        BuildNodes();
        return view;
    }

    internal IEnumerable<StationView> TasksFor(StationView parent) => views.Values.Where(v=>v.Source == parent);
    internal bool PortBusy(StationView self) => views.Values.Any(v=>v != self && v.Source == null && v.IsRtu &&
        v.Occupied && string.Equals(v.Endpoint,self.Endpoint,StringComparison.OrdinalIgnoreCase));

    void BuildNodes()
    {
        Nodes.Children.Clear();
        labels.Clear();
        foreach (var root in views.Values.Where(v=>v.Source == null))
        {
            AddNode(root);
            foreach (var child in TasksFor(root)) AddNode(child);
        }
        RefreshNodes();
    }

    void AddNode(StationView view)
    {
        var panel = new DockPanel { Margin = new Thickness(view.Source == null ? 0 : 14,3,0,3) };
        Nodes.Children.Add(panel);
        var menu = new ContextMenu();
        void ActionItem(string name,Action action)
        {
            var item = new MenuItem {Header=name};
            item.Click += (_,_)=>action();
            menu.Items.Add(item);
        }
        if (view.IsMaster && view.Source == null) ActionItem("新增轮询任务",()=>AddPage(true,view));
        ActionItem("重命名",()=>Rename(view));
        if (views.Count>1) ActionItem("移除配置",()=>RemovePage(view));
        var more = new Button {Content="⋯",ToolTip="管理标签",Padding=new Thickness(6,4,6,4),Background=Brushes.Transparent};
        more.Click += (_,_)=>{menu.PlacementTarget=more; menu.IsOpen=true;};
        DockPanel.SetDock(more,System.Windows.Controls.Dock.Right);
        panel.Children.Add(more);
        if (view.IsMaster && view.Source == null)
        {
            var add = new Button {Content="＋",ToolTip="新增轮询任务，共享此连接",Padding=new Thickness(5),
                Background=Brushes.Transparent,Margin=new Thickness(0)};
            add.Click += (_,_)=>AddPage(true,view);
            DockPanel.SetDock(add,System.Windows.Controls.Dock.Right);
            panel.Children.Add(add);
        }
        var title = new TextBlock {Text=view.Label,TextTrimming=TextTrimming.CharacterEllipsis};
        var detail = new TextBlock {FontSize=11,Margin=new Thickness(0,4,0,0),TextTrimming=TextTrimming.CharacterEllipsis};
        labels.Add(view,detail);
        var button = new Button {Content=new StackPanel {Children={title,detail}},ContextMenu=menu,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,Background=Brushes.Transparent,
            Margin=new Thickness(0),Padding=new Thickness(6)};
        button.Click += (_,_)=>Activate(view.Id);
        panel.Children.Add(button);
    }

    void Rename(StationView view)
    {
        var name = new TextBox {Text=view.Label,MaxLength=24,Margin=new Thickness(0,0,0,10)};
        var save = new Button {Content="保存",IsDefault=true};
        var dialog = new Window {Owner=this,Title="重命名标签",Width=320,SizeToContent=SizeToContent.Height,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Background,Foreground=Foreground,
            Content=new StackPanel {Margin=new Thickness(16),Children={name,save}}};
        save.Click += (_,_)=>{
            var label = name.Text.Trim();
            if (label.Length == 0 || views.Values.Any(v=>v!=view && v.Label==label))
            { MessageBox.Show(dialog,"名称不能为空或重复。"); return; }
            view.Label = label;
            if (Document(view.Id) is { } tab) tab.Title=view.Label;
            BuildNodes();
            dialog.DialogResult=true;
        };
        dialog.ShowDialog();
    }

    void RemovePage(StationView view)
    {
        if (view.Occupied || TasksFor(view).Any())
        { MessageBox.Show(this,"请先停止此标签并移除其下的轮询任务。"); return; }
        if (MessageBox.Show(this,$"移除「{view.Label}」及其点位配置？","移除标签",MessageBoxButton.YesNo,
            MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Document(view.Id) is { } doc) doc.Close();
        Dock.Layout.CollectGarbage();
        hiddenTabs.Remove(view.Id);
        views.Remove(view.Id);
        BuildNodes();
    }

    void RefreshNodes()
    {
        foreach (var doc in Dock.Layout.Descendents().OfType<LayoutDocument>())
        {
            if (doc.Content is not StationView station) continue;
            var title=station.Online ? "●  "+station.Label : station.Label;
            if (doc.Title!=title) doc.Title=title;
        }
        int connected=0,running=0;
        foreach (var (view,text) in labels)
        {
            if (view.Online && view.Source == null) connected++;
            if (view.Running) running++;
            string state = view.Online ? view.IsMaster && !view.Running ? "Ⅱ" : "●" : "○";
            text.Text = view.Source == null ? $"{state}  {view.Endpoint}" :
                $"{state}  FC{view.ReadCode:D2} · {view.Start.Text} · {view.Period.Text} ms";
            text.ToolTip = $"{view.Label} · {view.Endpoint} · 站号 {view.Unit.Text} · {view.State.Text}";
            text.SetResourceReference(ForegroundProperty,view.Online ? "Green" : "Muted");
            view.RefreshSource();
        }
        Status.Text = $"在线连接  {connected}     │     轮询中  {running}     │     TX  {tx}     RX  {rx}     ERR  {errors}";
    }
}
