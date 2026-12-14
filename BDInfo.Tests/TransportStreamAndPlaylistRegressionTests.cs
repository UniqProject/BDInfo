using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class TransportStreamAndPlaylistRegressionTests
{
    [Fact]
    public void Scan_AvcUnspecifiedLengthPesAtEof_FlushesEighthAccessUnitAndMatchesIPBBPBPB()
    {
        // Mirrors report table case `bd.m2ts`: 8 access units in decoding order IPBBPBPB with PES_packet_length == 0.
        string[] expectedTags = ["I", "P", "B", "B", "P", "B", "P", "B"];
        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null));
        m2ts.AddPcrPacket(90_000);

        var sps = VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080);
        var pps = VideoBitstreamBuilder.BuildAvcPpsNal();

        for (var i = 0; i < expectedTags.Length; i++)
        {
            var (nalRefIdc, nalType, sliceType) = expectedTags[i] switch
            {
                "I" => ((byte)3, (byte)5, 7U),
                "P" => ((byte)2, (byte)1, 5U),
                _ => ((byte)0, (byte)1, 6U)
            };

            var aud = VideoBitstreamBuilder.BuildAvcAudNal();
            var slice = VideoBitstreamBuilder.BuildAvcSliceNal(nalRefIdc, nalType, firstMbInSlice: 0, sliceType: sliceType, frameNum: (uint)i);
            var au = i == 0
                ? BitWriter.Concat(aud, sps, pps, slice, new byte[220])
                : BitWriter.Concat(aud, slice, new byte[220]);

            var dts = 90_000UL + (ulong)i * 3_753UL;
            var pts = dts + 3_753UL;
            m2ts.AddVideoPes(
                M2tsBuilder.DefaultVideoPid,
                au,
                pts90k: pts,
                dts90k: dts,
                explicitPesPacketLength: 0,
                forceMidPesAdaptationField: i == expectedTags.Length - 1);
        }

        var playlist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO));
        var streamFile = new TSStreamFile(new MemoryFileInfo("00001.M2TS", m2ts.ToArray()));

        streamFile.Scan([playlist], isFullScan: true);

        var clipVideo = Assert.IsType<TSVideoStream>(streamFile.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(clipVideo.IsInitialized);
        Assert.Equal(1920, clipVideo.Width);
        Assert.Equal(1080, clipVideo.Height);

        var context = Assert.IsType<TSCodecAVC.ExtendedDataSet>(clipVideo.ExtendedData);
        Assert.Equal(8, context.PesPacketsScanned);

        var diagnostics = streamFile.StreamDiagnostics[M2tsBuilder.DefaultVideoPid];
        Assert.Equal(8, diagnostics.Count);
        Assert.Equal("IPBBPBPB", string.Concat(diagnostics.Select(static d => d.Tag)));
    }

    [Fact]
    public void Scan_HevcUnspecifiedLengthPesAtEof_FlushesSixthAccessUnitAndMatchesIPBBBP()
    {
        // Mirrors report table case `uhd.m2ts`: 6 access units in decoding order IPBBBP with PES_packet_length == 0.
        string[] expectedTags = ["I", "P", "B", "B", "B", "P"];
        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
        m2ts.AddPcrPacket(90_000);

        var vps = VideoBitstreamBuilder.BuildHevcVpsNal();
        var sps = VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160);
        var pps = VideoBitstreamBuilder.BuildHevcPpsNal();
        var hdrSei = VideoBitstreamBuilder.BuildHevcSeiNal(
            39,
            true,
            (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
            (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400)));

        for (var i = 0; i < expectedTags.Length; i++)
        {
            var (nalType, sliceType) = expectedTags[i] switch
            {
                "I" => ((byte)19, 2U), // IDR_W_RADL, I-slice
                "P" => ((byte)1, 1U),  // TRAIL_R, P-slice
                _ => ((byte)0, 0U)     // TRAIL_N, B-slice
            };

            var aud = VideoBitstreamBuilder.BuildHevcAudNal();
            var slice = VideoBitstreamBuilder.BuildHevcSliceNal(nalType, sliceType);
            var au = i == 0
                ? BitWriter.Concat(aud, vps, sps, pps, hdrSei, slice, new byte[220])
                : BitWriter.Concat(aud, slice, new byte[220]);

            var dts = 90_000UL + (ulong)i * 3_753UL;
            var pts = dts + 3_753UL;
            m2ts.AddVideoPes(
                M2tsBuilder.DefaultVideoPid,
                au,
                pts90k: pts,
                dts90k: dts,
                explicitPesPacketLength: 0,
                forceMidPesAdaptationField: i == expectedTags.Length - 1);
        }

        var playlist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO));
        var streamFile = new TSStreamFile(new MemoryFileInfo("00002.M2TS", m2ts.ToArray()));

        streamFile.Scan([playlist], isFullScan: true);

        var clipVideo = Assert.IsType<TSVideoStream>(streamFile.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(clipVideo.IsInitialized);
        Assert.Equal(3840, clipVideo.Width);
        Assert.Equal(2160, clipVideo.Height);

        var context = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(clipVideo.ExtendedData);
        Assert.Equal(6, context.PesPacketsScanned);

        var diagnostics = streamFile.StreamDiagnostics[M2tsBuilder.DefaultVideoPid];
        Assert.Equal(6, diagnostics.Count);
        Assert.Equal("IPBBBP", string.Concat(diagnostics.Select(static d => d.Tag)));
    }

    [Fact]
    public void Scan_SingleFrameAvcAndHevcM2ts_InitializesAndRecordsDiagnosticAtNormalEof()
    {
        // Single-frame AVC M2TS
        var avcM2ts = new M2tsBuilder();
        avcM2ts.AddPatPacket();
        avcM2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null));
        avcM2ts.AddPcrPacket(90_000);
        avcM2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildAvcAudNal(),
                VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080),
                VideoBitstreamBuilder.BuildAvcPpsNal(),
                VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7)),
            pts90k: 90_000);

        var avcPlaylist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO));
        var avcFile = new TSStreamFile(new MemoryFileInfo("SINGLE_AVC.M2TS", avcM2ts.ToArray()));
        avcFile.Scan([avcPlaylist], isFullScan: false);

        var avcClip = Assert.IsType<TSVideoStream>(avcFile.Streams[M2tsBuilder.DefaultVideoPid]);
        var avcPlStream = Assert.IsType<TSVideoStream>(avcPlaylist.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(avcClip.IsInitialized);
        Assert.Equal(1920, avcPlStream.Width);
        var avcDiag = Assert.Single(avcFile.StreamDiagnostics[M2tsBuilder.DefaultVideoPid]);
        Assert.Equal("I", avcDiag.Tag);
        Assert.True(avcDiag.Bytes > 0);

        // Single-frame HEVC M2TS
        var hevcM2ts = new M2tsBuilder();
        hevcM2ts.AddPatPacket();
        hevcM2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
        hevcM2ts.AddPcrPacket(90_000);
        hevcM2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildHevcAudNal(),
                VideoBitstreamBuilder.BuildHevcVpsNal(),
                VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160),
                VideoBitstreamBuilder.BuildHevcPpsNal(),
                VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2)),
            pts90k: 90_000);

        var hevcPlaylist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO));
        var hevcFile = new TSStreamFile(new MemoryFileInfo("SINGLE_HEVC.M2TS", hevcM2ts.ToArray()));
        hevcFile.Scan([hevcPlaylist], isFullScan: false);

        var hevcClip = Assert.IsType<TSVideoStream>(hevcFile.Streams[M2tsBuilder.DefaultVideoPid]);
        var hevcPlStream = Assert.IsType<TSVideoStream>(hevcPlaylist.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(hevcClip.IsInitialized);
        Assert.Equal(3840, hevcPlStream.Width);
        var hevcDiag = Assert.Single(hevcFile.StreamDiagnostics[M2tsBuilder.DefaultVideoPid]);
        Assert.Equal("I", hevcDiag.Tag);
        Assert.True(hevcDiag.Bytes > 0);
    }

    [Fact]
    public void Scan_QuickScanHevcM2tsWithHdr10PlusInThirdAndFourthPackets_DetectsHdr10PlusAndProfileBUpgrade()
    {
        // Reproduces quick-scan early termination: packets 1 and 2 have no HDR10+ SEI,
        // packet 3 carries HDR10+ v1 Profile A, and packet 4 upgrades to HDR10+ v1 Profile B (at byte 4070).
        foreach (var useFixedLengthPes in new[] { false, true })
        {
            var m2ts = new M2tsBuilder();
            m2ts.AddPatPacket();
            m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
            m2ts.AddPcrPacket(90_000);

            var aud = VideoBitstreamBuilder.BuildHevcAudNal();
            var vps = VideoBitstreamBuilder.BuildHevcVpsNal();
            var sps = VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160);
            var pps = VideoBitstreamBuilder.BuildHevcPpsNal();
            var idrSlice = VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2);
            var pSlice = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1);

            var profileASei = VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (4U, VideoBitstreamBuilder.BuildHevcHdr10PlusItuTt35Payload(
                    applicationVersion: 1,
                    targetedSystemDisplayMaxLuminance: 0U,
                    toneMappingFlag: false)));

            var profileBSei = VideoBitstreamBuilder.BuildHevcSeiNal(
                40,
                true,
                (4U, VideoBitstreamBuilder.BuildHevcHdr10PlusItuTt35Payload(
                    applicationVersion: 1,
                    targetedSystemDisplayMaxLuminance: 10_000_000U,
                    toneMappingFlag: true)));

            var au1 = BitWriter.Concat(aud, vps, sps, pps, idrSlice);
            var au2 = BitWriter.Concat(aud, pSlice);
            var au3 = BitWriter.Concat(aud, profileASei, pSlice);
            var au4Prefix = BitWriter.Concat(aud, pSlice);
            var au4 = BitWriter.Concat(au4Prefix, new byte[4070 - au4Prefix.Length], profileBSei, new byte[2500]);

            byte[][] accessUnits = [au1, au2, au3, au4];
            for (var i = 0; i < accessUnits.Length; i++)
            {
                var dts = 90_000UL + (ulong)i * 3_753UL;
                // PES_packet_length counts the 3 optional PES header bytes + 10 PTS/DTS bytes + elementary payload.
                ushort? explicitLen = useFixedLengthPes ? checked((ushort)(13 + accessUnits[i].Length)) : (ushort)0;
                m2ts.AddVideoPes(
                    M2tsBuilder.DefaultVideoPid,
                    accessUnits[i],
                    pts90k: dts + 3_753UL,
                    dts90k: dts,
                    explicitPesPacketLength: explicitLen);
            }

            var playlist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO));
            var streamFile = new TSStreamFile(new MemoryFileInfo("QUICK_HDR10PLUS_PKT3.M2TS", m2ts.ToArray()));
            streamFile.Scan([playlist], isFullScan: false);

            var clipVideo = Assert.IsType<TSVideoStream>(streamFile.Streams[M2tsBuilder.DefaultVideoPid]);
            var playlistVideo = Assert.IsType<TSVideoStream>(playlist.Streams[M2tsBuilder.DefaultVideoPid]);
            Assert.True(clipVideo.IsInitialized);
            Assert.Contains(" / HDR10+ v1 Profile B / ", clipVideo.Description);
            Assert.Contains(" / HDR10+ v1 Profile B / ", playlistVideo.Description);
        }

        // Single-frame fixed-length HEVC M2TS also finalizes IsInitialized cleanly at EOF.
        var singlePayload = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcVpsNal(),
            VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (4U, VideoBitstreamBuilder.BuildHevcHdr10PlusItuTt35Payload())),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));
        var singleFixedM2ts = new M2tsBuilder();
        singleFixedM2ts.AddPatPacket();
        singleFixedM2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
        singleFixedM2ts.AddPcrPacket(90_000);
        singleFixedM2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            singlePayload,
            pts90k: 90_000,
            explicitPesPacketLength: checked((ushort)(8 + singlePayload.Length)));

        var fixedPlaylist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO));
        var fixedFile = new TSStreamFile(new MemoryFileInfo("SINGLE_FIXED_HEVC.M2TS", singleFixedM2ts.ToArray()));
        fixedFile.Scan([fixedPlaylist], isFullScan: false);

        var fixedClip = Assert.IsType<TSVideoStream>(fixedFile.Streams[M2tsBuilder.DefaultVideoPid]);
        var fixedPlVideo = Assert.IsType<TSVideoStream>(fixedPlaylist.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(fixedClip.IsInitialized);
        Assert.Contains(" / HDR10+ v1 Profile B / ", fixedPlVideo.Description);
    }

    [Fact]
    public void Scan_TruncatedFixedLengthFinalPes_IsNotScannedAndDoesNotDuplicatePreviousTag()
    {
        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null));
        m2ts.AddPcrPacket(90_000);

        var sps = VideoBitstreamBuilder.BuildAvcSpsNal();
        var pps = VideoBitstreamBuilder.BuildAvcPpsNal();

        // PES 1: valid unspecified-length I-frame
        m2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildAvcAudNal(),
                sps,
                pps,
                VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7)),
            pts90k: 90_000);

        // PES 2: fixed-length PES declaring 2000 bytes, truncated after ~60 payload bytes at EOF
        var bSlicePayload = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(0, 1, 0, 6));
        m2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            bSlicePayload,
            pts90k: 93_753,
            explicitPesPacketLength: 2000);

        var playlist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO));
        var streamFile = new TSStreamFile(new MemoryFileInfo("TRUNC_FIXED.M2TS", m2ts.ToArray()));
        streamFile.Scan([playlist], isFullScan: true);

        var clipVideo = Assert.IsType<TSVideoStream>(streamFile.Streams[M2tsBuilder.DefaultVideoPid]);
        var context = Assert.IsType<TSCodecAVC.ExtendedDataSet>(clipVideo.ExtendedData);
        Assert.Equal(1, context.PesPacketsScanned);

        var diagnostics = streamFile.StreamDiagnostics[M2tsBuilder.DefaultVideoPid];
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal("I", diagnostics[0].Tag);
        Assert.Null(diagnostics[1].Tag);
    }

    [Fact]
    public void Scan_AbortScanTrue_DoesNotFlushOrEmitEofDiagnostics()
    {
        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null));
        m2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildAvcAudNal(),
                VideoBitstreamBuilder.BuildAvcSpsNal(),
                VideoBitstreamBuilder.BuildAvcPpsNal(),
                VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7)),
            pts90k: 90_000);

        var playlist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO));
        var streamFile = new TSStreamFile(new MemoryFileInfo("ABORT.M2TS", m2ts.ToArray()))
        {
            AbortScan = true
        };

        streamFile.Scan([playlist], isFullScan: true);
        Assert.Empty(streamFile.StreamDiagnostics);
    }

    [Fact]
    public void Scan_PlaylistCodecMismatchOnSamePid_NeverCopiesCrossCodecFieldsOrThrowsInvalidCast()
    {
        // Case A: Playlist (and AngleStreams) declare HEVC on PID 0x1011, while clip has AVC on PID 0x1011.
        var hevcPlaylist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO));
        var hevcAngleStream = new TSVideoStream
        {
            PID = M2tsBuilder.DefaultVideoPid,
            StreamType = TSStreamType.HEVC_VIDEO,
            VideoFormat = TSVideoFormat.VIDEOFORMAT_2160p,
            FrameRate = TSFrameRate.FRAMERATE_24
        };
        hevcPlaylist.AngleStreams.Add(new Dictionary<ushort, TSStream>
        {
            [M2tsBuilder.DefaultVideoPid] = hevcAngleStream
        });

        var avcM2ts = new M2tsBuilder();
        avcM2ts.AddPatPacket();
        avcM2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null));
        avcM2ts.AddPcrPacket(90_000);
        avcM2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildAvcAudNal(),
                VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080),
                VideoBitstreamBuilder.BuildAvcPpsNal(),
                VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7)),
            pts90k: 90_000);

        var avcFile = new TSStreamFile(new MemoryFileInfo("MISMATCH_AVC.M2TS", avcM2ts.ToArray()));
        avcFile.Scan([hevcPlaylist], isFullScan: true);

        var playlistHevc = Assert.IsType<TSVideoStream>(hevcPlaylist.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.Null(playlistHevc.ExtendedData);
        Assert.Equal(0, playlistHevc.Width);
        Assert.Equal(0, hevcAngleStream.Width);
        Assert.Equal(2160, hevcAngleStream.Height);
        var description = Record.Exception(() => _ = playlistHevc.Description);
        Assert.Null(description);

        // Defensive getter check: even if foreign AVC ExtendedData is directly assigned to an HEVC TSVideoStream,
        // Description and CodecName must pattern-match safely without throwing InvalidCastException.
        playlistHevc.VideoFormat = TSVideoFormat.VIDEOFORMAT_2160p;
        playlistHevc.FrameRate = TSFrameRate.FRAMERATE_23_976;
        playlistHevc.AspectRatio = TSAspectRatio.ASPECT_16_9;
        playlistHevc.ExtendedData = ((TSVideoStream)avcFile.Streams[M2tsBuilder.DefaultVideoPid]).ExtendedData;

        var descText = playlistHevc.Description;
        var codecName = playlistHevc.CodecName;
        Assert.Contains("2160p", descText);
        Assert.Equal("MPEG-H HEVC Video", codecName);

        // Case B: Reverse mismatch (AVC playlist stream paired with HEVC clip on PID 0x1011).
        var avcPlaylist = M2tsBuilder.CreatePlaylistForStreams((M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO));
        var hevcM2ts = new M2tsBuilder();
        hevcM2ts.AddPatPacket();
        hevcM2ts.AddPmtPacket((M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null));
        hevcM2ts.AddPcrPacket(90_000);
        hevcM2ts.AddVideoPes(
            M2tsBuilder.DefaultVideoPid,
            BitWriter.Concat(
                VideoBitstreamBuilder.BuildHevcAudNal(),
                VideoBitstreamBuilder.BuildHevcVpsNal(),
                VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160),
                VideoBitstreamBuilder.BuildHevcPpsNal(),
                VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2)),
            pts90k: 90_000);

        var hevcFile = new TSStreamFile(new MemoryFileInfo("MISMATCH_HEVC.M2TS", hevcM2ts.ToArray()));
        hevcFile.Scan([avcPlaylist], isFullScan: true);

        var playlistAvc = Assert.IsType<TSVideoStream>(avcPlaylist.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.Null(playlistAvc.ExtendedData);
        Assert.Equal(0, playlistAvc.Width);
        playlistAvc.ExtendedData = ((TSVideoStream)hevcFile.Streams[M2tsBuilder.DefaultVideoPid]).ExtendedData;
        Assert.Equal("MPEG-4 AVC Video", playlistAvc.CodecName);
        Assert.Null(Record.Exception(() => _ = playlistAvc.Description));
    }
}
