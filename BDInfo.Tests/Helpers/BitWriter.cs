using System.Numerics;

namespace BDInfo.Tests.Helpers;

internal sealed class BitWriter
{
    private readonly List<byte> _bytes = [];
    private int _bitPosition;

    public int BitLength => _bitPosition;

    public void WriteBit(bool bit)
    {
        var byteIndex = _bitPosition >> 3;
        var bitInByte = 7 - (_bitPosition & 7);
        if (byteIndex >= _bytes.Count)
        {
            _bytes.Add(0);
        }

        if (bit)
        {
            _bytes[byteIndex] |= (byte)(1 << bitInByte);
        }

        _bitPosition++;
    }

    public void WriteBits(ulong value, int bitCount)
    {
        if ((uint)bitCount > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(bitCount));
        }

        for (var i = bitCount - 1; i >= 0; i--)
        {
            WriteBit(((value >> i) & 1UL) != 0);
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            WriteBits(b, 8);
        }
    }

    public void WriteUe(uint value)
    {
        var codeNumPlus1 = (ulong)value + 1UL;
        var leadingZeroBits = BitOperations.Log2(codeNumPlus1);
        for (var i = 0; i < leadingZeroBits; i++)
        {
            WriteBit(false);
        }

        WriteBit(true);
        if (leadingZeroBits > 0)
        {
            var suffixMask = (1UL << leadingZeroBits) - 1UL;
            WriteBits(codeNumPlus1 & suffixMask, leadingZeroBits);
        }
    }

    public void WriteSe(int value)
    {
        uint codeNum;
        if (value == 0)
        {
            codeNum = 0;
        }
        else if (value > 0)
        {
            codeNum = checked((uint)(2L * value - 1L));
        }
        else
        {
            codeNum = checked((uint)(-2L * value));
        }

        WriteUe(codeNum);
    }

    public void WriteRbspTrailingBits()
    {
        WriteBit(true);
        while ((_bitPosition & 7) != 0)
        {
            WriteBit(false);
        }
    }

    public byte[] ToArray() => [.. _bytes];

    public static byte[] EscapeRbspToEbsp(ReadOnlySpan<byte> rbsp)
    {
        var output = new List<byte>(rbsp.Length + 8);
        var zeroRun = 0;
        foreach (var b in rbsp)
        {
            if (zeroRun == 2 && b <= 0x03)
            {
                output.Add(0x03);
                zeroRun = 0;
            }

            output.Add(b);
            zeroRun = b == 0x00 ? zeroRun + 1 : 0;
        }

        return [.. output];
    }

    public static byte[] WrapAvcNal(
        byte nalRefIdc,
        byte nalUnitType,
        ReadOnlySpan<byte> rbsp,
        bool fourByteStartCode = true,
        bool escapeRbsp = true)
    {
        var payload = escapeRbsp ? EscapeRbspToEbsp(rbsp) : rbsp.ToArray();
        var startCodeLen = fourByteStartCode ? 4 : 3;
        var result = new byte[startCodeLen + 1 + payload.Length];
        result[startCodeLen - 1] = 0x01;
        result[startCodeLen] = (byte)(((nalRefIdc & 0x03) << 5) | (nalUnitType & 0x1F));
        payload.CopyTo(result, startCodeLen + 1);
        return result;
    }

    public static byte[] WrapMvcNal(
        byte nalRefIdc,
        byte nalUnitType,
        bool nonIdrFlag,
        byte priorityId,
        ushort viewId,
        byte temporalId,
        bool anchorPicFlag,
        bool interViewFlag,
        ReadOnlySpan<byte> rbsp,
        bool svcExtensionFlag = false,
        bool fourByteStartCode = true,
        bool escapeRbsp = true)
    {
        var payload = escapeRbsp ? EscapeRbspToEbsp(rbsp) : rbsp.ToArray();
        var startCodeLen = fourByteStartCode ? 4 : 3;
        var result = new byte[startCodeLen + 4 + payload.Length];
        result[startCodeLen - 1] = 0x01;
        result[startCodeLen] = (byte)(((nalRefIdc & 0x03) << 5) | (nalUnitType & 0x1F));
        result[startCodeLen + 1] = (byte)(
            (svcExtensionFlag ? 0x80 : 0x00) |
            (nonIdrFlag ? 0x40 : 0x00) |
            (priorityId & 0x3F));
        result[startCodeLen + 2] = (byte)((viewId >> 2) & 0xFF);
        result[startCodeLen + 3] = (byte)(
            ((viewId & 0x03) << 6) |
            ((temporalId & 0x07) << 3) |
            (anchorPicFlag ? 0x04 : 0x00) |
            (interViewFlag ? 0x02 : 0x00) |
            0x01); // reserved_one_bit = 1
        payload.CopyTo(result, startCodeLen + 4);
        return result;
    }

    public static byte[] WrapHevcNal(
        byte nalUnitType,
        ReadOnlySpan<byte> rbsp,
        byte layerId = 0,
        byte temporalIdPlus1 = 1,
        bool fourByteStartCode = true,
        bool escapeRbsp = true)
    {
        var payload = escapeRbsp ? EscapeRbspToEbsp(rbsp) : rbsp.ToArray();
        var startCodeLen = fourByteStartCode ? 4 : 3;
        var result = new byte[startCodeLen + 2 + payload.Length];
        result[startCodeLen - 1] = 0x01;
        result[startCodeLen] = (byte)(((nalUnitType & 0x3F) << 1) | ((layerId >> 5) & 0x01));
        result[startCodeLen + 1] = (byte)(((layerId & 0x1F) << 3) | (temporalIdPlus1 & 0x07));
        payload.CopyTo(result, startCodeLen + 2);
        return result;
    }

    public static byte[] Concat(params byte[][] chunks)
    {
        var total = 0;
        foreach (var chunk in chunks)
        {
            total += chunk.Length;
        }

        var combined = new byte[total];
        var offset = 0;
        foreach (var chunk in chunks)
        {
            Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
            offset += chunk.Length;
        }

        return combined;
    }
}
