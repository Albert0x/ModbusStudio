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
        Register(Master,pages.FirstOrDefault(p=>p.Id=="master") ??
            new("master","主站 1",true,null,settings?.Master ?? [],[]),null);
        Register(Slave,pages.FirstOrDefault(p=>p.Id=="slave") ??
            new("slave","从站 1",false,null,settings?.Slave ?? [],[]),null);
        foreach (var page in pages.Where(p=>p.Id is not ("master" or "slave")).OrderBy(p=>p.Parent != null))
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
        foreach (var v in views.Values) Attach(v,false);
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
            var anchor = Document(view.Source?.Id ?? (view.IsMaster ? "master" : "slave"));
            var pane = anchor?.Parent as LayoutDocumentPane ??
                Dock.Layout.Descendents().OfType<LayoutDocumentPane>().First();
            doc = new LayoutDocument { ContentId=view.Id,Content=view };
            pane.Children.Add(doc);
        }
        doc.Title = view.Label;
        doc.CanClose = false;
        if (activate) doc.IsActive = true;
    }

    void AddMaster(object sender,RoutedEventArgs e) => AddPage(true);
    void AddSlave(object sender,RoutedEventArgs e) => AddPage(false);

    StationView AddPage(bool master,StationView? parent = null)
    {
        if (views.Count>=128)
        {
            MessageBox.Show(this,"单个项目最多 128 个标签。");
            return parent ?? (master ? Master : Slave);
        }
        string prefix = parent != null ? "任务" : master ? "主站" : "从站";
        int n = 1;
        while (views.Values.Any(v=>v.Label == $"{prefix} {n}")) n++;
        var view = new StationView();
        Register(view,new(Guid.NewGuid().ToString("N"),$"{prefix} {n}",master,parent?.Id,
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
        if (view != Master && view != Slave) ActionItem("关闭并移除标签",()=>RemovePage(view));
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
            Attach(view,false);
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
        if (Document(view.Id) is { Parent:LayoutDocumentPane pane } doc) pane.Children.Remove(doc);
        views.Remove(view.Id);
        BuildNodes();
    }

    void RefreshNodes()
    {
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
