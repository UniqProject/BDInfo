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

using System.Diagnostics;
using System.Numerics;
using BDInfoLib.BDROM.IO;

namespace BDInfoLib.BDROM;

public class TSStreamState
{
    public ulong TransferCount;

    public string StreamTag;

    public ulong TotalPackets;
    public ulong WindowPackets;
    public ulong PendingPesPackets;

    public ulong TotalBytes;
    public ulong WindowBytes;

    public long PeakTransferLength;
    public long PeakTransferRate;

    public double TransferMarker = 0;
    public double TransferInterval = 0;

    public TSStreamBuffer StreamBuffer = new();

    public uint Parse;
    public bool TransferState;
    public int TransferLength;
    public int PacketLength;
    public bool PacketLengthVariable;
    internal bool IsUnspecifiedLengthPes { get; set; }
    public byte PacketLengthParse;
    public byte PacketParse;

    public byte PTSParse;
    public BigInteger PTS = 0;
    public ulong PTSTemp;
    public BigInteger PTSLast = 0;
    public BigInteger PTSPrev = 0;
    public BigInteger PTSDiff = 0;
    public ulong PTSCount;
    public BigInteger PTSTransfer = 0;

    public byte DTSParse;
    public BigInteger DTSTemp = 0;
    public BigInteger DTSPrev = 0;

    public byte PESHeaderLength;
    public byte PESHeaderFlags;
#if DEBUG && !BETA
    public byte PESHeaderIndex = 0;
    public byte[] PESHeader = new byte[256 + 9];
#endif
}

public class TSPacketParser
{
    public bool SyncState;
    public byte TimeCodeParse = 4;
    public byte PacketLength;
    public byte HeaderParse;

    public uint TimeCode;
    public byte TransportErrorIndicator;
    public byte PayloadUnitStartIndicator;
    public byte TransportPriority;
    public ushort PID;
    public byte TransportScramblingControl;
    public byte AdaptionFieldControl;

    public bool AdaptionFieldState;
    public byte AdaptionFieldParse;
    public byte AdaptionFieldLength;
    public bool VariablePacketEnd;

    public ushort PCRPID = 0xFFFF;
    public byte PCRParse;
    public BigInteger PreviousPCR = 0;
    public BigInteger PCR = 0;
    public BigInteger PCRCount = 0;
    public BigInteger PTSFirst = ulong.MaxValue;
    public BigInteger PTSLast = ulong.MinValue;
    public BigInteger PTSDiff = 0;

    public byte[] PAT = new byte[1024];
    public bool PATSectionStart;
    public byte PATPointerField;
    public uint PATOffset;
    public byte PATSectionLengthParse;
    public ushort PATSectionLength;
    public uint PATSectionParse;
    public bool PATTransferState;
    public byte PATSectionNumber;
    public byte PATLastSectionNumber;

    public ushort TransportStreamId = 0xFFFF;

    public List<TSDescriptor> PMTProgramDescriptors = new();
    public ushort PMTPID = 0xFFFF;
    public Dictionary<ushort, byte[]> PMT = new();
    public bool PMTSectionStart;
    public ushort PMTProgramInfoLength;
    public byte PMTProgramDescriptor;
    public byte PMTProgramDescriptorLengthParse;
    public byte PMTProgramDescriptorLength;
    public ushort PMTStreamInfoLength = 0;
    public uint PMTStreamDescriptorLengthParse = 0;
    public uint PMTStreamDescriptorLength = 0;
    public byte PMTPointerField;
    public uint PMTOffset;
    public uint PMTSectionLengthParse;
    public ushort PMTSectionLength;
    public uint PMTSectionParse;
    public bool PMTTransferState;
    public byte PMTSectionNumber;
    public byte PMTLastSectionNumber;

    public byte PMTTemp;

    public TSStream Stream;
    public TSStreamState StreamState;

    public ulong TotalPackets;

    internal ushort ActiveVideoPid;
    internal BigInteger ActiveVideoPts;
    internal bool HasActiveVideoPts;
}

public class TSStreamDiagnostics
{
    public ulong Bytes;
    public ulong Packets;
    public double Marker;
    public double Interval;
    public string Tag;
}

public class TSStreamFile
{
    public bool AbortScan = false;
    public IFileInfo FileInfo;
    public string Name;
    public long Size;
    public double Length;

    public TSInterleavedFile InterleavedFile = null;

    private readonly Dictionary<ushort, TSStreamState> _streamStates = new();

    public Dictionary<ushort, TSStream> Streams = new();

    public Dictionary<ushort, List<TSStreamDiagnostics>> StreamDiagnostics = new();

    private Dictionary<ushort, TSStream> _stagedStreams;
    private Dictionary<ushort, List<TSStreamDiagnostics>> _stagedDiagnostics;
    private double _stagedLength;

    private Dictionary<ushort, TSStream> ActiveStreams => _stagedStreams ?? Streams;
    private Dictionary<ushort, List<TSStreamDiagnostics>> ActiveDiagnostics => _stagedDiagnostics ?? StreamDiagnostics;

    private sealed record PlaylistScanClips(
        TSPlaylistFile Playlist,
        List<TSStreamClip> AllMatchingClips,
        List<TSStreamClip> MainAngleClips,
        List<TSStreamClip>[] AngleClips);

    private List<TSPlaylistFile> _playlists;
    private List<PlaylistScanClips> _playlistScanCache = [];

    public TSStreamFile(IFileInfo fileInfo)
    {
        FileInfo = fileInfo;
        Name = fileInfo.Name.ToUpper();
    }

    public string DisplayName
    {
        get
        {
            if (BDInfoLibSettings.EnableSSIF &&
                InterleavedFile != null)
            {
                return InterleavedFile.Name;
            }
            return Name;
        }
    }

    public string GetFilePath()
    {
        return !string.IsNullOrEmpty(FileInfo.FullName) ? FileInfo.FullName : string.Empty;
    }

