using Microsoft.VisualBasic.FileIO;
using ModbusStudio.Core;
using System.Text;

namespace ModbusStudio.Infrastructure;

public static class PointSheet
{
    static readonly string[] Header = ["站号","数据区","地址","名称","单位","描述","数据类型","字节序","倍率"];
    static readonly string[] Areas = ["","线圈","离散输入","保持寄存器","输入寄存器"];
    public const int Limit = 20000;
    public const int MaxBytes = 32 * 1024 * 1024;

    public static PointSpec[] Read(string path,IEnumerable<PointSpec>? existing=null)
    {
        var previous=existing?.ToDictionary(p=>p.Key);
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes) throw new InvalidDataException("点表文件超过 32 MB。");
        var rows = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".xlsx" => Workbook.Read(file),
            ".csv" => Csv(file),
            _ => throw new InvalidDataException("请选择 .xlsx 或 .csv 点表。")
        };
        int[]? columns = null;
        var map = new PointMap();
        var keys = new HashSet<(byte,Area,ushort)>();
        int line = 0;
        foreach (var row in rows)
        {
            line++;
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (columns == null)
            {
                columns = Header.Select(name=>Array.FindIndex(row,s=>s.Trim()==name)).ToArray();
                if (columns.Contains(-1) || Header.Any(h=>row.Count(v=>v.Trim()==h)!=1))
                    throw new InvalidDataException("表头缺失或重复。需要 " + string.Join("、",Header));
                foreach(var name in new[]{"报警下限","报警上限"})
                {
                    if(row.Count(v=>v.Trim()==name)>1) throw new InvalidDataException("重复列 · "+name);
                    columns=[..columns,Array.FindIndex(row,v=>v.Trim()==name)];
                }
                continue;
            }
            if (keys.Count >= Limit) throw new InvalidDataException($"点表最多 {Limit} 个点。");
            string Cell(int i) => columns[i]<row.Length ? row[columns[i]] : "";
            string Field(int i) => Cell(i).Trim();
            try
            {
                int area = Array.IndexOf(Areas,Field(1));
                if (area<1 && (!int.TryParse(Field(1),out area) || area is <1 or >4))
                    throw new ArgumentException("数据区须为中文名称或 01–04。");
                if (!byte.TryParse(Field(0),out var unit) || !ushort.TryParse(Field(2),out var address))
                    throw new ArgumentException("站号或地址无效。");
                if (!Enum.TryParse<RegisterType>(Field(6),true,out var type) || !Enum.IsDefined(type))
                    throw new ArgumentException("数据类型无效。");
                var prior=previous?.GetValueOrDefault((unit,(Area)area,address));
                string? LimitField(int i,string? fallback)=>columns[i]<0 ? fallback :
                    Field(i).Length==0 ? null : Field(i);
                var point = new PointSpec(unit,(Area)area,address,type,Field(7).ToUpperInvariant(),Field(8),
                    Cell(3),Cell(4),Cell(5),LimitField(9,prior?.Low),LimitField(10,prior?.High));
                if (!keys.Add(point.Key)) throw new ArgumentException("重复的站号、数据区和地址。");
                map.Set(point);
            }
            catch (ArgumentException ex) { throw new InvalidDataException($"第 {line} 行 · {ex.Message}",ex); }
        }
        if (keys.Count == 0) throw new InvalidDataException("点表没有数据。");
        return map.Items.ToArray();
    }

    public static void Write(string path,IEnumerable<PointSpec> points)
    {
        var data = new PointMap().Merge(points).Items.OrderBy(p=>p.Key).ToArray();
        if (data.Length is 0 or > Limit) throw new InvalidDataException($"点表需要 1–{Limit} 个点。");
        IEnumerable<string[]> Rows()
        {
            yield return [..Header,"报警下限","报警上限"];
            foreach (var p in data) yield return [p.Unit.ToString(),Areas[(int)p.Area],p.Address.ToString(),
                p.Name,p.UnitLabel,p.Description,p.Type.ToString(),p.Order,p.Factor,p.Low??"",p.High??""];
        }
        StudioFile.Write(path,stream=>{
            if (Path.GetExtension(path).Equals(".xlsx",StringComparison.OrdinalIgnoreCase))
                Workbook.Write(stream,Rows());
            else if (Path.GetExtension(path).Equals(".csv",StringComparison.OrdinalIgnoreCase))
            {
                using var writer = new StreamWriter(stream,new UTF8Encoding(true),leaveOpen:true);
                foreach (var fields in Rows())
                    writer.WriteLine(string.Join(",",fields.Select((s,i)=>Quote(i is >=3 and <=5 ? Protect(s) : s))));
            }
            else throw new InvalidDataException("请选择 .xlsx 或 .csv 点表。");
        });
    }

    // 保护 Excel 打开 CSV 时可能解释为公式的文本，原有前缀一并转义。
    static bool NeedsEscape(string value) => value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '\'';
    internal static string Protect(string value) => NeedsEscape(value) ? "'" + value : value;
    internal static string Quote(string value) => "\"" + value.Replace("\"","\"\"") + "\"";

    static IEnumerable<string[]> Csv(Stream file)
    {
        using var reader = new TextFieldParser(file,new UTF8Encoding(false,true),true);
        reader.SetDelimiters(",");
        reader.TrimWhiteSpace = false;
        while (!reader.EndOfData)
        {
            var fields = reader.ReadFields();
            if (fields == null) break;
            for (int i=0;i<fields.Length;i++)
                if (fields[i].StartsWith('\'') && NeedsEscape(fields[i][1..])) fields[i]=fields[i][1..];
            yield return fields;
        }
    }
}

public static class StudioFile
{
    public static void Write(string path,Action<Stream> write)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write))
        {
            write(stream);
            stream.Flush(true);
        }
        File.Move(temp,path,true);
    }
}
