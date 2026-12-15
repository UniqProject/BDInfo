//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

#nullable enable

using System.Buffers;
using System.Numerics;

namespace BDInfoLib.BDROM;

internal static class TSH26XCommon
{
    internal const int StackUnescapeThreshold = 512;
    internal const byte ExtendedSarIdc = 255;

    private static ReadOnlySpan<byte> StartCode3 => [0x00, 0x00, 0x01];

    internal delegate void RbspHandler<in TContext>(ReadOnlySpan<byte> rbsp, TContext context);

    internal delegate void RbspHandler<in TContext, in TArg>(ReadOnlySpan<byte> rbsp, TContext context, TArg arg);

    internal static bool TryReadNextAnnexBNal(
        ReadOnlySpan<byte> data,
        ref int searchOffset,
        int minNalBytes,
        out ReadOnlySpan<byte> nalUnit,
        out bool hasNextStartCode)
    {
        nalUnit = default;
        hasNextStartCode = false;

        if (minNalBytes <= 0 || searchOffset < 0 || searchOffset > data.Length - (3 + minNalBytes))
        {
            return false;
        }

        var relStart = data[searchOffset..].IndexOf(StartCode3);
        if (relStart < 0)
        {
            searchOffset = data.Length;
            return false;
        }

        var nalStart = searchOffset + relStart + 3;
        if (nalStart + minNalBytes > data.Length)
        {
            searchOffset = data.Length;
            return false;
        }

        var nextRel = data[nalStart..].IndexOf(StartCode3);
        int nalEnd;
        if (nextRel >= 0)
        {
            hasNextStartCode = true;
            var nextCodePos = nalStart + nextRel;
            nalEnd = nextCodePos > nalStart && data[nextCodePos - 1] == 0x00
                ? nextCodePos - 1
                : nextCodePos;
            searchOffset = nextCodePos;
        }
        else
        {
            nalEnd = data.Length;
            searchOffset = data.Length;
        }

        nalUnit = data[nalStart..nalEnd];
        return true;
    }

