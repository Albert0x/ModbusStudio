using System.Text;

namespace ModbusStudio.Infrastructure;

public static class PacketSheet
{
    static readonly string[] Header=["时间","标签","角色","端点","协议","方向","类型","站号","功能码 HEX",
        "功能","地址","数量","状态","长度 B","往返 ms","帧头 / CRC","解析","原始 HEX"];

    public static void Write(string path,IEnumerable<string[]> records)
    {
        IEnumerable<string[]> Rows()
        {
            yield return Header;
            foreach(var row in records)
            {
                if(row.Length!=Header.Length) throw new InvalidDataException("报文导出列数不一致。");
                yield return row;
            }
        }
        StudioFile.Write(path,stream=>{
            switch(Path.GetExtension(path).ToLowerInvariant())
            {
                case ".xlsx":
                    Workbook.Write(stream,Rows(),packetWidths:[30,24,14,26,10,10,10,10,16,22,12,12,12,12,14,44,65,80]);
                    break;
                case ".csv":
                    using(var writer=new StreamWriter(stream,new UTF8Encoding(true),leaveOpen:true))
                        foreach(var row in Rows())
                            writer.WriteLine(string.Join(",",row.Select(v=>PointSheet.Quote(PointSheet.Protect(v)))));
                    break;
                default: throw new InvalidDataException("请选择 .xlsx 或 .csv 文件。");
            }
        });
    }
}
