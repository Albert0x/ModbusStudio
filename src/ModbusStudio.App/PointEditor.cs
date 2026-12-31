using System.Windows;
using System.Windows.Controls;
using ModbusStudio.Core;

namespace ModbusStudio.App;

public partial class StationView
{
    void EditPoint(object sender,RoutedEventArgs e)
    {
        if (busy || stopping) return;
        var selected = (Table.SelectedItem as RegisterRow)?.Address;
        if (!Online)
        {
            try { Prepare(); }
            catch (ArgumentException ex) { Hint.Text = ex.Message; return; }
        }
        var row = rows.FirstOrDefault(r=>r.Address == selected) ?? rows[0];
        var codec = row.Slot.Format;
        var address = new TextBox {Text=(row.Slot.Point?.Address ?? row.Address).ToString(),Width=76};
        var name = new TextBox {Text=row.Slot.Point?.Name ?? "",Width=206,MaxLength=80};
        var unitLabel = new TextBox {Text=row.Slot.Point?.UnitLabel ?? "",Width=156,MaxLength=32};
        var description = new TextBox {Text=row.Slot.Point?.Description ?? "",Height=64,AcceptsReturn=true,
            TextWrapping=TextWrapping.Wrap,MaxLength=500,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var type = new ComboBox {ItemsSource=Enum.GetValues<RegisterType>(),SelectedItem=codec.Type,Width=96,Height=30};
        var order = new ComboBox {ItemsSource=ValueFormat.Orders(codec.Type),SelectedItem=codec.Order,Width=122,Height=30};
        var scale = new TextBox {Text=codec.Factor,Width=90};
        type.SelectionChanged += (_,_)=>{
            order.ItemsSource=ValueFormat.Orders((RegisterType)type.SelectedItem);
            order.SelectedIndex=0;
        };
        var panel = new StackPanel {Margin=new Thickness(20)};
        panel.Resources.MergedDictionaries.Add(Resources);
        panel.Children.Add(new TextBlock {Text=$"{Label}  ·  站号 {range.Unit}  ·  {Function.SelectedItem}  ·  {range.Start}–{range.Start+range.Count-1}"});
        var fields = new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,14,0,10)};
        void Field(string label,Control value) => fields.Children.Add(new StackPanel {
            Margin=new Thickness(0,0,8,0),Children={new TextBlock {Text=label,Margin=new Thickness(0,0,0,6)},value}});
        Field("起始地址",address);
        Field("类型",type);
        Field("字节序",order);
        Field("倍率",scale);
        type.IsEnabled = order.IsEnabled = scale.IsEnabled = !range.Bits;
        panel.Children.Add(fields);
        fields = new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,0,0,10)};
        Field("点位名称",name);
        Field("工程单位",unitLabel);
        panel.Children.Add(fields);
        panel.Children.Add(new TextBlock {Text="描述",Margin=new Thickness(0,0,0,6)});
        panel.Children.Add(description);
        var low=new TextBox {Text=row.Slot.Point?.Low ?? "",Width=175,MaxLength=128,Name="LowerLimit"};
        var high=new TextBox {Text=row.Slot.Point?.High ?? "",Width=175,MaxLength=128,Name="UpperLimit"};
        fields=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(0,14,0,0)};
        Field("报警下限 · 工程值",low);
        Field("报警上限 · 工程值",high);
        panel.Children.Add(fields);
        panel.Children.Add(new TextBlock {Text="低于下限或高于上限时报警，留空关闭对应方向。",Margin=new Thickness(0,8,0,0)});
        var status = new TextBlock {Text="仅修改本标签的点位定义，不发送报文。",Margin=new Thickness(0,12,0,16)};
        panel.Children.Add(status);
        var save = new Button {Content="保存点位",IsDefault=true};
        var reset = new Button {Content="恢复默认",ToolTip="清除点位定义及报警限值，不改变寄存器值"};
        panel.Children.Add(new StackPanel {Orientation=Orientation.Horizontal,Children={save,reset,new Button {Content="取消",IsCancel=true}}});
        var dialog = new Window {Owner=Window.GetWindow(this),Title="点位格式",Content=panel,Background=Background,
            Foreground=Foreground,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        void ApplyPoint(bool clear)
        {
            try
            {
                if (!ushort.TryParse(address.Text,out var start) || start < range.Start || start >= range.Start+range.Count)
                    throw new ArgumentException("起始地址须在当前范围内。");
                if (clear)
                {
                    if (MessageBox.Show(dialog,$"清除地址 {start} 的点位定义和报警限值？","恢复默认",
                        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
                    Points.Reset(range.Unit,range.Area,start);
                }
                else
                {
                    var point = new PointSpec(range.Unit,range.Area,start,(RegisterType)type.SelectedItem,
                        (string)order.SelectedItem,scale.Text.Trim(),name.Text.Trim(),unitLabel.Text.Trim(),description.Text,
                        string.IsNullOrWhiteSpace(low.Text)?null:low.Text.Trim(),string.IsNullOrWhiteSpace(high.Text)?null:high.Text.Trim());
                    if (start + point.Format().Width > range.Start + range.Count)
                        throw new ArgumentException("剩余寄存器不足，请调整读取范围。");
                    Points.Set(point);
                }
                Info($"点位 {range.Unit} · FC{ReadCode:D2} · {start:D5} · "+(clear?"已重置":$"下限 {low.Text} · 上限 {high.Text}"));
                Rebuild();
                Update();
                Table.SelectedIndex = Array.FindLastIndex(rows,r=>r.Address<=start);
                Table.ScrollIntoView(Table.SelectedItem);
                dialog.DialogResult = true;
            }
            catch (ArgumentException ex) { status.Text = ex.Message; }
        }
        save.Click += (_,_)=>ApplyPoint(false);
        reset.Click += (_,_)=>ApplyPoint(true);
        dialog.ShowDialog();
    }
}
