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

namespace BDInfoLib.BDROM;

public class TSStreamBuffer
{
    internal const int MaxBufferSize = 5242880;

    private readonly byte[] _buffer = new byte[MaxBufferSize];
    private int _bufferLength;
    private int _position;
    private int _skipBits;

    public int TransferLength { get; set; }

    public bool IsClipped { get; private set; }

    public long Length => _bufferLength;

    public long Position => _position;

    internal ReadOnlySpan<byte> UnreadSpan => _buffer.AsSpan(_position, _bufferLength - _position);

    public void Add(byte[] buffer, int offset, int length)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        if (length <= 0)
        {
            return;
        }

        if ((uint)offset > (uint)buffer.Length || length > buffer.Length - offset)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        TransferLength += length;

        var available = _buffer.Length - _bufferLength;
        if (length > available)
        {
            IsClipped = true;
            length = available;
        }

        if (length <= 0)
        {
            return;
        }

        Array.Copy(buffer, offset, _buffer, _bufferLength, length);
        _bufferLength += length;
    }

    public void Seek(long offset, SeekOrigin loc)
    {
        var target = loc switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _bufferLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(loc))
        };

        if (target < 0 || target > _bufferLength)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        _position = (int)target;
    }

    public void Reset()
    {
        _bufferLength = 0;
        _position = 0;
        _skipBits = 0;
        TransferLength = 0;
        IsClipped = false;
    }

    public void BeginRead()
    {
        _position = 0;
        _skipBits = 0;
    }

    public void EndRead()
    {
        _skipBits = 0;
    }

    public byte[] ReadBytes(int bytes)
    {
        if (bytes < 0 || (long)_position + bytes > _bufferLength)
        {
            return null;
        }

        if (bytes == 0)
        {
            return Array.Empty<byte>();
        }

        var value = new byte[bytes];
        Array.Copy(_buffer, _position, value, 0, bytes);
        _position += bytes;
        return value;
    }

    internal int Read(Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        var remaining = _bufferLength - _position;
        if (remaining <= 0)
        {
            return 0;
        }

        var toRead = Math.Min(destination.Length, remaining);
        _buffer.AsSpan(_position, toRead).CopyTo(destination);
        _position += toRead;
        _skipBits = 0;
        return toRead;
    }

    public byte ReadByte(bool skipH26XEmulationByte)
    {
        return TryReadByteCore(skipH26XEmulationByte, out var value, out _) ? value : (byte)0;
    }

    public byte ReadByte()
    {
        return ReadByte(false);
    }

    public bool ReadBool(bool skipH26XEmulationByte)
    {
        return TryReadBitsCore(1, skipH26XEmulationByte, out var value) && value != 0;
    }

    public bool ReadBool()
    {
        return ReadBool(false);
    }

    public ushort ReadBits2(int bits, bool skipH26XEmulationByte)
    {
        if ((uint)bits > 16)
        {
            return 0;
        }

        return TryReadBitsCore(bits, skipH26XEmulationByte, out var value) ? (ushort)value : (ushort)0;
    }

    public ushort ReadBits2(int bits)
    {
        return ReadBits2(bits, false);
    }

    public uint ReadBits4(int bits, bool skipH26XEmulationByte)
    {
        if ((uint)bits > 32)
        {
            return 0;
        }

        return TryReadBitsCore(bits, skipH26XEmulationByte, out var value) ? (uint)value : 0U;
    }

    public uint ReadBits4(int bits)
    {
        return ReadBits4(bits, false);
    }

    public ulong ReadBits8(int bits, bool skipH26XEmulationByte)
    {
        if ((uint)bits > 64)
        {
            return 0UL;
        }

        return TryReadBitsCore(bits, skipH26XEmulationByte, out var value) ? value : 0UL;
    }

    public ulong ReadBits8(int bits)
    {
        return ReadBits8(bits, false);
    }

    public void BSSkipBits(int bits, bool skipH26XEmulationByte)
    {
        if (bits <= 0)
        {
            return;
        }

        if (!skipH26XEmulationByte)
        {
            if (DataBitStreamRemain() < bits)
            {
                return;
            }

            var totalBits = (long)_skipBits + bits;
            _position += (int)(totalBits >> 3);
            _skipBits = (int)(totalBits & 7);
            return;
        }

        var savedPos = _position;
        var savedSkipBits = _skipBits;
        var remaining = bits;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, 64);
            if (!TryReadBitsCore(chunk, true, out _))
            {
                _position = savedPos;
                _skipBits = savedSkipBits;
                return;
            }

            remaining -= chunk;
        }
    }

    public void BSSkipBits(int bits)
    {
        BSSkipBits(bits, false);
    }

    public void BSSkipNextByte()
    {
        if (_skipBits > 0)
        {
            BSSkipBits(8 - _skipBits);
        }
    }

    public void BSResetBits()
    {
        _skipBits = 0;
    }

    public void BSSkipBytes(int bytes, bool skipH26XEmulationByte)
    {
        if (bytes == 0)
        {
            return;
        }

        if (bytes > 0)
        {
            if (!skipH26XEmulationByte)
            {
                if ((long)_position + bytes > _bufferLength)
                {
                    return;
                }

                _position += bytes;
                return;
            }

            var savedPos = _position;
            for (var i = 0; i < bytes; i++)
            {
                if (!TryReadByteCore(true, out _, out _))
                {
                    _position = savedPos;
                    return;
                }
            }
        }
        else
        {
            var target = (long)_position + (_skipBits >> 3) + bytes;
            if (target < 0 || target > _bufferLength)
            {
                return;
            }

            _position = (int)target;
        }
    }

    public void BSSkipBytes(int bytes)
    {
        BSSkipBytes(bytes, false);
    }

    public uint ReadExp(bool skipH26XEmulationByte)
    {
        return TryReadExpCore(skipH26XEmulationByte, out var value) ? value : 0U;
    }

    public uint ReadExp()
    {
        return ReadExp(false);
    }

    public void SkipExp(bool skipH26XEmulationByte)
    {
        TryReadExpCore(skipH26XEmulationByte, out _);
    }

    public void SkipExp()
    {
        SkipExp(false);
    }

    public void SkipExpMulti(int num, bool skipH26XEmulationByte)
    {
        var savedPos = _position;
        var savedSkipBits = _skipBits;
        for (var i = 0; i < num; i++)
        {
            if (!TryReadExpCore(skipH26XEmulationByte, out _))
            {
                _position = savedPos;
                _skipBits = savedSkipBits;
                return;
            }
        }
    }

    public void SkipExpMulti(int num)
    {
        SkipExpMulti(num, false);
    }

    public long DataBitStreamRemain()
    {
        return (long)(_bufferLength - _position) * 8 - _skipBits;
    }

    public long DataBitStreamRemainBytes()
    {
        return _bufferLength - _position;
    }

    private bool TryReadByteCore(bool skipH26XEmulationByte, out byte value, out int bytePhysicalIndex)
    {
        if (_position >= _bufferLength)
        {
            value = 0;
            bytePhysicalIndex = _position;
            return false;
        }

        var pos = _position;
        var current = _buffer[pos];
        if (skipH26XEmulationByte &&
            current == 0x03 &&
            pos >= 2 &&
            _buffer[pos - 2] == 0x00 &&
            _buffer[pos - 1] == 0x00)
        {
            if (pos + 1 >= _bufferLength)
            {
                value = 0;
                bytePhysicalIndex = pos;
                return false;
            }

            bytePhysicalIndex = pos + 1;
            value = _buffer[bytePhysicalIndex];
            _position = pos + 2;
            return true;
        }

        bytePhysicalIndex = pos;
        value = current;
        _position = pos + 1;
        return true;
    }

    private bool TryReadBitsCore(int bits, bool skipH26XEmulationByte, out ulong value)
    {
        if (bits == 0)
        {
            value = 0UL;
            return true;
        }

        if ((uint)bits > 64 || DataBitStreamRemain() < bits)
        {
            value = 0UL;
            return false;
        }

        var savedPos = _position;
        var savedSkipBits = _skipBits;

        var totalBitsFromByteStart = savedSkipBits + bits;
        var bytesToFetch = (totalBitsFromByteStart + 7) >> 3;

        Span<byte> fetched = stackalloc byte[9];
        var lastBytePhysicalIndex = savedPos;

        for (var i = 0; i < bytesToFetch; i++)
        {
            if (i == 0 && savedSkipBits > 0)
            {
                if (_position >= _bufferLength)
                {
                    _position = savedPos;
                    _skipBits = savedSkipBits;
                    value = 0UL;
                    return false;
                }

                lastBytePhysicalIndex = _position;
                fetched[0] = _buffer[_position++];
                continue;
            }

            if (!TryReadByteCore(skipH26XEmulationByte, out fetched[i], out lastBytePhysicalIndex))
            {
                _position = savedPos;
                _skipBits = savedSkipBits;
                value = 0UL;
                return false;
            }
        }

        UInt128 accumulator = 0;
        for (var i = 0; i < bytesToFetch; i++)
        {
            accumulator = (accumulator << 8) | fetched[i];
        }

        var trailingUnusedBits = bytesToFetch * 8 - totalBitsFromByteStart;
        var shifted = accumulator >> trailingUnusedBits;
        value = bits == 64
            ? (ulong)shifted
            : (ulong)shifted & ((1UL << bits) - 1UL);

        var newSkipBits = totalBitsFromByteStart & 7;
        if (newSkipBits == 0)
        {
            _skipBits = 0;
        }
        else
        {
            _position = lastBytePhysicalIndex;
            _skipBits = newSkipBits;
        }

        return true;
    }

    private bool TryReadExpCore(bool skipH26XEmulationByte, out uint value)
    {
        var savedPos = _position;
        var savedSkipBits = _skipBits;

        var leadingZeroes = 0;
        while (true)
        {
            if (!TryReadBitsCore(1, skipH26XEmulationByte, out var bit))
            {
                _position = savedPos;
                _skipBits = savedSkipBits;
                value = 0U;
                return false;
            }

            if (bit != 0)
            {
                break;
            }

            if (++leadingZeroes > 31)
            {
                _position = savedPos;
                _skipBits = savedSkipBits;
                value = 0U;
                return false;
            }
        }

        if (leadingZeroes == 0)
        {
            value = 0U;
            return true;
        }

        if (!TryReadBitsCore(leadingZeroes, skipH26XEmulationByte, out var suffix))
        {
            _position = savedPos;
            _skipBits = savedSkipBits;
            value = 0U;
            return false;
        }

        var codeNum = (1UL << leadingZeroes) - 1UL + suffix;
        if (codeNum > uint.MaxValue)
        {
            _position = savedPos;
            _skipBits = savedSkipBits;
            value = 0U;
            return false;
        }

        value = (uint)codeNum;
        return true;
    }
}
