using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

public partial class AlarmWindow : Window
{
    readonly MainWindow main;
    readonly EventJournal journal;
    Button tab;
    int request;

    internal AlarmWindow(MainWindow main,EventJournal journal)
    {
        InitializeComponent();
        this.main=main;
        this.journal=journal;
        Owner=main;
        Day.SelectedDate=DateTime.Today;
        tab=Current;
        Choose(Current,new RoutedEventArgs());
        RefreshCounts();
    }

    internal void RefreshCounts()
    {
        int pending=main.ActiveAlarms.Count(a=>a.Category=="待确认");
        Counts.Text=$"当前 {main.ActiveAlarms.Count}     待确认 {pending}";
        Counts.SetResourceReference(ForegroundProperty,pending>0?"Red":"Muted");
        UpdateSelection();
    }

    void Column(string title,string path,double width)
    {
        var style=new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
        if(path=="Category")
        {
            foreach(var (label,color) in new[]{("待确认","Red"),("触发","Red"),("错误","Red"),
                ("已确认","Blue"),("确认","Blue"),("恢复","Green")})
                style.Triggers.Add(new DataTrigger{Binding=new Binding(path),Value=label,
                    Setters={new Setter(TextBlock.ForegroundProperty,new DynamicResourceExtension(color))}});
            style.Triggers.Add(new DataTrigger{Binding=new Binding("IsSelected"){
                RelativeSource=new RelativeSource(RelativeSourceMode.FindAncestor,typeof(DataGridRow),1)},Value=true,
                Setters={new Setter(TextBlock.ForegroundProperty,System.Windows.Media.Brushes.White)}});
        }
        Grid.Columns.Add(new DataGridTextColumn {Header=title,Binding=new Binding(path),ElementStyle=style,
            MinWidth=width,Width=path is "Message" or "Source"?new DataGridLength(1,DataGridLengthUnitType.Star):new DataGridLength(width)});
    }

    void Choose(object sender,RoutedEventArgs e)
    {
        request++;
        tab=(Button)sender;
        foreach(var button in new[]{Current,HistoryTab,LogTab})
        {
            button.SetResourceReference(BackgroundProperty,button==tab?"ControlBg":"Base");
            button.SetResourceReference(ForegroundProperty,button==tab?"Blue":"Muted");
        }
        bool live=tab==Current;
        Actions.Visibility=live?Visibility.Visible:Visibility.Collapsed;
        Filters.Visibility=live?Visibility.Collapsed:Visibility.Visible;
        Grid.ItemsSource=null;
        Grid.Columns.Clear();
        if(!live) Column("事件时间","Timestamp",188);
        Column(live?"状态":"事件","Category",94);
        if(tab!=LogTab)
        {
            if(live) Column("触发时间","StartTime",156);
            Column("方向","Direction",66);
            Column("点位 · 单位","Point",154);
            Column(live?"当前值":"事件值","Value",100);
            Column("限值","Limit",90);
            if(live) Column("触发值","Initial",90);
            else Column("确认人","Operator",95);
            Column("连接 · 站号 · 数据区","Source",285);
        }
        if(live)
        {
            Grid.ItemsSource=main.ActiveAlarms;
            Summary.Text="显示当前工作台的越限点位。暂停轮询时保留最后读数，断开后记为监测结束。";
            UpdateSelection();
        }
        else
        {
            Column("详情","Message",380);
            Column("项目","Project",220);
            if(tab==HistoryTab) Column("报警编号","Incident",300);
            Reload(this,e);
        }
    }

    void Selection(object sender,SelectionChangedEventArgs e)=>UpdateSelection();
    void UpdateSelection()=>Confirm.IsEnabled=Grid.SelectedItems.OfType<ActiveAlarm>().Any(a=>a.Category=="待确认");
    void Acknowledge(object sender,RoutedEventArgs e)
    {
        foreach(var alarm in Grid.SelectedItems.OfType<ActiveAlarm>().ToArray()) alarm.Acknowledge();
        UpdateSelection();
    }

    void SearchKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter) Reload(sender,e);
    }

    async void Reload(object sender,RoutedEventArgs e)
    {
        int id=++request;
        Grid.ItemsSource=null;
        if(Day.SelectedDate is not {} date) { Summary.Text="请选择查询日期。"; return; }
        Summary.Text="正在读取本机记录…";
        try
        {
            var page=await journal.Read(date,tab==HistoryTab,Search.Text.Trim());
            if(id!=request) return;
            Grid.ItemsSource=page.Rows;
            Summary.Text=$"{date:yyyy-MM-dd}   ·   符合 {page.Matches:N0} 条，显示最新 {page.Rows.Length:N0} 条   ·   {DateTime.Now:HH:mm:ss} 查询"+
                (page.Damaged>0?$"   ·   已跳过 {page.Damaged} 行损坏记录":"");
        }
        catch(Exception ex) { if(id==request) Summary.Text="事件查询失败 · "+ex.Message; }
    }
}
