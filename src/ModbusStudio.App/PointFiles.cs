using Microsoft.Win32;
using ModbusStudio.Core;
using ModbusStudio.Infrastructure;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ModbusStudio.App;

public partial class StationView
{
    const string SheetFilter = "Excel 点表 (*.xlsx)|*.xlsx|CSV 点表 (*.csv)|*.csv";

    void SaveTemplate(object sender,RoutedEventArgs e) => owner.ExportTemplate(Source ?? this);

    internal PointSpec[] ExportPoints()
    {
        if (!Online) Prepare();
        if (!range.Bits && !validFactor) throw new ArgumentException("请先修正倍率。");
        // 保留其他数据区和当前视口之外的显式点位，补齐当前区域的默认行。
        var defaults = rows.Where(r=>!r.Slot.Custom && r.Slot.Complete).Select(r=>
            new PointSpec(range.Unit,range.Area,r.Address,r.Slot.Format.Type,r.Slot.Format.Order,r.Slot.Format.Factor));
        return Points.Items.Concat(defaults).ToArray();
    }

    void ExportSheet(object sender,RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog {Filter=SheetFilter,FileName="点表",Title="导出本标签点表（全部自定义点及当前范围）"};
        if (dialog.ShowDialog(Window.GetWindow(this))!=true) return;
        try
        {
            var points = ExportPoints();
            PointSheet.Write(dialog.FileName,points);
            Info($"已导出 {points.Length} 个点 · {dialog.FileName}");
        }
        catch (Exception ex) { FileError("导出点表失败",ex); }
    }

    void FileError(string title,Exception ex)
    {
        Error($"{title} · {ex.Message}");
        MessageBox.Show(Window.GetWindow(this),ex.Message,title,MessageBoxButton.OK,MessageBoxImage.Warning);
    }

    void ImportSheet(object sender,RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog {Filter=SheetFilter,Title="导入到 "+Label};
        if (dialog.ShowDialog(Window.GetWindow(this))!=true) return;
        try { ImportPoints(PointSheet.Read(dialog.FileName,Points.Items)); }
        catch (Exception ex) { FileError("导入点表失败",ex); }
    }

    internal void ImportPoints(PointSpec[] incoming)
    {
        if (!Online) Prepare();
        var merged = Points.Merge(incoming);
        var old = Points.Items.ToDictionary(p=>p.Key);
        int added = incoming.Count(p=>!old.ContainsKey(p.Key));
        int changed = incoming.Count(p=>old.TryGetValue(p.Key,out var current) && current!=p);
        int outside = incoming.Count(p=>p.Unit!=range.Unit || p.Area!=range.Area ||
            p.Address<range.Start || p.Address+p.Format().Width>range.Start+range.Count);
        var panel = new DockPanel {Margin=new Thickness(18)};
        var title = new TextBlock {Text=$"{Label}   ·   新增 {added}   ·   更新 {changed}   ·   不变 {incoming.Length-added-changed}   ·   当前范围外 {outside}",
            FontSize=15,Margin=new Thickness(0,0,0,12)};
        DockPanel.SetDock(title,Dock.Top);
        panel.Children.Add(title);
        var ok = new Button {Content="确认合并"};
        var buttons = new WrapPanel {Margin=new Thickness(0,14,0,0),Children={ok,
            new Button {Content="取消",IsCancel=true},new TextBlock {Text="按站号、数据区和地址合并，保留其他点位。不会写入设备。"}}};
        DockPanel.SetDock(buttons,Dock.Bottom);
        panel.Children.Add(buttons);
        var grid = new DataGrid {IsReadOnly=true,AutoGenerateColumns=false,RowHeight=28,HeadersVisibility=DataGridHeadersVisibility.Column,
            Background=Background,Foreground=Foreground,RowBackground=Background,GridLinesVisibility=DataGridGridLinesVisibility.None};
        grid.SetResourceReference(DataGrid.AlternatingRowBackgroundProperty,"Alternate");
        foreach (var key in new[]{"变更","站号","数据区","地址","名称","单位","下限","上限","描述","类型","字节序","倍率"})
            grid.Columns.Add(new DataGridTextColumn {Header=key,Binding=new Binding(key),MinWidth=64,MaxWidth=250});
        grid.ItemsSource=incoming.Select(p=>new {
            变更=old.TryGetValue(p.Key,out var value) ? value==p ? "不变" : "更新" : "新增",
            站号=p.Unit, 数据区=$"FC{(int)p.Area:D2}",地址=p.Address,名称=p.Name,单位=p.UnitLabel,描述=p.Description,
            类型=p.Type,字节序=p.Order,倍率=p.Factor,下限=p.Low,上限=p.High}).ToArray();
        panel.Children.Add(grid);
        var preview = new Window {Owner=Window.GetWindow(this),Title="导入点表预览",Width=900,Height=480,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel,Foreground=Foreground,Background=Background};
        ok.Click += (_,_)=>preview.DialogResult=true;
        if (preview.ShowDialog()!=true) return;
        Points = merged;
        Rebuild();
        Update();
        Info($"导入点表 · 新增 {added} · 更新 {changed} · 范围外 {outside}");
    }
}
