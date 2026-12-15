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

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using BDInfoLib.BDROM.IO;

// ReSharper disable UnusedVariable
// ReSharper disable UnusedMember.Global

namespace BDInfoLib.BDROM;

public sealed record TSSubPlayItemEntry(
    string ClipName,
    string ClipInfoName,
    string CodecId,
    double TimeIn,
    double TimeOut,
    ushort SyncPlayItemId,
    double SyncStartTime = 0);

public sealed record TSSubPathExtensionEntry(
    byte SubPathType,
    bool IsRepeatSubPath,
    IReadOnlyList<TSSubPlayItemEntry> SubPlayItems);

public class TSPlaylistFile
{
    private sealed record PlayItemStnLayout(
        double RelativeLength,
        IReadOnlyList<ushort> VideoPids,
        int VideoCount,
        IReadOnlyList<ushort> PgTextPids,
        int PgTextCount,
        IReadOnlyList<ushort> IgPids,
        int IgCount,
        int SecondaryVideoCount);

    private readonly IFileInfo _fileInfo;
    public string FileType;
    public bool IsInitialized;
    public string Name;
    public BDROM BDROM;
    public bool HasHiddenTracks;
    public bool HasLoops;
    public bool IsCustom;

    public bool MVCBaseViewR;
    public bool FixedOffsetDuringPopUp;
    public bool Has3DExtension;
    public int MvcOffsetSequenceCount;

    public List<double> Chapters = new();

    public Dictionary<ushort, TSStream> Streams = new();
    public Dictionary<ushort, TSStream> PlaylistStreams = new();
    public Dictionary<ushort, TSStream> DependentPlaylistStreams = new();
    public List<TSSubPathExtensionEntry> SubPathExtensions = new();
    private readonly List<TSStreamClipFile> _dependentSubPathClipFiles = new();
    internal Dictionary<ushort, byte> StreamOffsetSequenceIds { get; } = new();
    internal HashSet<ushort> StereoscopicGraphicsPids { get; } = new();
    public List<TSStreamClip> StreamClips = new();
    public List<TSStreamClip> DependentStreamClips = new();
    public List<Dictionary<ushort, TSStream>> AngleStreams = new();
    public List<Dictionary<double, TSStreamClip>> AngleClips = new();
    public int AngleCount;

    public List<TSStream> SortedStreams = new();
    public List<TSVideoStream> VideoStreams = new();
    public List<TSAudioStream> AudioStreams = new();
    public List<TSTextStream> TextStreams = new();
    public List<TSGraphicsStream> GraphicsStreams = new();

    public TSPlaylistFile(BDROM bdrom, IFileInfo fileInfo)
    {
        BDROM = bdrom;
        _fileInfo = fileInfo;
        Name = fileInfo.Name.ToUpper();
    }

    public TSPlaylistFile(BDROM bdrom, string name, List<TSStreamClip> clips)
    {
        BDROM = bdrom;
        Name = name;
        IsCustom = true;
        foreach (var clip in clips)
        {
            var newClip = new TSStreamClip(clip.StreamFile, clip.StreamClipFile)
            {
                Name = clip.Name,
                TimeIn = clip.TimeIn,
                TimeOut = clip.TimeOut
            };

            newClip.Length = newClip.TimeOut - newClip.TimeIn;
            newClip.RelativeTimeIn = TotalLength;
            newClip.RelativeTimeOut = newClip.RelativeTimeIn + newClip.Length;
            newClip.AngleIndex = clip.AngleIndex;
            newClip.Chapters.Add(clip.TimeIn);
            StreamClips.Add(newClip);

            if (newClip.AngleIndex > AngleCount)
            {
                AngleCount = newClip.AngleIndex;
            }
            if (newClip.AngleIndex == 0)
            {
                Chapters.Add(newClip.RelativeTimeIn);
            }
        }
        LoadStreamClips();
        IsInitialized = true;
    }

    public override string ToString()
    {
        return Name;
    }