    private bool ScanStream(
        TSStream stream,
        TSStreamState streamState,
        TSStreamBuffer buffer,
        bool isFullScan,
        bool isEndOfStream = false)
    {
        streamState.StreamTag = null;

        long bitrate = 0;
        if (stream is { IsAudioStream: true } && streamState.PTSTransfer > 0)
        {
            bitrate = (long)Math.Round(
                buffer.TransferLength * 8.0 /
                ((double)streamState.PTSTransfer / 90000));

            if (bitrate > streamState.PeakTransferRate)
            {
                streamState.PeakTransferRate = bitrate;
            }
        }
        if (buffer.TransferLength > streamState.PeakTransferLength)
        {
            streamState.PeakTransferLength = buffer.TransferLength;
        }

        buffer.BeginRead();
        switch (stream.StreamType)
        {
            case TSStreamType.MPEG2_VIDEO:
                TSCodecMPEG2.Scan(
                    (TSVideoStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.AVC_VIDEO:
                TSCodecAVC.Scan(
                    (TSVideoStream)stream, buffer, ref streamState.StreamTag, isFullScan, isEndOfStream);
                SyncAvcMetadata((TSVideoStream)stream);
                break;

            case TSStreamType.MVC_VIDEO:
                TSCodecMVC.Scan(
                    (TSVideoStream)stream,
                    buffer,
                    ref streamState.StreamTag,
                    isFullScan,
                    isEndOfStream,
                    pesPts90KHz: streamState.PTSCount > 0 ? (ulong)(streamState.PTS & 0x1_FFFF_FFFFUL) : null);
                break;

            case TSStreamType.HEVC_VIDEO:
                TSCodecHEVC.Scan(
                    (TSVideoStream)stream, buffer, ref streamState.StreamTag, isFullScan, isEndOfStream);
                SyncHevcMetadata();
                break;

            case TSStreamType.VC1_VIDEO:
                TSCodecVC1.Scan(
                    (TSVideoStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.MPEG1_AUDIO:
            case TSStreamType.MPEG2_AUDIO:
                TSCodecMPA.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.MPEG2_AAC_AUDIO:
            case TSStreamType.MPEG4_AAC_AUDIO:
                TSCodecAAC.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.AC3_AUDIO:
                TSCodecAC3.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.AC3_PLUS_AUDIO:
            case TSStreamType.AC3_PLUS_SECONDARY_AUDIO:
                TSCodecAC3.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.AC3_TRUE_HD_AUDIO:
                TSCodecTrueHD.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                SyncTrueHdMetadata((TSAudioStream)stream);
                break;

            case TSStreamType.LPCM_AUDIO:
                TSCodecLPCM.Scan(
                    (TSAudioStream)stream, buffer, ref streamState.StreamTag);
                break;

            case TSStreamType.DTS_AUDIO:
                TSCodecDTS.Scan(
                    (TSAudioStream)stream, buffer, bitrate, ref streamState.StreamTag);
                SyncDtsMetadata((TSAudioStream)stream);
                break;

            case TSStreamType.DTS_HD_AUDIO:
            case TSStreamType.DTS_HD_MASTER_AUDIO:
            case TSStreamType.DTS_HD_SECONDARY_AUDIO:
                TSCodecDTSHD.Scan(
                    (TSAudioStream)stream, buffer, bitrate, ref streamState.StreamTag);
                SyncDtsHdMetadata((TSAudioStream)stream);
                break;

            case TSStreamType.PRESENTATION_GRAPHICS:
                if (isFullScan)
                    TSCodecPGS.Scan(
                        (TSGraphicsStream)stream, buffer, ref streamState.StreamTag);
                else
                    stream.IsInitialized = true;
                break;

            default:
                stream.IsInitialized = true;
                break;
        }
        buffer.EndRead();
        streamState.StreamBuffer.Reset();

        var isAVC = false;
        var isMVC = false;
        foreach (var finishedStream in ActiveStreams.Values)
        {
            if (!finishedStream.IsInitialized)
            {
                return false;
            }
            if (!isFullScan &&
                !isEndOfStream &&
                finishedStream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } hevcStream &&
                TSCodecHEVC.NeedsQuickScanMetadata(hevcStream))
            {
                return false;
            }
            if (!isFullScan &&
                !isEndOfStream &&
                finishedStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } mvcStream &&
                TSCodecMVC.NeedsQuickScanMetadata(mvcStream))
            {
                return false;
            }
            if (!isFullScan &&
                !isEndOfStream &&
                finishedStream is TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO } trueHdStream &&
                TSCodecTrueHD.NeedsBitDepthResolution(trueHdStream) &&
                _streamStates.TryGetValue(trueHdStream.PID, out var thdState) &&
                thdState.TransferCount < TSCodecTrueHD.MaxQuickScanBitDepthPesPackets)
            {
                return false;
            }
            if (!isFullScan &&
                !isEndOfStream &&
                finishedStream is TSAudioStream
                {
                    StreamType: TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO
                } dtsHdStream &&
                TSCodecDTSHD.NeedsQuickScanPresentationMetadata(
                    dtsHdStream,
                    _streamStates.TryGetValue(dtsHdStream.PID, out var dtsHdState) ? dtsHdState.TransferCount : 0))
            {
                return false;
            }
            switch (finishedStream.StreamType)
            {
                case TSStreamType.AVC_VIDEO:
                    isAVC = true;
                    break;
                case TSStreamType.MVC_VIDEO:
                    isMVC = true;
                    break;
            }
        }
        if (BDInfoLibSettings.EnableSSIF && InterleavedFile != null && isMVC && !isAVC)
        {
            return false;
        }
        return true;
    }

    private void UpdateStreamBitrates(ushort ptsPid, BigInteger pts, BigInteger ptsDiff, bool hasPts = true)
    {
        if (_playlists == null) return;

        var activeStreams = ActiveStreams;
        foreach (var pid in _streamStates.Keys
                     .Where(pid => !activeStreams.ContainsKey(pid) || !activeStreams[pid].IsVideoStream || pid == ptsPid)
                     .Where(pid => _streamStates[pid].WindowPackets != 0 || _streamStates[pid].WindowBytes != 0))
        {
            UpdateStreamBitrate(pid, ptsPid, pts, ptsDiff, hasPts);
        }

        foreach (var playlist in _playlists)
        {
            var packetSeconds = playlist.StreamClips
                .Where(clip => clip.AngleIndex == 0)
                .Sum(clip => Math.Max(
                    clip.PacketSeconds,
                    TSPlaylistFile.IsDependentClipActive(clip.DependentStreamClip)
                        ? clip.DependentStreamClip.PacketSeconds
                        : 0));

            if (!(packetSeconds > 0)) continue;

            foreach (var playlistStream in playlist.SortedStreams.Where(playlistStream => playlistStream.IsVBR))
            {
                playlistStream.BitRate = (long)Math.Round(playlistStream.PayloadBytes * 8.0 / packetSeconds);
            }
        }
    }

    private void UpdateStreamBitrate(ushort pid, ushort ptspid, BigInteger pts, BigInteger ptsDiff, bool hasPts)
    {
        if (_playlists == null) return;

        var streamState = _streamStates[pid];
        var ptsTicks = (long)pts;
        var streamTime = TSStreamClip.Convert90KHzToSeconds(pts);
        var streamInterval = TSStreamClip.Convert90KHzToSeconds(ptsDiff);
        var streamOffset = streamTime + streamInterval;

        foreach (var entry in _playlistScanCache)
        {
            var playlist = entry.Playlist;
            foreach (var clip in entry.AllMatchingClips)
            {
                if (hasPts && clip.HasTimeRange && !clip.ContainsPtsTicks90KHz(ptsTicks))
                    continue;

                clip.PayloadBytes += streamState.WindowBytes;
                clip.PacketCount += streamState.WindowPackets;

                var clampedOffset = clip.ClampEndTimestamp(streamOffset);
                if (clampedOffset > clip.TimeIn &&
                    clampedOffset - clip.TimeIn > clip.PacketSeconds)
                {
                    clip.PacketSeconds = clampedOffset - clip.TimeIn;
                }

                var playlistStreams = playlist.Streams;
                var effectiveAngleIndex = clip.IsDependentViewClip
                    ? clip.PairedMainClip?.AngleIndex ?? 0
                    : clip.AngleIndex;
                if (effectiveAngleIndex > 0 &&
                    effectiveAngleIndex < playlist.AngleStreams.Count + 1)
                {
                    playlistStreams = playlist.AngleStreams[effectiveAngleIndex - 1];
                }

                if (!playlistStreams.ContainsKey(pid)) continue;

                var stream = playlistStreams[pid];

                stream.PayloadBytes += streamState.WindowBytes;
                stream.PacketCount += streamState.WindowPackets;

                if (stream.IsVideoStream)
                {
                    var effectiveInterval = clip.HasTimeRange
                        ? Math.Max(0.0, clampedOffset - Math.Max(streamTime, clip.TimeIn))
                        : streamInterval;
                    stream.PacketSeconds += effectiveInterval;

                    if (stream.PacketSeconds > 0)
                    {
                        stream.ActiveBitRate = (long)Math.Round(
                            stream.PayloadBytes * 8.0 /
                            stream.PacketSeconds);
                    }
                }

                if (stream.StreamType == TSStreamType.AC3_TRUE_HD_AUDIO && ((TSAudioStream)stream).CoreStream != null)
                {
                    stream.ActiveBitRate -= ((TSAudioStream)stream).CoreStream.BitRate;
                }
            }
        }

        if (ActiveStreams.TryGetValue(pid, out var activeStream))
        {
            activeStream.PayloadBytes += streamState.WindowBytes;
            activeStream.PacketCount += streamState.WindowPackets;

            if (activeStream.IsVideoStream)
            {
                var diag = new TSStreamDiagnostics
                {
                    Marker = streamTime,
                    Interval = streamInterval,
                    Bytes = streamState.WindowBytes,
                    Packets = streamState.WindowPackets,
                    Tag = streamState.StreamTag
                };
                ActiveDiagnostics[pid].Add(diag);
                streamState.StreamTag = null;

                activeStream.PacketSeconds += streamInterval;
            }
        }
        streamState.WindowPackets = 0;
        streamState.WindowBytes = 0;
    }

    public void Scan(List<TSPlaylistFile> playlists, bool isFullScan)
    {
        if (playlists == null || playlists.Count == 0)
        {
            return;
        }

        var previousSize = Size;
        var previousLength = Length;
        var scanSucceeded = false;
        const int dataSize = 5242880;
        Stream fileStream = null;
        try
        {
            _playlists = playlists;
            _playlistScanCache = BuildPlaylistScanCache(playlists);
            _stagedStreams = new Dictionary<ushort, TSStream>();
            _stagedDiagnostics = new Dictionary<ushort, List<TSStreamDiagnostics>>();
            _stagedLength = 0;
            _streamStates.Clear();

            if (BDInfoLibSettings.EnableSSIF && InterleavedFile != null)
            {
                if (InterleavedFile.FileInfo != null)
                    fileStream = InterleavedFile.FileInfo.OpenRead();
            }
            else
            {
                fileStream = FileInfo.OpenRead();
            }

            Size = 0;

            var parser = new TSPacketParser();

            var buffer = new byte[dataSize];
            int bufferLength;
            while ((bufferLength = fileStream.Read(buffer, 0, buffer.Length)) > 0 && !AbortScan)
            {
                for (var i = 0; i < bufferLength; i++)
                {
                    if (parser.SyncState == false)
                    {
                        if (parser.TimeCodeParse > 0)
                        {
                            parser.TimeCodeParse--;
                            switch (parser.TimeCodeParse)
                            {
                                case 3:
                                    parser.TimeCode = 0;
                                    parser.TimeCode |= ((uint)buffer[i] & 0x3F) << 24;
                                    break;
                                case 2:
                                    parser.TimeCode |= ((uint)buffer[i] & 0xFF) << 16;
                                    break;
                                case 1:
                                    parser.TimeCode |= ((uint)buffer[i] & 0xFF) << 8;
                                    break;
                                case 0:
                                    parser.TimeCode |= (uint)buffer[i] & 0xFF;
                                    break;
                            }
                        }
                        else if (buffer[i] == 0x47)
                        {
                            parser.SyncState = true;
                            parser.PacketLength = 187;
                            parser.TimeCodeParse = 4;
                            parser.HeaderParse = 3;
                        }
                    }
                    else if (parser.HeaderParse > 0)
                    {
                        parser.PacketLength--;
                        parser.HeaderParse--;

                        switch (parser.HeaderParse)
                        {
                            case 2:
                            {
                                parser.TransportErrorIndicator = (byte)(buffer[i] >> 7 & 0x1);
                                parser.PayloadUnitStartIndicator = (byte)(buffer[i] >> 6 & 0x1);
                                parser.TransportPriority = (byte)(buffer[i] >> 5 & 0x1);
                                parser.PID = (ushort)((buffer[i] & 0x1f) << 8);
                            }
                                break;

                            case 1:
                            {
                                parser.PID |= buffer[i];
                                parser.Stream = ActiveStreams.TryGetValue(parser.PID, out var currentStream) ? currentStream : null;
                                if (!_streamStates.ContainsKey(parser.PID))
                                {
                                    _streamStates[parser.PID] = new TSStreamState();
                                }
                                parser.StreamState = _streamStates[parser.PID];
                                parser.StreamState.TotalPackets++;
                                if (parser.PayloadUnitStartIndicator == 1 &&
                                    parser.Stream is { IsVideoStream: true } &&
                                    parser.StreamState.PTSCount > 0)
                                {
                                    parser.StreamState.PendingPesPackets++;
                                }
                                else
                                {
                                    parser.StreamState.WindowPackets++;
                                }
                                parser.TotalPackets++;

                                if (parser.PID == 0x1FFF && parser.HasActiveVideoPts)
                                {
                                    UpdateStreamBitrate(
                                        0x1FFF,
                                        parser.ActiveVideoPid,
                                        parser.ActiveVideoPts,
                                        ptsDiff: 0,
                                        hasPts: true);
                                }
                            }
                                break;

                            case 0:
                            {
                                parser.TransportScramblingControl = (byte)(buffer[i] >> 6 & 0x3);
                                parser.AdaptionFieldControl = (byte)(buffer[i] >> 4 & 0x3);

                                if ((parser.AdaptionFieldControl & 0x2) == 0x2)
                                {
                                    parser.AdaptionFieldState = true;
                                }
                                if (parser.PayloadUnitStartIndicator == 1)
                                {
                                    if (parser.PID == 0)
                                    {
                                        parser.PATSectionStart = true;
                                    }
                                    else if (parser.PID == parser.PMTPID)
                                    {
                                        parser.PMTSectionStart = true;
                                    }
                                    else if (parser.StreamState is { TransferState: true })
                                    {
                                        parser.StreamState.TransferState = false;
                                        parser.StreamState.IsUnspecifiedLengthPes = false;
                                        parser.StreamState.TransferCount++;

                                        var isFinished = ScanStream(parser.Stream,
                                            parser.StreamState,
                                            parser.StreamState.StreamBuffer,
                                            isFullScan);

                                        if (!isFullScan && isFinished)
                                        {
                                            CompleteQuickScan();
                                            scanSucceeded = true;
                                            return;
                                        }
                                    }
                                }
                            }
                                break;
                        }
                    }
                    else if (parser.AdaptionFieldState)
                    {
                        parser.PacketLength--;
                        parser.AdaptionFieldParse = buffer[i];
                        parser.AdaptionFieldLength = buffer[i];
                        parser.AdaptionFieldState = false;
                        parser.VariablePacketEnd = true;
                    }
                    else if (parser.AdaptionFieldParse > 0)
                    {
                        parser.PacketLength--;
                        parser.AdaptionFieldParse--;
                        if (parser.AdaptionFieldLength - parser.AdaptionFieldParse == 1)
                        {
                            if ((buffer[i] & 0x10) == 0x10)
                            {
                                parser.PCRParse = 6;
                                parser.PCR = 0;
                            }
                        }
                        else if (parser.PCRParse > 0)
                        {
                            parser.PCRParse--;
                            parser.PCR = (parser.PCR << 8) + (ulong)buffer[i];
                            if (parser.PCRParse == 0)
                            {
                                parser.PreviousPCR = parser.PCR;
                                parser.PCR = (parser.PCR & 0x1FF) +
                                             (parser.PCR >> 15) * 300;
                            }
                            parser.PCRCount++;
                        }
                        if (parser.PacketLength <= 0)
                        {
                            parser.SyncState = false;
                        }
                    }
                    else
                    {
                        int offset;
                        if (parser.PID == 0)
                        {
                            if (parser.PATTransferState)
                            {
                                if (bufferLength - i > parser.PATSectionLength)
                                {
                                    offset = parser.PATSectionLength;
                                }
                                else
                                {
                                    offset = bufferLength - i;
                                }
                                if (parser.PacketLength <= offset)
                                {
                                    offset = parser.PacketLength;
                                }

                                for (var k = 0; k < offset; k++)
                                {
                                    parser.PAT[parser.PATOffset++] = buffer[i++];
                                    parser.PATSectionLength--;
                                    parser.PacketLength--;
                                }
                                --i;

                                if (parser.PATSectionLength == 0)
                                {
                                    parser.PATTransferState = false;
                                    if (parser.PATSectionNumber == parser.PATLastSectionNumber)
                                    {
                                        for (var k = 0; k < parser.PATOffset - 4; k += 4)
                                        {
                                            var programNumber = (uint)((parser.PAT[k] << 8) +
                                                                       parser.PAT[k + 1]);

                                            var programPID = (ushort)(((parser.PAT[k + 2] & 0x1F) << 8) +
                                                                      parser.PAT[k + 3]);

                                            if (programNumber == 1)
                                            {
                                                parser.PMTPID = programPID;
                                            }
                                        }
                                    }
                                }
                            }
                            else
                            {
                                --parser.PacketLength;
                                if (parser.PATSectionStart)
                                {
                                    parser.PATPointerField = buffer[i];
                                    if (parser.PATPointerField == 0)
                                    {
                                        parser.PATSectionLengthParse = 3;
                                    }
                                    parser.PATSectionStart = false;
                                }
                                else if (parser.PATPointerField > 0)
                                {
                                    --parser.PATPointerField;
                                    if (parser.PATPointerField == 0)
                                    {
                                        parser.PATSectionLengthParse = 3;
                                    }
                                }
                                else if (parser.PATSectionLengthParse > 0)
                                {
                                    --parser.PATSectionLengthParse;
                                    switch (parser.PATSectionLengthParse)
                                    {
                                        case 2:
                                            break;
                                        case 1:
                                            parser.PATSectionLength = (ushort)
                                                ((buffer[i] & 0xF) << 8);
                                            break;
                                        case 0:
                                            parser.PATSectionLength |= buffer[i];
                                            if (parser.PATSectionLength > 1021)
                                            {
                                                parser.PATSectionLength = 0;
                                            }
                                            else
                                            {
                                                parser.PATSectionParse = 5;
                                            }
                                            break;
                                    }
                                }
                                else if (parser.PATSectionParse > 0)
                                {
                                    --parser.PATSectionLength;
                                    --parser.PATSectionParse;

                                    switch (parser.PATSectionParse)
                                    {
                                        case 4:
                                            parser.TransportStreamId = (ushort)
                                                (buffer[i] << 8);
                                            break;
                                        case 3:
                                            parser.TransportStreamId |= buffer[i];
                                            break;
                                        case 2:
                                            break;
                                        case 1:
                                            parser.PATSectionNumber = buffer[i];
                                            if (parser.PATSectionNumber == 0)
                                            {
                                                parser.PATOffset = 0;
                                            }
                                            break;
                                        case 0:
                                            parser.PATLastSectionNumber = buffer[i];
                                            parser.PATTransferState = true;
                                            break;
                                    }
                                }
                            }
                            if (parser.PacketLength <= 0)
                            {
                                parser.SyncState = false;
                            }
                        }
                        else if (parser.PID == parser.PMTPID)
                        {
                            if (parser.PMTTransferState)
                            {
                                if (bufferLength - i >= parser.PMTSectionLength)
                                {
                                    offset = parser.PMTSectionLength;
                                }
                                else
                                {
                                    offset = bufferLength - i;
                                }
                                if (parser.PacketLength <= offset)
                                {
                                    offset = parser.PacketLength;
                                }
                                if (!parser.PMT.ContainsKey(parser.PID))
                                {
                                    parser.PMT[parser.PID] = new byte[1024];
                                }

                                var pmt = parser.PMT[parser.PID];
                                for (var k = 0; k < offset; k++)
                                {
                                    if (parser.PMTOffset >= pmt.Length && pmt.Length < 16384)
                                    {
                                        Array.Resize(ref pmt, pmt.Length * 2);
                                        parser.PMT[parser.PID] = pmt;
                                    }

                                    if (parser.PMTOffset < pmt.Length)
                                    {
                                        pmt[parser.PMTOffset++] = buffer[i];
                                    }

                                    i++;
                                    --parser.PMTSectionLength;
                                    --parser.PacketLength;
                                }
                                --i;

                                if (parser.PMTSectionLength == 0)
                                {
                                    parser.PMTTransferState = false;
                                    if (parser.PMTSectionNumber == parser.PMTLastSectionNumber)
                                    {
                                        try
                                        {
                                            var pmtEnd = (int)parser.PMTOffset - 4;
                                            var k = 0;
                                            while (k + 5 <= pmtEnd)
                                            {
                                                var streamType = pmt[k];

                                                var streamPID = (ushort)
                                                    (((pmt[k + 1] & 0x1F) << 8) +
                                                     pmt[k + 2]);

                                                var streamInfoLength = (ushort)
                                                    (((pmt[k + 3] & 0xF) << 8) +
                                                     pmt[k + 4]);

                                                if (k + 5 + streamInfoLength > pmtEnd)
                                                {
                                                    break;
                                                }

                                                if (!ActiveStreams.ContainsKey(streamPID))
                                                {
                                                    var streamDescriptors = new List<TSDescriptor>();
                                                    var descEnd = k + 5 + streamInfoLength;
                                                    var d = k + 5;
                                                    while (d + 2 <= descEnd)
                                                    {
                                                        var descName = pmt[d];
                                                        var descLength = pmt[d + 1];
                                                        if (d + 2 + descLength > descEnd)
                                                        {
                                                            break;
                                                        }

                                                        var descriptor = new TSDescriptor(descName, descLength);
                                                        if (descLength > 0)
                                                        {
                                                            Array.Copy(pmt, d + 2, descriptor.Value, 0, descLength);
                                                        }

                                                        streamDescriptors.Add(descriptor);
                                                        d += 2 + descLength;
                                                    }

                                                    CreateStream(streamPID, streamType, streamDescriptors);
                                                    if (ActiveStreams.TryGetValue(streamPID, out var createdStream) &&
                                                        createdStream.IsGraphicsStream)
                                                    {
                                                        createdStream.IsInitialized = !isFullScan;
                                                    }
                                                }

                                                k += 5 + streamInfoLength;
                                            }
                                        }
                                        catch (ThreadInterruptedException)
                                        {
                                            return;
                                        }
                                        catch (Exception ex)
                                        {
                                            // TODO
                                            Console.WriteLine(ex.Message);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                --parser.PacketLength;
                                if (parser.PMTSectionStart)
                                {
                                    parser.PMTPointerField = buffer[i];
                                    if (parser.PMTPointerField == 0)
                                    {
                                        parser.PMTSectionLengthParse = 3;
                                    }
                                    parser.PMTSectionStart = false;
                                }
                                else if (parser.PMTPointerField > 0)
                                {
                                    --parser.PMTPointerField;
                                    if (parser.PMTPointerField == 0)
                                    {
                                        parser.PMTSectionLengthParse = 3;
                                    }
                                }
                                else if (parser.PMTSectionLengthParse > 0)
                                {
                                    --parser.PMTSectionLengthParse;
                                    switch (parser.PMTSectionLengthParse)
                                    {
                                        case 2:
                                            if (buffer[i] != 0x2)
                                            {
                                                parser.PMTSectionLengthParse = 0;
                                            }
                                            break;
                                        case 1:
                                            parser.PMTSectionLength = (ushort)
                                                ((buffer[i] & 0xF) << 8);
                                            break;
                                        case 0:
                                            parser.PMTSectionLength |= buffer[i];
                                            if (parser.PMTSectionLength > 1021)
                                            {
                                                parser.PMTSectionLength = 0;
                                            }
                                            else
                                            {
                                                parser.PMTSectionParse = 9;
                                            }
                                            break;
                                    }
                                }
                                else if (parser.PMTSectionParse > 0)
                                {
                                    --parser.PMTSectionLength;
                                    --parser.PMTSectionParse;

                                    switch (parser.PMTSectionParse)
                                    {
                                        case 8:
                                        case 7:
                                            break;
                                        case 6:
                                            parser.PMTTemp = buffer[i];
                                            break;
                                        case 5:
                                            parser.PMTSectionNumber = buffer[i];
                                            if (parser.PMTSectionNumber == 0)
                                            {
                                                parser.PMTOffset = 0;
                                                parser.PMTProgramDescriptors.Clear();
                                            }
                                            break;
                                        case 4:
                                            parser.PMTLastSectionNumber = buffer[i];
                                            break;
                                        case 3:
                                            parser.PCRPID = (ushort)
                                                ((buffer[i] & 0x1F) << 8);
                                            break;
                                        case 2:
                                            parser.PCRPID |= buffer[i];
                                            break;
                                        case 1:
                                            parser.PMTProgramInfoLength = (ushort)
                                                ((buffer[i] & 0xF) << 8);
                                            break;
                                        case 0:
                                            parser.PMTProgramInfoLength |= buffer[i];
                                            if (parser.PMTProgramInfoLength > parser.PMTSectionLength)
                                            {
                                                parser.PMTProgramInfoLength = parser.PMTSectionLength;
                                            }
                                            if (parser.PMTProgramInfoLength == 0)
                                            {
                                                parser.PMTTransferState = true;
                                            }
                                            else
                                            {
                                                parser.PMTProgramDescriptorLengthParse = 2;
                                            }
                                            break;
                                    }
                                }
                                else if (parser.PMTProgramInfoLength > 0)
                                {
                                    --parser.PMTSectionLength;
                                    --parser.PMTProgramInfoLength;

                                    if (parser.PMTProgramDescriptorLengthParse > 0)
                                    {
                                        --parser.PMTProgramDescriptorLengthParse;
                                        switch (parser.PMTProgramDescriptorLengthParse)
                                        {
                                            case 1:
                                                parser.PMTProgramDescriptor = buffer[i];
                                                break;
                                            case 0:
                                                var descLength = (byte)Math.Min(buffer[i], parser.PMTProgramInfoLength);
                                                parser.PMTProgramDescriptorLength = descLength;
                                                parser.PMTProgramDescriptors.Add(
                                                    new TSDescriptor(
                                                        parser.PMTProgramDescriptor,
                                                        descLength));
                                                if (descLength == 0 && parser.PMTProgramInfoLength > 0)
                                                {
                                                    parser.PMTProgramDescriptorLengthParse = 2;
                                                }
                                                break;
                                        }
                                    }
                                    else if (parser.PMTProgramDescriptorLength > 0)
                                    {
                                        --parser.PMTProgramDescriptorLength;

                                        var descriptor = parser.PMTProgramDescriptors[^1];

                                        var valueIndex =
                                            descriptor.Value.Length -
                                            parser.PMTProgramDescriptorLength - 1;

                                        descriptor.Value[valueIndex] = buffer[i];

                                        if (parser is { PMTProgramDescriptorLength: 0, PMTProgramInfoLength: > 0 })
                                        {
                                            parser.PMTProgramDescriptorLengthParse = 2;
                                        }
                                    }
                                    if (parser.PMTProgramInfoLength == 0)
                                    {
                                        parser.PMTProgramDescriptorLength = 0;
                                        parser.PMTProgramDescriptorLengthParse = 0;
                                        parser.PMTTransferState = true;
                                    }
                                }
                            }
                            if (parser.PacketLength <= 0)
                            {
                                parser.SyncState = false;
                            }
                        }
                        else if (parser is { Stream: { }, StreamState: { }, TransportScramblingControl: 0 })
                        {
                            var stream = parser.Stream;
                            var streamState = parser.StreamState;

                            streamState.Parse =
                                (streamState.Parse << 8) + buffer[i];

                            if (streamState.TransferState)
                            {
                                if (bufferLength - i >= streamState.PacketLength &&
                                    streamState is { PacketLength: > 0, PacketLengthVariable: false })
                                {
                                    offset = streamState.PacketLength;
                                }
                                else if (bufferLength - i >= parser.PacketLength &&
                                         parser.PacketLength > 0 && streamState.PacketLengthVariable)
                                {
                                    offset = parser.PacketLength;
                                }
                                else
                                {
                                    offset = bufferLength - i;
                                }
                                if (parser.PacketLength <= offset)
                                {
                                    offset = parser.PacketLength;
                                }
                                streamState.TransferLength = offset;

                                if (!stream.IsInitialized ||
                                    stream.IsVideoStream ||
                                    stream.IsGraphicsStream ||
                                    (stream is TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO } trueHdAudio &&
                                     TSCodecTrueHD.NeedsBitDepthResolution(trueHdAudio)) ||
                                    (stream is TSAudioStream
                                     {
                                         StreamType: TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO
                                     } dtsHdAudio &&
                                     TSCodecDTSHD.NeedsPresentationMetadata(dtsHdAudio, isFullScan, streamState.TransferCount)))
                                {
                                    streamState.StreamBuffer.Add(
                                        buffer, i, offset);
                                }
                                else
                                {
                                    streamState.StreamBuffer.TransferLength += offset;
                                }

                                i += streamState.TransferLength - 1;
                                streamState.PacketLength -= streamState.TransferLength;
                                parser.PacketLength -= (byte)streamState.TransferLength;

                                streamState.TotalBytes += (ulong)streamState.TransferLength;
                                streamState.WindowBytes += (ulong)streamState.TransferLength;

                                if (parser.VariablePacketEnd && streamState.PacketLengthVariable)
                                {
                                    parser.VariablePacketEnd = false;
                                    streamState.PacketLengthVariable = false;
                                }

                                if (streamState.PacketLength == 0)
                                {
                                    streamState.TransferState = false;
                                    streamState.IsUnspecifiedLengthPes = false;
                                    streamState.TransferCount++;
                                    var isFinished = ScanStream(stream,
                                        streamState,
                                        streamState.StreamBuffer,
                                        isFullScan);

                                    if (!isFullScan && isFinished)
                                    {
                                        CompleteQuickScan();
                                        scanSucceeded = true;
                                        return;
                                    }
                                }
                            }
                            else
                            {
                                --parser.PacketLength;

                                var headerFound = stream.IsVideoStream &&
                                                  streamState.Parse == 0x000001FD;

                                if (stream.IsVideoStream &&
                                    streamState.Parse is >= 0x000001E0 and <= 0x000001EF)
                                {
                                    headerFound = true;
                                }

                                if (stream.IsAudioStream &&
                                    streamState.Parse == 0x000001BD)
                                {
                                    headerFound = true;
                                }
                                if (stream.IsAudioStream &&
                                    streamState.Parse is >= 0x000001C0 and <= 0x000001DF)
                                {
                                    headerFound = true;
                                }
                                if (stream.IsAudioStream &&
                                    streamState.Parse is 0x000001FA or 0x000001FD)
                                {
                                    headerFound = true;
                                }

                                if (stream is { IsVideoStream: false, IsAudioStream: false } &&
                                    streamState.Parse is 0x000001FA or 0x000001FD or 0x000001BD
                                        or >= 0x000001E0 and <= 0x000001EF)
                                {
                                    headerFound = true;
                                }

                                if (headerFound)
                                {
                                    streamState.PacketLengthParse = 2;
                                    streamState.IsUnspecifiedLengthPes = false;
#if DEBUG && !BETA
                                    streamState.PESHeaderIndex = 0;
                                    streamState.PESHeader[streamState.PESHeaderIndex++] =
                                        (byte)((streamState.Parse >> 24) & 0xFF);
                                    streamState.PESHeader[streamState.PESHeaderIndex++] =
                                        (byte)((streamState.Parse >> 16) & 0xFF);
                                    streamState.PESHeader[streamState.PESHeaderIndex++] =
                                        (byte)((streamState.Parse >> 8) & 0xFF);
                                    streamState.PESHeader[streamState.PESHeaderIndex++] =
                                        (byte)(streamState.Parse & 0xFF);
#endif
                                }
                                else if (streamState.PacketLengthParse > 0)
                                {
                                    --streamState.PacketLengthParse;
                                    switch (streamState.PacketLengthParse)
                                    {
                                        case 1:
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] =
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 0:
                                            streamState.PacketLength =
                                                (int)(streamState.Parse & 0xFFFF);
                                            streamState.IsUnspecifiedLengthPes = streamState.PacketLength == 0;
                                            if (streamState.PacketLength == 0)
                                            {
                                                parser.VariablePacketEnd = false;
                                                streamState.PacketLengthVariable = true;
                                            }


                                            streamState.PacketParse = 3;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] =
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;
                                    }
                                }
                                else if (streamState.PacketParse > 0)
                                {
                                    --streamState.PacketLength;
                                    --streamState.PacketParse;

                                    switch (streamState.PacketParse)
                                    {
                                        case 2:
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] =
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 1:
                                            streamState.PESHeaderFlags =
                                                (byte)(streamState.Parse & 0xFF);
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] =
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 0:
                                            streamState.PESHeaderLength =
                                                (byte)(streamState.Parse & 0xFF);
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] =
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            if ((streamState.PESHeaderFlags & 0xC0) == 0x80)
                                            {
                                                streamState.PTSParse = 5;
                                            }
                                            else if ((streamState.PESHeaderFlags & 0xC0) == 0xC0)
                                            {
                                                streamState.DTSParse = 10;
                                            }
                                            else if (streamState.PendingPesPackets > 0)
                                            {
                                                streamState.WindowPackets += streamState.PendingPesPackets;
                                                streamState.PendingPesPackets = 0;
                                            }
                                            if (streamState.PESHeaderLength == 0)
                                            {
                                                streamState.TransferState = true;
                                            }
                                            break;
                                    }
                                }
                                else if (streamState.PTSParse > 0)
                                {
                                    --streamState.PacketLength;
                                    --streamState.PESHeaderLength;
                                    --streamState.PTSParse;

                                    switch (streamState.PTSParse)
                                    {
                                        case 4:
                                            streamState.PTSTemp =
                                                ((ulong)(streamState.Parse & 0xE)) << 29;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            break;

                                        case 3:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFF) << 22;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 2:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFE) << 14;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 1:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFF) << 7;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 0:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFE) >> 1;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            streamState.PTS = streamState.PTSTemp;

                                            if (streamState.PTS != streamState.PTSLast)
                                            {
                                                if (streamState.PTSLast > 0)
                                                {
                                                    streamState.PTSTransfer = streamState.PTS - streamState.PTSLast;
                                                }
                                                streamState.PTSLast = streamState.PTS;
                                            }

                                            CompletePesTimestamp(parser, stream, streamState, streamState.PTS);
                                            break;
                                    }
                                }
                                else if (streamState.DTSParse > 0)
                                {
                                    --streamState.PacketLength;
                                    --streamState.PESHeaderLength;
                                    --streamState.DTSParse;

                                    switch (streamState.DTSParse)
                                    {
                                        case 9:
                                            streamState.PTSTemp =
                                                ((ulong)(streamState.Parse & 0xE)) << 29;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 8:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFF) << 22;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 7:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFE) << 14;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            break;

                                        case 6:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFF) << 7;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 5:
                                            streamState.PTSTemp |=
                                                (streamState.Parse & 0xFE) >> 1;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            streamState.PTS = streamState.PTSTemp;
                                            if (streamState.PTS > streamState.PTSLast)
                                            {
                                                streamState.PTSLast = streamState.PTS;
                                            }
                                            break;

