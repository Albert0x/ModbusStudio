using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ModbusStudio.Infrastructure;

namespace ModbusStudio.App;

public sealed class TrendPlot : FrameworkElement
{
    internal static readonly Brush[] Colors=[
        Brushes.DodgerBlue,Brushes.MediumSeaGreen,Brushes.DarkOrange,
        Brushes.MediumPurple,Brushes.IndianRed,Brushes.DarkTurquoise];
    Sample[] frames=[];
    int position;

    internal void Show(Sample[] data,int index)
    {
        frames=data;
        position=index;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double left=94,top=16,w=ActualWidth-left-45,h=ActualHeight-top-38;
        if(w<100 || h<30) return;
        var rule=new Pen((Brush)FindResource("Rule"),1);
        var ink=(Brush)FindResource("Muted");
        var face=new Typeface("Consolas");
        void Caption(string label,double x,double y,TextAlignment alignment)
        {
            var text=new FormattedText(label,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                face,12,ink,VisualTreeHelper.GetDpi(this).PixelsPerDip){TextAlignment=alignment};
            dc.DrawText(text,new Point(x,y-8));
        }

        int start=Math.Max(0,position-299);
        int count=position-start+1;
        int channels=frames.Length==0 ? 0 : frames[position].Values.Length;
        var values=new double[channels,count];
        double min=double.PositiveInfinity,max=double.NegativeInfinity;
        for(int i=0;i<channels;i++)
            for(int j=0;j<count;j++)
            {
                double v=values[i,j]=History.Number(frames[start+j].Values[i]);
                if(!double.IsFinite(v)) continue;
                min=Math.Min(min,v);
                max=Math.Max(max,v);
            }
        if(!double.IsFinite(min)) { min=0; max=1; }
        // 归一化之后再相减，避免正负极大浮点数的差溢出。
        double scale=Math.Max(Math.Abs(min),Math.Abs(max));
        if(scale==0) scale=1;
        double low=min/scale,high=max/scale;
        double pad=high==low ? 0.1 : (high-low)*0.1;
        low=Math.Max(-double.MaxValue/scale,low-pad);
        high=Math.Min(double.MaxValue/scale,high+pad);
        for(int k=0;k<=4;k++)
        {
            double y=top+h*k/4;
            dc.DrawLine(rule,new(left,y),new(left+w,y));
            double label=(high*(4-k)/4+low*k/4)*scale;
            Caption(label.ToString("G6",CultureInfo.InvariantCulture),left-10,y,TextAlignment.Right);
        }
        if(channels==0) return;
        long origin=frames[start].Milliseconds;
        long duration=Math.Max(1,frames[position].Milliseconds-origin);
        for(int k=0;k<=4;k++)
        {
            double x=left+w*k/4;
            dc.DrawLine(rule,new(x,top),new(x,top+h));
            if(count==1 && k>0) continue;
            double seconds=(duration*k/4d-duration)/1000;
            Caption(k==4 || count==1 ? "0 s" : $"{seconds:0.###} s",x,top+h+19,TextAlignment.Center);
        }
        for(int i=0;i<channels;i++)
        {
            var pen=new Pen(Colors[i],2);
            Point? last=null;
            for(int j=0;j<count;j++)
            {
                double value=values[i,j];
                if(!double.IsFinite(value)) { last=null; continue; }
                var point=new Point(left+w*(frames[start+j].Milliseconds-origin)/duration,
                    top+h*((high-value/scale)/(high-low)));
                if(last is Point prev) dc.DrawLine(pen,prev,point);
                if(j==count-1 || count<40 || last==null) dc.DrawEllipse(Colors[i],null,point,3,3);
                last=point;
            }
        }
    }
}
