using System.Globalization;
using System.Numerics;

namespace ModbusStudio.Core;

public enum RegisterType { UInt16, Int16, UInt32, Int32, Float32, UInt64, Int64, Float64 }

public sealed class ValueFormat
{
    static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    public static string[] Orders(RegisterType type) => type switch
    {
        RegisterType.UInt16 or RegisterType.Int16 => ["AB","BA"],
        RegisterType.UInt32 or RegisterType.Int32 or RegisterType.Float32 => ["ABCD","BADC","CDAB","DCBA"],
        RegisterType.UInt64 or RegisterType.Int64 or RegisterType.Float64 => ["ABCDEFGH","BADCFEHG","GHEFCDAB","HGFEDCBA"],
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public RegisterType Type { get; }
    public string Order { get; }
    public int Width => Order.Length / 2;
    public string Factor { get; }
    readonly double scale;
    readonly BigInteger coefficient;
    readonly int decimals;

    // 整数按定点数计算，避免 UInt64 经过 double 丢失低位。
    static bool Fixed(string value,out BigInteger number,out int places)
    {
        number = 0;
        int point = value.IndexOf('.');
        places = point < 0 ? 0 : value.Length-point-1;
        return value.Length is >0 and <=80 && value.AsSpan(1).IndexOfAny('+','-') < 0
            && value.All(c=>char.IsAsciiDigit(c) || c is '+' or '-' or '.')
            && BigInteger.TryParse(point < 0 ? value : value.Remove(point,1),NumberStyles.AllowLeadingSign,Culture,out number);
    }

    public ValueFormat(RegisterType type = RegisterType.UInt16,string order = "AB",string factor = "1")
    {
        if (!Orders(type).Contains(order)) throw new ArgumentException("字节序与数据类型不匹配。");
        if (!Fixed(factor,out coefficient,out decimals) || coefficient.IsZero ||
            !double.TryParse(factor,NumberStyles.Float,Culture,out scale))
            throw new ArgumentException("倍率须为非零十进制数，小数点用 .");
        Type = type;
        Order = order;
        Factor = factor;
    }

    public string Decode(ReadOnlySpan<ushort> words,bool scaled = true)
    {
        if (words.Length < Width) return "不完整";
        ulong bits = 0;
        for (int i=0;i<Order.Length;i++)
        {
            var octet = (byte)(words[i/2] >> (i%2 == 0 ? 8 : 0));
            bits |= (ulong)octet << Shift(i);
        }
        if (Type is RegisterType.Float32 or RegisterType.Float64)
        {
            double raw = Type == RegisterType.Float32 ? BitConverter.UInt32BitsToSingle((uint)bits) : BitConverter.UInt64BitsToDouble(bits);
            if (!scaled || scale == 1) return Type == RegisterType.Float32 ? ((float)raw).ToString("R",Culture) : raw.ToString("R",Culture);
            double value = raw * scale;
            if (double.IsFinite(raw) && (!double.IsFinite(value) || raw != 0 && value == 0)) return "超出范围";
            return value.ToString(Type == RegisterType.Float32 ? "G9" : "G17",Culture);
        }
        BigInteger integer = Type switch
        {
            RegisterType.Int16 => (short)bits,
            RegisterType.Int32 => (int)bits,
            RegisterType.Int64 => (long)bits,
            _ => bits
        };
        if (!scaled) return integer.ToString(Culture);
        integer *= coefficient;
        if (decimals == 0) return integer.ToString(Culture);
        string digits = BigInteger.Abs(integer).ToString(Culture).PadLeft(decimals+1,'0');
        return (integer.Sign < 0 ? "-" : "") + digits.Insert(digits.Length-decimals,".").TrimEnd('0').TrimEnd('.');
    }

    int Shift(int i) => 8 * (Order.Length-1-(Order[i]-'A'));

    public bool TryEncode(string input,Span<ushort> words)
    {
        if (words.Length < Width) return false;
        ulong bits;
        if (Type is RegisterType.Float32 or RegisterType.Float64)
        {
            if (!double.TryParse(input,NumberStyles.Float,Culture,out var value) || !double.IsFinite(value)) return false;
            if (value == 0 && input.Split('e','E')[0].Any(c=>c is >= '1' and <= '9')) return false;
            double raw = value / scale;
            if (!double.IsFinite(raw) || raw == 0 && value != 0) return false;
            if (Type == RegisterType.Float32)
            {
                float single = (float)raw;
                if (!float.IsFinite(single) || single == 0 && raw != 0) return false;
                bits = BitConverter.SingleToUInt32Bits(single);
            }
            else bits = BitConverter.DoubleToUInt64Bits(raw);
        }
        else
        {
            if (!Fixed(input,out var number,out int places)) return false;
            var raw = BigInteger.DivRem(number * BigInteger.Pow(10,decimals),coefficient * BigInteger.Pow(10,places),out var remainder);
            bool signed = Type is RegisterType.Int16 or RegisterType.Int32 or RegisterType.Int64;
            var bound = BigInteger.One << (Width*16 - (signed ? 1 : 0));
            if (!remainder.IsZero || raw >= bound || raw < (signed ? -bound : BigInteger.Zero)) return false;
            bits = (ulong)(raw & ulong.MaxValue);
        }
        for (int i=0;i<Width;i++)
            words[i] = (ushort)(((bits >> Shift(i*2) & 255) << 8) | (bits >> Shift(i*2+1) & 255));
        return true;
    }
}
