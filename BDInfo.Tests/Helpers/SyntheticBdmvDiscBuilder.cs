using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using BDInfoLib.BDROM;

namespace BDInfo.Tests.Helpers;

internal static class SyntheticBdmvDiscBuilder
{
    public static void CreateBdmvFolder(string rootFolderPath)
    {
        var bdmvDir = Path.Combine(rootFolderPath, "BDMV");
        var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        var clipinfDir = Path.Combine(bdmvDir, "CLIPINF");
        var streamDir = Path.Combine(bdmvDir, "STREAM");

        Directory.CreateDirectory(playlistDir);
        Directory.CreateDirectory(clipinfDir);
        Directory.CreateDirectory(streamDir);

        File.WriteAllBytes(Path.Combine(bdmvDir, "index.bdmv"), BuildIndexBdmv());
        File.WriteAllBytes(Path.Combine(clipinfDir, "00001.clpi"), BuildClpiFile());
        File.WriteAllBytes(Path.Combine(playlistDir, "00000.mpls"), BuildMplsFile());
        File.WriteAllBytes(Path.Combine(streamDir, "00001.m2ts"), BuildMultiSecondHevcM2ts());
    }

    [SupportedOSPlatform("windows")]
    public static void CreateUdfIsoFromFolder(string sourceRootFolderPath, string outputIsoPath, string volumeLabel = "SYNTH_UHD_ISO")
    {
        var fsiType = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
            ?? throw new InvalidOperationException("IMAPI2FS.MsftFileSystemImage is unavailable on this machine.");

        dynamic fsi = Activator.CreateInstance(fsiType)!;
        try
        {
            fsi.FileSystemsToCreate = 4; // FsiFileSystemUDF
            fsi.UDFRevision = 0x102;     // UDF 1.02 (natively supported by DiscUtils.Udf.UdfReader)
            fsi.VolumeName = volumeLabel;
            fsi.Root.AddTree(sourceRootFolderPath, false);

            dynamic result = fsi.CreateResultImage();
            IStream comStream = (IStream)result.ImageStream;
            WriteComStreamToFile(comStream, outputIsoPath);
        }
        finally
        {
            if (Marshal.IsComObject(fsi))
            {
                Marshal.ReleaseComObject(fsi);
            }
        }
    }

    private static void WriteComStreamToFile(IStream comStream, string outputIsoPath)
    {
        var dir = Path.GetDirectoryName(outputIsoPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var buffer = new byte[64 * 1024];
        var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            using var fs = File.Create(outputIsoPath);
            while (true)
            {
                Marshal.WriteInt32(bytesReadPtr, 0);
                comStream.Read(buffer, buffer.Length, bytesReadPtr);
                var read = Marshal.ReadInt32(bytesReadPtr);
                if (read <= 0)
                {
                    break;
                }

                fs.Write(buffer, 0, read);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytesReadPtr);
        }
    }

    private static byte[] BuildIndexBdmv()
    {
        var data = new byte[64];
        Encoding.ASCII.GetBytes("INDX0300").CopyTo(data, 0);
        return data;
    }

