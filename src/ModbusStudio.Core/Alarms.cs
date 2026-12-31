using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace ModbusStudio.Core;

public enum AlarmState { Normal, Low, High, Invalid }
public enum AlarmAction { Raised, Acknowledged, Recovered, Ended }
public record AlarmChange(Guid Id,DateTimeOffset Started,AlarmAction Action,AlarmState State,
    string Value,string Threshold,bool Confirmed,string Reason);

// 按界面显示的工程值精确比较，避免 UInt64 和小倍率在 double 转换时丢位。
internal readonly record struct EngineeringNumber(BigInteger Digits,int Power)
{
    static readonly Regex Syntax=new(@"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]{1,3})?\z",
        RegexOptions.NonBacktracking);
    public static EngineeringNumber? Parse(string? text)
    {
        if(text is not {Length: >0 and <=128} || !Syntax.IsMatch(text)) return null;
        var parts=text.Split('e','E');
        int dot=parts[0].IndexOf('.');
        int power=parts.Length==1 ? 0 : int.Parse(parts[1],CultureInfo.InvariantCulture);
        if(dot>=0) power-=parts[0].Length-dot-1;
        return new(BigInteger.Parse(parts[0].Replace(".",""),CultureInfo.InvariantCulture),power);
    }
    public int Compare(EngineeringNumber other)
    {
        int common=Math.Min(Power,other.Power);
        return (Digits*BigInteger.Pow(10,Power-common)).CompareTo(other.Digits*BigInteger.Pow(10,other.Power-common));
    }
}

public sealed class AlarmMonitor
{
    readonly EngineeringNumber? lower,upper;
    public PointSpec Point {get;}
    public AlarmChange? Active {get;private set;}
    public string LastValue {get;private set;}="—";
    public AlarmState State {get;private set;}
    public event Action<AlarmChange>? Changed;

    public AlarmMonitor(PointSpec point)
    {
        Point=point;
        lower=EngineeringNumber.Parse(point.Low);
        upper=EngineeringNumber.Parse(point.High);
        if(point.Low!=null && lower==null || point.High!=null && upper==null)
            throw new ArgumentException("报警限值须为有效数字，使用小数点，留空表示禁用。");
        if(lower is {} lo && upper is {} hi && lo.Compare(hi)>=0)
            throw new ArgumentException("报警下限必须小于上限。");
    }

    public void Observe(string value)
    {
        LastValue=value;
        var number=EngineeringNumber.Parse(value);
        State=number==null ? AlarmState.Invalid :
            lower is {} lo && number.Value.Compare(lo)<0 ? AlarmState.Low :
            upper is {} hi && number.Value.Compare(hi)>0 ? AlarmState.High : AlarmState.Normal;
        if(State==AlarmState.Invalid || State==Active?.State) return;
        if(Active!=null)
        {
            var previous=Active;
            Active=null;
            Changed?.Invoke(previous with {Action=AlarmAction.Recovered,Value=value,
                Reason=State==AlarmState.Normal ? "回到限内" : "转为反向越限"});
        }
        if(State==AlarmState.Normal) return;
        Active=new(Guid.NewGuid(),DateTimeOffset.Now,AlarmAction.Raised,State,value,
            (State==AlarmState.Low ? Point.Low : Point.High)!,false,"");
        Changed?.Invoke(Active);
    }

    public bool Acknowledge(Guid id)
    {
        if(Active==null || Active.Id!=id || Active.Confirmed) return false;
        Active=Active with {Confirmed=true,Action=AlarmAction.Acknowledged,Value=LastValue};
        Changed?.Invoke(Active);
        return true;
    }

    public void End(string reason)
    {
        if(Active==null) return;
        var previous=Active;
        Active=null;
        Changed?.Invoke(previous with {Action=AlarmAction.Ended,Value=LastValue,Reason=reason});
    }
}