    public ulong InterleavedFileSize
    {
        get
        {
            return StreamClips.Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.InterleavedFileSize);
        }
    }
    public ulong FileSize
    {
        get
        {
            var baseSize = StreamClips.Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.FileSize);
            var depSize = GetActiveDependentStreamClips()
                .Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.FileSize);
            return baseSize + depSize;
        }
    }

    public ulong EstimatedSize
    {
        get
        {
            var enableSsif = BDInfoLibSettings.EnableSSIF;
            var baseSize = StreamClips.Aggregate<TSStreamClip, ulong>(
                0,
                (current, clip) => current + (clip?.GetEstimatedSize(enableSsif) ?? 0));
            var depSize = GetActiveDependentStreamClips()
                .Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.FileSize);
            return baseSize + depSize;
        }
    }
    public double TotalLength
    {
        get
        {
            return StreamClips.Where(clip => clip.AngleIndex == 0).Sum(clip => clip.Length);
        }
    }

    public double TotalAngleLength
    {
        get
        {
            return StreamClips.Sum(clip => clip.Length);
        }
    }

    public ulong TotalSize
    {
        get
        {
            var baseSize = StreamClips.Where(clip => clip.AngleIndex == 0)
                .Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.PacketSize);
            var depSize = GetActiveDependentStreamClips()
                .Where(clip => (clip.PairedMainClip?.AngleIndex ?? 0) == 0)
                .Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.PacketSize);
            return baseSize + depSize;
        }
    }

    public ulong TotalAngleSize
    {
        get
        {
            var baseSize = StreamClips.Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.PacketSize);
            var depSize = GetActiveDependentStreamClips()
                .Aggregate<TSStreamClip, ulong>(0, (current, clip) => current + clip.PacketSize);
            return baseSize + depSize;
        }
    }

    public ulong TotalBitRate
    {
        get
        {
            if (TotalLength > 0)
            {
                return (ulong)Math.Round(((TotalSize * 8.0) / TotalLength));
            }
            return 0;
        }
    }

    public ulong TotalAngleBitRate
    {
        get
        {
            if (TotalAngleLength > 0)
            {
                return (ulong)Math.Round(((TotalAngleSize * 8.0) / TotalAngleLength));
            }
            return 0;
        }
    }

    public string GetFilePath()
    {
        return !string.IsNullOrEmpty(_fileInfo.FullName) ? _fileInfo.FullName : string.Empty;
    }

    public void Scan(Dictionary<string, TSStreamFile> streamFiles, Dictionary<string, TSStreamClipFile> streamClipFiles)
    {
        Stream fileStream = null;
        BinaryReader fileReader = null;

        try
        {
            Streams.Clear();
            PlaylistStreams.Clear();
            DependentPlaylistStreams.Clear();
            SubPathExtensions.Clear();
            _dependentSubPathClipFiles.Clear();
            StreamOffsetSequenceIds.Clear();
            StereoscopicGraphicsPids.Clear();
            FixedOffsetDuringPopUp = false;
            Has3DExtension = false;
            MvcOffsetSequenceCount = 0;
            StreamClips.Clear();
            DependentStreamClips.Clear();

            fileStream = _fileInfo.OpenRead();
            fileReader = new BinaryReader(fileStream!);
            var streamLength = (ulong)fileStream.Length;

            var data = new byte[streamLength];
            var dataLength = fileReader.Read(data, 0, data.Length);

            var pos = 0;

            FileType = ToolBox.ReadString(data, 8, ref pos);
            if (FileType != "MPLS0100" && FileType != "MPLS0200" && FileType != "MPLS0300")
            {
                throw new Exception($"Playlist {_fileInfo.Name} has an unknown file type {FileType}.");
            }

            var playlistOffset = ReadInt32(data, ref pos);
            var chaptersOffset = ReadInt32(data, ref pos);
            var extensionsOffset = ReadInt32(data, ref pos);

            // misc flags
            pos = 0x38;
            var miscFlags = ReadByte(data, ref pos);
                
            // MVC_Base_view_R_flag is stored in 4th bit
            MVCBaseViewR = (miscFlags & 0x10) != 0;

            pos = playlistOffset;

            var playlistLength = ReadInt32(data, ref pos);
            var playlistReserved = ReadInt16(data, ref pos);
            var itemCount = ReadInt16(data, ref pos);
            var subitemCount = ReadInt16(data, ref pos);

            var chapterClips = new List<TSStreamClip>();
            var playItemStnLayouts = new List<PlayItemStnLayout>(itemCount);
            for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
            {
                var itemStart = pos;
                var itemLength = ReadInt16(data, ref pos);
                var itemName = ToolBox.ReadString(data, 5, ref pos);
                var itemType = ToolBox.ReadString(data, 4, ref pos);

                TSStreamFile streamFile = null;
                var streamFileName = $"{itemName}.M2TS";
                if (streamFiles.ContainsKey(streamFileName))
                {
                    streamFile = streamFiles[streamFileName];
                }
                if (streamFile == null)
                {
                    Debug.WriteLine($"Playlist {_fileInfo.Name} referenced missing file {streamFileName}.");
                }

                TSStreamClipFile streamClipFile = null;
                var streamClipFileName = $"{itemName}.CLPI";
                if (streamClipFiles.ContainsKey(streamClipFileName))
                {
                    streamClipFile = streamClipFiles[streamClipFileName];
                }
                if (streamClipFile == null)
                {
                    throw new Exception($"Playlist {_fileInfo.Name} referenced missing file {streamFileName}.");
                }

                pos += 1;
                var multiangle = (data[pos] >> 4) & 0x01;
                var condition = data[pos] & 0x0F;
                pos += 2;

                var inTime = ReadInt32(data, ref pos);
                if (inTime < 0) inTime &= 0x7FFFFFFF;
                var timeIn = TSStreamClip.Convert45KHzToSeconds(inTime);

                var outTime = ReadInt32(data, ref pos);
                if (outTime < 0) outTime &= 0x7FFFFFFF;
                var timeOut = TSStreamClip.Convert45KHzToSeconds(outTime);

                var streamClip = new TSStreamClip(streamFile, streamClipFile)
                {
                    Name = streamFileName, //TODO
                    TimeIn = timeIn,
                    TimeOut = timeOut
                };

                streamClip.Length = streamClip.TimeOut - streamClip.TimeIn;
                streamClip.RelativeTimeIn = TotalLength;
                streamClip.RelativeTimeOut = streamClip.RelativeTimeIn + streamClip.Length;
                streamClip.RelativeLength = streamClip.Length / TotalLength;
                StreamClips.Add(streamClip);
                chapterClips.Add(streamClip);

                pos += 12;
                if (multiangle > 0)
                {
                    int angles = data[pos];
                    pos += 2;
                    for (var angle = 0; angle < angles - 1; angle++)
                    {
                        var angleName = ToolBox.ReadString(data, 5, ref pos);
                        var angleType = ToolBox.ReadString(data, 4, ref pos);
                        pos += 1;

                        TSStreamFile angleFile = null;
                        var angleFileName = $"{angleName}.M2TS";
                        if (streamFiles.ContainsKey(angleFileName))
                        {
                            angleFile = streamFiles[angleFileName];
                        }
                        if (angleFile == null)
                        {
                            throw new Exception($"Playlist {_fileInfo.Name} referenced missing angle file {angleFileName}.");
                        }

                        TSStreamClipFile angleClipFile = null;
                        var angleClipFileName = $"{angleName}.CLPI";
                        if (streamClipFiles.ContainsKey(angleClipFileName))
                        {
                            angleClipFile = streamClipFiles[angleClipFileName];
                        }
                        if (angleClipFile == null)
                        {
                            throw new Exception($"Playlist {_fileInfo.Name} referenced missing angle file {angleClipFileName}.");
                        }

                        var angleClip = new TSStreamClip(angleFile, angleClipFile)
                        {
                            AngleIndex = angle + 1,
                            TimeIn = streamClip.TimeIn,
                            TimeOut = streamClip.TimeOut,
                            RelativeTimeIn = streamClip.RelativeTimeIn,
                            RelativeTimeOut = streamClip.RelativeTimeOut,
                            Length = streamClip.Length
                        };
                        StreamClips.Add(angleClip);
                    }
                    if (angles - 1 > AngleCount) AngleCount = angles - 1;
                }

                var streamInfoLength = ReadInt16(data, ref pos);
                pos += 2;
                int streamCountVideo = data[pos++];
                int streamCountAudio = data[pos++];
                int streamCountPg = data[pos++];
                int streamCountIg = data[pos++];
                int streamCountSecondaryAudio = data[pos++];
                int streamCountSecondaryVideo = data[pos++];
                int streamCountPip = data[pos++];
                pos += 5;

#if DEBUG
                Debug.WriteLine(
                    $"{Name} : {streamFileName} -> V:{streamCountVideo} A:{streamCountAudio} PG:{streamCountPg} IG:{streamCountIg} 2A:{streamCountSecondaryAudio} 2V:{streamCountSecondaryVideo} PIP:{streamCountPip}");
#endif

                var itemVideoPids = new List<ushort>(streamCountVideo);
                var itemPgPids = new List<ushort>(streamCountPg);
                var itemIgPids = new List<ushort>(streamCountIg);

                for (var i = 0; i < streamCountVideo; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    itemVideoPids.Add(stream?.PID ?? 0);
                    if (stream == null) continue;
                    if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                        PlaylistStreams[stream.PID] = stream;
                }
                for (var i = 0; i < streamCountAudio; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    if (stream == null) continue;

                    if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                        PlaylistStreams[stream.PID] = stream;
                }
                for (var i = 0; i < streamCountPg; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    itemPgPids.Add(stream?.PID ?? 0);
                    if (stream == null) continue;

                    if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                        PlaylistStreams[stream.PID] = stream;
                }
                for (var i = 0; i < streamCountIg; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    itemIgPids.Add(stream?.PID ?? 0);
                    if (stream == null) continue;

                    if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                        PlaylistStreams[stream.PID] = stream;
                }
                for (var i = 0; i < streamCountSecondaryAudio; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    if (stream != null)
                    {
                        if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                            PlaylistStreams[stream.PID] = stream;
                    }
                    pos += 2;
                }
                for (var i = 0; i < streamCountSecondaryVideo; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    if (stream != null)
                    {
                        if (!PlaylistStreams.ContainsKey(stream.PID) || streamClip.RelativeLength > 0.01)
                            PlaylistStreams[stream.PID] = stream;
                    }

                    pos += 6;
                }
                /*
                 * TODO
                 * 
                for (var i = 0; i < streamCountPIP; i++)
                {
                    var stream = CreatePlaylistStream(data, ref pos);
                    if (stream != null) PlaylistStreams[stream.PID] = stream;
                }
                */

                playItemStnLayouts.Add(new PlayItemStnLayout(
                    RelativeLength: streamClip.RelativeLength,
                    VideoPids: itemVideoPids,
                    VideoCount: streamCountVideo,
                    PgTextPids: itemPgPids,
                    PgTextCount: streamCountPg,
                    IgPids: itemIgPids,
                    IgCount: streamCountIg,
                    SecondaryVideoCount: streamCountSecondaryVideo));

                pos += itemLength - (pos - itemStart) + 2;
            }

            pos = chaptersOffset + 4;

            var chapterCount = ReadInt16(data, ref pos);

            for (var chapterIndex = 0; chapterIndex < chapterCount; chapterIndex++)
            {
                int chapterType = data[pos+1];

                if (chapterType == 1)
                {
                    var streamFileIndex = (data[pos + 2] << 8) + data[pos + 3];

                    var chapterTime = ((long)data[pos + 4] << 24) +
                                      ((long)data[pos + 5] << 16) +
                                      ((long)data[pos + 6] << 8) +
                                      data[pos + 7];

                    var streamClip = chapterClips[streamFileIndex];

                    var chapterSeconds = TSStreamClip.Convert45KHzToSeconds(chapterTime);

                    var relativeSeconds = streamClip.MapToPlaylistTime(chapterSeconds);

                    // TODO: Ignore short last chapter?
                    if (TotalLength - relativeSeconds > 1.0)
                    {
                        streamClip.Chapters.Add(chapterSeconds);
                        this.Chapters.Add(relativeSeconds);
                    }
                }
                else
                {
                    // TODO: Handle other chapter types?
                }
                pos += 14;
            }

            if (extensionsOffset > 0 && extensionsOffset < data.Length)
            {
                TSBdmvExtensionData.Parse(
                    data,
                    extensionsOffset,
                    (id1, id2, entryData) =>
                    {
                        if (id1 != 2)
                            return;

                        switch (id2)
                        {
                            case 1:
                                ParseStnTableSs(entryData, playItemStnLayouts);
                                break;
                            case 2:
                                ParseSubPathEntriesExtension(entryData, streamFiles, streamClipFiles, chapterClips);
                                break;
                        }
                    });
            }

            if (Has3DExtension && BDROM != null)
            {
                BDROM.Is3D = true;
            }
        }
        finally
        {
            fileReader?.Close();
            fileStream?.Close();
        }
    }

    public void Initialize()
    {
        LoadStreamClips();

        var clipTimes = new Dictionary<string, List<double>>();
        foreach (var clip in StreamClips.Where(clip => clip!.AngleIndex == 0))
        {
            if (clip.Name != null && clipTimes.ContainsKey(clip.Name))
            {
                if (clipTimes[clip.Name].Contains(clip.TimeIn))
                {
                    HasLoops = true;
                    break;
                }

                clipTimes[clip.Name].Add(clip.TimeIn);
            }
            else
            {
                if (clip.Name != null) 
                    clipTimes[clip.Name] = new List<double> { clip.TimeIn };
            }
        }
        ClearBitrates();
        IsInitialized = true;
    }

    protected static TSStream CreatePlaylistStream(byte[] data, ref int pos)
    {
        TSStream stream = null;

        var start = pos;

        int headerLength = data[pos++];
        var headerPos = pos;
        int headerType = data[pos++];

        var pid = 0;
        var subpathid = 0;
        var subclipid = 0;

        switch (headerType)
        {
            case 1:
                pid = ReadInt16(data, ref pos);
                break;
            case 2:
                subpathid = data[pos++];
                subclipid = data[pos++];
                pid = ReadInt16(data, ref pos);
                break;
            case 3:
                subpathid = data[pos++];
                pid = ReadInt16(data, ref pos);
                break;
            case 4:
                subpathid = data[pos++];
                subclipid = data[pos++];
                pid = ReadInt16(data, ref pos);
                break;
        }

        pos = headerPos + headerLength;

        int streamLength = data[pos++];
        var streamPos = pos;

        var streamType = (TSStreamType)data[pos++];
        switch (streamType)
        {
            case TSStreamType.MVC_VIDEO:
            case TSStreamType.HEVC_VIDEO:
            case TSStreamType.AVC_VIDEO:
            case TSStreamType.MPEG1_VIDEO:
            case TSStreamType.MPEG2_VIDEO:
            case TSStreamType.VC1_VIDEO:

                var videoFormat = (TSVideoFormat)(data[pos] >> 4);
                var frameRate = (TSFrameRate)(data[pos] & 0xF);
                var aspectRatio = (TSAspectRatio)(data[pos + 1] >> 4);

                stream = new TSVideoStream
                {
                    VideoFormat = videoFormat,
                    AspectRatio = aspectRatio,
                    FrameRate = frameRate
                };

#if DEBUG
                Debug.WriteLine($"\t{pid} {streamType} {videoFormat} {frameRate} {aspectRatio}");
#endif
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

                int audioFormat = ReadByte(data, ref pos);

                var channelLayout = (TSChannelLayout)(audioFormat >> 4);
                var sampleRate = (TSSampleRate)(audioFormat & 0xF);

                var audioLanguage = ToolBox.ReadString(data, 3, ref pos);

                stream = new TSAudioStream
                {
                    ChannelLayout = channelLayout,
                    SampleRate = TSAudioStream.ConvertSampleRate(sampleRate),
                    LanguageCode = audioLanguage
                };

#if DEBUG
                Debug.WriteLine($"\t{pid} {streamType} {audioLanguage} {channelLayout} {sampleRate}");
#endif
                break;

            case TSStreamType.INTERACTIVE_GRAPHICS:
            case TSStreamType.PRESENTATION_GRAPHICS:

                var graphicsLanguage = ToolBox.ReadString(data, 3, ref pos);

                stream = new TSGraphicsStream
                {
                    LanguageCode = graphicsLanguage
                };

                if (data[pos] != 0)
                {
                    // TODO
                }

#if DEBUG
                Debug.WriteLine($"\t{pid} {streamType} {graphicsLanguage}");
#endif
                break;

            case TSStreamType.SUBTITLE:

                int code = ReadByte(data, ref pos); // TODO
                var textLanguage = ToolBox.ReadString(data, 3, ref pos);

                stream = new TSTextStream
                {
                    LanguageCode = textLanguage
                };

#if DEBUG
                Debug.WriteLine($"\t{pid} {streamType} {textLanguage}");
#endif

                break;
        }

        pos = streamPos + streamLength;

        if (stream == null) return null;

        stream.PID = (ushort)pid;
        stream.StreamType = streamType;

        return stream;
    }

    // BD-ROM Part 3 ExtensionData ID1 = 2, ID2 = 1: STN_table_SS()
    private void ParseStnTableSs(
        ReadOnlySpan<byte> entryData,
        IReadOnlyList<PlayItemStnLayout> playItemLayouts)
    {
        if (entryData.Length < 4 || playItemLayouts.Count == 0)
            return;

        Has3DExtension = true;

        var pos = 0;
        if (!DoesPerPlayItemFramingMatch(entryData, startOffset: 0, playItemLayouts.Count) &&
            DoesPerPlayItemFramingMatch(entryData, startOffset: 4, playItemLayouts.Count))
        {
            pos = 4;
        }

        for (var itemIndex = 0; itemIndex < playItemLayouts.Count; itemIndex++)
        {
            if (pos + 2 > entryData.Length)
                break;

            var itemSsLength = BinaryPrimitives.ReadUInt16BigEndian(entryData.Slice(pos, 2));
            pos += 2;
            if (itemSsLength == 0)
                continue;

            if (pos + itemSsLength > entryData.Length)
                break;

            var itemSpan = entryData.Slice(pos, itemSsLength);
            pos += itemSsLength;

            if (itemSpan.Length < 2)
                continue;

            if ((itemSpan[0] & 0x80) != 0)
                FixedOffsetDuringPopUp = true;

            var layout = playItemLayouts[itemIndex];
            var innerPos = 2;

            // 1. Primary video dependent-view blocks (SS_dependent_view_block)
            for (var v = 0; v < layout.VideoCount; v++)
            {
                if (!TryParsePlaylistStreamFromSpan(itemSpan, ref innerPos, out var depStream))
                    break;

                if (innerPos + 2 > itemSpan.Length)
                    break;

                var numOffsetSeqs = itemSpan[innerPos + 1] & 0x3F;
                innerPos += 2;

                if (numOffsetSeqs > MvcOffsetSequenceCount)
                    MvcOffsetSequenceCount = numOffsetSeqs;

                if (depStream == null)
                    continue;

                if (!DependentPlaylistStreams.ContainsKey(depStream.PID) || layout.RelativeLength > 0.01)
                    DependentPlaylistStreams[depStream.PID] = depStream;

                if (!PlaylistStreams.ContainsKey(depStream.PID) || layout.RelativeLength > 0.01)
                    PlaylistStreams[depStream.PID] = depStream.Clone();
            }

            // 2. PG / TextST 3D-Plane offset sequence assignments
            for (var k = 0; k < layout.PgTextCount; k++)
            {
                if (innerPos + 2 > itemSpan.Length)
                    break;

                var offsetSeqId = itemSpan[innerPos++];
                var pgFlags = itemSpan[innerPos++];
                var isSsPg = (pgFlags & 0x40) != 0;
                var isTopAs = (pgFlags & 0x20) != 0;
                var isBottomAs = (pgFlags & 0x10) != 0;

                if (isSsPg && !TrySkipStereoStreamGroup(itemSpan, ref innerPos, entryCount: 2))
                    break;
                if (isTopAs && !TrySkipStereoStreamGroup(itemSpan, ref innerPos, entryCount: 1))
                    break;
                if (isBottomAs && !TrySkipStereoStreamGroup(itemSpan, ref innerPos, entryCount: 1))
                    break;

                var pgPid = k < layout.PgTextPids.Count ? layout.PgTextPids[k] : (ushort)0;
                if (pgPid == 0)
                    continue;

                if (offsetSeqId != 0xFF && offsetSeqId < 64)
                {
                    if (!StreamOffsetSequenceIds.ContainsKey(pgPid) || layout.RelativeLength > 0.01)
                        StreamOffsetSequenceIds[pgPid] = offsetSeqId;
                    ApplyOffsetSequenceToStream(PlaylistStreams.GetValueOrDefault(pgPid), offsetSeqId, isSsPg);
                }
                else if (isSsPg)
                {
                    StereoscopicGraphicsPids.Add(pgPid);
                    ApplyOffsetSequenceToStream(PlaylistStreams.GetValueOrDefault(pgPid), -1, isStereoscopic: true);
                }

                if (isSsPg)
                    StereoscopicGraphicsPids.Add(pgPid);
            }

            // 3. IG 3D-Plane offset sequence assignments
            var flatIgEntryIsTwoBytes = layout.SecondaryVideoCount == 0 &&
                                        layout.IgCount > 0 &&
                                        itemSpan.Length - innerPos == 2 * layout.IgCount;
            for (var l = 0; l < layout.IgCount; l++)
            {
                if (innerPos + 2 > itemSpan.Length)
                    break;

                var igOffsetSeqId = itemSpan[innerPos++];
                _ = itemSpan[innerPos++]; // IG_plane_offset_direction/value_during_BB_video
                var isSsIg = false;

                if (!flatIgEntryIsTwoBytes)
                {
                    if (innerPos + 2 > itemSpan.Length)
                        break;

                    var igFlags = itemSpan[innerPos];
                    innerPos += 2;
                    isSsIg = (igFlags & 0x80) != 0 || (igFlags & 0x01) != 0;
                    if (isSsIg && !TrySkipStereoStreamGroup(itemSpan, ref innerPos, entryCount: 2))
                        break;
                }

                var igPid = l < layout.IgPids.Count ? layout.IgPids[l] : (ushort)0;
                if (igPid == 0)
                    continue;

                if (igOffsetSeqId != 0xFF && igOffsetSeqId < 64)
                {
                    if (!StreamOffsetSequenceIds.ContainsKey(igPid) || layout.RelativeLength > 0.01)
                        StreamOffsetSequenceIds[igPid] = igOffsetSeqId;
                    ApplyOffsetSequenceToStream(PlaylistStreams.GetValueOrDefault(igPid), igOffsetSeqId, isSsIg);
                }
                else if (isSsIg)
                {
                    StereoscopicGraphicsPids.Add(igPid);
                    ApplyOffsetSequenceToStream(PlaylistStreams.GetValueOrDefault(igPid), -1, isStereoscopic: true);
                }

                if (isSsIg)
                    StereoscopicGraphicsPids.Add(igPid);
            }
        }
    }

    private static bool DoesPerPlayItemFramingMatch(ReadOnlySpan<byte> data, int startOffset, int playItemCount)
    {
        if (startOffset < 0 || startOffset > data.Length)
            return false;

        var pos = startOffset;
        for (var i = 0; i < playItemCount; i++)
        {
            if (pos + 2 > data.Length)
                return false;

            var len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2 + len;
            if (pos > data.Length)
                return false;
        }

        // Allow up to 3 trailing 0x00 alignment bytes at the end of the ExtensionData payload block.
        if (data.Length - pos > 3)
            return false;

        for (var k = pos; k < data.Length; k++)
        {
            if (data[k] != 0)
                return false;
        }

        return true;
    }

    private static bool TryParsePlaylistStreamFromSpan(
        ReadOnlySpan<byte> data,
        ref int pos,
        out TSStream stream)
    {
        stream = null;
        if (pos + 2 > data.Length)
            return false;

        int headerLength = data[pos++];
        if (headerLength < 1 || pos + headerLength >= data.Length)
            return false;

        var headerPos = pos;
        int headerType = data[pos++];
        ushort pid = 0;

        switch (headerType)
        {
            case 1 when pos + 2 <= headerPos + headerLength:
                pid = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                break;
            case 2 or 4 when pos + 4 <= headerPos + headerLength:
                pid = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 2, 2));
                break;
            case 3 when pos + 3 <= headerPos + headerLength:
                pid = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 1, 2));
                break;
        }

        pos = headerPos + headerLength;
        if (pos >= data.Length)
            return false;

        int streamLength = data[pos++];
        if (streamLength < 1 || pos + streamLength > data.Length)
            return false;

        var attrs = data.Slice(pos, streamLength);
        pos += streamLength;

        var streamType = (TSStreamType)attrs[0];
        switch (streamType)
        {
            case TSStreamType.MVC_VIDEO:
            case TSStreamType.HEVC_VIDEO:
            case TSStreamType.AVC_VIDEO:
            case TSStreamType.MPEG1_VIDEO:
            case TSStreamType.MPEG2_VIDEO:
            case TSStreamType.VC1_VIDEO:
            {
                var videoFormat = attrs.Length > 1 ? (TSVideoFormat)(attrs[1] >> 4) : TSVideoFormat.Unknown;
                var frameRate = attrs.Length > 1 ? (TSFrameRate)(attrs[1] & 0xF) : TSFrameRate.Unknown;
                var aspectRatio = attrs.Length > 2 ? (TSAspectRatio)(attrs[2] >> 4) : TSAspectRatio.Unknown;

                stream = new TSVideoStream
                {
                    PID = pid,
                    StreamType = streamType,
                    VideoFormat = videoFormat,
                    FrameRate = frameRate,
                    AspectRatio = aspectRatio
                };
                break;
            }
        }

        return true;
    }

    private static bool TrySkipStereoStreamGroup(ReadOnlySpan<byte> data, ref int pos, int entryCount)
    {
        for (var i = 0; i < entryCount; i++)
        {
            if (pos >= data.Length)
                return false;

            int entryLen = data[pos++];
            if (entryLen <= 0 || pos + entryLen > data.Length)
                return false;

            pos += entryLen;
        }

        // Optional stream_attributes() block (e.g. length=5, coding_type=0x90/0x91/0x92) or 2 reserved bytes.
        if (pos + 2 <= data.Length)
        {
            int nextLen = data[pos];
            if (nextLen >= 4 &&
                pos + 1 + nextLen <= data.Length &&
                data[pos + 1] is (byte)TSStreamType.PRESENTATION_GRAPHICS
                    or (byte)TSStreamType.INTERACTIVE_GRAPHICS
                    or (byte)TSStreamType.SUBTITLE)
            {
                pos += 1 + nextLen;
                if ((pos & 1) != 0 && pos < data.Length && data[pos] == 0)
                    pos++;
            }
            else if (data[pos] == 0 && data[pos + 1] == 0)
            {
                pos += 2;
            }
        }

        return true;
    }

    private static void ApplyOffsetSequenceToStream(TSStream stream, int offsetSequenceId, bool isStereoscopic)
    {
        switch (stream)
        {
            case TSGraphicsStream graphicsStream:
                if (offsetSequenceId >= 0)
                    graphicsStream.OffsetSequenceId = offsetSequenceId;
                if (isStereoscopic)
                    graphicsStream.IsStereoscopic = true;
                break;

            case TSTextStream textStream when offsetSequenceId >= 0:
                textStream.OffsetSequenceId = offsetSequenceId;
                break;
        }
    }

    // BD-ROM Part 3 ExtensionData ID1 = 2, ID2 = 2: SubPath_entries_extension()
    private void ParseSubPathEntriesExtension(
        ReadOnlySpan<byte> entryData,
        Dictionary<string, TSStreamFile> streamFiles,
        Dictionary<string, TSStreamClipFile> streamClipFiles,
        IReadOnlyList<TSStreamClip> chapterClips)
    {
        if (entryData.Length < 6)
            return;

        _ = BinaryPrimitives.ReadUInt32BigEndian(entryData[..4]); // length
        int subPathCount = BinaryPrimitives.ReadUInt16BigEndian(entryData.Slice(4, 2));
        var pos = 6;

        for (var i = 0; i < subPathCount; i++)
        {
            if (pos + 10 > entryData.Length)
                break;

            var subPathLen = BinaryPrimitives.ReadUInt32BigEndian(entryData.Slice(pos, 4));
            pos += 4;
            if (subPathLen < 6 || (ulong)pos + subPathLen > (ulong)entryData.Length)
                break;

            var subPathSpan = entryData.Slice(pos, (int)subPathLen);
            pos += (int)subPathLen;

            var subPathType = subPathSpan[1];
            var isRepeat = (subPathSpan[3] & 0x01) != 0;
            int subPlayItemCount = subPathSpan[5];

            if (subPathType is 8 or 9)
                Has3DExtension = true;

            var items = new List<TSSubPlayItemEntry>(subPlayItemCount);
            var spiPos = 6;
            for (var j = 0; j < subPlayItemCount; j++)
            {
                if (spiPos + 2 > subPathSpan.Length)
                    break;

                int spiLen = BinaryPrimitives.ReadUInt16BigEndian(subPathSpan.Slice(spiPos, 2));
                spiPos += 2;
                if (spiLen < 22 || spiPos + spiLen > subPathSpan.Length)
                    break;

                var spiSpan = subPathSpan.Slice(spiPos, spiLen);
                spiPos += spiLen;

                var clipId = Encoding.ASCII.GetString(spiSpan[..5]);
                var codecId = Encoding.ASCII.GetString(spiSpan.Slice(5, 4));
                var inTime = BinaryPrimitives.ReadUInt32BigEndian(spiSpan.Slice(14, 4));
                var outTime = BinaryPrimitives.ReadUInt32BigEndian(spiSpan.Slice(18, 4));
                var syncPlayItemId = spiLen >= 24
                    ? BinaryPrimitives.ReadUInt16BigEndian(spiSpan.Slice(22, 2))
                    : (ushort)0;
                var hasSyncStartPts = spiLen >= 28;
                var syncStartPts = hasSyncStartPts
                    ? BinaryPrimitives.ReadUInt32BigEndian(spiSpan.Slice(24, 4))
                    : 0U;

                var clipName = $"{clipId}.M2TS";
                var clipInfoName = $"{clipId}.CLPI";
                var depTimeIn = TSStreamClip.Convert45KHzToSeconds(inTime);
                var depTimeOut = TSStreamClip.Convert45KHzToSeconds(outTime);
                var syncStartTime = TSStreamClip.Convert45KHzToSeconds(syncStartPts);
                items.Add(new TSSubPlayItemEntry(
                    ClipName: clipName,
                    ClipInfoName: clipInfoName,
                    CodecId: codecId,
                    TimeIn: depTimeIn,
                    TimeOut: depTimeOut,
                    SyncPlayItemId: syncPlayItemId,
                    SyncStartTime: syncStartTime));

                TSStreamClipFile depClipFile = null;
                if (subPathType is 8 or 9 &&
                    streamClipFiles != null &&
                    streamClipFiles.TryGetValue(clipInfoName.ToUpperInvariant(), out depClipFile) &&
                    !_dependentSubPathClipFiles.Contains(depClipFile))
                {
                    _dependentSubPathClipFiles.Add(depClipFile);
                }

                if (subPathType == 8)
                {
                    var normalizedClipName = clipName.ToUpperInvariant();
                    TSStreamFile depStreamFile = null;
                    streamFiles?.TryGetValue(normalizedClipName, out depStreamFile);

                    if (depStreamFile != null || depClipFile != null)
                    {
                        var depClip = new TSStreamClip(depStreamFile, depClipFile)
                        {
                            Name = normalizedClipName,
                            TimeIn = depTimeIn,
                            TimeOut = depTimeOut,
                            Length = depTimeOut - depTimeIn,
                            IsDependentViewClip = true
                        };

                        TSStreamClip pairedMainClip = null;
                        if (chapterClips != null)
                        {
                            if (syncPlayItemId < chapterClips.Count)
                                pairedMainClip = chapterClips[syncPlayItemId];
                            else if (j < chapterClips.Count)
                                pairedMainClip = chapterClips[j];
                        }

                        if (pairedMainClip != null)
                        {
                            depClip.PairedMainClip = pairedMainClip;
                            var syncOffset = hasSyncStartPts &&
                                             syncStartPts > 0 &&
                                             syncStartTime >= pairedMainClip.TimeIn &&
                                             syncStartTime <= pairedMainClip.TimeOut
                                ? syncStartTime - pairedMainClip.TimeIn
                                : 0.0;
                            depClip.RelativeTimeIn = pairedMainClip.RelativeTimeIn + syncOffset;
                            depClip.RelativeTimeOut = depClip.RelativeTimeIn + depClip.Length;
                            depClip.RelativeLength = pairedMainClip.RelativeLength;
                            pairedMainClip.DependentStreamClip ??= depClip;
                        }

                        DependentStreamClips.Add(depClip);
                    }
                }
            }

            SubPathExtensions.Add(new TSSubPathExtensionEntry(
                SubPathType: subPathType,
                IsRepeatSubPath: isRepeat,
                SubPlayItems: items));
        }
    }

    public static bool IsDependentClipActive(TSStreamClip dependentClip) =>
        BDInfoLibSettings.EnableSSIF &&
        dependentClip is { IsDependentViewClip: true } &&
        dependentClip.PairedMainClip?.StreamFile?.InterleavedFile == null;

    public IEnumerable<TSStreamClip> GetActiveDependentStreamClips()
    {
        if (!BDInfoLibSettings.EnableSSIF)
            yield break;

        foreach (var depClip in DependentStreamClips)
        {
            if (IsDependentClipActive(depClip))
                yield return depClip;
        }
    }

    public List<TSStreamClip> GetFileDisplayStreamClips()
    {
        if (!BDInfoLibSettings.EnableSSIF || DependentStreamClips.Count == 0)
            return StreamClips;

        var result = new List<TSStreamClip>(StreamClips.Count + DependentStreamClips.Count);
        HashSet<TSStreamClip> addedDependents = null;

        foreach (var clip in StreamClips)
        {
            result.Add(clip);
            if (clip?.DependentStreamClip != null && IsDependentClipActive(clip.DependentStreamClip))
            {
                addedDependents ??= new HashSet<TSStreamClip>(ReferenceEqualityComparer.Instance);
                if (addedDependents.Add(clip.DependentStreamClip))
                {
                    result.Add(clip.DependentStreamClip);
                }
            }
        }

        foreach (var depClip in DependentStreamClips)
        {
            if (IsDependentClipActive(depClip))
            {
                addedDependents ??= new HashSet<TSStreamClip>(ReferenceEqualityComparer.Instance);
                if (addedDependents.Add(depClip))
                {
                    result.Add(depClip);
                }
            }
        }

        return result;
    }

    public bool HasActiveDependentStreamFile(string streamFileName)
    {
        if (!BDInfoLibSettings.EnableSSIF || string.IsNullOrEmpty(streamFileName))
            return false;

        foreach (var depClip in DependentStreamClips)
        {
            if (IsDependentClipActive(depClip) &&
                string.Equals(depClip.Name, streamFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal List<TSStreamClip> GetMatchingStreamClips(string streamFileName, int? angleIndex = null)
    {
        var result = new List<TSStreamClip>();
        if (string.IsNullOrEmpty(streamFileName))
            return result;

        foreach (var clip in StreamClips)
        {
            if (clip == null || !string.Equals(clip.Name, streamFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (angleIndex.HasValue && clip.AngleIndex != angleIndex.Value)
                continue;

            result.Add(clip);
        }

        foreach (var depClip in GetActiveDependentStreamClips())
        {
            if (!string.Equals(depClip.Name, streamFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var effectiveAngle = depClip.PairedMainClip?.AngleIndex ?? 0;
            if (angleIndex.HasValue && effectiveAngle != angleIndex.Value)
                continue;

            result.Add(depClip);
        }

        return result;
    }

    public static bool TryResolveClipDiagnostics(
        TSStreamClip clip,
        ushort pid,
        out TSStreamClip diagnosticsClip,
        out List<TSStreamDiagnostics> diagnostics)
    {
        diagnosticsClip = clip;
        diagnostics = null;
        if (clip == null)
            return false;

        if (clip.StreamFile?.StreamDiagnostics != null &&
            clip.StreamFile.StreamDiagnostics.TryGetValue(pid, out diagnostics))
        {
            return true;
        }

        if (IsDependentClipActive(clip.DependentStreamClip) &&
            clip.DependentStreamClip.StreamFile?.StreamDiagnostics != null &&
            clip.DependentStreamClip.StreamFile.StreamDiagnostics.TryGetValue(pid, out diagnostics))
        {
            diagnosticsClip = clip.DependentStreamClip;
            return true;
        }

        return false;
    }

    public IEnumerable<(TSStreamClip DiagnosticsClip, TSStreamDiagnostics Diagnostic, double PlaylistTime)>
        EnumerateSelectedClipDiagnostics(ushort pid, int angleIndex)
    {
        foreach (var clip in StreamClips)
        {
            if (clip == null ||
                clip.AngleIndex != angleIndex ||
                !TryResolveClipDiagnostics(clip, pid, out var diagClip, out var diagList))
            {
                continue;
            }

            foreach (var diag in diagList)
            {
                if (diagClip.HasTimeRange && !diagClip.ContainsTimestamp(diag.Marker))
                    continue;

                yield return (diagClip, diag, diagClip.MapToPlaylistTime(diag.Marker));
            }
        }
    }

    private IEnumerable<TSStreamClip> EnumerateMvcCandidateClips()
    {
        foreach (var clip in StreamClips)
        {
            if (clip?.StreamFile == null)
                continue;

            if (clip.StreamFile.InterleavedFile != null && !BDInfoLibSettings.EnableSSIF)
                continue;

            yield return clip;
        }

        foreach (var depClip in GetActiveDependentStreamClips())
        {
            if (depClip.StreamFile != null)
                yield return depClip;
        }
    }

    private void LoadStreamClips()
    {
        AngleClips.Clear();
        if (AngleCount > 0)
        {
            for (var angleIndex = 0; angleIndex < AngleCount; angleIndex++)
            {
                AngleClips.Add(new Dictionary<double, TSStreamClip>());
            }
        }

        TSStreamClip referenceClip = null;
        if (StreamClips.Count > 0)
        {
            referenceClip = StreamClips[0];
        }
        foreach (var clip in StreamClips)
        {
            if (referenceClip?.StreamFile == null && clip.StreamFile != null)
                referenceClip = clip;

            if ((clip.StreamClipFile?.Streams.Count ?? 0) > (referenceClip?.StreamClipFile?.Streams.Count ?? 0) &&
                clip.RelativeLength > 0.01)
            {
                referenceClip = clip;
            }
            else if (clip.Length > referenceClip?.Length && clip.StreamFile != null)
            {
                referenceClip = clip;
            }

            if (AngleCount <= 0) continue;

            if (clip.AngleIndex == 0)
            {
                for (var angleIndex = 0; angleIndex < AngleCount; angleIndex++)
                {
                    AngleClips[angleIndex][clip.RelativeTimeIn] = clip;
                }
            }
            else
            {
                AngleClips[clip.AngleIndex - 1][clip.RelativeTimeIn] = clip;
            }
        }

        if (referenceClip == null) return;

        foreach (var clipStream in referenceClip.StreamClipFile.Streams.Values!)
        {
            if (clipStream != null && Streams.ContainsKey(clipStream.PID)) continue;

            var stream = clipStream?.Clone();
            if (clipStream != null) Streams[clipStream.PID] = stream;

            if (!IsCustom && !PlaylistStreams.ContainsKey(stream.PID))
            {
                stream.IsHidden = true;
                HasHiddenTracks = true;
            }

            if (stream.IsVideoStream)
            {
                VideoStreams.Add((TSVideoStream)stream);
            }
            else if (stream.IsAudioStream)
            {
                AudioStreams.Add((TSAudioStream)stream);
            }
            else if (stream.IsGraphicsStream)
            {
                var graphicsStream = (TSGraphicsStream)stream;
                if (StreamOffsetSequenceIds.TryGetValue(graphicsStream.PID, out var offsetSeqId))
                    graphicsStream.OffsetSequenceId = offsetSeqId;
                if (StereoscopicGraphicsPids.Contains(graphicsStream.PID))
                    graphicsStream.IsStereoscopic = true;
                GraphicsStreams.Add(graphicsStream);
            }
            else if (stream.IsTextStream)
            {
                var textStream = (TSTextStream)stream;
                if (StreamOffsetSequenceIds.TryGetValue(textStream.PID, out var offsetSeqId))
                    textStream.OffsetSequenceId = offsetSeqId;
                TextStreams.Add(textStream);
            }
        }

        // Discover and synchronize MVC dependent-view streams across all relevant playlist clips
        // (including mixed 2D/3D playlists and separate dependent SubPath M2TS clips when SSIF is absent).
        HashSet<TSStreamFile> syncedMvcFiles = null;
        foreach (var mvcClip in EnumerateMvcCandidateClips())
        {
            syncedMvcFiles ??= new HashSet<TSStreamFile>(ReferenceEqualityComparer.Instance);
            if (!syncedMvcFiles.Add(mvcClip.StreamFile))
                continue;

            foreach (var clipMvcStream in mvcClip.StreamFile.Streams.Values)
            {
                if (clipMvcStream.StreamType != TSStreamType.MVC_VIDEO)
                    continue;

                if (!Streams.TryGetValue(clipMvcStream.PID, out var existingStream))
                {
                    var containerMvcTemplate = ResolveDependentMvcContainerTemplate(mvcClip, clipMvcStream.PID);
                    var mvcStream = (TSVideoStream)(containerMvcTemplate?.Clone() ?? clipMvcStream.Clone());
                    mvcStream.ExtendedData = null;

                    if (!IsCustom &&
                        DependentPlaylistStreams.Count > 0 &&
                        !DependentPlaylistStreams.ContainsKey(mvcStream.PID) &&
                        !PlaylistStreams.ContainsKey(mvcStream.PID))
                    {
                        mvcStream.IsHidden = true;
                        HasHiddenTracks = true;
                    }

                    if (MvcOffsetSequenceCount > 0)
                        TSCodecMVC.ApplyContainerOffsetSequenceCount(mvcStream, MvcOffsetSequenceCount);

                    Streams[mvcStream.PID] = mvcStream;
                    VideoStreams.Add(mvcStream);
                    existingStream = mvcStream;
                }

                if (existingStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } targetMvcVideo &&
                    clipMvcStream is TSVideoStream clipMvcVideo)
                {
                    if (clipMvcVideo.BitRate > targetMvcVideo.BitRate)
                        targetMvcVideo.BitRate = clipMvcVideo.BitRate;
                    targetMvcVideo.IsVBR = clipMvcVideo.IsVBR;

                    if (MvcOffsetSequenceCount > 0)
                        TSCodecMVC.ApplyContainerOffsetSequenceCount(targetMvcVideo, MvcOffsetSequenceCount);
                    TSCodecMVC.SyncToPlaylistStream(
                        clipMvcVideo,
                        targetMvcVideo,
                        GetMatchingStreamClips(mvcClip.Name, angleIndex: 0),
                        mvcClip.Name);
                }
            }
        }

        if (referenceClip.StreamFile != null)
        {
            foreach (var clipStream in referenceClip.StreamFile.Streams.Values)
            {
                if (clipStream.StreamType == TSStreamType.MVC_VIDEO)
                    continue;

                if (!Streams.ContainsKey(clipStream.PID)) continue;

                var stream = Streams[clipStream.PID];

                if (stream.StreamType != clipStream.StreamType) continue;

                if (clipStream.BitRate > stream.BitRate)
                {
                    stream.BitRate = clipStream.BitRate;
                }
                stream.IsVBR = clipStream.IsVBR;

                if (stream.IsVideoStream &&
                    clipStream.IsVideoStream)
                {
                    var videoStream = (TSVideoStream)stream;
                    var clipVideoStream = (TSVideoStream)clipStream;
                    switch (clipVideoStream.StreamType)
                    {
                        case TSStreamType.HEVC_VIDEO:
                            TSCodecHEVC.SyncToPlaylistStream(clipVideoStream, videoStream);
                            break;
                        case TSStreamType.AVC_VIDEO:
                            TSCodecAVC.SyncToPlaylistStream(clipVideoStream, videoStream);
                            break;
                        case TSStreamType.MVC_VIDEO:
                            if (MvcOffsetSequenceCount > 0)
                                TSCodecMVC.ApplyContainerOffsetSequenceCount(videoStream, MvcOffsetSequenceCount);
                            TSCodecMVC.SyncToPlaylistStream(clipVideoStream, videoStream);
                            break;
                        default:
                            videoStream.EncodingProfile = clipVideoStream.EncodingProfile;
                            videoStream.ExtendedData = clipVideoStream.ExtendedData;
                            break;
                    }
                }
                else if (stream.IsAudioStream &&
                         clipStream.IsAudioStream)
                {
                    var audioStream = (TSAudioStream)stream;
                    var clipAudioStream = (TSAudioStream)clipStream;

                    if (clipAudioStream.ChannelCount > audioStream.ChannelCount)
                    {
                        audioStream.ChannelCount = clipAudioStream.ChannelCount;
                    }
                    if (clipAudioStream.LFE > audioStream.LFE)
                    {
                        audioStream.LFE = clipAudioStream.LFE;
                    }
                    if (clipAudioStream.SampleRate > audioStream.SampleRate)
                    {
                        audioStream.SampleRate = clipAudioStream.SampleRate;
                    }
                    var clipBitDepthUnresolved = clipAudioStream.ExtendedData is TSCodecTrueHD.TrueHdMetadata { IsBitDepthResolved: false };
                    var playlistBitDepthUnresolved = audioStream.ExtendedData is TSCodecTrueHD.TrueHdMetadata { IsBitDepthResolved: false };
                    if ((playlistBitDepthUnresolved && !clipBitDepthUnresolved) ||
                        (audioStream.BitDepth == 0 && clipAudioStream.BitDepth > 0) ||
                        (!clipBitDepthUnresolved && clipAudioStream.BitDepth > audioStream.BitDepth))
                    {
                        audioStream.BitDepth = clipAudioStream.BitDepth;
                    }
                    if (clipAudioStream.DialNorm < audioStream.DialNorm)
                    {
                        audioStream.DialNorm = clipAudioStream.DialNorm;
                    }
                    if (clipAudioStream.AtmosObjectCount > audioStream.AtmosObjectCount)
                    {
                        audioStream.AtmosObjectCount = clipAudioStream.AtmosObjectCount;
                    }
                    if (clipAudioStream.AudioMode != TSAudioMode.Unknown)
                    {
                        audioStream.AudioMode = clipAudioStream.AudioMode;
                    }
                    if (clipAudioStream.HasExtensions)
                    {
                        audioStream.HasExtensions = true;
                    }
                    if (!Equals(clipAudioStream.ExtendedData, audioStream.ExtendedData) &&
                        !(clipAudioStream.ExtendedData is TSCodecTrueHD.TrueHdMetadata { IsBitDepthResolved: false } &&
                          audioStream.ExtendedData is TSCodecTrueHD.TrueHdMetadata { IsBitDepthResolved: true }))
                    {
                        if (audioStream.ExtendedData is TSCodecDTSHD.DtsHdMetadata existingDtsHd &&
                            clipAudioStream.ExtendedData is TSCodecDTSHD.DtsHdMetadata incomingDtsHd)
                        {
                            audioStream.ExtendedData = TSCodecDTSHD.MergeMetadata(existingDtsHd, incomingDtsHd);
                        }
                        else
                        {
                            audioStream.ExtendedData = clipAudioStream.ExtendedData;
                        }
                    }
                    if (clipAudioStream.CoreStream != null)
                    {
                        audioStream.CoreStream = (TSAudioStream)clipAudioStream.CoreStream.Clone();
                    }
                }
                else if (stream.IsGraphicsStream &&
                         clipStream.IsGraphicsStream)
                {
                    var graphicsStream = (TSGraphicsStream)stream;
                    var clipGraphicsStream = (TSGraphicsStream)clipStream;
                            
                    graphicsStream.Captions = clipGraphicsStream.Captions;
                    graphicsStream.ForcedCaptions = clipGraphicsStream.ForcedCaptions;
                    graphicsStream.Width = clipGraphicsStream.Width;
                    graphicsStream.Height = clipGraphicsStream.Height;
                    graphicsStream.CaptionIDs = clipGraphicsStream.CaptionIDs;
                }
            }
        }

        TSVideoStream baseHevcStream = null;
        foreach (var videoStream in VideoStreams)
        {
            if (videoStream.StreamType == TSStreamType.HEVC_VIDEO &&
                !TSCodecHEVC.IsDolbyVisionStream(videoStream))
            {
                baseHevcStream = videoStream;
                break;
            }
        }

        if (baseHevcStream != null)
        {
            foreach (var videoStream in VideoStreams)
            {
                if (videoStream.StreamType == TSStreamType.HEVC_VIDEO &&
                    !ReferenceEquals(videoStream, baseHevcStream) &&
                    TSCodecHEVC.IsDolbyVisionStream(videoStream))
                {
                    TSCodecHEVC.PropagateBaseLayerMetadata(baseHevcStream, videoStream);
                }
            }
        }

        for (var i = 0; i < AngleCount; i++)
        {
            AngleStreams.Add(new Dictionary<ushort, TSStream>());
        }

        if (!BDInfoLibSettings.KeepStreamOrder)
        {
            VideoStreams.Sort(CompareVideoStreams);
        }
        foreach (var stream in VideoStreams)
        {
            SortedStreams.Add(stream);
            for (var i = 0; i < AngleCount; i++)
            {
                var angleStream = stream.Clone();
                angleStream.AngleIndex = i + 1;
                if (angleStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } angleMvcVideo &&
                    syncedMvcFiles != null)
                {
                    if (angleMvcVideo.ExtendedData is TSCodecMVC.ExtendedDataSet angleMvcCtx)
                        angleMvcCtx.ResetOffsetMetadataStats();
                    foreach (var mvcFile in syncedMvcFiles)
                    {
                        if (mvcFile.Streams.TryGetValue(angleMvcVideo.PID, out var fileStream) &&
                            fileStream is TSVideoStream clipMvcVideo)
                        {
                            TSCodecMVC.SyncToPlaylistStream(
                                clipMvcVideo,
                                angleMvcVideo,
                                GetMatchingStreamClips(mvcFile.Name, angleIndex: i + 1),
                                mvcFile.Name);
                        }
                    }
                }
                AngleStreams[i][angleStream.PID] = angleStream;
                SortedStreams.Add(angleStream);
            }
        }

        if (!BDInfoLibSettings.KeepStreamOrder)
        {
            AudioStreams.Sort(CompareAudioStreams);
        }
        foreach (var stream in AudioStreams)
        {
            SortedStreams.Add(stream);
        }

        if (!BDInfoLibSettings.KeepStreamOrder)
        {
            GraphicsStreams.Sort(CompareGraphicsStreams);
        }
        foreach (var stream in GraphicsStreams)
        {
            SortedStreams.Add(stream);
        }

        if (!BDInfoLibSettings.KeepStreamOrder)
        {
            TextStreams.Sort(CompareTextStreams);
        }
        foreach (var stream in TextStreams)
        {
            SortedStreams.Add(stream);
        }
    }

    private TSVideoStream ResolveDependentMvcContainerTemplate(TSStreamClip clip, ushort mvcPid)
    {
        if (DependentPlaylistStreams.TryGetValue(mvcPid, out var plDep) &&
            plDep is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } plDepVideo)
        {
            return plDepVideo;
        }

        if (PlaylistStreams.TryGetValue(mvcPid, out var plMain) &&
            plMain is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } plMainVideo)
        {
            return plMainVideo;
        }

        if (clip?.StreamClipFile?.DependentStreams != null &&
            clip.StreamClipFile.DependentStreams.TryGetValue(mvcPid, out var clpiDep) &&
            clpiDep is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } clpiDepVideo)
        {
            return clpiDepVideo;
        }

        if (clip is { IsDependentViewClip: true, StreamClipFile.Streams: { } depClipStreams } &&
            depClipStreams.TryGetValue(mvcPid, out var depClipMain) &&
            depClipMain is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } depClipVideo)
        {
            return depClipVideo;
        }

        if (clip?.PairedMainClip?.StreamClipFile?.DependentStreams != null &&
            clip.PairedMainClip.StreamClipFile.DependentStreams.TryGetValue(mvcPid, out var pairedDep) &&
            pairedDep is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } pairedDepVideo)
        {
            return pairedDepVideo;
        }

        foreach (var depClipFile in _dependentSubPathClipFiles)
        {
            if (depClipFile.Streams.TryGetValue(mvcPid, out var subPathStream) &&
                subPathStream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } subPathVideo)
            {
                return subPathVideo;
            }

            if (depClipFile.DependentStreams.TryGetValue(mvcPid, out var subPathDep) &&
                subPathDep is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO } subPathDepVideo)
            {
                return subPathDepVideo;
            }
        }

        return null;
    }

    public void ClearBitrates() => ClearBitrates(includeStreamFiles: true);

    public void ClearBitrates(bool includeStreamFiles)
    {
        foreach (var clip in StreamClips.Concat(DependentStreamClips))
        {
            clip.PayloadBytes = 0;
            clip.PacketCount = 0;
            clip.PacketSeconds = 0;

            if (!includeStreamFiles || clip.StreamFile == null) continue;

            foreach (var stream in clip.StreamFile.Streams.Values)
            {
                stream.PayloadBytes = 0;
                stream.PacketCount = 0;
                stream.PacketSeconds = 0;
            }

            clip.StreamFile.StreamDiagnostics.Clear();
        }

        foreach (var stream in SortedStreams)
        {
            stream.PayloadBytes = 0;
            stream.PacketCount = 0;
            stream.PacketSeconds = 0;
        }

        foreach (var stream in Streams.Values)
        {
            stream.PayloadBytes = 0;
            stream.PacketCount = 0;
            stream.PacketSeconds = 0;
        }

        foreach (var angleDict in AngleStreams)
        {
            foreach (var angleStream in angleDict.Values)
            {
                angleStream.PayloadBytes = 0;
                angleStream.PacketCount = 0;
                angleStream.PacketSeconds = 0;
            }
        }
    }

    public void ResetFullScanMetadata()
    {
        foreach (var stream in SortedStreams)
        {
            ResetMvcStreamOffsetStats(stream);
        }

        foreach (var stream in Streams.Values)
        {
            ResetMvcStreamOffsetStats(stream);
        }

        foreach (var angleDict in AngleStreams)
        {
            foreach (var angleStream in angleDict.Values)
            {
                ResetMvcStreamOffsetStats(angleStream);
            }
        }
    }

    private static void ResetMvcStreamOffsetStats(TSStream stream)
    {
        if (stream is TSVideoStream { StreamType: TSStreamType.MVC_VIDEO, ExtendedData: TSCodecMVC.ExtendedDataSet mvcCtx })
        {
            mvcCtx.ResetOffsetMetadataStats();
        }
    }

    public bool IsValid
    {
        get
        {
            if (!IsInitialized) return false;

            if (BDInfoLibSettings.FilterShortPlaylists &&
                TotalLength < BDInfoLibSettings.FilterShortPlaylistsValue)
            {
                return false;
            }

            return !HasLoops || !BDInfoLibSettings.FilterLoopingPlaylists;
        }
    }

    public static int CompareVideoStreams(TSVideoStream x, TSVideoStream y)
    {
        if (x == null && y == null)
        {
            return 0;
        }

        if (x == null && y != null)
        {
            return 1;
        }

        if (x != null && y == null)
        {
            return -1;
        }

        if (x.Height > y.Height)
        {
            return -1;
        }

        if (y.Height > x.Height)
        {
            return 1;
        }

        var xIsDependentMvc = x.StreamType == TSStreamType.MVC_VIDEO;
        var yIsDependentMvc = y.StreamType == TSStreamType.MVC_VIDEO;
        if (xIsDependentMvc != yIsDependentMvc)
        {
            return xIsDependentMvc ? 1 : -1;
        }

        if (x.PID > y.PID)
        {
            return 1;
        }

        if (y.PID > x.PID)
        {
            return -1;
        }

        return 0;
    }

    public static int CompareAudioStreams(TSAudioStream x, TSAudioStream y)
    {
        if (x == y)
        {
            return 0;
        }

        if (x == null && y == null)
        {
            return 0;
        }

        if (x == null && y != null)
        {
            return -1;
        }

        if (x != null && y == null)
        {
            return 1;
        }

        if (x.ChannelCount > y.ChannelCount)
        {
            return -1;
        }

        if (y.ChannelCount > x.ChannelCount)
        {
            return 1;
        }

        var sortX = GetStreamTypeSortIndex(x.StreamType);
        var sortY = GetStreamTypeSortIndex(y.StreamType);

        if (sortX > sortY)
        {
            return -1;
        }

        if (sortY > sortX)
        {
            return 1;
        }

        if (x.LanguageCode == "eng")
        {
            return -1;
        }

        if (y.LanguageCode == "eng")
        {
            return 1;
        }

        if (x.LanguageCode != y.LanguageCode)
            return string.CompareOrdinal(x.LanguageName, y.LanguageName);
            
        if (x.PID < y.PID)
        {
            return -1;
        }

        return y.PID < x.PID ? 1 : 0;
    }

    public static int CompareTextStreams(TSTextStream x, TSTextStream y)
    {
        if (x == y)
        {
            return 0;
        }

        if (x == null && y == null)
        {
            return 0;
        }

        if (x == null && y != null)
        {
            return -1;
        }

        if (x != null && y == null)
        {
            return 1;
        }

        if (x.LanguageCode == "eng")
        {
            return -1;
        }

        if (y.LanguageCode == "eng")
        {
            return 1;
        }

        if (x.LanguageCode != y.LanguageCode) 
            return string.CompareOrdinal(x.LanguageName, y.LanguageName);

        if (x.PID > y.PID)
        {
            return 1;
        }

        if (y.PID > x.PID)
        {
            return -1;
        }

        return 0;

    }

    private static int CompareGraphicsStreams(TSGraphicsStream x, TSGraphicsStream y)
    {
        if (x == y)
        {
            return 0;
        }

        if (x == null && y == null)
        {
            return 0;
        }

        if (x == null && y != null)
        {
            return -1;
        }

        if (x != null && y == null)
        {
            return 1;
        }

        var sortX = GetStreamTypeSortIndex(x.StreamType);
        var sortY = GetStreamTypeSortIndex(y.StreamType);

        if (sortX > sortY)
        {
            return -1;
        }

        if (sortY > sortX)
        {
            return 1;
        }

        if (x.LanguageCode == "eng")
        {
            return -1;
        }

        if (y.LanguageCode == "eng")
        {
            return 1;
        }

        if (x.LanguageCode != y.LanguageCode) 
            return string.CompareOrdinal(x.LanguageName, y.LanguageName);

        if (x.PID > y.PID)
        {
            return 1;
        }

        if (y.PID > x.PID)
        {
            return -1;
        }

        return 0;

    }

    private static int GetStreamTypeSortIndex(TSStreamType? streamType)
    {
        return streamType switch
        {
            TSStreamType.Unknown => 0,
            TSStreamType.MPEG1_VIDEO => 1,
            TSStreamType.MPEG2_VIDEO => 2,
            TSStreamType.AVC_VIDEO => 3,
            TSStreamType.VC1_VIDEO => 4,
            TSStreamType.MVC_VIDEO => 5,
            TSStreamType.HEVC_VIDEO => 6,
            TSStreamType.MPEG1_AUDIO => 1,
            TSStreamType.MPEG2_AUDIO => 2,
            TSStreamType.AC3_PLUS_SECONDARY_AUDIO => 3,
            TSStreamType.DTS_HD_SECONDARY_AUDIO => 4,
            TSStreamType.AC3_AUDIO => 5,
            TSStreamType.DTS_AUDIO => 6,
            TSStreamType.AC3_PLUS_AUDIO => 7,
            TSStreamType.MPEG2_AAC_AUDIO => 8,
            TSStreamType.MPEG4_AAC_AUDIO => 9,
            TSStreamType.DTS_HD_AUDIO => 10,
            TSStreamType.AC3_TRUE_HD_AUDIO => 11,
            TSStreamType.DTS_HD_MASTER_AUDIO => 12,
            TSStreamType.LPCM_AUDIO => 13,
            TSStreamType.SUBTITLE => 1,
            TSStreamType.INTERACTIVE_GRAPHICS => 2,
            TSStreamType.PRESENTATION_GRAPHICS => 3,
            _ => 0
        };
    }

    protected static int ReadInt32(byte[] data, ref int pos)
    {
        var val = (data[pos] << 24) +
                  (data[pos + 1] << 16) +
                  (data[pos + 2] << 8) +
                  data[pos + 3];

        pos += 4;

        return val;
    }

    protected static int ReadInt16(byte[] data, ref int pos)
    {
        var val = (data[pos] << 8) + data[pos + 1];

        pos += 2;

        return val;
    }

    protected static byte ReadByte(byte[] data, ref int pos)
    {
        return data[pos++];
    }
}