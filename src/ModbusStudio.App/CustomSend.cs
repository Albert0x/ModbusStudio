using ModbusStudio.Communication;
using ModbusStudio.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ModbusStudio.App;

public partial class StationView
{
    sealed record CustomMessage(byte Unit,byte[] Pdu);

    async void CustomSend(object sender,RoutedEventArgs e)
    {
        if(!master || !ready || busy || stopping || session==null) return;
        var current=session;
        CustomMessage? message;
        busy=true;
        Update();
        try { message=EditMessage(); }
        finally { busy=false; Update(); }
        if(message==null || session!=current || stopping || owner.IsClosing) return;
        await Execute(false,custom:message);
    }

    CustomMessage? EditMessage()
    {
        var form=new StackPanel {Margin=new Thickness(20)};
        var dialog=new Window {Owner=Window.GetWindow(this),Title="自定义报文发送",Content=form,Width=650,
            SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,Background=Background,Foreground=Foreground,
            WindowStartupLocation=WindowStartupLocation.CenterOwner};
        form.Children.Add(new TextBlock{Text=$"{Label}   ·   {(IsRtu?"RTU":"TCP")}   ·   {Endpoint}",
            FontSize=16,TextTrimming=TextTrimming.CharacterEllipsis});
        form.Children.Add(new TextBlock{Text="站号（十进制）",Margin=new Thickness(0,18,0,0)});
        var unit=new TextBox {Text=range.Unit.ToString(),Width=90,HorizontalAlignment=HorizontalAlignment.Left,MaxLength=3};
        form.Children.Add(unit);
        form.Children.Add(new TextBlock{Text="PDU（十六进制） · 功能码 + 数据，不含站号、MBAP 或 CRC",Margin=new Thickness(0,12,0,0)});
        var pdu=new TextBox {Text=$"{ReadCode:X2} {range.Start>>8:X2} {range.Start&255:X2} {range.Count>>8:X2} {range.Count&255:X2}",
            TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,Height=74,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        form.Children.Add(pdu);
        var preview=new TextBlock {TextWrapping=TextWrapping.Wrap};
        form.Children.Add(new ScrollViewer{Content=preview,Height=108,Margin=new Thickness(0,12,0,0),
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var note=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,14)};
        form.Children.Add(note);
        var send=new Button {Content="确认发送一次",Foreground=Brushes.White,Background=Brushes.RoyalBlue};
        form.Children.Add(new StackPanel {Orientation=Orientation.Horizontal,Children={send,new Button{Content="取消",IsCancel=true}}});
        CustomMessage? pending=null;
        void Validate()
        {
            try
            {
                if(!byte.TryParse(unit.Text,out byte id)) throw new ArgumentException("TCP 站号范围 0–255，RTU 站号范围 1–247。");
                if(IsRtu) RtuFrame.ValidateUnit(id);
                byte[] data=PduInfo.ParseHex(pdu.Text);
                var spec=PduInfo.Decode(data,true);
                var hex=IsRtu?PduInfo.Hex(RtuFrame.Encode(id,data)):
                    $"[事务号自动分配] 00 00 00 {data.Length+1:X2} {id:X2} {PduInfo.Hex(data)}";
                preview.Text=$"站号 {id}   ·   FC{spec.Function:X2} {spec.Name}   ·   {spec.Summary}\n\nTX   {hex}";
                note.Text=spec.Function<=4?"从已连接设备读取一次。响应请查看「报文分析」。":
                    "此指令可能修改设备。请核对目标和全部字节，发送后请自行回读确认。";
                note.SetResourceReference(ForegroundProperty,spec.Function<=4?"Muted":"Red");
                send.Content=spec.Function<=4?"确认发送一次":"确认风险并发送一次";
                pending=new(id,data);
                send.IsEnabled=true;
            }
            catch(Exception ex) when(ex is ArgumentException or System.IO.InvalidDataException)
            {
                preview.Text=ex.Message;
                note.Text="";
                pending=null;
                send.IsEnabled=false;
            }
        }
        unit.TextChanged+=(_,_)=>Validate();
        pdu.TextChanged+=(_,_)=>Validate();
        send.Click+=(_,_)=>{ if(pending!=null) dialog.DialogResult=true; };
        Validate();
        return dialog.ShowDialog()==true?pending:null;
    }
}
