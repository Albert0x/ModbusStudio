namespace ModbusStudio.Core;

public sealed record PointSpec(byte Unit, Area Area, ushort Address, RegisterType Type, string Order, string Factor,
    string Name = "", string UnitLabel = "", string Description = "",string? Low=null,string? High=null)
{
    public ValueFormat Format() => new(Type,Order,Factor);
    [System.Text.Json.Serialization.JsonIgnore]
    public (byte Unit,Area Area,ushort Address) Key => (Unit,Area,Address);
}

public record struct PointSlot(ushort Address, ValueFormat Format, int Count, PointSpec? Point)
{
    public bool Custom => Point != null;
    public bool Complete => Count == Format.Width;
}

public sealed class PointMap
{
    readonly Dictionary<(byte,Area,ushort),PointSpec> points = [];
    public IEnumerable<PointSpec> Items => points.Values;
    public void Reset(byte unit, Area area, ushort address) => points.Remove((unit,area,address));

    public void Set(PointSpec point)
    {
        if(point.Low!=null || point.High!=null) _=new AlarmMonitor(point);
        if (point.Name is not {Length: <=80} || point.UnitLabel is not {Length: <=32} ||
            point.Description is not {Length: <=500} || string.IsNullOrWhiteSpace(point.Factor))
            throw new ArgumentException("请检查名称（80 字）、单位（32 字）、描述（500 字）和倍率。");
        int end = point.Address + point.Format().Width;
        if (!Enum.IsDefined(point.Area) || end > 65536)
            throw new ArgumentException("请检查数据区及地址范围。");
        if (point.Area is Area.Coils or Area.Discrete &&
            (point.Type != RegisterType.UInt16 || point.Order != "AB" || point.Factor != "1"))
            throw new ArgumentException("位数据区只允许 UInt16、AB、倍率 1。");
        // 单点最多覆盖四个地址，导入大点表时只需核对相邻起点。
        for (int i=Math.Max(0,point.Address-3);i<end;i++)
            if (i!=point.Address && points.TryGetValue((point.Unit,point.Area,(ushort)i),out var other) &&
                i + other.Format().Width > point.Address)
                throw new ArgumentException($"与地址 {other.Address} 的点位重叠，请先恢复该点默认格式。");
        points[point.Key] = point;
    }

    public PointMap Merge(IEnumerable<PointSpec> changes)
    {
        var batch = changes.ToArray();
        var keys = batch.Select(p=>p.Key).ToHashSet();
        if (keys.Count != batch.Length) throw new ArgumentException("点表内有重复的站号、数据区和地址。");
        var result = new PointMap();
        foreach (var point in Items.Where(p=>!keys.Contains(p.Key)).Concat(batch)) result.Set(point);
        return result;
    }

    // 自定义点优先。范围从多字点位中部开始，或默认分组被截断时，残组仅展示 HEX。
    public IEnumerable<PointSlot> Layout(RangeSpec range, ValueFormat fallback)
    {
        range.Validate();
        int cursor = range.Start, end = cursor + range.Count;
        foreach (var point in points.Values.Where(p=>p.Area == range.Area && p.Unit == range.Unit && p.Address < end)
                     .OrderBy(p=>p.Address))
        {
            var codec = point.Format();
            int next = Math.Min(end,point.Address + codec.Width);
            if (next <= cursor) continue;
            while (cursor < point.Address)
            {
                int count = Math.Min(fallback.Width,point.Address-cursor);
                yield return new((ushort)cursor,fallback,count,null);
                cursor += count;
            }
            yield return new((ushort)cursor,codec,next-cursor,point);
            cursor = next;
        }
        while (cursor < end)
        {
            int count = Math.Min(fallback.Width,end-cursor);
            yield return new((ushort)cursor,fallback,count,null);
            cursor += count;
        }
    }
}