    private static byte[] BuildClpiFile()
    {
        var data = new byte[96];
        Encoding.ASCII.GetBytes("HDMV0300").CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12, 4), 40); // clipIndex = 40
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(40, 4), 28); // clipLength = 28

        var clipData = data.AsSpan(44, 28);
        clipData[8] = 1; // streamCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(10, 2), M2tsBuilder.DefaultVideoPid);
        clipData[12] = 9; // stream coding info length
        clipData[13] = (byte)TSStreamType.HEVC_VIDEO;
        clipData[14] = ((byte)TSVideoFormat.VIDEOFORMAT_2160p << 4) | (byte)TSFrameRate.FRAMERATE_24;
        clipData[15] = (byte)TSAspectRatio.ASPECT_16_9 << 4;
        return data;
    }

    private static byte[] BuildMplsFile()
    {
        var data = new byte[224];
        Encoding.ASCII.GetBytes("MPLS0300").CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8, 4), 64);  // playlistOffset = 64
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12, 4), 160); // chaptersOffset = 160
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16, 4), 0);   // extensionsOffset = 0

        // Playlist section at offset 64
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(64, 4), 80); // playlistLength
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(68, 2), 0);  // reserved
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(70, 2), 1);  // itemCount = 1
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(72, 2), 0);  // subitemCount = 0

        // PlayItem #0 at offset 74 (itemLength = 66 => next pos = 74 + 66 + 2 = 142)
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(74, 2), 66);
        Encoding.ASCII.GetBytes("00001").CopyTo(data, 76);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(data, 81);
        data[86] = 0x00; // multiangle = 0

        // 24.0 seconds total length (timeIn = 2.0s, timeOut = 26.0s in 45 kHz ticks) >= 20s short-playlist filter
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(88, 4), 2 * 45_000);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(92, 4), 26 * 45_000);

        // STN table at offset 108
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(108, 2), 32); // streamInfoLength
        data[112] = 1; // streamCountVideo = 1

        // Video stream entry at offset 124
        data[124] = 5; // streamEntry length
        data[125] = 1; // streamEntry type = 1 (PlayItem PID)
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(126, 2), M2tsBuilder.DefaultVideoPid);

        data[130] = 5; // streamAttributes length
        data[131] = (byte)TSStreamType.HEVC_VIDEO;
        data[132] = ((byte)TSVideoFormat.VIDEOFORMAT_2160p << 4) | (byte)TSFrameRate.FRAMERATE_24;
        data[133] = (byte)TSAspectRatio.ASPECT_16_9 << 4;

        // Chapters (PlayListMark) at offset 160
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(160, 4), 30);
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(164, 2), 2); // 2 chapters

        // Chapter 1 at 2.0s (relative 0.0s)
        data[167] = 1; // Entry-mark
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(168, 2), 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(170, 4), 2 * 45_000);

        // Chapter 2 at 14.0s (relative 12.0s)
        data[181] = 1; // Entry-mark
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(182, 2), 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(184, 4), 14 * 45_000);

        return data;
    }

    private static byte[] BuildMultiSecondHevcM2ts()
    {
        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
        m2ts.AddPcrPacket(180_000);

        var vps = VideoBitstreamBuilder.BuildHevcVpsNal();
        var sps = VideoBitstreamBuilder.BuildHevcSpsNal(
            width: 3840,
            height: 2160,
            numUnitsInTick: 1,
            timeScale: 24);
        var pps = VideoBitstreamBuilder.BuildHevcPpsNal();
        var hdrSei = VideoBitstreamBuilder.BuildHevcSeiNal(
            39,
            true,
            (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
            (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400)));

        // 24 access units spaced across 24 seconds (90_000 ticks/sec from 2.0s..25.0s) with I, P, B tags and varying sizes
        // so 1s, 5s, and 10s bitrate window charts, frame-size chart, frame-type-count, and frame-type-size all populate.
        string[] pattern = ["I", "P", "B", "B", "P", "B"];
        for (var i = 0; i < 24; i++)
        {
            var frameKind = pattern[i % pattern.Length];
            var (nalType, sliceType, payloadPadding) = frameKind switch
            {
                "I" => ((byte)19, 2U, 1800),
                "P" => ((byte)1, 1U, 900),
                _ => ((byte)0, 0U, 450)
            };

            var aud = VideoBitstreamBuilder.BuildHevcAudNal();
            var slice = VideoBitstreamBuilder.BuildHevcSliceNal(nalType, sliceType);
            var au = i == 0
                ? BitWriter.Concat(aud, vps, sps, pps, hdrSei, slice, new byte[payloadPadding])
                : BitWriter.Concat(aud, slice, new byte[payloadPadding]);

            var dts = 180_000UL + (ulong)i * 90_000UL;
            var pts = dts + 3_750UL;
            m2ts.AddVideoPes(M2tsBuilder.DefaultVideoPid, au, pts90k: pts, dts90k: dts, explicitPesPacketLength: 0);
        }

        m2ts.AddPcrPacket(26 * 90_000UL);
        return m2ts.ToArray();
    }
}