                                        case 4:
                                            streamState.DTSTemp =
                                                ((ulong)(streamState.Parse & 0xE)) << 29;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            break;

                                        case 3:
                                            streamState.DTSTemp |=
                                                (streamState.Parse & 0xFF) << 22;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            break;

                                        case 2:
                                            streamState.DTSTemp |=
                                                (streamState.Parse & 0xFE) << 14;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif
                                            break;

                                        case 1:
                                            streamState.DTSTemp |=
                                                (streamState.Parse & 0xFF) << 7;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xFF);
#endif
                                            break;

                                        case 0:
                                            streamState.DTSTemp |=
                                                (streamState.Parse & 0xFE) >> 1;
#if DEBUG && !BETA
                                            streamState.PESHeader[streamState.PESHeaderIndex++] = 
                                                (byte)(streamState.Parse & 0xff);
#endif

                                            CompletePesTimestamp(parser, stream, streamState, streamState.DTSTemp);
                                            break;
                                    }
                                }
                                else if (streamState.PESHeaderLength > 0)
                                {
                                    --streamState.PacketLength;
                                    --streamState.PESHeaderLength;
#if DEBUG && !BETA
                                    streamState.PESHeader[streamState.PESHeaderIndex++] =
                                        (byte)(streamState.Parse & 0xFF);
#endif
                                    if (streamState.PESHeaderLength == 0)
                                    {
                                        streamState.TransferState = true;
                                    }
                                }
                            }
                            if (parser.PacketLength <= 0)
                            {
                                parser.SyncState = false;
                            }
                        }
                        else
                        {
                            parser.PacketLength--;
                            if (bufferLength - i >= parser.PacketLength)
                            {
                                i += parser.PacketLength;
                                parser.PacketLength = 0;
                            }
                            else
                            {
                                parser.PacketLength -= (byte)(bufferLength - i + 1);
                                i = bufferLength;
                            }
                            if (parser.PacketLength <= 0)
                            {
                                parser.SyncState = false;
                            }
                        }
                    }
                }
                Size += bufferLength;
            }

            if (AbortScan)
            {
                return;
            }

            CompleteScanAtEof(isFullScan);
            scanSucceeded = true;
        }
        catch (ThreadInterruptedException)
        {
            Debug.WriteLine("Thread Interrupted");

            fileStream?.Close();
        }
        finally
        {
            if (!scanSucceeded)
            {
                Size = previousSize;
                Length = previousLength;
            }

            _stagedStreams = null;
            _stagedDiagnostics = null;
            _streamStates.Clear();
            _playlists = null;
            _playlistScanCache = [];
            fileStream?.Close();
        }
    }

    private void CompletePesTimestamp(
        TSPacketParser parser,
        TSStream stream,
        TSStreamState streamState,
        BigInteger decodeTimestamp)
    {
        if (streamState.PTSCount > 0)
        {
            var delta = decodeTimestamp - streamState.DTSPrev;
            if (delta > 0)
            {
                streamState.PTSDiff = delta;
            }

            if (stream.IsVideoStream)
            {
                UpdateStreamBitrates(stream.PID, streamState.PTSPrev, streamState.PTSDiff);
                if (streamState.PTSPrev < parser.PTSFirst)
                {
                    parser.PTSFirst = streamState.PTSPrev;
                }
                if (streamState.PTS < parser.PTSFirst)
                {
                    parser.PTSFirst = streamState.PTS;
                }
                if (streamState.PTSPrev > parser.PTSLast)
                {
                    parser.PTSLast = streamState.PTSPrev;
                }
                if (streamState.PTS > parser.PTSLast)
                {
                    parser.PTSLast = streamState.PTS;
                }
                _stagedLength = TSStreamClip.Convert90KHzToSeconds(parser.PTSLast - parser.PTSFirst);
            }
        }

        if (streamState.PendingPesPackets > 0)
        {
            streamState.WindowPackets += streamState.PendingPesPackets;
            streamState.PendingPesPackets = 0;
        }

        streamState.PTSPrev = streamState.PTS;
        streamState.DTSPrev = decodeTimestamp;
        streamState.PTSCount++;

        if (stream.IsVideoStream)
        {
            parser.ActiveVideoPid = stream.PID;
            parser.ActiveVideoPts = streamState.PTS;
            parser.HasActiveVideoPts = true;
        }

        if (streamState.PESHeaderLength == 0)
        {
            streamState.TransferState = true;
        }
    }

    private void CompleteQuickScan()
    {
        SyncAllStreamMetadataToPlaylists();
        PublishStagedScanResults();
    }

    private void CompleteScanAtEof(bool isFullScan)
    {
        var activeStreams = ActiveStreams;
        foreach (var stream in activeStreams.Values.Where(stream => stream.IsVideoStream))
        {
            if (!_streamStates.TryGetValue(stream.PID, out var streamState) ||
                !streamState.TransferState)
            {
                CompleteUninitializedVideoStreamAtEof(stream);
                continue;
            }

            streamState.TransferState = false;
            var shouldFlush = streamState.IsUnspecifiedLengthPes &&
                              streamState.StreamBuffer.Length > 0;
            streamState.IsUnspecifiedLengthPes = false;

            if (shouldFlush)
            {
                streamState.TransferCount++;
                ScanStream(
                    stream,
                    streamState,
                    streamState.StreamBuffer,
                    isFullScan,
                    isEndOfStream: true);
            }
            else
            {
                streamState.StreamTag = null;
                streamState.StreamBuffer.Reset();
                CompleteUninitializedVideoStreamAtEof(stream);
            }
        }

        foreach (var stream in activeStreams.Values)
        {
            switch (stream)
            {
                case TSAudioStream { StreamType: TSStreamType.AC3_PLUS_AUDIO, IsInitialized: false } ac3PlusStream:
                    TSCodecAC3.CompleteStreamAtEof(ac3PlusStream);
                    break;
                case TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO, IsInitialized: false } trueHdStream:
                    TSCodecTrueHD.CompleteStreamAtEof(trueHdStream);
                    break;
                case TSAudioStream { StreamType: TSStreamType.DTS_AUDIO, IsInitialized: false } dtsStream:
                    TSCodecDTS.CompleteStreamAtEof(dtsStream);
                    break;
                case TSAudioStream
                {
                    StreamType: TSStreamType.DTS_HD_AUDIO
                        or TSStreamType.DTS_HD_MASTER_AUDIO
                        or TSStreamType.DTS_HD_SECONDARY_AUDIO,
                    IsInitialized: false
                } dtsHdStream:
                    TSCodecDTSHD.CompleteStreamAtEof(dtsHdStream);
                    break;
            }
        }

        BigInteger fallbackPts = 0;
        BigInteger fallbackDiff = 0;
        var hasFallbackPts = false;
        foreach (var stream in activeStreams.Values.Where(stream => stream.IsVideoStream))
        {
            var framePts = fallbackPts;
            var frameDiff = fallbackDiff;
            var hasFramePts = hasFallbackPts;
            if (_streamStates.TryGetValue(stream.PID, out var streamState))
            {
                if (streamState.PTSCount > 0)
                {
                    hasFramePts = true;
                    framePts = streamState.PTSPrev;
                    frameDiff = streamState.PTSDiff > 0
                        ? streamState.PTSDiff
                        : DeriveSingleFrameDurationTicks(stream);
                }
                else if (streamState.PTSLast > fallbackPts)
                {
                    framePts = streamState.PTSLast;
                    frameDiff = DeriveSingleFrameDurationTicks(stream);
                }

                if (streamState.PTSCount > 0 && (!hasFallbackPts || streamState.PTSLast > fallbackPts))
                {
                    hasFallbackPts = true;
                    fallbackPts = streamState.PTSLast;
                    fallbackDiff = frameDiff;
                }
            }

            UpdateStreamBitrates(stream.PID, framePts, frameDiff, hasFramePts);
        }

        SyncAllStreamMetadataToPlaylists();
        PublishStagedScanResults();
    }

    private void PublishStagedScanResults()
    {
        if (_stagedStreams != null)
        {
            Streams = _stagedStreams;
            _stagedStreams = null;
        }

        if (_stagedDiagnostics != null)
        {
            StreamDiagnostics = _stagedDiagnostics;
            _stagedDiagnostics = null;
        }

        Length = _stagedLength;
    }

    private static void CompleteUninitializedVideoStreamAtEof(TSStream stream)
    {
        if (stream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO, IsInitialized: false } hevcStream)
        {
            TSCodecHEVC.CompleteStreamAtEof(hevcStream);
        }
        else if (stream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO, IsInitialized: false } mvcStream)
        {
            TSCodecMVC.CompleteStreamAtEof(mvcStream);
        }
    }

    private List<PlaylistScanClips> BuildPlaylistScanCache(List<TSPlaylistFile> playlists)
    {
        var cache = new List<PlaylistScanClips>(playlists.Count);
        foreach (var playlist in playlists)
        {
            if (playlist == null)
                continue;

            var hasClips = playlist.StreamClips.Count > 0 || playlist.DependentStreamClips.Count > 0;
            var allClips = playlist.GetMatchingStreamClips(Name);
            var mainAngleClips = hasClips ? playlist.GetMatchingStreamClips(Name, angleIndex: 0) : null;
            var angleClips = new List<TSStreamClip>[playlist.AngleStreams.Count];
            for (var i = 0; i < angleClips.Length; i++)
            {
                angleClips[i] = hasClips ? playlist.GetMatchingStreamClips(Name, angleIndex: i + 1) : null;
            }

            cache.Add(new PlaylistScanClips(playlist, allClips, mainAngleClips, angleClips));
        }

        return cache;
    }

    private void SyncAllStreamMetadataToPlaylists()
    {
        SyncAvcMetadata();
        SyncMvcMetadata();
        SyncHevcMetadata();
        SyncTrueHdMetadata();
        SyncDtsMetadata();
        SyncDtsHdMetadata();
    }

    private static BigInteger DeriveSingleFrameDurationTicks(TSStream stream)
    {
        if (stream is TSVideoStream { FrameRateEnumerator: > 0, FrameRateDenominator: > 0 } videoStream)
        {
            return (BigInteger)Math.Round(
                TSStreamClip.TicksPerSecond90KHz * videoStream.FrameRateDenominator / videoStream.FrameRateEnumerator);
        }

        return 0;
    }

    private void CreateStream(ushort streamPID, byte streamType, List<TSDescriptor> streamDescriptors)
    {
        TSStream stream = null;

        switch ((TSStreamType)streamType)
        {
            case TSStreamType.MVC_VIDEO:
            case TSStreamType.AVC_VIDEO:
            case TSStreamType.HEVC_VIDEO:
            case TSStreamType.MPEG1_VIDEO:
            case TSStreamType.MPEG2_VIDEO:
            case TSStreamType.VC1_VIDEO:
            {
                stream = new TSVideoStream();
            }
                break;

            case TSStreamType.AC3_AUDIO:
            case TSStreamType.AC3_PLUS_AUDIO:
            case TSStreamType.AC3_PLUS_SECONDARY_AUDIO:
            case TSStreamType.AC3_TRUE_HD_AUDIO:
            case TSStreamType.DTS_AUDIO:
            case TSStreamType.DTS_HD_AUDIO:
            case TSStreamType.DTS_HD_MASTER_AUDIO:
            case TSStreamType.DTS_HD_SECONDARY_AUDIO:
            case TSStreamType.LPCM_AUDIO:
            case TSStreamType.MPEG1_AUDIO:
            case TSStreamType.MPEG2_AUDIO:
            case TSStreamType.MPEG2_AAC_AUDIO:
            case TSStreamType.MPEG4_AAC_AUDIO:
            {
                stream = new TSAudioStream();
            }
                break;

            case TSStreamType.INTERACTIVE_GRAPHICS:
            case TSStreamType.PRESENTATION_GRAPHICS:
            {
                stream = new TSGraphicsStream();
            }
                break;

            case TSStreamType.SUBTITLE:
            {
                stream = new TSTextStream();
            }
                break;
        }

        var activeStreams = ActiveStreams;
        if (stream != null && !activeStreams.ContainsKey(streamPID))
        {
            stream.PID = streamPID;
            stream.StreamType = (TSStreamType)streamType;
            stream.Descriptors = streamDescriptors;
            activeStreams[stream.PID] = stream;
        }
        var activeDiagnostics = ActiveDiagnostics;
        if (!activeDiagnostics.ContainsKey(streamPID))
        {
            activeDiagnostics[streamPID] = new List<TSStreamDiagnostics>();
        }
    }

    private void SyncAvcMetadata(TSVideoStream singleStream = null)
    {
        if (_playlists == null)
        {
            return;
        }

        if (singleStream != null)
        {
            SyncAvcStreamToPlaylists(singleStream);
            return;
        }

        foreach (var stream in ActiveStreams.Values)
        {
            if (stream is TSVideoStream { StreamType: TSStreamType.AVC_VIDEO } clipVideo)
            {
                SyncAvcStreamToPlaylists(clipVideo);
            }
        }
    }

    private void SyncAvcStreamToPlaylists(TSVideoStream clipVideo)
    {
        if (clipVideo is not { StreamType: TSStreamType.AVC_VIDEO })
        {
            return;
        }

        foreach (var playlist in _playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            if (playlist.Streams.TryGetValue(clipVideo.PID, out var playlistStream) &&
                playlistStream is TSVideoStream { StreamType: TSStreamType.AVC_VIDEO } playlistVideo)
            {
                TSCodecAVC.SyncToPlaylistStream(clipVideo, playlistVideo);
            }

            foreach (var angleDict in playlist.AngleStreams)
            {
                if (angleDict.TryGetValue(clipVideo.PID, out var angleStream) &&
                    angleStream is TSVideoStream { StreamType: TSStreamType.AVC_VIDEO } angleVideo)
                {
                    TSCodecAVC.SyncToPlaylistStream(clipVideo, angleVideo);
                }
            }
        }
    }

    private void SyncMvcMetadata(TSVideoStream singleStream = null)
    {
        if (_playlists == null)
        {
            return;
        }

        if (singleStream != null)
        {
            SyncMvcStreamToPlaylists(singleStream);
            return;
        }

        foreach (var stream in ActiveStreams.Values)
        {
            if (stream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } clipVideo)
            {
                SyncMvcStreamToPlaylists(clipVideo);
            }
        }
    }

    private void SyncMvcStreamToPlaylists(TSVideoStream clipVideo)
    {
        if (clipVideo is not { StreamType: TSStreamType.MVC_VIDEO })
        {
            return;
        }

        foreach (var entry in _playlistScanCache)
        {
            var playlist = entry.Playlist;
            if (entry.MainAngleClips is not { Count: 0 } &&
                playlist.Streams.TryGetValue(clipVideo.PID, out var playlistStream) &&
                playlistStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } playlistVideo)
            {
                if (playlist.MvcOffsetSequenceCount > 0)
                    TSCodecMVC.ApplyContainerOffsetSequenceCount(playlistVideo, playlist.MvcOffsetSequenceCount);
                TSCodecMVC.SyncToPlaylistStream(
                    clipVideo,
                    playlistVideo,
                    entry.MainAngleClips,
                    Name);
            }

            for (var angleIdx = 0; angleIdx < playlist.AngleStreams.Count; angleIdx++)
            {
                var angleClips = angleIdx < entry.AngleClips.Length
                    ? entry.AngleClips[angleIdx]
                    : (playlist.StreamClips.Count > 0 || playlist.DependentStreamClips.Count > 0
                        ? playlist.GetMatchingStreamClips(Name, angleIndex: angleIdx + 1)
                        : null);
                if (angleClips is { Count: 0 })
                    continue;

                var angleDict = playlist.AngleStreams[angleIdx];
                if (angleDict.TryGetValue(clipVideo.PID, out var angleStream) &&
                    angleStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } angleVideo)
                {
                    if (playlist.MvcOffsetSequenceCount > 0)
                        TSCodecMVC.ApplyContainerOffsetSequenceCount(angleVideo, playlist.MvcOffsetSequenceCount);
                    TSCodecMVC.SyncToPlaylistStream(
                        clipVideo,
                        angleVideo,
                        angleClips,
                        Name);
                }
            }
        }
    }

    private void SyncTrueHdMetadata(TSAudioStream singleStream = null)
    {
        if (_playlists == null)
        {
            return;
        }

        if (singleStream != null)
        {
            SyncTrueHdStreamToPlaylists(singleStream);
            return;
        }

        foreach (var stream in ActiveStreams.Values)
        {
            if (stream is TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO } clipAudio)
            {
                SyncTrueHdStreamToPlaylists(clipAudio);
            }
        }
    }

    private void SyncTrueHdStreamToPlaylists(TSAudioStream clipAudio)
    {
        if (clipAudio is not { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO })
        {
            return;
        }

        foreach (var playlist in _playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            if (playlist.Streams.TryGetValue(clipAudio.PID, out var playlistStream) &&
                playlistStream is TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO } playlistAudio)
            {
                TSCodecTrueHD.SyncToPlaylistStream(clipAudio, playlistAudio);
            }

            foreach (var angleDict in playlist.AngleStreams)
            {
                if (angleDict.TryGetValue(clipAudio.PID, out var angleStream) &&
                    angleStream is TSAudioStream { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO } angleAudio)
                {
                    TSCodecTrueHD.SyncToPlaylistStream(clipAudio, angleAudio);
                }
            }
        }
    }

    private void SyncDtsMetadata(TSAudioStream singleStream = null)
    {
        if (_playlists == null)
        {
            return;
        }

        if (singleStream != null)
        {
            SyncDtsStreamToPlaylists(singleStream);
            return;
        }

        foreach (var stream in ActiveStreams.Values)
        {
            if (stream is TSAudioStream { StreamType: TSStreamType.DTS_AUDIO } clipAudio)
            {
                SyncDtsStreamToPlaylists(clipAudio);
            }
        }
    }

    private void SyncDtsStreamToPlaylists(TSAudioStream clipAudio)
    {
        if (clipAudio is not { StreamType: TSStreamType.DTS_AUDIO, IsInitialized: true })
        {
            return;
        }

        foreach (var playlist in _playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            if (playlist.Streams.TryGetValue(clipAudio.PID, out var playlistStream) &&
                playlistStream is TSAudioStream { StreamType: TSStreamType.DTS_AUDIO } playlistAudio)
            {
                TSCodecDTS.SyncToPlaylistStream(clipAudio, playlistAudio);
            }

            foreach (var angleDict in playlist.AngleStreams)
            {
                if (angleDict.TryGetValue(clipAudio.PID, out var angleStream) &&
                    angleStream is TSAudioStream { StreamType: TSStreamType.DTS_AUDIO } angleAudio)
                {
                    TSCodecDTS.SyncToPlaylistStream(clipAudio, angleAudio);
                }
            }
        }
    }

    private void SyncDtsHdMetadata(TSAudioStream singleStream = null)
    {
        if (_playlists == null)
        {
            return;
        }

        if (singleStream != null)
        {
            SyncDtsHdStreamToPlaylists(singleStream);
            return;
        }

        foreach (var stream in ActiveStreams.Values)
        {
            if (stream is TSAudioStream
                {
                    StreamType: TSStreamType.DTS_HD_AUDIO
                        or TSStreamType.DTS_HD_MASTER_AUDIO
                        or TSStreamType.DTS_HD_SECONDARY_AUDIO
                } clipAudio)
            {
                SyncDtsHdStreamToPlaylists(clipAudio);
            }
        }
    }

    private void SyncDtsHdStreamToPlaylists(TSAudioStream clipAudio)
    {
        if (clipAudio is not
            {
                StreamType: TSStreamType.DTS_HD_AUDIO
                    or TSStreamType.DTS_HD_MASTER_AUDIO
                    or TSStreamType.DTS_HD_SECONDARY_AUDIO,
                IsInitialized: true
            })
        {
            return;
        }

        foreach (var playlist in _playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            if (playlist.Streams.TryGetValue(clipAudio.PID, out var playlistStream) &&
                playlistStream is TSAudioStream playlistAudio &&
                playlistAudio.StreamType == clipAudio.StreamType)
            {
                TSCodecDTSHD.SyncToPlaylistStream(clipAudio, playlistAudio);
            }

            foreach (var angleDict in playlist.AngleStreams)
            {
                if (angleDict.TryGetValue(clipAudio.PID, out var angleStream) &&
                    angleStream is TSAudioStream angleAudio &&
                    angleAudio.StreamType == clipAudio.StreamType)
                {
                    TSCodecDTSHD.SyncToPlaylistStream(clipAudio, angleAudio);
                }
            }
        }
    }

    private void SyncHevcMetadata()
    {
        var activeStreams = ActiveStreams;
        TSVideoStream baseHevc = null;
        foreach (var stream in activeStreams.Values)
        {
            if (stream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } videoStream &&
                !TSCodecHEVC.IsDolbyVisionStream(videoStream))
            {
                baseHevc = videoStream;
                break;
            }
        }

        if (baseHevc != null)
        {
            foreach (var stream in activeStreams.Values)
            {
                if (stream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } videoStream &&
                    !ReferenceEquals(videoStream, baseHevc) &&
                    TSCodecHEVC.IsDolbyVisionStream(videoStream))
                {
                    TSCodecHEVC.PropagateBaseLayerMetadata(baseHevc, videoStream);
                }
            }
        }

        if (_playlists == null)
        {
            return;
        }

        foreach (var playlist in _playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            foreach (var stream in activeStreams.Values)
            {
                if (stream is not TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } clipVideo)
                {
                    continue;
                }

                if (playlist.Streams.TryGetValue(clipVideo.PID, out var playlistStream) &&
                    playlistStream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } playlistVideo)
                {
                    TSCodecHEVC.SyncToPlaylistStream(clipVideo, playlistVideo);
                }

                foreach (var angleDict in playlist.AngleStreams)
                {
                    if (angleDict.TryGetValue(clipVideo.PID, out var angleStream) &&
                        angleStream is TSVideoStream { StreamType: TSStreamType.HEVC_VIDEO } angleVideo)
                    {
                        TSCodecHEVC.SyncToPlaylistStream(clipVideo, angleVideo);
                    }
                }
            }

            TSVideoStream playlistBaseHevc = null;
            foreach (var videoStream in playlist.VideoStreams)
            {
                if (videoStream.StreamType == TSStreamType.HEVC_VIDEO &&
                    !TSCodecHEVC.IsDolbyVisionStream(videoStream))
                {
                    playlistBaseHevc = videoStream;
                    break;
                }
            }

            if (playlistBaseHevc != null)
            {
                foreach (var videoStream in playlist.VideoStreams)
                {
                    if (videoStream.StreamType == TSStreamType.HEVC_VIDEO &&
                        !ReferenceEquals(videoStream, playlistBaseHevc) &&
                        TSCodecHEVC.IsDolbyVisionStream(videoStream))
                    {
                        TSCodecHEVC.PropagateBaseLayerMetadata(playlistBaseHevc, videoStream);
                    }
                }
            }
        }
    }
}