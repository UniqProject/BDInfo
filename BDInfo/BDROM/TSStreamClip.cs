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

using System.Numerics;

namespace BDInfoLib.BDROM;

public class TSStreamClip
{
    public const double TicksPerSecond90KHz = 90000.0;
    public const double TicksPerSecond45KHz = 45000.0;

    public int AngleIndex = 0;
    public string Name;
    public double TimeIn;
    public double TimeOut;
    public double RelativeTimeIn;
    public double RelativeTimeOut;
    public double Length;
    public double RelativeLength;

    public ulong FileSize;
    public ulong InterleavedFileSize;
    public ulong PayloadBytes = 0;
    public ulong PacketCount = 0;
    public double PacketSeconds = 0;

    public List<double> Chapters = new();

    public TSStreamFile StreamFile;
    public TSStreamClipFile StreamClipFile;
    public TSStreamClip PairedMainClip;
    public TSStreamClip DependentStreamClip;
    public bool IsDependentViewClip;

    public TSStreamClip(TSStreamFile streamFile, TSStreamClipFile streamClipFile)
    {
        if (streamFile != null)
        {
            Name = streamFile.Name;
            StreamFile = streamFile;

            if (StreamFile.FileInfo != null)
                FileSize = (ulong)StreamFile.FileInfo.Length;

            if (StreamFile.InterleavedFile is { FileInfo: { } }) 
                InterleavedFileSize = (ulong)StreamFile.InterleavedFile.FileInfo.Length;
        }
        StreamClipFile = streamClipFile;
    }

    public string DisplayName
    {
        get
        {
            if (StreamFile is { InterleavedFile: { } } && BDInfoLibSettings.EnableSSIF)
            {
                return StreamFile.InterleavedFile.Name;
            }
            return Name;
        }
    }

    public ulong PacketSize => PacketCount * 192;

    public ulong PacketBitRate
    {
        get
        {
            if (PacketSeconds > 0)
            {
                return (ulong)Math.Round(PacketSize * 8.0 / PacketSeconds);
            }
            return 0;
        }
    }

    public bool HasTimeRange => TimeOutTicks90KHz > TimeInTicks90KHz;

    public long TimeInTicks90KHz => ConvertSecondsTo90KHzTicks(TimeIn);

    public long TimeOutTicks90KHz => ConvertSecondsTo90KHzTicks(TimeOut);

    public static long ConvertSecondsTo90KHzTicks(double seconds) =>
        (long)Math.Round(seconds * TicksPerSecond90KHz);

    public static double Convert90KHzToSeconds(BigInteger ticks) =>
        (double)ticks / TicksPerSecond90KHz;

    public static double Convert90KHzToSeconds(ulong ticks) =>
        ticks / TicksPerSecond90KHz;

    public static double Convert45KHzToSeconds(long ticks) =>
        ticks / TicksPerSecond45KHz;

    public bool ContainsPtsTicks90KHz(long ptsTicks90KHz)
    {
        var inTicks = TimeInTicks90KHz;
        var outTicks = TimeOutTicks90KHz;
        return outTicks > inTicks && ptsTicks90KHz >= inTicks && ptsTicks90KHz < outTicks;
    }

    public bool ContainsTimestamp(double timestampSeconds) =>
        ContainsPtsTicks90KHz(ConvertSecondsTo90KHzTicks(timestampSeconds));

    public double ClampEndTimestamp(double endTimestampSeconds) =>
        TimeOut > TimeIn ? Math.Min(endTimestampSeconds, TimeOut) : endTimestampSeconds;

    public double MapToPlaylistTime(double timestampSeconds) =>
        timestampSeconds - TimeIn + RelativeTimeIn;

    public ulong GetEstimatedSize(bool enableSsif) =>
        enableSsif && InterleavedFileSize > 0 ? InterleavedFileSize : FileSize;

    public bool IsCompatible(TSStreamClip clip)
    {
        foreach (var stream1 in StreamFile.Streams.Values)
        {
            if (!clip.StreamFile.Streams.ContainsKey(stream1.PID)) continue;

            var stream2 = clip.StreamFile.Streams[stream1.PID];
            if (stream1.StreamType != stream2.StreamType)
            {
                return false;
            }
        }
        return true;
    }
}