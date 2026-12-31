using static ModbusStudio.Core.Registers;

namespace ModbusStudio.Core;

internal static class Pdu
{
    public static byte[] Encode(RangeSpec spec, ushort[] values)
    {
        var bytes = new byte[spec.ByteCount];
        for (int i=0; i<spec.Count; i++)
        {
            if (!spec.Bits) Put(bytes,2*i,values[i]);
            else
            {
                if (values[i] > 1) throw new ArgumentException("线圈只能写入 0 或 1。");
                bytes[i/8] |= (byte)(values[i] << (i%8));
            }
        }
        return bytes;
    }

    public static ushort[] Decode(RangeSpec spec, byte[] bytes, int offset)
    {
        var values = new ushort[spec.Count];
        for (int i=0; i<values.Length; i++)
            values[i] = spec.Bits ? (ushort)((bytes[offset+i/8] >> (i%8)) & 1) : Word(bytes,offset+2*i);
        return values;
    }
}

public abstract class MasterBase : IMaster
{
    protected abstract Task<byte[]> Exchange(byte unit, byte[] request, CancellationToken token);
    public abstract void Dispose();

    public async Task<byte[]> Custom(byte unit,byte[] pdu,CancellationToken token)
    {
        var request=pdu.ToArray();
        PduInfo.Decode(request,true);
        var reply=await Exchange(unit,request,token).ConfigureAwait(false);
        PduInfo.Decode(reply,false,request);
        return reply;
    }

    static byte[] Header(byte fc,ushort start,ushort arg)
    {
        byte[] pdu = [fc,0,0,0,0];
        Put(pdu,1,start);
        Put(pdu,3,arg);
        return pdu;
    }

    async Task<byte[]> Query(byte unit,byte[] request,CancellationToken token)
    {
        var reply = await Exchange(unit,request,token).ConfigureAwait(false);
        var fc = request[0];
        if (reply.Length == 2 && reply[0] == (fc | 128))
            throw new InvalidDataException($"FC{fc:X2} 异常响应 0x{reply[1]:X2}");
        if (reply.Length < 2 || reply[0] != fc)
            throw new InvalidDataException($"FC{fc:X2} 响应功能码或长度错误");
        return reply;
    }

    public async Task<ushort[]> Read(RangeSpec spec,CancellationToken token)
    {
        spec.Validate();
        var reply = await Query(spec.Unit,Header((byte)spec.Area,spec.Start,spec.Count),token).ConfigureAwait(false);
        if (reply.Length != 2 + spec.ByteCount || reply[1] != spec.ByteCount)
            throw new InvalidDataException("读取响应字节数不匹配");
        return Pdu.Decode(spec,reply,2);
    }

    public Task Write(byte unit,ushort address,ushort value,CancellationToken token) =>
        WriteValues(new(unit,address,1),[value],false,token);

    public async Task WriteValues(RangeSpec spec,ushort[] values,bool multiple,CancellationToken token)
    {
        spec.Validate();
        if (!spec.Writable) throw new ArgumentException("输入区为只读。");
        if (values.Length != spec.Count || spec.Count > spec.MaxWrite || (!multiple && spec.Count != 1))
            throw new ArgumentException("写入数量无效或与数据长度不匹配。");
        var data = Pdu.Encode(spec,values);
        byte[] request;
        if (multiple)
        {
            var header = Header((byte)(spec.Bits ? 15 : 16),spec.Start,spec.Count);
            request = [..header,(byte)data.Length,..data];
        }
        else request = Header((byte)(spec.Bits ? 5 : 6),spec.Start,
            spec.Bits && values[0] == 1 ? (ushort)0xff00 : values[0]);
        var reply = await Query(spec.Unit,request,token).ConfigureAwait(false);
        if (!reply.AsSpan().SequenceEqual(request.AsSpan(0,5)))
            throw new InvalidDataException("写入回显不匹配，请读回确认设备状态。");
    }
}
