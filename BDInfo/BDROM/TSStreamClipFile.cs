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

namespace BDInfoLib.BDROM;

public class TSStreamClipFile
{
    public IFileInfo FileInfo;
    public string FileType;
    public bool IsValid;
    public string Name;

    public Dictionary<ushort, TSStream> Streams = new();
    public Dictionary<ushort, TSStream> DependentStreams = new();

    public TSStreamClipFile(IFileInfo fileInfo)
    {
        FileInfo = fileInfo;
        Name = fileInfo.Name.ToUpper();
    }

    public void Scan()
    {
        Stream fileStream = null;
        BinaryReader fileReader = null;
        ulong streamLength = 0;

        try
        {
#if DEBUG
            Debug.WriteLine($"Scanning {Name}...");
#endif
            Streams.Clear();
            DependentStreams.Clear();

            if (FileInfo != null)
            {
                fileStream = FileInfo.OpenRead();
                if (fileStream != null)
                {
                    fileReader = new BinaryReader(fileStream);
                    streamLength = (ulong)fileStream.Length;
                }
            }

            var data = new byte[streamLength];
            fileReader?.Read(data, 0, data.Length);

            var fileType = new byte[8];
            Array.Copy(data, 0, fileType, 0, fileType.Length);

            FileType = Encoding.ASCII.GetString(fileType);
            if (FileType != "HDMV0100" &&
                FileType != "HDMV0200" &&
                FileType != "HDMV0300")
            {
                throw new Exception($"Clip info file {FileInfo?.Name} has an unknown file type {FileType}.");
            }
#if DEBUG
            Debug.WriteLine($"\tFileType: {FileType}");
#endif
            var clipIndex = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(12, 4));
            if (clipIndex > 0 && clipIndex <= data.Length - 4)
            {
                ParseProgramInfoBlock(data.AsSpan(clipIndex), Streams);
            }

            // BD-ROM Part 3 3D ExtensionData (offset 24): ID1 = 2, ID2 = 5 => ProgramInfo_SS
            if (data.Length >= 28)
            {
                var extensionsOffset = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(24, 4));
                if (extensionsOffset > 0 && extensionsOffset < data.Length)
                {
                    TSBdmvExtensionData.Parse(
                        data,
                        extensionsOffset,
                        (id1, id2, entryData) =>
                        {
                            if (id1 == 2 && id2 == 5)
                            {
                                ParseProgramInfoBlock(entryData, DependentStreams);
                            }
                        });
                }
            }

            IsValid = true;
        }
        finally
        {
            fileReader?.Close();
            fileStream?.Close();
        }
    }

    private static void ParseProgramInfoBlock(
        ReadOnlySpan<byte> programSection,
        Dictionary<ushort, TSStream> targetStreams)
    {
        if (programSection.Length < 4)
            return;

        var clipLength = BinaryPrimitives.ReadUInt32BigEndian(programSection[..4]);
        var availablePayload = programSection.Length - 4;
        var clampedLength = clipLength <= (uint)availablePayload ? (int)clipLength : availablePayload;
        if (clampedLength < 10)
            return;

        var clipData = programSection.Slice(4, clampedLength);

        var sequenceCount = Math.Max(1, (int)clipData[1]);
        var seqOffset = 2;

        for (var seqIndex = 0; seqIndex < sequenceCount; seqIndex++)
        {
            if (seqOffset + 8 > clipData.Length)
                break;

            int streamCount = clipData[seqOffset + 6];
#if DEBUG
            Debug.WriteLine($"\tStreamCount: {streamCount}");
#endif
            var streamOffset = seqOffset + 8;
            for (var streamIndex = 0; streamIndex < streamCount; streamIndex++)
            {
                if (streamOffset + 3 > clipData.Length)
                    return;

                TSStream stream = null;

                var pid = BinaryPrimitives.ReadUInt16BigEndian(clipData.Slice(streamOffset, 2));
                streamOffset += 2;

                int codingInfoLength = clipData[streamOffset];
                if (codingInfoLength < 1 || streamOffset + 1 + codingInfoLength > clipData.Length)
                    return;

                var codingInfo = clipData.Slice(streamOffset + 1, codingInfoLength);
                var streamType = (TSStreamType)codingInfo[0];
                switch (streamType)
                {
                    case TSStreamType.MVC_VIDEO:
                    case TSStreamType.HEVC_VIDEO:
                    case TSStreamType.AVC_VIDEO:
                    case TSStreamType.MPEG1_VIDEO:
                    case TSStreamType.MPEG2_VIDEO:
                    case TSStreamType.VC1_VIDEO:
                    {
                        var videoFormat = codingInfo.Length > 1
                            ? (TSVideoFormat)(codingInfo[1] >> 4)
                            : TSVideoFormat.Unknown;
                        var frameRate = codingInfo.Length > 1
                            ? (TSFrameRate)(codingInfo[1] & 0xF)
                            : TSFrameRate.Unknown;
                        var aspectRatio = codingInfo.Length > 2
                            ? (TSAspectRatio)(codingInfo[2] >> 4)
                            : TSAspectRatio.Unknown;

                        stream = new TSVideoStream
                        {
                            VideoFormat = videoFormat,
                            AspectRatio = aspectRatio,
                            FrameRate = frameRate,
                        };
#if DEBUG
                        Debug.WriteLine($"\t{pid} {streamType} {videoFormat} {frameRate} {aspectRatio}");
#endif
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
                        var channelLayout = codingInfo.Length > 1
                            ? (TSChannelLayout)(codingInfo[1] >> 4)
                            : TSChannelLayout.Unknown;
                        var sampleRate = codingInfo.Length > 1
                            ? (TSSampleRate)(codingInfo[1] & 0xF)
                            : TSSampleRate.Unknown;
                        var languageCode = codingInfo.Length >= 5
                            ? Encoding.ASCII.GetString(codingInfo.Slice(2, 3))
                            : string.Empty;

                        stream = new TSAudioStream
                        {
                            LanguageCode = languageCode,
                            ChannelLayout = channelLayout,
                            SampleRate = TSAudioStream.ConvertSampleRate(sampleRate)
                        };
#if DEBUG
                        Debug.WriteLine($"\t{pid} {streamType} {languageCode} {channelLayout} {sampleRate}");
#endif
                    }
                        break;

                    case TSStreamType.INTERACTIVE_GRAPHICS:
                    case TSStreamType.PRESENTATION_GRAPHICS:
                    {
                        var languageCode = codingInfo.Length >= 4
                            ? Encoding.ASCII.GetString(codingInfo.Slice(1, 3))
                            : string.Empty;

                        stream = new TSGraphicsStream
                        {
                            LanguageCode = languageCode
                        };
#if DEBUG
                        Debug.WriteLine($"\t{pid} {streamType} {languageCode}");
#endif
                    }
                        break;

                    case TSStreamType.SUBTITLE:
                    {
                        var languageCode = codingInfo.Length >= 5
                            ? Encoding.ASCII.GetString(codingInfo.Slice(2, 3))
                            : string.Empty;
#if DEBUG
                        Debug.WriteLine($"\t{pid} {streamType} {languageCode}");
#endif
                        stream = new TSTextStream
                        {
                            LanguageCode = languageCode
                        };
                    }
                        break;
                }

                if (stream != null && !targetStreams.ContainsKey(pid))
                {
                    stream.PID = pid;
                    stream.StreamType = streamType;
                    targetStreams.Add(pid, stream);
                }

                streamOffset += codingInfoLength + 1;
            }

            seqOffset = streamOffset;
        }
    }
}
