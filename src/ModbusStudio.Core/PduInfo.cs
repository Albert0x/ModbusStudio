using static ModbusStudio.Core.Registers;

namespace ModbusStudio.Core;

public sealed record PduInfo(byte Function,string Name,string Summary,ushort? Address=null,
    ushort? Count=null,byte? ExceptionCode=null)
{
    public static byte[] ParseHex(string text)
    {
        var groups=text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        string hex=string.Concat(groups);
        if(hex.Length is <2 or >506 || groups.Any(g=>g.Length%2!=0) || !hex.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("请输入 1–253 字节十六进制 PDU，每字节两位。");
        var bytes=Convert.FromHexString(hex);
        Decode(bytes,true);
        return bytes;
    }

    public static string Hex(byte[] data)=>BitConverter.ToString(data).Replace('-',' ');

    public static PduInfo Decode(byte[] pdu,bool request,byte[]? original=null)
    {
        if(pdu.Length is <1 or >253) throw new InvalidDataException("PDU 长度无效");
        byte fc=(byte)(pdu[0]&127);
        if(fc==0 || request && pdu[0]>=128) throw new InvalidDataException("请求功能码须为 01–7F");
        if(original!=null && (original.Length==0 || original[0]!=fc))
            throw new InvalidDataException("响应功能码不匹配");
        string name=fc switch {
            1=>"读线圈",2=>"读离散输入",3=>"读保持寄存器",4=>"读输入寄存器",
            5=>"写单线圈",6=>"写单寄存器",15=>"写多线圈",16=>"写多寄存器",_=>"其他功能"};
        if(pdu[0]>=128)
        {
            if(pdu.Length!=2) throw new InvalidDataException("异常响应长度错误");
            string reason=pdu[1] switch {1=>"非法功能",2=>"非法数据地址",3=>"非法数据值",4=>"设备故障",
                5=>"确认",6=>"设备忙",8=>"存储奇偶校验错误",10=>"网关路径不可用",11=>"目标设备无响应",_=>"其他异常"};
            return new(fc,name,$"异常 0x{pdu[1]:X2} · {reason}",original is {Length:>=5} && fc is <=6 or 15 or 16 ?
                Word(original,1):null,ExceptionCode:pdu[1]);
        }
        if(fc is not (<=6 or 15 or 16))
            return new(fc,name,$"自定义 PDU · {pdu.Length} 字节");

        static string Values(byte[] bytes,int start,int count,bool bits)
        {
            var values=Enumerable.Range(0,count).Select(i=>bits ?
                ((bytes[start+i/8]>>(i%8))&1).ToString() : Word(bytes,start+i*2).ToString());
            return string.Join(bits?"":", ",values);
        }

        bool bits=fc is 1 or 2 or 5 or 15;
        if(!request && fc<=4)
        {
            if(pdu.Length<3 || pdu[1]!=pdu.Length-2 || pdu[1]>250 || !bits && pdu[1]%2!=0)
                throw new InvalidDataException("读取响应字节数错误");
            ushort? start=null;
            ushort count=(ushort)(bits?pdu[1]*8:pdu[1]/2);
            if(original!=null)
            {
                var query=Decode(original,true);
                start=query.Address;
                count=query.Count!.Value;
                if((bits?(count+7)/8:count*2)!=pdu[1]) throw new InvalidDataException("响应与请求数量不符");
            }
            string prefix=start.HasValue?$"地址 {start} · 数量 {count}":"无请求上下文";
            return new(fc,name,$"{prefix} · {pdu[1]} 字节 · {(bits?"位序 LSB→MSB":"原值")} {Values(pdu,2,count,bits)}",start,count);
        }
        bool batch=request && fc is 15 or 16;
        if(batch ? pdu.Length<7 : pdu.Length!=5) throw new InvalidDataException("PDU 字段长度错误");
        ushort address=Word(pdu,1),arg=Word(pdu,3);
        if(!request && original!=null && (original.Length<5 || !pdu.AsSpan().SequenceEqual(original.AsSpan(0,5))))
            throw new InvalidDataException("写入回显与请求不符");
        if(fc is 5 or 6)
        {
            if(fc==5 && arg is not (0 or 0xff00)) throw new InvalidDataException("线圈写值须为 FF00 或 0000");
            return new(fc,name,$"地址 {address} · 值 {(fc==5?arg>>15:arg)} (0x{arg:X4})",address,1);
        }
        int max=fc switch {15=>1968,16=>123,1 or 2=>2000,_=>125};
        if(arg==0 || arg>max || address+arg>65536) throw new InvalidDataException("数量或地址范围无效");
        string summary=$"地址 {address} · 数量 {arg}";
        if(batch)
        {
            int size=bits?(arg+7)/8:arg*2;
            if(pdu[5]!=size || pdu.Length!=6+size) throw new InvalidDataException("批量写入字节数错误");
            summary+=$" · {size} 字节 · 值 {Values(pdu,6,arg,bits)}";
        }
        return new(fc,name,summary,address,arg);
    }
}