    internal static void ParseWithRbsp<TContext>(
        ReadOnlySpan<byte> rawPayload,
        TContext context,
        RbspHandler<TContext> handler)
    {
        if (rawPayload.IsEmpty)
        {
            return;
        }

        if (rawPayload.Length <= StackUnescapeThreshold)
        {
            Span<byte> stackBuffer = stackalloc byte[StackUnescapeThreshold];
            var length = UnescapeRbsp(rawPayload, stackBuffer);
            handler(stackBuffer[..length], context);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(rawPayload.Length);
        try
        {
            var length = UnescapeRbsp(rawPayload, rented.AsSpan(0, rawPayload.Length));
            handler(rented.AsSpan(0, length), context);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static void ParseWithRbsp<TContext, TArg>(
        ReadOnlySpan<byte> rawPayload,
        TContext context,
        TArg arg,
        RbspHandler<TContext, TArg> handler)
    {
        if (rawPayload.IsEmpty)
        {
            return;
        }

        if (rawPayload.Length <= StackUnescapeThreshold)
        {
            Span<byte> stackBuffer = stackalloc byte[StackUnescapeThreshold];
            var length = UnescapeRbsp(rawPayload, stackBuffer);
            handler(stackBuffer[..length], context, arg);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(rawPayload.Length);
        try
        {
            var length = UnescapeRbsp(rawPayload, rented.AsSpan(0, rawPayload.Length));
            handler(rented.AsSpan(0, length), context, arg);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static int UnescapeRbsp(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var zeroCount = 0;
        var written = 0;

        foreach (var current in source)
        {
            if (zeroCount >= 2 && current == 0x03)
            {
                // ITU-T H.264 7.4.1 / H.265 7.4.2.1: emulation_prevention_three_byte (0x03 following 0x00 0x00)
                zeroCount = 0;
                continue;
            }

            destination[written++] = current;
            zeroCount = current == 0x00 ? zeroCount + 1 : 0;
        }

        return written;
    }

    // ITU-T H.264 Table E-1 / H.265 Table E.1: Meaning of sample aspect ratio indicator (aspect_ratio_idc)
    internal static (uint SarWidth, uint SarHeight) ResolveSampleAspectRatio(
        bool aspectRatioInfoPresentFlag,
        byte aspectRatioIdc,
        ushort sarWidth,
        ushort sarHeight)
    {
        if (!aspectRatioInfoPresentFlag)
        {
            return (1U, 1U);
        }

        return aspectRatioIdc switch
        {
            1 => (1U, 1U),
            2 => (12U, 11U),
            3 => (10U, 11U),
            4 => (16U, 11U),
            5 => (40U, 33U),
            6 => (24U, 11U),
            7 => (20U, 11U),
            8 => (32U, 11U),
            9 => (80U, 33U),
            10 => (18U, 11U),
            11 => (15U, 11U),
            12 => (64U, 33U),
            13 => (160U, 99U),
            14 => (4U, 3U),
            15 => (3U, 2U),
            16 => (2U, 1U),
            ExtendedSarIdc when sarWidth > 0 && sarHeight > 0 => (sarWidth, sarHeight),
            _ => (1U, 1U)
        };
    }

    internal static ulong GreatestCommonDivisor(ulong a, ulong b)
    {
        while (b != 0)
        {
            var remainder = a % b;
            a = b;
            b = remainder;
        }

        return a;
    }

    internal static void SyncBitstreamVideoFields(TSVideoStream source, TSVideoStream target)
    {
        if (!string.IsNullOrEmpty(source.EncodingProfile) && target.EncodingProfile != source.EncodingProfile)
            target.EncodingProfile = source.EncodingProfile;

        if ((target.Width == 0 || target.WidthFromBitstream) && source.Width > 0)
        {
            target.Width = source.Width;
            target.WidthFromBitstream = true;
        }

        if ((target.Height == 0 || target.HeightFromBitstream) && source.Height > 0)
        {
            target.Height = source.Height;
            target.HeightFromBitstream = true;
        }

        if (target.VideoFormat == TSVideoFormat.Unknown || target.IsInterlacedFromBitstream)
        {
            target.IsInterlaced = source.IsInterlaced;
            target.IsInterlacedFromBitstream = true;
        }

        if (target.FrameRateEnumerator == 0 || target.FrameRateDenominator == 0 || target.FrameRateFromBitstream)
        {
            if (source is { FrameRateEnumerator: > 0, FrameRateDenominator: > 0 })
            {
                target.FrameRateEnumerator = source.FrameRateEnumerator;
                target.FrameRateDenominator = source.FrameRateDenominator;
                target.FrameRateFromBitstream = true;
            }
            else if (target.FrameRateFromBitstream)
            {
                target.FrameRateEnumerator = 0;
                target.FrameRateDenominator = 0;
                target.FrameRateFromBitstream = false;
            }
        }

        if (target.AspectRatio == TSAspectRatio.Unknown || target.AspectRatioFromBitstream)
        {
            target.AspectRatio = source.AspectRatio;
            target.AspectRatioFromBitstream = source.AspectRatio != TSAspectRatio.Unknown;
        }
    }
}

internal ref struct RbspBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly long _totalBits;
    private readonly long _rbspPayloadBits;
    private readonly bool _hasStopBit;
    private long _bitOffset;

    public RbspBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _totalBits = (long)data.Length * 8;
        _rbspPayloadBits = ComputeRbspPayloadBits(data, out _hasStopBit);
        _bitOffset = 0;
    }

    private static long ComputeRbspPayloadBits(ReadOnlySpan<byte> data, out bool hasStopBit)
    {
        for (var i = data.Length - 1; i >= 0; i--)
        {
            var b = data[i];
            if (b == 0)
            {
                continue;
            }

            var trailingZeros = BitOperations.TrailingZeroCount(b);
            hasStopBit = true;
            return i * 8L + (7 - trailingZeros);
        }

        hasStopBit = false;
        return 0;
    }

    public long BitOffset => _bitOffset;

    public long RbspPayloadBits => _rbspPayloadBits;

    public bool HasValidStopBit => _hasStopBit;

    public bool HasMoreRbspData() => _hasStopBit && _bitOffset < _rbspPayloadBits;

    public bool ValidateRbspTrailingBits(bool allowExtensionData = false) =>
        _hasStopBit && (allowExtensionData ? _bitOffset <= _rbspPayloadBits : _bitOffset == _rbspPayloadBits);

    public bool TryReadBit(out bool value)
    {
        if (_bitOffset >= _totalBits)
        {
            value = false;
            return false;
        }

        var byteIndex = (int)(_bitOffset >> 3);
        var bitShift = 7 - (int)(_bitOffset & 7);
        _bitOffset++;
        value = ((_data[byteIndex] >> bitShift) & 1) != 0;
        return true;
    }

    public bool TryReadBits(int count, out uint value)
    {
        if ((uint)count > 32 || _bitOffset + count > _totalBits)
        {
            value = 0;
            return false;
        }

        var result = 0U;
        for (var i = 0; i < count; i++)
        {
            var byteIndex = (int)(_bitOffset >> 3);
            var bitShift = 7 - (int)(_bitOffset & 7);
            _bitOffset++;
            result = (result << 1) | (uint)((_data[byteIndex] >> bitShift) & 1);
        }

        value = result;
        return true;
    }

    public bool TrySkipBits(long count)
    {
        if (count < 0 || _bitOffset + count > _totalBits)
        {
            return false;
        }

        _bitOffset += count;
        return true;
    }

    public bool TryReadUe(out uint value)
    {
        var leadingZeroBits = 0;
        while (true)
        {
            if (!TryReadBit(out var bit))
            {
                value = 0;
                return false;
            }

            if (bit)
            {
                break;
            }

            if (++leadingZeroBits <= 31)
            {
                continue;
            }

            value = 0;
            return false;
        }

        if (leadingZeroBits == 0)
        {
            value = 0;
            return true;
        }

        if (!TryReadBits(leadingZeroBits, out var suffix))
        {
            value = 0;
            return false;
        }

        var codeNum = (1UL << leadingZeroBits) - 1UL + suffix;
        if (codeNum > uint.MaxValue)
        {
            value = 0;
            return false;
        }

        value = (uint)codeNum;
        return true;
    }

    public bool TryReadSe(out int value)
    {
        if (!TryReadUe(out var codeNum))
        {
            value = 0;
            return false;
        }

        var magnitude = (codeNum + 1L) >> 1;
        var signedValue = (codeNum & 1U) != 0 ? magnitude : -magnitude;
        if (signedValue is < int.MinValue or > int.MaxValue)
        {
            value = 0;
            return false;
        }

        value = (int)signedValue;
        return true;
    }

    public bool TrySkipUe() => TryReadUe(out _);

    public bool TrySkipSe() => TryReadSe(out _);

    public bool TrySkipUeMulti(int count)
    {
        if (count < 0)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!TryReadUe(out _))
            {
                return false;
            }
        }

        return true;
    }
}
