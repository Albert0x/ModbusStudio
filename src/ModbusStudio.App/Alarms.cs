using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using ModbusStudio.Core;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

internal partial class ActiveAlarm(AlarmMonitor monitor,AlarmChange raised,string source,string point) : ObservableObject
{
    public Guid Id=>raised.Id;
    public string StartTime=>raised.Started.ToString("MM-dd HH:mm:ss.fff");
    public string Source=>source;
    public string Point=>point;
    public string Direction=>raised.State==AlarmState.High ? "高报" : "低报";
    public string Limit=>raised.Threshold;
    public string Initial=>raised.Value;
    [ObservableProperty] private string value=raised.Value;
    [ObservableProperty] private string category="待确认";
    public bool Acknowledge()=>monitor.Acknowledge(Id);
}

public partial class StationView
{
    readonly Dictionary<PointSpec,AlarmMonitor> monitors=[];
    readonly List<(RegisterRow Row,AlarmMonitor Monitor)> alarmRows=[];

    void BindAlarms()
    {
        alarmRows.Clear();
        var retained=new HashSet<PointSpec>();
        foreach(var row in rows)
        {
            if(row.Slot.Point is not {} point || point.Low==null && point.High==null) continue;
            if(!row.Slot.Complete) { row.AlarmText="不完整 · 未监测"; continue; }
            if(!monitors.TryGetValue(point,out var monitor))
            {
                monitor=new AlarmMonitor(point);
                monitor.Changed+=change=>{
                    owner.AlarmChanged(monitor,change,$"{Label} · {Endpoint} · 站{point.Unit} FC{(int)point.Area:D2}");
                    if(change.Action==AlarmAction.Acknowledged) UpdateAlarmRows();
                };
                monitors.Add(point,monitor);
            }
            retained.Add(point);
            alarmRows.Add((row,monitor));
        }
        foreach(var point in monitors.Keys.Where(p=>!retained.Contains(p)).ToArray())
        {
            monitors[point].End("监测范围或点位配置已更改");
            monitors.Remove(point);
        }
        Table.Columns[8].Visibility=rows.Any(r=>r.Slot.Point?.Low!=null || r.Slot.Point?.High!=null)
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateAlarmRows();
    }

    void UpdateAlarmRows()
    {
        foreach(var (row,monitor) in alarmRows)
        {
            var point=monitor.Point;
            var active=monitor.Active;
            row.AlarmActive=active!=null;
            string state=active==null ? monitor.LastValue=="—" ? "待采样" : "正常"
                : (active.State==AlarmState.High ? "高报" : "低报")+(active.Confirmed?" · 已确认":" · 待确认");
            if(monitor.State==AlarmState.Invalid) state=active==null ? "无效值" : state+" · 无效值";
            row.AlarmText=$"{state}   {point.Low??"—"} / {point.High??"—"}";
        }
    }

    void EvaluateAlarms()
    {
        foreach(var (row,monitor) in alarmRows)
        {
            monitor.Observe(row.Engineering);
            if(monitor.Active!=null) owner.UpdateReading(monitor.Active.Id,row.Engineering);
        }
        UpdateAlarmRows();
    }

    void EndAlarms()
    {
        foreach(var (row,monitor) in alarmRows)
        {
            monitor.End("连接或任务已停止");
            row.AlarmActive=false;
            row.AlarmText=$"已停止   {monitor.Point.Low??"—"} / {monitor.Point.High??"—"}";
        }
        monitors.Clear();
        alarmRows.Clear();
    }
}

public partial class MainWindow
{
    internal readonly ObservableCollection<ActiveAlarm> ActiveAlarms=[];
    readonly Dictionary<Guid,ActiveAlarm> incidents=[];
    AlarmWindow? alarmWindow;
    string JournalProject=>projectPath??"本地工作区";

    internal void UpdateReading(Guid id,string value)
    {
        if(incidents.TryGetValue(id,out var alarm)) alarm.Value=value;
    }

    internal void AlarmChanged(AlarmMonitor monitor,AlarmChange change,string source)
    {
        var point=monitor.Point;
        string name=$"{point.Address:D5}  {point.Name} {point.UnitLabel}".TrimEnd();
        string direction=change.State==AlarmState.High?"高报":"低报";
        string category=change.Action switch {
            AlarmAction.Raised=>"触发",AlarmAction.Acknowledged=>"确认",
            AlarmAction.Recovered=>"恢复",_=>"监测结束"};
        string actor=change.Action==AlarmAction.Acknowledged?Environment.UserName:"";
        if(change.Action==AlarmAction.Raised)
        {
            var alarm=new ActiveAlarm(monitor,change,source,name);
            incidents.Add(change.Id,alarm);
            ActiveAlarms.Insert(0,alarm);
        }
        else if(change.Action==AlarmAction.Acknowledged) incidents[change.Id].Category="已确认";
        else if(incidents.Remove(change.Id,out var ended)) ActiveAlarms.Remove(ended);

        int pending=ActiveAlarms.Count(a=>a.Category=="待确认");
        AlarmButton.Content=ActiveAlarms.Count==0?"报警与事件":$"报警与事件 {ActiveAlarms.Count} · 待确认 {pending}";
        AlarmButton.SetResourceReference(ForegroundProperty,pending>0?"Red":"Ink");
        string message=$"[{source}] {name} · {direction}{category} · 值 {change.Value} · 限值 {change.Threshold} {change.Reason} {actor}".TrimEnd();
        storage.Journal.Append(new(DateTimeOffset.Now,category,JournalProject,message,change.Id,source,name,
            direction,change.Value,change.Threshold,actor,change.Started));
        storage.Log(message);
        incoming.Writer.TryWrite(($"{DateTime.Now:HH:mm:ss.fff}  {message}",change.Action==AlarmAction.Raised?"Red":"Muted"));
        alarmWindow?.RefreshCounts();
    }

    void ShowAlarms(object sender,RoutedEventArgs e)
    {
        if(alarmWindow!=null) { alarmWindow.Activate(); return; }
        alarmWindow=new(this,storage.Journal);
        alarmWindow.Closed+=(_,_)=>alarmWindow=null;
        alarmWindow.Show();
    }
}
