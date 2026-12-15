using System.Buffers.Binary;
using System.Text;
using BDInfo.Tests.Helpers;
using BDInfo.ViewModels;
using BDInfoLib;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

[Collection("BDInfoSettings")]
public sealed class MvcCodecAnd3DContainerRegressionTests
{
    [Fact]
    public void Scan_StereoHighSubsetSpsMultiSliceAndNestedOfmd_ExtractsMetadataAnd3DPlaneDepthRanges()
    {
        var planeOffsets = new Dictionary<int, sbyte[]>
        {
            [0] = [0, 0, 0, 0],            // Defined zero-depth plane (screen plane)
            [1] = [6, 10, 14, 8],          // Pop-out plane (+6..+14 px)
            [4] = [-18, -12, -5, -9],      // Behind-screen plane (-18..-5 px)
            [7] = [-4, 0, 9, 12],          // Mixed behind/pop-out plane (-4..+12 px)
            [15] = [3, 3, 3, 3]            // Constant +3 px plane
        };

        var ofmdPayload = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
            sequenceCount: 32,
            framesInGop: 24,
            frameRateCode: (byte)TSFrameRate.FRAMERATE_23_976,
            pts90k: 54_000_000UL,
            planeOffsets: planeOffsets);

        // Verify exact Blu-ray 3D 10-minute start PTS header encoding (4F 46 4D 44 81 00 86 6F F9 80 A0 18 00 00).
        ReadOnlySpan<byte> expectedOfmdHeader =
        [
            0x4F, 0x46, 0x4D, 0x44, 0x81, 0x00, 0x86, 0x6F,
            0xF9, 0x80, 0xA0, 0x18, 0x00, 0x00
        ];
        Assert.True(ofmdPayload.AsSpan(16, 14).SequenceEqual(expectedOfmdHeader));

        var nestedSei = VideoBitstreamBuilder.BuildMvcScalableNestingPayload(
            operationPointFlag: false,
            allViewComponentsInAu: false,
            viewIds: [1],
            nestedMessages:
            [
                (5U, ofmdPayload),
                (5U, VideoBitstreamBuilder.BuildX264UserDataPayload("mvc-test=1"))
            ]);

        var mvcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(primaryPicType: 1),
            VideoBitstreamBuilder.BuildMvcSubsetSpsNal(spsId: 1, profileIdc: 128, levelIdc: 41, width: 1920, height: 1080),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1, picScalingMatrixPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (37U, nestedSei)),
            // Dependent-view GOP anchor picture uses non_idr_flag = 0, anchor_pic_flag = 1, slice_type = P (5)
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(
                nalRefIdc: 3,
                firstMbInSlice: 0,
                sliceType: 5,
                ppsId: 1,
                nonIdrFlag: false,
                viewId: 1,
                anchorPicFlag: true,
                interViewFlag: true),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(
                nalRefIdc: 3,
                firstMbInSlice: 4080,
                sliceType: 5,
                ppsId: 1,
                nonIdrFlag: false,
                viewId: 1,
                anchorPicFlag: true,
                interViewFlag: true));

        // 1. Quick scan reports deterministic total 3D-Planes count.
        var quickStream = new TSVideoStream
        {
            PID = 0x1012,
            StreamType = TSStreamType.MVC_VIDEO,
            BaseView = false
        };
        string? quickTag = null;
        TSCodecMVC.Scan(quickStream, TestBufferHelper.CreateReadBuffer(mvcAu), ref quickTag, isFullScan: false);

        Assert.True(quickStream.IsInitialized);
        Assert.Equal("P", quickTag);
        Assert.Equal(1920, quickStream.Width);
        Assert.Equal(1080, quickStream.Height);
        Assert.False(quickStream.IsInterlaced);
        Assert.Equal(24000, quickStream.FrameRateEnumerator);
        Assert.Equal(1001, quickStream.FrameRateDenominator);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, quickStream.AspectRatio);
        Assert.Equal("Stereo High Profile 4.1", quickStream.EncodingProfile);
        Assert.Equal(
            "Left Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32",
            quickStream.Description);

        // 2. Full scan also reports active defined plane count and exact per-plane min/max parallax ranges.
        var fullStream = new TSVideoStream
        {
            PID = 0x1012,
            StreamType = TSStreamType.MVC_VIDEO,
            BaseView = false
        };
        string? fullTag = null;
        TSCodecMVC.Scan(fullStream, TestBufferHelper.CreateReadBuffer(mvcAu), ref fullTag, isFullScan: true);

        Assert.Equal("P", fullTag);
        Assert.Equal(
            "Left Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32 (5 active)",
            fullStream.Description);

        var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(fullStream.ExtendedData);
        Assert.Equal(2, ctx.ViewCount);
        Assert.Equal([0, 1], ctx.ViewIds);
        Assert.Equal(1, ctx.ActiveViewId);
        Assert.True(ctx.AnchorFramesSeen);
        Assert.True(ctx.InterViewFramesSeen);
        Assert.True(ctx.IdrViewComponentsSeen);
        Assert.True(ctx.HasMvcScalableNestingSei);
        Assert.True(ctx.HasOffsetMetadata);
        Assert.Equal(32, ctx.OffsetSequenceCount);
        Assert.Equal(5, ctx.DefinedOffsetPlaneCount);
        Assert.Equal(4, ctx.NonZeroOffsetPlaneCount);
        Assert.Equal(54_000_000UL, ctx.OffsetMetadataFirstPts);
        Assert.True(ctx.IsX264);

        Assert.True(ctx.TryGetPlaneDepthRange(0, out var min0, out var max0));
        Assert.Equal((sbyte)0, min0);
        Assert.Equal((sbyte)0, max0);

        Assert.True(ctx.TryGetPlaneDepthRange(1, out var min1, out var max1));
        Assert.Equal((sbyte)6, min1);
        Assert.Equal((sbyte)14, max1);

        Assert.True(ctx.TryGetPlaneDepthRange(4, out var min4, out var max4));
        Assert.Equal((sbyte)(-18), min4);
        Assert.Equal((sbyte)(-5), max4);

        Assert.True(ctx.TryGetPlaneDepthRange(7, out var min7, out var max7));
        Assert.Equal((sbyte)(-4), min7);
        Assert.Equal((sbyte)12, max7);

        // Plane 2 had only 0x80 undefined bytes and must not be marked defined.
        Assert.False(ctx.TryGetPlaneDepthRange(2, out _, out _));
    }

    [Fact]
    public void Scan_MvcVuiExtensionOnlyTimingAndOperationPointNestedPicTiming_DetectsInterlaced25Fps()
    {
        // Base VUI omitted in Subset SPS; timing (50 ticks / 2 = 25 fps), HRD, and pic_struct_present_flag come solely from mvc_vui_parameters_extension().
        var subsetSps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal(
            spsId: 0,
            profileIdc: 118, // Multiview High Profile
            levelIdc: 41,
            width: 1920,
            height: 1080,
            frameMbsOnlyFlag: false,
            includeBaseVui: false,
            includeMvcVui: true,
            mvcVuiTimingInfoPresent: true,
            mvcVuiNumUnitsInTick: 1,
            mvcVuiTimeScale: 50,
            includeMvcVuiNalHrd: true,
            mvcVuiPicStructPresent: true);

        var pps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 0, spsId: 0);
        var nestedPicTiming = VideoBitstreamBuilder.BuildMvcScalableNestingPayload(
            operationPointFlag: true,
            viewIds: [0, 1],
            opTemporalId: 0,
            nestedMessages:
            [
                (0U, [0x80]), // buffering_period referencing sps_id = 0 (ue(0) = '1', padded)
                (1U, VideoBitstreamBuilder.BuildAvcPicTimingPayload(picStruct: 3, cpbDpbDelaysPresent: true))
            ]);

        var au = BitWriter.Concat(
            VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(primaryPicType: null),
            subsetSps,
            pps,
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (37U, nestedPicTiming)),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(
                nalRefIdc: 3,
                firstMbInSlice: 0,
                sliceType: 7,
                ppsId: 0,
                fieldPicFlag: true));

        var stream = new TSVideoStream { PID = 0x1012, StreamType = TSStreamType.MVC_VIDEO };
        string? tag = null;
        TSCodecMVC.Scan(stream, TestBufferHelper.CreateReadBuffer(au), ref tag, isFullScan: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal("I", tag);
        Assert.Equal(1920, stream.Width);
        Assert.Equal(1080, stream.Height);
        Assert.True(stream.IsInterlaced);
        Assert.Equal(25, stream.FrameRateEnumerator);
        Assert.Equal(1, stream.FrameRateDenominator);
        Assert.Equal("Multiview High Profile 4.1", stream.EncodingProfile);

        var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Equal((byte)3, ctx.PicStruct);
        Assert.True(ctx.FieldPicturesSeen);
    }

    [Fact]
    public void Scan_TruncatedSubsetSpsSvcExtensionAndTruncatedOfmd_AreRejectedCleanly()
    {
        var validSubsetSps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal(spsId: 1, profileIdc: 128, levelIdc: 41);
        var truncatedSubsetSps = validSubsetSps[..16];
        var svcSubsetSps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal(spsId: 2, profileIdc: 86, levelIdc: 41);
        var pps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1);
        var svcSlice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(
            nalRefIdc: 3,
            firstMbInSlice: 0,
            sliceType: 7,
            ppsId: 1,
            svcExtensionFlag: true);

        var fullOfmd = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(sequenceCount: 16, framesInGop: 24);
        var truncatedOfmd = fullOfmd[..(16 + 14 + 40)]; // Declares 16*24 = 384 matrix bytes, truncated to 40 bytes

        var stream = new TSVideoStream { PID = 0x1012, StreamType = TSStreamType.MVC_VIDEO };
        string? tag = null;
        TSCodecMVC.Scan(
            stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(
                truncatedSubsetSps,
                svcSubsetSps,
                pps,
                VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, truncatedOfmd)),
                svcSlice)),
            ref tag,
            isFullScan: true);

        Assert.False(stream.IsInitialized);
        Assert.Null(tag);
        var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Null(ctx.SubsetSeqParameterSets[1]);
        Assert.Null(ctx.SubsetSeqParameterSets[2]);
        Assert.False(ctx.HasOffsetMetadata);

        // Feeding the complete valid Subset SPS + MVC slice + OFMD afterwards initializes cleanly.
        var validMvcSlice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, firstMbInSlice: 0, sliceType: 5, ppsId: 1);
        TSCodecMVC.Scan(
            stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(
                validSubsetSps,
                VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, fullOfmd)),
                validMvcSlice)),
            ref tag,
            isFullScan: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal("P", tag);
        Assert.True(ctx.HasOffsetMetadata);
        Assert.Equal(16, ctx.OffsetSequenceCount);
    }

    [Fact]
    public void Scan_Full3DBdmvDiscWithSsifStnTableSsSubPathExtensionAndProgramInfoSs_PopulatesEyesAnd3DPlanes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "BDInfo_3D_MVC_" + Guid.NewGuid().ToString("N"));
        var prevEnableSsif = BDInfoLibSettings.EnableSSIF;
        var prevFilterShort = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;

            CreateSynthetic3DBdmvFolder(tempRoot, mvcBaseViewR: false);

            using var bdrom = new BDROM(tempRoot);
            bdrom.Scan();

            Assert.True(bdrom.Is3D);
            var playlist = bdrom.PlaylistFiles["00000.MPLS"];
            Assert.True(playlist.IsInitialized);
            Assert.True(playlist.Has3DExtension);
            Assert.True(playlist.FixedOffsetDuringPopUp);
            Assert.False(playlist.MVCBaseViewR);
            Assert.Equal(32, playlist.MvcOffsetSequenceCount);

            // Verify SubPath_entries_extension (ID1=2, ID2=2, SubPath_type=8 -> 00002.M2TS)
            var subPath = Assert.Single(playlist.SubPathExtensions);
            Assert.Equal((byte)8, subPath.SubPathType);
            var subPlayItem = Assert.Single(subPath.SubPlayItems);
            Assert.Equal("00002.M2TS", subPlayItem.ClipName);
            Assert.Equal("00002.CLPI", subPlayItem.ClipInfoName);

            // Verify base00001.CLPI ProgramInfo_SS (ID1=2, ID2=5) and dep 00002.CLPI MVC_VIDEO (0x20)
            var baseClpi = bdrom.StreamClipFiles["00001.CLPI"];
            Assert.Contains((ushort)0x1012, baseClpi.DependentStreams.Keys);
            var depClpi = bdrom.StreamClipFiles["00002.CLPI"];
            var depClpiMvc = Assert.IsType<TSVideoStream>(depClpi.Streams[0x1012]);
            Assert.Equal(TSStreamType.MVC_VIDEO, depClpiMvc.StreamType);
            Assert.Equal(TSVideoFormat.VIDEOFORMAT_1080p, depClpiMvc.VideoFormat);

            // Verify Playlist video streams (Left Eye AVC base + Right Eye MVC dependent when MVCBaseViewR == false)
            Assert.Equal(2, playlist.VideoStreams.Count);
            var avcStream = playlist.VideoStreams[0];
            var mvcStream = playlist.VideoStreams[1];
            Assert.Equal(TSStreamType.AVC_VIDEO, avcStream.StreamType);
            Assert.Equal(TSStreamType.MVC_VIDEO, mvcStream.StreamType);
            Assert.False(avcStream.IsHidden);
            Assert.False(mvcStream.IsHidden);
            Assert.Equal(
                "Left Eye / 1080p / 23.976 fps / 16:9 / High Profile 4.1",
                avcStream.Description);
            Assert.Equal(
                "Right Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32",
                mvcStream.Description);

            // Verify PG & IG 3D-Plane assignments from STN_table_SS (ID1=2, ID2=1)
            var pgEng = Assert.IsType<TSGraphicsStream>(playlist.Streams[0x1200]);
            var pgDeu = Assert.IsType<TSGraphicsStream>(playlist.Streams[0x1201]);
            var pgFra = Assert.IsType<TSGraphicsStream>(playlist.Streams[0x1202]);
            var igMenu = Assert.IsType<TSGraphicsStream>(playlist.Streams[0x1400]);

            Assert.Equal(1, pgEng.OffsetSequenceId);
            Assert.Equal("3D-Plane: 1", pgEng.Description);
            Assert.Equal(4, pgDeu.OffsetSequenceId);
            Assert.Equal("3D-Plane: 4", pgDeu.Description);
            Assert.Equal(-1, pgFra.OffsetSequenceId);
            Assert.Equal(string.Empty, pgFra.Description);
            Assert.Equal(0, igMenu.OffsetSequenceId);
            Assert.Equal("3D-Plane: 0", igMenu.Description);

            // Run full bitrate/frame diagnostics scan on the interleaved SSIF-backed clip
            playlist.ClearBitrates();
            var mainStreamFile = bdrom.StreamFiles["00001.M2TS"];
            Assert.NotNull(mainStreamFile.InterleavedFile);
            mainStreamFile.Scan([playlist], isFullScan: true);

            Assert.Equal(
                "Right Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32 (3 active)",
                mvcStream.Description);

            var avcDiagnostics = mainStreamFile.StreamDiagnostics[0x1011];
            var mvcDiagnostics = mainStreamFile.StreamDiagnostics[0x1012];
            Assert.Equal("IPBBPBPB", string.Concat(avcDiagnostics.Select(static d => d.Tag)));
            Assert.Equal("PPBBPBPB", string.Concat(mvcDiagnostics.Select(static d => d.Tag)));
            Assert.True(mvcStream.BitRate > 0);

            // Verify SVG chart generation for the MVC dependent stream (frame size, frame-type count, frame-type size)
            for (var chartKind = 0; chartKind < 6; chartKind++)
            {
                var chartVm = new ChartWindowViewModel(chartKind, playlist, 0x1012, angleIndex: 0);
                var svg = chartVm.ExportToSvgString(800, 480);
                Assert.Contains("<svg", svg);
            }
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = prevEnableSsif;
            BDInfoLibSettings.FilterShortPlaylists = prevFilterShort;
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void Scan_3DBdmvWithBaseViewRightAndDisableSsifToggle_ReportsSwappedEyesAndClean2DFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "BDInfo_3D_RBase_" + Guid.NewGuid().ToString("N"));
        var prevEnableSsif = BDInfoLibSettings.EnableSSIF;
        var prevFilterShort = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(tempRoot, mvcBaseViewR: true);

            // 1. With EnableSSIF = true and MVCBaseViewR = true: AVC is Right Eye, MVC is Left Eye.
            BDInfoLibSettings.EnableSSIF = true;
            using (var mainVm = new MainWindowViewModel())
            {
                mainVm.LoadFolder(tempRoot);
                var shortReport = mainVm.CreateReportViewModel().ReportText;
                Assert.Contains("MPEG-4 AVC Video", shortReport);
                Assert.Contains("Right Eye / 1080p / 23.976 fps / 16:9 / High Profile 4.1", shortReport);
                Assert.Contains("MPEG-4 MVC Video", shortReport);
                Assert.Contains("Left Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32", shortReport);
                Assert.Contains("3D-Plane: 1", shortReport);
                Assert.Contains("3D-Plane: 4", shortReport);

                mainVm.RunFullScan();
                var fullReport = mainVm.CreateReportViewModel().ReportText;
                Assert.Contains("Left Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32 (3 active)", fullReport);
            }

            // 2. With EnableSSIF = false: 2D base M2TS scan does not expose a dead 0-kbps MVC stream.
            BDInfoLibSettings.EnableSSIF = false;
            using (var bdrom2D = new BDROM(tempRoot))
            {
                bdrom2D.Scan();
                var pl2D = bdrom2D.PlaylistFiles["00000.MPLS"];
                var onlyVideo = Assert.Single(pl2D.VideoStreams);
                Assert.Equal(TSStreamType.AVC_VIDEO, onlyVideo.StreamType);
            }
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = prevEnableSsif;
            BDInfoLibSettings.FilterShortPlaylists = prevFilterShort;
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(0x40)] // Zero alignment bits in mvc_scalable_nesting.
    [InlineData(0x60)] // Compatibility case from the NTM-3D Big Buck Bunny subtitle demo.
    public void MvcReview_NestedOfmdForAllViews_ReportsDepth(byte nestingHeader)
    {
        // One sequence, two frames. Keep the UUID and payload independent of the production parser.
        var userData = Convert.FromHexString(
            "17EE8C60F84D11D98CD60800200C9A66" +
            "4F464D448100866FF98081028000" +
            "8507");
        byte[] nested = [nestingHeader, 5, (byte)userData.Length, .. userData];
        var sei = VideoBitstreamBuilder.BuildAvcSeiNal(true, (37U, nested));
        var stream = NewMvcVideo();
        var context = ScanMvcPacket(stream, sei);

        Assert.Equal(1, context.OffsetMetadataBlockCount);
        Assert.True(context.TryGetPlaneDepthRange(0, out var min, out var max));
        Assert.Equal((sbyte)-5, min);
        Assert.Equal((sbyte)7, max);
    }

    [Fact]
    public void MvcReview_DependentM2tsWithoutSsif_IsIncludedWhen3DIsEnabled()
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcReview_");
        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            File.Delete(Path.Combine(root.FullName, "BDMV", "STREAM", "SSIF", "00001.ssif"));
            using var disc = new BDROM(root.FullName);
            disc.Scan();

            var playlist = disc.PlaylistFiles["00000.MPLS"];
            Assert.True(playlist.Has3DExtension);
            Assert.Contains((ushort)0x1012, playlist.DependentPlaylistStreams.Keys);
            var mvc = Assert.Single(playlist.VideoStreams, s => s.StreamType == TSStreamType.MVC_VIDEO);
            Assert.Equal((ushort)0x1012, mvc.PID);
            Assert.Equal("Stereo High Profile 4.1", mvc.EncodingProfile);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(10, 20)]
    [InlineData(20, 10)]
    public void MvcReview_MixedPlaylist_MvcSurvivesEitherReferenceClip(int monoLength, int stereoLength)
    {
        var mono = new TSStreamFile(new MemoryFileInfo("00003.M2TS", []));
        var stereo = new TSStreamFile(new MemoryFileInfo("00001.M2TS", []))
        {
            InterleavedFile = new TSInterleavedFile(new MemoryFileInfo("00001.SSIF", []))
        };
        var avc = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var mvc = NewMvcVideo();
        mono.Streams.Add(avc.PID, avc);
        stereo.Streams.Add(avc.PID, avc.Clone());
        stereo.Streams.Add(mvc.PID, mvc);
        var monoInfo = new TSStreamClipFile(new MemoryFileInfo("00003.CLPI", []));
        var stereoInfo = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", []));
        monoInfo.Streams.Add(avc.PID, avc.Clone());
        stereoInfo.Streams.Add(avc.PID, avc.Clone());
        stereoInfo.DependentStreams.Add(mvc.PID, mvc.Clone());

        // Supply the state after both clips were scanned and before playlist initialization.
        var playlist = new TSPlaylistFile(null!, new MemoryFileInfo("00000.MPLS", []))
        {
            Has3DExtension = true,
            StreamClips =
            [
                new TSStreamClip(mono, monoInfo) { Length = monoLength, TimeOut = monoLength },
                new TSStreamClip(stereo, stereoInfo) { Length = stereoLength, TimeOut = stereoLength }
            ]
        };
        playlist.PlaylistStreams.Add(avc.PID, avc.Clone());
        playlist.DependentPlaylistStreams.Add(mvc.PID, mvc.Clone());

        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            playlist.Initialize();
            Assert.Contains(playlist.VideoStreams, s => s.StreamType == TSStreamType.MVC_VIDEO);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
        }
    }

    [Fact]
    public void MvcReview_TruncatedProgramInfoSs_PreservesBaseStreams()
    {
        var data = BuildBase3DClpiWithProgramInfoSs();
        var extension = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(24));
        var entryOffset = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(extension + 16));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(extension + entryOffset), 1);
        var clpi = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", data));

        clpi.Scan();

        Assert.Contains((ushort)0x1011, clpi.Streams.Keys);
        Assert.Empty(clpi.DependentStreams);
    }

    [Fact]
    public void MvcReview_SameSpsIdAndOperationCount_UpdatesMvcVuiTiming()
    {
        var stream = NewMvcVideo();
        var pps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1);
        var slice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5, nonIdrFlag: false, anchorPicFlag: true);
        foreach (var rate in new uint[] { 24, 25 })
        {
            var sps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal(
                spsId: 1, includeBaseVui: false, mvcVuiNumUnitsInTick: 1, mvcVuiTimeScale: rate * 2);
            ScanMvcPacket(stream, BitWriter.Concat(sps, pps, slice));
            Assert.Equal((int)rate * stream.FrameRateDenominator, stream.FrameRateEnumerator);
            Assert.True(stream.FrameRateDenominator > 0);
        }
    }

    [Fact]
    public void MvcReview_SharedClip_DoesNotLeakPlaneStatisticsBetweenPlaylists()
    {
        var common = NewMvcVideo();
        var extra = NewMvcVideo();
        var firstPlaylist = NewMvcVideo();
        var secondPlaylist = NewMvcVideo();
        var sps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal();
        var pps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1);
        var slice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5);
        byte[] PacketWithPlane(int plane)
        {
            var offsets = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
                sequenceCount: 2, framesInGop: 1, planeOffsets: new Dictionary<int, sbyte[]> { [plane] = [5] });
            return BitWriter.Concat(sps, pps, VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, offsets)), slice);
        }

        ScanMvcPacket(common, PacketWithPlane(0));
        ScanMvcPacket(extra, PacketWithPlane(1));
        TSCodecMVC.SyncToPlaylistStream(common, firstPlaylist);
        TSCodecMVC.SyncToPlaylistStream(common, secondPlaylist);
        TSCodecMVC.SyncToPlaylistStream(extra, secondPlaylist);

        Assert.Equal(2, Assert.IsType<TSCodecMVC.ExtendedDataSet>(secondPlaylist.ExtendedData).DefinedOffsetPlaneCount);
        Assert.Equal(1, Assert.IsType<TSCodecMVC.ExtendedDataSet>(firstPlaylist.ExtendedData).DefinedOffsetPlaneCount);
        Assert.Equal(1, Assert.IsType<TSCodecMVC.ExtendedDataSet>(common.ExtendedData).DefinedOffsetPlaneCount);
    }

    [Fact]
    public void MvcReview_IndependentRawHexStereoHighAccessUnit_ParsesDimensionsTimingAndAnchorSlice()
    {
        // Hand-assembled Annex B MVC dependent access unit (zero calls to VideoBitstreamBuilder):
        //   NAL 24 Dependent Unit Delimiter (primary_pic_type = 1)
        //   NAL 15 Subset SPS (Stereo High Profile 128, Level 4.1, sps_id = 1, 1920x1080p, 16:9 SAR 1:1,
        //          2 views [0, 1], mvc_vui_parameters_extension 48000 / (2 * 1001) = 23.976 fps with 00 00 03 EPB)
        //   NAL 8  PPS (pps_id = 1, sps_id = 1, CABAC)
        //   NAL 6  SEI mvc_scalable_nesting (0x60 NTM-3D alignment) + OFMD (2 planes, 2 frames: plane 0=[-4,+6], plane 1=[0x80,0x80])
        //   NAL 20 Coded Slice Extension (non_idr=0, view_id=1, anchor=1, inter_view=1, first_mb=0, slice_type=5 P, pps_id=1)
        var rawAu = Convert.FromHexString(
            "000000011830" +
            "000000016F8000294B3B01E0089F970100AA5AE5314B1500000303E90000BB8084" +
            "00000001684AE3C8" +
            "0000000106252560052217EE8C60F84D11D98CD60800200C9A664F464D448100866FF980820200008406808080" +
            "0000000174000047990040");

        var stream = NewMvcVideo();
        string? tag = null;
        TSCodecMVC.Scan(stream, TestBufferHelper.CreateReadBuffer(rawAu), ref tag, isFullScan: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal("P", tag);
        Assert.Equal(1920, stream.Width);
        Assert.Equal(1080, stream.Height);
        Assert.False(stream.IsInterlaced);
        Assert.Equal(24000, stream.FrameRateEnumerator);
        Assert.Equal(1001, stream.FrameRateDenominator);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, stream.AspectRatio);
        Assert.Equal("Stereo High Profile 4.1", stream.EncodingProfile);
        Assert.Equal("1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 2 (1 active)", stream.Description);

        var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Equal([0, 1], ctx.ViewIds);
        Assert.Equal(1, ctx.ActiveViewId);
        Assert.True(ctx.AnchorFramesSeen);
        Assert.True(ctx.InterViewFramesSeen);
        Assert.True(ctx.IdrViewComponentsSeen);
        Assert.True(ctx.TryGetPlaneDepthRange(0, out var min0, out var max0));
        Assert.Equal((sbyte)-4, min0);
        Assert.Equal((sbyte)6, max0);
        Assert.False(ctx.TryGetPlaneDepthRange(1, out _, out _));
    }

    [Fact]
    public void MvcReview_OutOfMuxDependentM2tsWithoutSsif_FullScanPopulatesMvcBitratePlanesAndCharts()
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcOutOfMux_");
        var prevEnableSsif = BDInfoLibSettings.EnableSSIF;
        var prevFilterShort = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            File.Delete(Path.Combine(root.FullName, "BDMV", "STREAM", "SSIF", "00001.ssif"));

            using var mainVm = new MainWindowViewModel();
            mainVm.LoadFolder(root.FullName);
            mainVm.SelectAllPlaylists();
            mainVm.RunFullScan();

            var fullReport = mainVm.CreateReportViewModel().ReportText;
            Assert.Contains("Left Eye / 1080p / 23.976 fps / 16:9 / High Profile 4.1", fullReport);
            Assert.Contains("Right Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32 (3 active)", fullReport);

            var playlist = Assert.Single(mainVm.GetReportPlaylists());
            Assert.Equal(8.0, playlist.TotalLength, precision: 3);
            var mvc = Assert.Single(playlist.VideoStreams, s => s.StreamType == TSStreamType.MVC_VIDEO);
            Assert.True(mvc.BitRate > 0);
            Assert.True(playlist.TotalSize > playlist.StreamClips[0].PacketSize);

            for (var chartKind = 0; chartKind < 6; chartKind++)
            {
                var chartVm = new ChartWindowViewModel(chartKind, playlist, mvc.PID, angleIndex: 0);
                Assert.Contains("<svg", chartVm.ExportToSvgString(800, 480));
            }
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = prevEnableSsif;
            BDInfoLibSettings.FilterShortPlaylists = prevFilterShort;
            root.Delete(recursive: true);
        }
    }

    private static TSVideoStream NewMvcVideo() => new() { PID = 0x1012, StreamType = TSStreamType.MVC_VIDEO };

    private static TSCodecMVC.ExtendedDataSet ScanMvcPacket(TSVideoStream stream, byte[] payload)
    {
        string? tag = null;
        TSCodecMVC.Scan(stream, TestBufferHelper.CreateReadBuffer(payload), ref tag, isFullScan: true);
        return Assert.IsType<TSCodecMVC.ExtendedDataSet>(stream.ExtendedData);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void MvcRecheck_FullScan_CountsAllFramesPresentedInsideDependentClip(int decodeLead)
    {
        const ushort pid = 0x1012;
        const ulong start = 180_000;
        const ulong frameTicks = 3_750;
        int[] displayOrder = [0, 2, 1, 4, 3, 6, 5, 7];
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));
        ulong expected = 0;
        for (var i = 0; i < displayOrder.Length; i++)
        {
            var au = BitWriter.Concat(
                VideoBitstreamBuilder.BuildMvcSubsetSpsNal(numUnitsInTick: 1, timeScale: 48,
                    mvcVuiNumUnitsInTick: 1, mvcVuiTimeScale: 48),
                VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
                VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, displayOrder[i] < i ? 6U : 5U),
                BitWriter.WrapAvcNal(0, 12, Enumerable.Repeat((byte)0xff, 200 + i).ToArray()));
            expected += (ulong)au.Length;
            builder.AddVideoPes(pid, au,
                pts90k: start + (ulong)displayOrder[i] * frameTicks,
                dts90k: start + (ulong)i * frameTicks - (ulong)decodeLead * frameTicks,
                explicitPesPacketLength: 0);
        }

        var file = new TSStreamFile(new MemoryFileInfo("00002.M2TS", builder.ToArray()));
        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        var duration = displayOrder.Length * (double)frameTicks / 90_000;
        var main = new TSStreamClip(null!, null!)
        {
            Name = "00001.M2TS", TimeIn = 2, TimeOut = 2 + duration, Length = duration
        };
        var dep = new TSStreamClip(file, null!)
        {
            TimeIn = main.TimeIn, TimeOut = main.TimeOut, Length = main.Length,
            IsDependentViewClip = true, PairedMainClip = main
        };
        main.DependentStreamClip = dep;
        playlist.StreamClips.Add(main);
        playlist.DependentStreamClips.Add(dep);

        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            file.Scan([playlist], true);
            Assert.Equal(displayOrder.Length, file.StreamDiagnostics[pid].Count);
            Assert.Equal(expected, (ulong)file.StreamDiagnostics[pid].Sum(d => (long)d.Bytes));
            Assert.Equal(expected, playlist.Streams[pid].PayloadBytes);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void MvcRecheck_FrameSizeChart_UsesDependentTimeOrigin(int shiftSeconds)
    {
        WithSeparateMvcScan((_, playlist) =>
        {
            var dep = Assert.Single(playlist.GetActiveDependentStreamClips());
            // Translate the dependent clock and diagnostics together. The presentation stays at the same position.
            dep.TimeIn += shiftSeconds;
            dep.TimeOut += shiftSeconds;
            foreach (var sample in dep.StreamFile.StreamDiagnostics[0x1012])
                sample.Marker += shiftSeconds;

            var chart = new ChartWindowViewModel(3, playlist, 0x1012, angleIndex: 0);
            var series = Assert.IsAssignableFrom<OxyPlot.Series.ItemsSeries>(chart.PlotViewModel.Series[0]);
            var points = series.ItemsSource.Cast<BDInfo.DataTypes.PlotMeasurement>();
            Assert.Contains(points, p => p.Maximum > 0 && p.Time >= 0 && p.Time < playlist.TotalLength);
        });
    }

    [Fact]
    public void MvcRecheck_FilesSection_ListsBothScannedFiles()
    {
        WithSeparateMvcScan((vm, _) =>
        {
            var report = vm.CreateReportViewModel().ReportText.ReplaceLineEndings("\n");
            var files = report.Split("\nFILES:\n")[1].Split("\nCHAPTERS:\n")[0];
            Assert.Contains("00001.M2TS", files);
            Assert.Contains("00002.M2TS", files);

            vm.SelectedPlaylist = vm.PlaylistFiles[0];
            Assert.Contains(vm.StreamFiles, f => f.ClipName == "00001.M2TS" && f.TotalSize > 0);
            Assert.Contains(vm.StreamFiles, f => f.ClipName == "00002.M2TS" && f.TotalSize > 0);
        });
    }

    private static void WithSeparateMvcScan(Action<MainWindowViewModel, TSPlaylistFile> verify)
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcRecheck_");
        var prevEnableSsif = BDInfoLibSettings.EnableSSIF;
        var prevFilterShort = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            File.Delete(Path.Combine(root.FullName, "BDMV", "STREAM", "SSIF", "00001.ssif"));
            using var vm = new MainWindowViewModel();
            vm.LoadFolder(root.FullName);
            vm.SelectAllPlaylists();
            vm.RunFullScan();
            verify(vm, Assert.Single(vm.GetReportPlaylists()));
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = prevEnableSsif;
            BDInfoLibSettings.FilterShortPlaylists = prevFilterShort;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(4500)]
    public void MvcRecheck_QuickScan_CountsEachOfmdBlockOnce(int fillerSize)
    {
        var stream = NewMvcVideo();
        var ofmd = VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U,
            VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(sequenceCount: 1, framesInGop: 1)));
        var slice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5);
        var first = BitWriter.Concat(VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1), ofmd, slice);
        var next = BitWriter.Concat(ofmd,
            BitWriter.WrapAvcNal(0, 12, Enumerable.Repeat((byte)0xff, fillerSize).ToArray()), slice);

        string? tag = null;
        TSCodecMVC.Scan(stream, TestBufferHelper.CreateReadBuffer(first), ref tag, isFullScan: false);
        tag = null;
        TSCodecMVC.Scan(stream, TestBufferHelper.CreateReadBuffer(next), ref tag, isFullScan: false);
        var context = Assert.IsType<TSCodecMVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Equal(2, context.OffsetMetadataBlockCount);
    }

    [Fact]
    public void MvcRecheck_SubPlayItemSyncStartPtsAndIdempotentOfmdSync_AlignsOffsetAndSkipsDirty()
    {
        // 1. Verify MPLS 28-byte SubPlayItem sync_start_PTS_of_PlayItem shifts dependent RelativeTimeIn
        var mplsBytes = Build3DMplsWithStnSsAndSubPathExt(mvcBaseViewR: false, syncStartTicksOverride: 5 * 45_000);
        var baseClpi = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", BuildBase3DClpiWithProgramInfoSs()));
        var depClpi = new TSStreamClipFile(new MemoryFileInfo("00002.CLPI", BuildDependentMvcClpi()));
        baseClpi.Scan();
        depClpi.Scan();

        var streamFiles = new Dictionary<string, TSStreamFile>
        {
            ["00001.M2TS"] = new(new MemoryFileInfo("00001.M2TS", [])),
            ["00002.M2TS"] = new(new MemoryFileInfo("00002.M2TS", []))
        };
        var clipFiles = new Dictionary<string, TSStreamClipFile>
        {
            ["00001.CLPI"] = baseClpi,
            ["00002.CLPI"] = depClpi
        };

        var playlist = new TSPlaylistFile(null!, new MemoryFileInfo("00000.MPLS", mplsBytes));
        playlist.Scan(streamFiles, clipFiles);

        var spi = Assert.Single(Assert.Single(playlist.SubPathExtensions).SubPlayItems);
        Assert.Equal(5.0, spi.SyncStartTime, precision: 3);
        var depClip = Assert.Single(playlist.DependentStreamClips);
        Assert.Equal(3.0, depClip.RelativeTimeIn, precision: 3);

        // 2. Verify AbsorbOffsetMetadataFrom leaves MetadataDirty false when syncing unchanged OFMD metadata
        var src = NewMvcVideo();
        var dst = NewMvcVideo();
        var ofmdPayload = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
            sequenceCount: 4,
            framesInGop: 2,
            planeOffsets: new Dictionary<int, sbyte[]> { [1] = [-3, 5] });
        var au = BitWriter.Concat(
            VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, ofmdPayload)),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5));

        var srcCtx = ScanMvcPacket(src, au);
        TSCodecMVC.SyncToPlaylistStream(src, dst);
        var dstCtx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(dst.ExtendedData);
        Assert.False(dstCtx.MetadataDirty);

        dstCtx.AbsorbOffsetMetadataFrom(srcCtx);
        Assert.False(dstCtx.MetadataDirty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MvcIntervals_AdjacentClips_CountEachPayloadOnce(bool split)
    {
        var (playlist, file) = ScanMvcIntervals(frameCount: 8, split ? 4 : 8);
        var frames = file.StreamDiagnostics[0x1012];
        Assert.Equal(8, frames.Count);
        Assert.Equal((ulong)frames.Sum(f => (long)f.Bytes), playlist.Streams[0x1012].PayloadBytes);
        Assert.All(playlist.DependentStreamClips,
            clip => Assert.Equal(clip.Length, clip.PacketSeconds, precision: 6));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void MvcIntervals_Duration_DoesNotIncludeInitialClockOffset(int frameCount)
    {
        var (playlist, file) = ScanMvcIntervals(frameCount, frameCount);
        var clip = Assert.Single(playlist.DependentStreamClips);
        Assert.Equal(frameCount, file.StreamDiagnostics[0x1012].Count);
        Assert.Equal(frameCount / 24.0, clip.PacketSeconds, precision: 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MvcIntervals_TrimmedPlaylist_DepthRangeIncludesOnlySelectedPictures(bool trim)
    {
        var (playlist, file) = ScanMvcIntervals(frameCount: 8, trim ? 4 : 8, stopAtCut: trim);
        var source = Assert.IsType<TSVideoStream>(file.Streams[0x1012]);
        var fileStats = Assert.IsType<TSCodecMVC.ExtendedDataSet>(source.ExtendedData);
        Assert.True(fileStats.TryGetPlaneDepthRange(0, out _, out var fileMax));
        Assert.Equal(8, fileMax);
        var target = Assert.IsType<TSVideoStream>(playlist.Streams[0x1012]);
        var selected = Assert.IsType<TSCodecMVC.ExtendedDataSet>(target.ExtendedData);
        Assert.True(selected.TryGetPlaneDepthRange(0, out var min, out var max));
        Assert.Equal(1, min);
        Assert.Equal(trim ? 4 : 8, max);
    }

    [Fact]
    public void MvcIntervals_MultiFrameGopOfmdTrimmedAt30Frames_ClipsMidGopPlaneDepthRange()
    {
        // Reproduces Big Buck Bunny 3D mid-GOP 30-frame trim (23.976 fps):
        // GOP 1 (24 frames, f=0..23) has plane 11 = +1..+24; GOP 2 (24 frames, f=24..47) has +25..+30 then +127.
        const ushort pid = 0x1012;
        const ulong startPts = 54_000_000;
        var gop1Offsets = Enumerable.Range(1, 24).Select(static v => (sbyte)v).ToArray();
        var gop2Offsets = Enumerable.Range(25, 6).Select(static v => (sbyte)v)
            .Concat(Enumerable.Repeat(sbyte.MaxValue, 18)).ToArray();

        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));

        for (var gop = 0; gop < 2; gop++)
        {
            var gopPts = startPts + (ulong)gop * 24UL * 3_754UL;
            var ofmd = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
                sequenceCount: 12,
                framesInGop: 24,
                frameRateCode: (byte)TSFrameRate.FRAMERATE_23_976,
                pts90k: gopPts,
                planeOffsets: new Dictionary<int, sbyte[]> { [11] = gop == 0 ? gop1Offsets : gop2Offsets });
            var au = BitWriter.Concat(
                VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
                VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
                VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, ofmd)),
                VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5, frameNum: (uint)gop));
            builder.AddVideoPes(pid, au, pts90k: gopPts, dts90k: gopPts - 3_754UL, explicitPesPacketLength: 0);
        }

        var file = new TSStreamFile(new MemoryFileInfo("00002.M2TS", builder.ToArray()));
        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        const double timeIn = 600.0;
        const double trimDuration = 30.0 * 1001.0 / 24000.0; // 1.25125 s (30 frames at 23.976 fps)
        var main = new TSStreamClip(null!, null!)
        {
            Name = "00001.M2TS", TimeIn = timeIn, TimeOut = timeIn + trimDuration, Length = trimDuration
        };
        var dep = new TSStreamClip(file, null!)
        {
            TimeIn = timeIn, TimeOut = timeIn + trimDuration, Length = trimDuration,
            IsDependentViewClip = true, PairedMainClip = main
        };
        main.DependentStreamClip = dep;
        playlist.StreamClips.Add(main);
        playlist.DependentStreamClips.Add(dep);

        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            file.Scan([playlist], isFullScan: true);

            var fileCtx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(((TSVideoStream)file.Streams[pid]).ExtendedData);
            Assert.True(fileCtx.TryGetPlaneDepthRange(11, out var fileMin, out var fileMax));
            Assert.Equal((sbyte)1, fileMin);
            Assert.Equal(sbyte.MaxValue, fileMax);

            var plCtx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(((TSVideoStream)playlist.Streams[pid]).ExtendedData);
            Assert.True(plCtx.TryGetPlaneDepthRange(11, out var plMin, out var plMax));
            Assert.Equal((sbyte)1, plMin);
            Assert.Equal((sbyte)30, plMax);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
        }
    }

    private static (TSPlaylistFile Playlist, TSStreamFile File) ScanMvcIntervals(
        int frameCount, int cut, bool stopAtCut = false)
    {
        const ushort pid = 0x1012;
        const ulong start = 54_000_000;
        const ulong ticks = 3_750;
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));
        for (var i = 0; i < frameCount; i++)
        {
            var pts = start + (ulong)i * ticks;
            var metadata = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
                sequenceCount: 1, framesInGop: 1, frameRateCode: (byte)TSFrameRate.FRAMERATE_24,
                pts90k: pts, planeOffsets: new Dictionary<int, sbyte[]> { [0] = [(sbyte)(i + 1)] });
            var au = BitWriter.Concat(
                VideoBitstreamBuilder.BuildMvcSubsetSpsNal(numUnitsInTick: 1, timeScale: 48,
                    mvcVuiNumUnitsInTick: 1, mvcVuiTimeScale: 48),
                VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
                VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, metadata)),
                VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5, frameNum: (uint)i));
            builder.AddVideoPes(pid, au, pts90k: pts, dts90k: pts - ticks, explicitPesPacketLength: 0);
        }

        var file = new TSStreamFile(new MemoryFileInfo("00002.M2TS", builder.ToArray()));
        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        void AddInterval(int first, int end)
        {
            var main = new TSStreamClip(null!, null!)
            {
                Name = "00001.M2TS", TimeIn = 600 + first / 24.0, TimeOut = 600 + end / 24.0,
                Length = (end - first) / 24.0, RelativeTimeIn = first / 24.0, RelativeTimeOut = end / 24.0
            };
            var dep = new TSStreamClip(file, null!)
            {
                TimeIn = main.TimeIn, TimeOut = main.TimeOut, Length = main.Length,
                RelativeTimeIn = main.RelativeTimeIn, RelativeTimeOut = main.RelativeTimeOut,
                IsDependentViewClip = true, PairedMainClip = main
            };
            main.DependentStreamClip = dep;
            playlist.StreamClips.Add(main);
            playlist.DependentStreamClips.Add(dep);
        }

        AddInterval(0, cut);
        if (!stopAtCut && cut < frameCount)
            AddInterval(cut, frameCount);

        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            file.Scan([playlist], true);
            return (playlist, file);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
        }
    }

    [Theory]
    [InlineData(2, 10)]
    [InlineData(4, 8)]
    public void MvcIntervals_FrameCountChart_RespectsTrim(int first, int end)
    {
        WithSeparateMvcScan((_, playlist) =>
        {
            var dep = Assert.Single(playlist.GetActiveDependentStreamClips());
            foreach (var clip in new[] { dep, dep.PairedMainClip })
            {
                clip.TimeIn = first;
                clip.TimeOut = end;
                clip.Length = clip.RelativeTimeOut = end - first;
            }
            var expected = dep.StreamFile.StreamDiagnostics[0x1012]
                .Count(d => d.Marker >= first && d.Marker < end && d.Tag != null);
            Assert.Equal(end - first, expected);
            var chart = new ChartWindowViewModel(4, playlist, 0x1012, angleIndex: 0);
            var series = Assert.IsType<OxyPlot.Series.PieSeries>(chart.PlotViewModel.Series[0]);
            var counts = series.ItemsSource.Cast<BDInfo.DataTypes.PlotBarItem>();
            Assert.Equal((double)expected, counts.Sum(p => p.Value));
        });
    }

    [Fact]
    public void MvcIntervals_FrameSizeChart_EmitsLastSecond()
    {
        WithSeparateMvcScan((_, playlist) =>
        {
            var chart = new ChartWindowViewModel(3, playlist, 0x1012, angleIndex: 0);
            var series = Assert.IsAssignableFrom<OxyPlot.Series.ItemsSeries>(chart.PlotViewModel.Series[0]);
            var points = series.ItemsSource.Cast<BDInfo.DataTypes.PlotMeasurement>();
            Assert.Contains(points, p => p.Time == 7 && p.Maximum > 0);
        });
    }

    [Fact]
    public void MvcIntervals_EstimatedPlaylistSize_IncludesBothLayouts()
    {
        WithSeparateMvcScan((vm, playlist) =>
        {
            var separateSize = playlist.FileSize;
            Assert.True(separateSize > 0);
            var file = new TSStreamFile(new MemoryFileInfo("00003.M2TS", new byte[1920]))
            {
                InterleavedFile = new TSInterleavedFile(new MemoryFileInfo("00003.SSIF", new byte[3072]))
            };
            var extra = new TSStreamClip(file, playlist.StreamClips[0].StreamClipFile)
            {
                TimeIn = 2, TimeOut = 10, Length = 8, RelativeTimeIn = 8, RelativeTimeOut = 16
            };
            playlist.StreamClips.Add(extra);
            vm.PlaylistFiles.Clear();
            vm.LoadPlaylists();
            var row = Assert.Single(vm.PlaylistFiles);
            Assert.Equal(separateSize + extra.InterleavedFileSize, row.EstimatedSize);
        });
    }

    [Theory]
    [InlineData(6, 30)]
    [InlineData(6, 24)]
    [InlineData(24, 30)]
    public void MvcAudit_OfmdAndVideoSelectTheSameFramesAt23976(int first, int end)
    {
        const ushort pid = 0x1012;
        // Match the source clock. At 24000/1001 fps each step takes 3753.75 ticks.
        // Picture 6 starts at 54022522 and picture 24 at 54090090.
        static ulong Pts(int index) => 54_000_000UL + (ulong)index * 15_015 / 4;

        var offsets = Enumerable.Range(7, 24).Select(n => (sbyte)n).ToArray();
        var ofmd = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
            sequenceCount: 1, framesInGop: 24, frameRateCode: (byte)TSFrameRate.FRAMERATE_23_976,
            pts90k: Pts(6), planeOffsets: new Dictionary<int, sbyte[]> { [0] = offsets });
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));
        for (var i = 6; i < 30; i++)
        {
            var slice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5, frameNum: (uint)(i - 6));
            var au = i == 6
                ? BitWriter.Concat(VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
                    VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
                    VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, ofmd)), slice)
                : slice;
            builder.AddVideoPes(pid, au, Pts(i), Pts(i - 1), explicitPesPacketLength: 0);
        }

        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        var file = new TSStreamFile(new MemoryFileInfo("00001.M2TS", builder.ToArray()));
        playlist.StreamClips.Add(new TSStreamClip(file, null!)
        {
            TimeIn = Pts(first) / 90_000.0, TimeOut = Pts(end) / 90_000.0,
            Length = (Pts(end) - Pts(first)) / 90_000.0
        });
        file.Scan([playlist], isFullScan: true);
        Assert.Equal(end - first, playlist.EnumerateSelectedClipDiagnostics(pid, 0).Count());
        var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(playlist.VideoStreams.Single().ExtendedData);
        Assert.True(ctx.TryGetPlaneDepthRange(0, out var min, out var max));
        Assert.Equal(first + 1, min);
        Assert.Equal(end, max);
    }

    [Fact]
    public void MvcAudit_RepeatedFullScans_RebuildThePlaylistBlockCount()
    {
        WithSeparateMvcScan((vm, playlist) =>
        {
            var dep = Assert.Single(playlist.GetActiveDependentStreamClips());
            var source = Assert.IsType<TSVideoStream>(dep.StreamFile.Streams[0x1012]);
            var expected = Assert.IsType<TSCodecMVC.ExtendedDataSet>(source.ExtendedData).OffsetMetadataBlockCount;
            Assert.Equal(1, expected);
            vm.RunFullScan();
            var mvc = Assert.IsType<TSVideoStream>(playlist.Streams[0x1012]);
            var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(mvc.ExtendedData);
            Assert.Equal(expected, ctx.OffsetMetadataBlockCount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MvcAudit_FrameSizeChart_GroupsByPresentationTime(bool reordered)
    {
        WithSeparateMvcScan((_, playlist) =>
        {
            var dep = Assert.Single(playlist.GetActiveDependentStreamClips());
            var list = dep.StreamFile.StreamDiagnostics[0x1012];
            list.Clear();
            int[] order = reordered ? [0, 2, 1, 3] : [0, 1, 2, 3];
            foreach (var index in order)
            {
                list.Add(new TSStreamDiagnostics
                {
                    Marker = dep.TimeIn + 1 + (index - 2) / 24.0, Interval = 1.0 / 24,
                    Bytes = (ulong)(index + 1) * 1024, Tag = index == 1 ? "B" : "P"
                });
            }

            var chart = new ChartWindowViewModel(3, playlist, 0x1012, angleIndex: 0);
            var series = Assert.IsAssignableFrom<OxyPlot.Series.ItemsSeries>(chart.PlotViewModel.Series[0]);
            var points = series.ItemsSource.Cast<BDInfo.DataTypes.PlotMeasurement>().ToArray();
            Assert.Equal(1.5, points[0].Value);
            Assert.Equal(3.5, points[1].Value);
            Assert.Equal(3, points[1].Minimum);
        });
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public void MvcAudit_TrimmedStream_CountsPacketsBelongingToSelectedFrames(int cut)
    {
        // The helper emits one transport packet for each of the eight MVC access units.
        var (playlist, file) = ScanMvcIntervals(frameCount: 8, cut, stopAtCut: true);
        Assert.Equal(8UL, file.Streams[0x1012].PacketCount);
        Assert.Equal((ulong)cut, playlist.Streams[0x1012].PacketCount);
    }

    [Theory]
    [InlineData(90_000)]
    [InlineData(0)]
    public void MvcAudit_TrimmedStream_ExcludesLeadingPictureRegardlessOfClockOrigin(int start)
    {
        const ushort pid = 0x1012;
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));
        var au = BitWriter.Concat(VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5));
        for (var i = 0; i < 3; i++)
            builder.AddVideoPes(pid, au, (ulong)(start + i * 3750), explicitPesPacketLength: 0);

        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        var file = new TSStreamFile(new MemoryFileInfo("00001.M2TS", builder.ToArray()));
        playlist.StreamClips.Add(new TSStreamClip(file, null!)
        {
            TimeIn = (start + 3750) / 90_000.0, TimeOut = (start + 11250) / 90_000.0, Length = 2.0 / 24
        });
        file.Scan([playlist], isFullScan: true);
        Assert.Equal(2, playlist.EnumerateSelectedClipDiagnostics(pid, 0).Count());
        Assert.Equal((ulong)au.Length * 2, playlist.Streams[pid].PayloadBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MvcSync_QuickDiscScan_RetainsBitstreamPlaneCount(bool containerDeclaresPlanes)
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcQuickScan_");
        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            if (!containerDeclaresPlanes)
            {
                var path = Path.Combine(root.FullName, "BDMV", "PLAYLIST", "00000.mpls");
                var data = File.ReadAllBytes(path);
                // Locate the MVC attributes and the following two offset sequence bytes.
                ReadOnlySpan<byte> attrs = [0x05, 0x20, 0x61, 0x30, 0, 0, 0, 32];
                var start = data.AsSpan().IndexOf(attrs);
                Assert.True(start >= 0);
                data[start + attrs.Length - 1] = 0;
                File.WriteAllBytes(path, data);
            }

            using var disc = new BDROM(root.FullName);
            disc.Scan();
            var playlist = Assert.Single(disc.PlaylistFiles.Values);
            var file = Assert.Single(playlist.StreamClips).StreamFile;
            var mvc = Assert.IsType<TSVideoStream>(file.Streams[0x1012]);
            var source = Assert.IsType<TSCodecMVC.ExtendedDataSet>(mvc.ExtendedData);
            Assert.Equal(32, source.OffsetSequenceCount);
            Assert.Equal(containerDeclaresPlanes ? 32 : 0, playlist.MvcOffsetSequenceCount);
            var target = Assert.IsType<TSVideoStream>(playlist.Streams[0x1012]);
            Assert.Contains("3D-Planes: 32", target.Description);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void MvcSync_PesLength_DoesNotChangePlaylistMetadata(bool explicitLength, bool fullScan)
    {
        var file = BuildMvcSyncFile("00001.M2TS", depth: 9, explicitLength);
        var playlist = M2tsBuilder.CreatePlaylistForStreams((0x1012, TSStreamType.MVC_VIDEO));
        playlist.StreamClips.Add(new TSStreamClip(file, null!) { TimeIn = 2, TimeOut = 3, Length = 1 });

        file.Scan([playlist], isFullScan: fullScan);
        var mvc = Assert.IsType<TSVideoStream>(file.Streams[0x1012]);
        var source = Assert.IsType<TSCodecMVC.ExtendedDataSet>(mvc.ExtendedData);
        Assert.True(source.HasOffsetMetadata);
        var target = Assert.IsType<TSCodecMVC.ExtendedDataSet>(playlist.VideoStreams.Single().ExtendedData);
        Assert.True(target.TryGetPlaneDepthRange(0, out var min, out var max));
        Assert.Equal((9, 9), ((int)min, (int)max));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MvcSync_AlternateAngle_KeepsDepthStatisticsSeparate(bool alternateFirst)
    {
        const ushort pid = 0x1012;
        var mainFile = BuildMvcSyncFile("00001.M2TS", depth: 7);
        var alternateFile = BuildMvcSyncFile("00002.M2TS", depth: 19);
        var playlist = M2tsBuilder.CreatePlaylistForStreams((pid, TSStreamType.MVC_VIDEO));
        playlist.AngleCount = 1;
        playlist.StreamClips.Add(new TSStreamClip(mainFile, null!) { TimeIn = 2, TimeOut = 3, Length = 1 });
        playlist.StreamClips.Add(new TSStreamClip(alternateFile, null!)
        {
            TimeIn = 2, TimeOut = 3, Length = 1, AngleIndex = 1
        });
        var alternate = NewMvcVideo();
        alternate.AngleIndex = 1;
        playlist.AngleStreams.Add(new Dictionary<ushort, TSStream> { [pid] = alternate });
        var files = alternateFirst ? new[] { alternateFile, mainFile } : new[] { mainFile, alternateFile };
        foreach (var file in files)
            file.Scan([playlist], isFullScan: true);

        static (int Min, int Max) Depth(TSVideoStream video)
        {
            var ctx = Assert.IsType<TSCodecMVC.ExtendedDataSet>(video.ExtendedData);
            Assert.True(ctx.TryGetPlaneDepthRange(0, out var min, out var max));
            return (min, max);
        }

        Assert.Equal((7, 7), Depth(playlist.VideoStreams.Single()));
        Assert.Equal((19, 19), Depth(alternate));
    }

    private static TSStreamFile BuildMvcSyncFile(string name, sbyte depth, bool explicitLength = false)
    {
        const ushort pid = 0x1012;
        const ulong pts = 180_000;
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((pid, TSStreamType.MVC_VIDEO, null));
        var metadata = VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
            sequenceCount: 1, framesInGop: 1, pts90k: pts,
            planeOffsets: new Dictionary<int, sbyte[]> { [0] = [depth] });
        var au = BitWriter.Concat(
            VideoBitstreamBuilder.BuildMvcSubsetSpsNal(),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, metadata)),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5));
        // With PTS and DTS, 13 PES header bytes follow the length field.
        builder.AddVideoPes(pid, au, pts, pts - 3754,
            explicitPesPacketLength: explicitLength ? checked((ushort)(au.Length + 13)) : (ushort)0);
        builder.AddVideoPes(pid, VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, 0, 5, frameNum: 1),
            pts + 3754, pts, explicitPesPacketLength: 0);
        return new TSStreamFile(new MemoryFileInfo(name, builder.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MvcSync_PaddingAfterTrimmedDependentView_DoesNotCountTowardsSelection(bool ssif)
    {
        var (baseBytes, depBytes, _) = Build3DStreamsWithLateSecondPacketOfmd();
        var nullPacket = new byte[192];
        nullPacket.AsSpan(4).Fill(0xFF);
        nullPacket[4] = 0x47;
        nullPacket[5] = 0x1F;
        nullPacket[7] = 0x10;

        ulong ScanSize(byte[] padding)
        {
            var playlist = M2tsBuilder.CreatePlaylistForStreams(
                (0x1011, TSStreamType.AVC_VIDEO), (0x1012, TSStreamType.MVC_VIDEO));
            var mainFile = new TSStreamFile(new MemoryFileInfo("00001.M2TS", baseBytes));
            var depFile = new TSStreamFile(new MemoryFileInfo("00002.M2TS", [..depBytes, ..padding]));
            if (ssif)
            {
                mainFile.InterleavedFile = new TSInterleavedFile(new MemoryFileInfo(
                    "00001.SSIF", [..depBytes, ..padding, ..baseBytes]));
            }
            // Each view contains eight seconds. Only the first four seconds are selected.
            var main = new TSStreamClip(mainFile, null!) { TimeIn = 2, TimeOut = 6, Length = 4 };
            var dep = new TSStreamClip(depFile, null!)
            {
                TimeIn = 2, TimeOut = 6, Length = 4,
                PairedMainClip = main, IsDependentViewClip = true
            };
            main.DependentStreamClip = dep;
            playlist.StreamClips.Add(main);
            playlist.DependentStreamClips.Add(dep);
            mainFile.Scan([playlist], isFullScan: true);
            if (!ssif)
                depFile.Scan([playlist], isFullScan: true);
            Assert.Equal(4, playlist.EnumerateSelectedClipDiagnostics(0x1012, 0).Count());
            Assert.Equal(4, playlist.EnumerateSelectedClipDiagnostics(0x1011, 0).Count());
            return playlist.TotalSize;
        }

        var previous = BDInfoLibSettings.EnableSSIF;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            Assert.Equal(ScanSize([]), ScanSize(nullPacket));
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previous;
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void MvcSelection_ScanningOneTitlePreservesPlaneCountInOtherTitle(bool ssif, bool scanBoth)
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcSelection_");
        var previousSsif = BDInfoLibSettings.EnableSSIF;
        var previousFilter = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            var bdmv = Path.Combine(root.FullName, "BDMV");
            var second = Build3DMplsWithStnSsAndSubPathExt(mvcBaseViewR: false);

            // Give the second title its own base and dependent files.
            foreach (var (original, copy) in new[] { ("00001", "00011"), ("00002", "00012") })
            {
                var clip = second.AsSpan().IndexOf(Encoding.ASCII.GetBytes(original + "M2TS"));
                Assert.True(clip >= 0);
                Encoding.ASCII.GetBytes(copy).CopyTo(second, clip);
                File.Copy(Path.Combine(bdmv, "CLIPINF", original + ".clpi"), Path.Combine(bdmv, "CLIPINF", copy + ".clpi"));
                File.Copy(Path.Combine(bdmv, "STREAM", original + ".m2ts"), Path.Combine(bdmv, "STREAM", copy + ".m2ts"));
            }

            var interleaved = Path.Combine(bdmv, "STREAM", "SSIF", "00001.ssif");
            if (ssif)
                File.Copy(interleaved, Path.Combine(bdmv, "STREAM", "SSIF", "00011.ssif"));
            else
                File.Delete(interleaved);

            // Only the MVC bitstream supplies the plane count for this playlist.
            ReadOnlySpan<byte> attrs = [0x05, 0x20, 0x61, 0x30, 0, 0, 0, 32];
            var start = second.AsSpan().IndexOf(attrs);
            Assert.True(start >= 0);
            second[start + attrs.Length - 1] = 0;
            File.WriteAllBytes(Path.Combine(bdmv, "PLAYLIST", "00001.mpls"), second);

            using var vm = new MainWindowViewModel();
            vm.LoadFolder(root.FullName);
            var other = vm.BdRom.PlaylistFiles["00001.MPLS"];
            Assert.Equal(0, other.MvcOffsetSequenceCount);
            Assert.Contains("3D-Planes: 32", other.Streams[0x1012].Description);

            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00000.MPLS").IsChecked = true;
            vm.PlaylistFiles.Single(p => p.PlayListName == "00001.MPLS").IsChecked = scanBoth;
            vm.RunFullScan();

            Assert.Contains("3D-Planes: 32", other.Streams[0x1012].Description);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previousSsif;
            BDInfoLibSettings.FilterShortPlaylists = previousFilter;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MvcSelection_SharedStreamFiles_PreservesUnselectedPlaylistAcrossSequentialScans(bool ssif)
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcSharedSelection_");
        var previousSsif = BDInfoLibSettings.EnableSSIF;
        var previousFilter = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            var bdmv = Path.Combine(root.FullName, "BDMV");
            if (!ssif)
                File.Delete(Path.Combine(bdmv, "STREAM", "SSIF", "00001.ssif"));

            // Second playlist shares the exact same 00001/00002 stream files and relies on bitstream plane count.
            var second = Build3DMplsWithStnSsAndSubPathExt(mvcBaseViewR: false);
            ReadOnlySpan<byte> attrs = [0x05, 0x20, 0x61, 0x30, 0, 0, 0, 32];
            var start = second.AsSpan().IndexOf(attrs);
            Assert.True(start >= 0);
            second[start + attrs.Length - 1] = 0;
            File.WriteAllBytes(Path.Combine(bdmv, "PLAYLIST", "00001.mpls"), second);

            using var vm = new MainWindowViewModel();
            vm.LoadFolder(root.FullName);
            var first = vm.BdRom.PlaylistFiles["00000.MPLS"];
            var other = vm.BdRom.PlaylistFiles["00001.MPLS"];
            Assert.Equal(0, other.MvcOffsetSequenceCount);
            Assert.Contains("3D-Planes: 32", other.Streams[0x1012].Description);

            // Scan 00000.MPLS only: shared stream files are scanned, while unselected 00001.MPLS stays untouched.
            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00000.MPLS").IsChecked = true;
            vm.RunFullScan();

            var firstBitRate = first.Streams[0x1012].BitRate;
            var firstSize = first.TotalSize;
            Assert.True(firstBitRate > 0);
            Assert.True(firstSize > 0);
            Assert.Contains("3D-Planes: 32 (3 active)", first.Streams[0x1012].Description);
            Assert.Equal("Right Eye / 1080p / 23.976 fps / 16:9 / Stereo High Profile 4.1 / 3D-Planes: 32",
                other.Streams[0x1012].Description);
            Assert.Equal(0UL, other.TotalSize);

            // Now scan 00001.MPLS only: 00000.MPLS must retain its previously computed full-scan bitrates & depth stats.
            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00001.MPLS").IsChecked = true;
            vm.RunFullScan();

            Assert.Equal(firstBitRate, first.Streams[0x1012].BitRate);
            Assert.Equal(firstSize, first.TotalSize);
            Assert.Contains("3D-Planes: 32 (3 active)", first.Streams[0x1012].Description);
            Assert.Equal(firstBitRate, other.Streams[0x1012].BitRate);
            Assert.Equal(firstSize, other.TotalSize);
            Assert.Contains("3D-Planes: 32 (3 active)", other.Streams[0x1012].Description);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previousSsif;
            BDInfoLibSettings.FilterShortPlaylists = previousFilter;
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void MvcSharedScan_PreservesChartDataOfUnselectedTitle(bool ssif, bool failRead)
    {
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcSharedScan_");
        var previousSsif = BDInfoLibSettings.EnableSSIF;
        var previousFilter = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            var bdmv = Path.Combine(root.FullName, "BDMV");
            if (!ssif)
                File.Delete(Path.Combine(bdmv, "STREAM", "SSIF", "00001.ssif"));
            File.Copy(Path.Combine(bdmv, "PLAYLIST", "00000.mpls"), Path.Combine(bdmv, "PLAYLIST", "00001.mpls"));

            using var vm = new MainWindowViewModel();
            vm.LoadFolder(root.FullName);
            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00000.MPLS").IsChecked = true;
            vm.RunFullScan();

            var first = vm.BdRom.PlaylistFiles["00000.MPLS"];
            var originalBytes = first.Streams[0x1012].PayloadBytes;
            var expected = ReadFrames(first);
            Assert.NotEmpty(expected);

            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00001.MPLS").IsChecked = true;
            if (failRead)
            {
                // Open succeeds. Reading fails after scanning has started on the shared file.
                if (ssif)
                {
                    var interleaved = Assert.Single(first.StreamClips).StreamFile.InterleavedFile;
                    interleaved.FileInfo = new FailedReadFile(interleaved.FileInfo);
                }
                else
                {
                    var dependent = Assert.Single(first.GetActiveDependentStreamClips()).StreamFile;
                    dependent.FileInfo = new FailedReadFile(dependent.FileInfo);
                }
                var error = Assert.Throws<InvalidOperationException>(vm.RunFullScan);
                Assert.IsType<IOException>(error.InnerException);
            }
            else
            {
                vm.RunFullScan();
            }

            Assert.Equal(originalBytes, first.Streams[0x1012].PayloadBytes);
            Assert.Equal(expected, ReadFrames(first));
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previousSsif;
            BDInfoLibSettings.FilterShortPlaylists = previousFilter;
            root.Delete(recursive: true);
        }

        static (double Time, long Bytes)[] ReadFrames(TSPlaylistFile title) =>
            title.EnumerateSelectedClipDiagnostics(0x1012, 0)
                .Select(frame => (frame.PlaylistTime, (long)frame.Diagnostic.Bytes))
                .ToArray();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public void MvcSharedScan_MidStreamFailureOrInterruption_PreservesCompleteChartDataOfUnselectedTitle(
        bool ssif,
        int failureMode)
    {
        // failureMode: 0 = mid-stream IOException, 1 = mid-stream AbortScan, 2 = mid-stream ThreadInterruptedException
        var root = Directory.CreateTempSubdirectory("BDInfo_MvcMidStreamShared_");
        var previousSsif = BDInfoLibSettings.EnableSSIF;
        var previousFilter = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root.FullName, mvcBaseViewR: false);
            var bdmv = Path.Combine(root.FullName, "BDMV");
            if (!ssif)
                File.Delete(Path.Combine(bdmv, "STREAM", "SSIF", "00001.ssif"));
            File.Copy(Path.Combine(bdmv, "PLAYLIST", "00000.mpls"), Path.Combine(bdmv, "PLAYLIST", "00001.mpls"));

            using var vm = new MainWindowViewModel();
            vm.LoadFolder(root.FullName);
            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00000.MPLS").IsChecked = true;
            vm.RunFullScan();

            var first = vm.BdRom.PlaylistFiles["00000.MPLS"];
            var originalBytes = first.Streams[0x1012].PayloadBytes;
            var expected = first.EnumerateSelectedClipDiagnostics(0x1012, 0)
                .Select(frame => (frame.PlaylistTime, (long)frame.Diagnostic.Bytes))
                .ToArray();
            Assert.Equal(8, expected.Length);

            vm.UnselectPlaylists();
            vm.PlaylistFiles.Single(p => p.PlayListName == "00001.MPLS").IsChecked = true;
            TSStreamFile sharedOwner;
            if (ssif)
            {
                sharedOwner = Assert.Single(first.StreamClips).StreamFile;
                sharedOwner.InterleavedFile.FileInfo = new MidStreamFailureFile(
                    sharedOwner.InterleavedFile.FileInfo,
                    sharedOwner,
                    failureMode);
            }
            else
            {
                sharedOwner = Assert.Single(first.GetActiveDependentStreamClips()).StreamFile;
                sharedOwner.FileInfo = new MidStreamFailureFile(
                    sharedOwner.FileInfo,
                    sharedOwner,
                    failureMode);
            }

            if (failureMode == 0)
            {
                var error = Assert.Throws<InvalidOperationException>(vm.RunFullScan);
                Assert.IsType<IOException>(error.InnerException);
            }
            else
            {
                var second = vm.BdRom.PlaylistFiles["00001.MPLS"];
                second.ClearBitrates(includeStreamFiles: false);
                second.ResetFullScanMetadata();
                sharedOwner.AbortScan = false;
                sharedOwner.Scan([second], isFullScan: true);
            }

            var actual = first.EnumerateSelectedClipDiagnostics(0x1012, 0)
                .Select(frame => (frame.PlaylistTime, (long)frame.Diagnostic.Bytes))
                .ToArray();
            Assert.Equal(originalBytes, first.Streams[0x1012].PayloadBytes);
            Assert.Equal(expected, actual);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previousSsif;
            BDInfoLibSettings.FilterShortPlaylists = previousFilter;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MainWindowViewModel_LoadingAnotherDiscAfterSelectiveScan_AllowsPreviousDiscGarbageCollection()
    {
        var root1 = Directory.CreateTempSubdirectory("BDInfo_GcDisc1_");
        var root2 = Directory.CreateTempSubdirectory("BDInfo_GcDisc2_");
        var previousSsif = BDInfoLibSettings.EnableSSIF;
        var previousFilter = BDInfoLibSettings.FilterShortPlaylists;
        try
        {
            BDInfoLibSettings.EnableSSIF = true;
            BDInfoLibSettings.FilterShortPlaylists = false;
            CreateSynthetic3DBdmvFolder(root1.FullName, mvcBaseViewR: false);
            CreateSynthetic3DBdmvFolder(root2.FullName, mvcBaseViewR: false);

            using var vm = new MainWindowViewModel();
            var (weakDisc1, weakPlaylist1) = LoadAndScanFirstDisc(vm, root1.FullName);

            // Opening a second disc must release all references to the first disc and its playlists.
            vm.LoadFolder(root2.FullName);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(weakDisc1.IsAlive);
            Assert.False(weakPlaylist1.IsAlive);
        }
        finally
        {
            BDInfoLibSettings.EnableSSIF = previousSsif;
            BDInfoLibSettings.FilterShortPlaylists = previousFilter;
            root1.Delete(recursive: true);
            root2.Delete(recursive: true);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static (WeakReference DiscRef, WeakReference PlaylistRef) LoadAndScanFirstDisc(
            MainWindowViewModel viewModel,
            string folderPath)
        {
            viewModel.LoadFolder(folderPath);
            viewModel.UnselectPlaylists();
            viewModel.PlaylistFiles.Single(p => p.PlayListName == "00000.MPLS").IsChecked = true;
            viewModel.RunFullScan();
            return (
                new WeakReference(viewModel.BdRom),
                new WeakReference(viewModel.BdRom.PlaylistFiles["00000.MPLS"]));
        }
    }

    private sealed class FailedReadFile(BDInfoLib.BDROM.IO.IFileInfo source) : BDInfoLib.BDROM.IO.IFileInfo
    {
        public string Name => source.Name;
        public string FullName => source.FullName;
        public string Extension => source.Extension;
        public long Length => source.Length;
        public bool IsImage => source.IsImage;
        public bool IsDir => source.IsDir;
        public StreamReader OpenText() => source.OpenText();
        public Stream OpenRead() => new FailedReadStream();

        private sealed class FailedReadStream : MemoryStream
        {
            public override int Read(byte[] buffer, int offset, int count) =>
                throw new IOException("Simulated failure reading a shared file.");
        }
    }

    private sealed class MidStreamFailureFile(
        BDInfoLib.BDROM.IO.IFileInfo source,
        TSStreamFile owner,
        int failureMode) : BDInfoLib.BDROM.IO.IFileInfo
    {
        public string Name => source.Name;
        public string FullName => source.FullName;
        public string Extension => source.Extension;
        public long Length => source.Length;
        public bool IsImage => source.IsImage;
        public bool IsDir => source.IsDir;
        public StreamReader OpenText() => source.OpenText();

        public Stream OpenRead()
        {
            using var inner = source.OpenRead();
            using var ms = new MemoryStream();
            inner.CopyTo(ms);
            return new PartialFailureStream(ms.ToArray(), owner, failureMode);
        }

        private sealed class PartialFailureStream(byte[] fullData, TSStreamFile owner, int failureMode) : Stream
        {
            private readonly int _halfAlignedLength = Math.Max(192, (fullData.Length / 2 / 192) * 192);
            private int _step;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => fullData.Length;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_step++ == 0)
                {
                    var n = Math.Min(count, _halfAlignedLength);
                    fullData.AsSpan(0, n).CopyTo(buffer.AsSpan(offset, n));
                    return n;
                }

                if (failureMode == 0)
                    throw new IOException("Simulated mid-stream read failure after partial frames.");
                if (failureMode == 1)
                {
                    owner.AbortScan = true;
                    return Math.Min(count, 192);
                }

                throw new System.Threading.ThreadInterruptedException();
            }
        }
    }

    private static void CreateSynthetic3DBdmvFolder(string rootFolderPath, bool mvcBaseViewR)
    {
        var bdmvDir = Path.Combine(rootFolderPath, "BDMV");
        var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        var clipinfDir = Path.Combine(bdmvDir, "CLIPINF");
        var streamDir = Path.Combine(bdmvDir, "STREAM");
        var ssifDir = Path.Combine(streamDir, "SSIF");

        Directory.CreateDirectory(playlistDir);
        Directory.CreateDirectory(clipinfDir);
        Directory.CreateDirectory(ssifDir);

        var indexBytes = new byte[64];
        Encoding.ASCII.GetBytes("INDX0200").CopyTo(indexBytes, 0);
        File.WriteAllBytes(Path.Combine(bdmvDir, "index.bdmv"), indexBytes);

        File.WriteAllBytes(Path.Combine(clipinfDir, "00001.clpi"), BuildBase3DClpiWithProgramInfoSs());
        File.WriteAllBytes(Path.Combine(clipinfDir, "00002.clpi"), BuildDependentMvcClpi());
        File.WriteAllBytes(Path.Combine(playlistDir, "00000.mpls"), Build3DMplsWithStnSsAndSubPathExt(mvcBaseViewR));

        var (baseM2ts, depM2ts, interleavedSsif) = Build3DStreamsWithLateSecondPacketOfmd();
        File.WriteAllBytes(Path.Combine(streamDir, "00001.m2ts"), baseM2ts);
        File.WriteAllBytes(Path.Combine(streamDir, "00002.m2ts"), depM2ts);
        File.WriteAllBytes(Path.Combine(ssifDir, "00001.ssif"), interleavedSsif);
    }

    private static byte[] BuildBase3DClpiWithProgramInfoSs()
    {
        var mainProgramBlock = BuildClpiProgramBlock(
            (0x1011, [0x1B, 0x61, 0x30, 0x00, 0x00]), // AVC 1080p 23.976 16:9
            (0x1200, [0x90, (byte)'e', (byte)'n', (byte)'g', 0x00]),
            (0x1201, [0x90, (byte)'d', (byte)'e', (byte)'u', 0x00]),
            (0x1202, [0x90, (byte)'f', (byte)'r', (byte)'a', 0x00]),
            (0x1400, [0x91, (byte)'e', (byte)'n', (byte)'g', 0x00]));

        var programInfoSsBlock = BuildClpiProgramBlock(
            (0x1012, [0x20, 0x61, 0x30, 0x00, 0x00])); // MVC 1080p 23.976 16:9

        var extData = BuildExtensionDataBlock((2, 5, programInfoSsBlock));

        const int programOffset = 40;
        var extOffset = programOffset + mainProgramBlock.Length;
        var data = new byte[extOffset + extData.Length];
        Encoding.ASCII.GetBytes("HDMV0200").CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12, 4), programOffset);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(24, 4), extOffset);
        mainProgramBlock.CopyTo(data, programOffset);
        extData.CopyTo(data, extOffset);
        return data;
    }

    private static byte[] BuildDependentMvcClpi()
    {
        var depProgramBlock = BuildClpiProgramBlock(
            (0x1012, [0x20, 0x61, 0x30, 0x00, 0x00]));

        const int programOffset = 40;
        var data = new byte[programOffset + depProgramBlock.Length];
        Encoding.ASCII.GetBytes("HDMV0200").CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12, 4), programOffset);
        depProgramBlock.CopyTo(data, programOffset);
        return data;
    }

    private static byte[] BuildClpiProgramBlock(params (ushort Pid, byte[] CodingInfo)[] streams)
    {
        var payload = new List<byte>
        {
            0x00, // reserved
            0x01, // number_of_program_sequences = 1
            0x00, 0x00, 0x00, 0x00, // SPN_program_sequence_start
            0x01, 0x00, // program_map_PID = 0x0100
            (byte)streams.Length,
            0x00  // reserved
        };

        foreach (var (pid, codingInfo) in streams)
        {
            payload.Add((byte)(pid >> 8));
            payload.Add((byte)(pid & 0xFF));
            payload.Add((byte)codingInfo.Length);
            payload.AddRange(codingInfo);
        }

        var block = new byte[4 + payload.Count];
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(0, 4), (uint)payload.Count);
        payload.CopyTo(block, 4);
        return block;
    }

    private static byte[] Build3DMplsWithStnSsAndSubPathExt(bool mvcBaseViewR, int? syncStartTicksOverride = null)
    {
        var stnBytes = new List<byte>();
        // Base STN header (16 bytes total: 2 length + 2 reserved + 7 counts + 5 reserved)
        stnBytes.AddRange([0x00, 0x00, 0x00, 0x00]);
        stnBytes.Add(1); // 1 primary video
        stnBytes.Add(0); // 0 audio
        stnBytes.Add(3); // 3 PG
        stnBytes.Add(1); // 1 IG
        stnBytes.Add(0); // 0 secondary audio
        stnBytes.Add(0); // 0 secondary video
        stnBytes.Add(0); // 0 PIP
        stnBytes.AddRange([0, 0, 0, 0, 0]);

        // Video 0x1011 AVC
        AddMplsMainClipStream(stnBytes, 0x1011, [0x1B, 0x61, 0x30, 0x00, 0x00]);
        // 3 PG streams
        AddMplsMainClipStream(stnBytes, 0x1200, [0x90, (byte)'e', (byte)'n', (byte)'g', 0x00]);
        AddMplsMainClipStream(stnBytes, 0x1201, [0x90, (byte)'d', (byte)'e', (byte)'u', 0x00]);
        AddMplsMainClipStream(stnBytes, 0x1202, [0x90, (byte)'f', (byte)'r', (byte)'a', 0x00]);
        // 1 IG stream
        AddMplsMainClipStream(stnBytes, 0x1400, [0x91, (byte)'e', (byte)'n', (byte)'g', 0x00]);

        var stnArray = stnBytes.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(stnArray.AsSpan(0, 2), (ushort)(stnArray.Length - 2));

        // PlayItem (34 fixed bytes before STN_table + stnArray.Length)
        var itemBodyLen = 32 + stnArray.Length;
        var playListSection = new List<byte>();
        playListSection.AddRange([0, 0, 0, 0]); // playlistLength placeholder
        playListSection.AddRange([0x00, 0x00]); // reserved
        playListSection.AddRange([0x00, 0x01]); // itemCount = 1
        playListSection.AddRange([0x00, 0x00]); // subItemCount = 0

        playListSection.Add((byte)(itemBodyLen >> 8));
        playListSection.Add((byte)(itemBodyLen & 0xFF));
        playListSection.AddRange(Encoding.ASCII.GetBytes("00001M2TS"));
        playListSection.AddRange([0x00, 0x01, 0x00]); // multiangle=0, condition=1, stc_id=0
        var inTicks = 2 * 45_000;
        var outTicks = 10 * 45_000;
        playListSection.AddRange([(byte)(inTicks >> 24), (byte)(inTicks >> 16), (byte)(inTicks >> 8), (byte)inTicks]);
        playListSection.AddRange([(byte)(outTicks >> 24), (byte)(outTicks >> 16), (byte)(outTicks >> 8), (byte)outTicks]);
        playListSection.AddRange(new byte[12]);
        playListSection.AddRange(stnArray);

        var playListBytes = playListSection.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(playListBytes.AsSpan(0, 4), playListBytes.Length - 4);

        // PlayListMark (1 chapter at 2.0s)
        var markBytes = new byte[20];
        BinaryPrimitives.WriteInt32BigEndian(markBytes.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteInt16BigEndian(markBytes.AsSpan(4, 2), 1);
        markBytes[7] = 1; // Entry-mark
        BinaryPrimitives.WriteInt16BigEndian(markBytes.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteInt32BigEndian(markBytes.AsSpan(10, 4), inTicks);

        // Extension 2.1: STN_table_SS
        var stnSsItem = new List<byte>
        {
            0x80, 0x00, // Fixed_offset_during_PopUp_flag = 1, reserved = 0
            // SS_dependent_view_block: stream_entry (type=2 SubClip, subPathId=0, subClipId=0, PID=0x1012)
            0x09, 0x02, 0x00, 0x00, 0x10, 0x12, 0x00, 0x00, 0x00, 0x00,
            // stream_attributes (MVC_VIDEO 0x20, 1080p 23.976 16:9)
            0x05, 0x20, 0x61, 0x30, 0x00, 0x00,
            // reserved + number_of_offset_sequences = 32
            0x00, 32,
            // 3 PG entries: PID 0x1200 -> plane 1, PID 0x1201 -> plane 4, PID 0x1202 -> 0xFF (unassigned)
            0x01, 0x00,
            0x04, 0x00,
            0xFF, 0x00,
            // 1 IG entry (4-byte aligned): PID 0x1400 -> plane 0
            0x00, 0x00, 0x00, 0x00
        };
        var stnSsBlock = new byte[2 + stnSsItem.Count];
        BinaryPrimitives.WriteUInt16BigEndian(stnSsBlock.AsSpan(0, 2), (ushort)stnSsItem.Count);
        stnSsItem.CopyTo(stnSsBlock, 2);

        // Extension 2.2: SubPath_entries_extension (SubPath_type = 8 -> 00002.M2TS, 28-byte SubPlayItem)
        var spi = new byte[28];
        Encoding.ASCII.GetBytes("00002M2TS").CopyTo(spi, 0);
        spi[12] = 0x02; // connection_condition = 1, is_multi_clip = 0
        spi[13] = 0x00; // stc_id = 0
        BinaryPrimitives.WriteInt32BigEndian(spi.AsSpan(14, 4), inTicks);
        BinaryPrimitives.WriteInt32BigEndian(spi.AsSpan(18, 4), outTicks);
        BinaryPrimitives.WriteUInt16BigEndian(spi.AsSpan(22, 2), 0); // sync_PlayItem_id = 0
        BinaryPrimitives.WriteInt32BigEndian(spi.AsSpan(24, 4), syncStartTicksOverride ?? inTicks); // sync_start_PTS_of_PlayItem

        var subPathBody = new byte[6 + 2 + spi.Length];
        subPathBody[1] = 8; // SubPath_type = 8 (Out-of-mux 3D MVC)
        subPathBody[5] = 1; // 1 SubPlayItem
        BinaryPrimitives.WriteUInt16BigEndian(subPathBody.AsSpan(6, 2), (ushort)spi.Length);
        spi.CopyTo(subPathBody, 8);

        var subPathExt = new byte[6 + 4 + subPathBody.Length];
        BinaryPrimitives.WriteUInt32BigEndian(subPathExt.AsSpan(0, 4), (uint)(2 + 4 + subPathBody.Length));
        BinaryPrimitives.WriteUInt16BigEndian(subPathExt.AsSpan(4, 2), 1); // 1 ext SubPath
        BinaryPrimitives.WriteUInt32BigEndian(subPathExt.AsSpan(6, 4), (uint)subPathBody.Length);
        subPathBody.CopyTo(subPathExt, 10);

        var extData = BuildExtensionDataBlock(
            (2, 1, stnSsBlock),
            (2, 2, subPathExt));

        const int playlistOffset = 64;
        var chaptersOffset = playlistOffset + playListBytes.Length;
        var extensionsOffset = chaptersOffset + markBytes.Length;
        var mpls = new byte[extensionsOffset + extData.Length];

        Encoding.ASCII.GetBytes("MPLS0200").CopyTo(mpls, 0);
        BinaryPrimitives.WriteInt32BigEndian(mpls.AsSpan(8, 4), playlistOffset);
        BinaryPrimitives.WriteInt32BigEndian(mpls.AsSpan(12, 4), chaptersOffset);
        BinaryPrimitives.WriteInt32BigEndian(mpls.AsSpan(16, 4), extensionsOffset);
        mpls[0x38] = mvcBaseViewR ? (byte)0x10 : (byte)0x00;

        playListBytes.CopyTo(mpls, playlistOffset);
        markBytes.CopyTo(mpls, chaptersOffset);
        extData.CopyTo(mpls, extensionsOffset);
        return mpls;
    }

    private static void AddMplsMainClipStream(List<byte> dest, ushort pid, byte[] attrs)
    {
        dest.Add(9); // stream_entry length
        dest.Add(1); // type = 1 (PlayItem)
        dest.Add((byte)(pid >> 8));
        dest.Add((byte)(pid & 0xFF));
        dest.AddRange([0, 0, 0, 0, 0, 0]);

        dest.Add((byte)attrs.Length);
        dest.AddRange(attrs);
    }

    private static byte[] BuildExtensionDataBlock(params (ushort Id1, ushort Id2, byte[] Payload)[] entries)
    {
        var headerSize = 12 + entries.Length * 12;
        var alignedPayloads = new List<(ushort Id1, ushort Id2, int Start, int Length, byte[] Data)>(entries.Length);
        var currentOffset = headerSize;

        foreach (var (id1, id2, payload) in entries)
        {
            var paddedLen = (payload.Length + 3) & ~3;
            var padded = new byte[paddedLen];
            payload.CopyTo(padded, 0);
            alignedPayloads.Add((id1, id2, currentOffset, payload.Length, padded));
            currentOffset += paddedLen;
        }

        var block = new byte[currentOffset];
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(0, 4), (uint)(currentOffset - 4));
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(4, 4), (uint)headerSize);
        block[11] = (byte)entries.Length;

        for (var i = 0; i < alignedPayloads.Count; i++)
        {
            var (id1, id2, start, len, padded) = alignedPayloads[i];
            var entrySpan = block.AsSpan(12 + i * 12, 12);
            BinaryPrimitives.WriteUInt16BigEndian(entrySpan[..2], id1);
            BinaryPrimitives.WriteUInt16BigEndian(entrySpan.Slice(2, 2), id2);
            BinaryPrimitives.WriteUInt32BigEndian(entrySpan.Slice(4, 4), (uint)start);
            BinaryPrimitives.WriteUInt32BigEndian(entrySpan.Slice(8, 4), (uint)len);
            padded.CopyTo(block, start);
        }

        return block;
    }

    private static (byte[] BaseM2ts, byte[] DepM2ts, byte[] InterleavedSsif) Build3DStreamsWithLateSecondPacketOfmd()
    {
        string[] basePattern = ["I", "P", "B", "B", "P", "B", "P", "B"];
        string[] mvcPattern = ["P", "P", "B", "B", "P", "B", "P", "B"];

        var baseBuilder = new M2tsBuilder();
        baseBuilder.AddPatPacket();
        baseBuilder.AddPmtPacket(
            (0x1011, TSStreamType.AVC_VIDEO, null),
            (0x1200, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1201, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1202, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1400, TSStreamType.INTERACTIVE_GRAPHICS, null));
        baseBuilder.AddPcrPacket(2 * 90_000UL);

        var depBuilder = new M2tsBuilder();
        depBuilder.AddPatPacket();
        depBuilder.AddPmtPacket((0x1012, TSStreamType.MVC_VIDEO, null));
        depBuilder.AddPcrPacket(2 * 90_000UL);

        var ssifBuilder = new M2tsBuilder();
        ssifBuilder.AddPatPacket();
        ssifBuilder.AddPmtPacket(
            (0x1011, TSStreamType.AVC_VIDEO, null),
            (0x1012, TSStreamType.MVC_VIDEO, null),
            (0x1200, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1201, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1202, TSStreamType.PRESENTATION_GRAPHICS, null),
            (0x1400, TSStreamType.INTERACTIVE_GRAPHICS, null));
        ssifBuilder.AddPcrPacket(2 * 90_000UL);

        var avcSps = VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080, levelIdc: 41);
        var avcPps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 0, spsId: 0);
        var mvcSubsetSps = VideoBitstreamBuilder.BuildMvcSubsetSpsNal(spsId: 1, profileIdc: 128, levelIdc: 41, width: 1920, height: 1080);
        var mvcPps = VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1);

        var ofmdNested = VideoBitstreamBuilder.BuildMvcScalableNestingPayload(
            operationPointFlag: false,
            allViewComponentsInAu: false,
            viewIds: [1],
            nestedMessages:
            [
                (5U, VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
                    sequenceCount: 32,
                    framesInGop: 8,
                    planeOffsets: new Dictionary<int, sbyte[]>
                    {
                        [0] = [0, 0, 0, 0],
                        [1] = [8, 10, 12, 10],
                        [4] = [-6, -8, -6, -4]
                    }))
            ]);
        var mvcOfmdSei = VideoBitstreamBuilder.BuildAvcSeiNal(true, (37U, ofmdNested));

        for (var i = 0; i < basePattern.Length; i++)
        {
            var dts = 2 * 90_000UL + (ulong)i * 90_000UL;
            var pts = dts + 3_753UL;

            var (avcRefIdc, avcNalType, avcSliceType) = basePattern[i] switch
            {
                "I" => ((byte)3, (byte)5, 7U),
                "P" => ((byte)2, (byte)1, 5U),
                _ => ((byte)0, (byte)1, 6U)
            };
            var avcSlice = VideoBitstreamBuilder.BuildAvcSliceNal(avcRefIdc, avcNalType, 0, avcSliceType, frameNum: (uint)i);
            var avcAu = i == 0
                ? BitWriter.Concat(VideoBitstreamBuilder.BuildAvcAudNal(), avcSps, avcPps, avcSlice, new byte[400])
                : BitWriter.Concat(VideoBitstreamBuilder.BuildAvcAudNal(), avcSlice, new byte[300]);

            var (mvcRefIdc, mvcSliceType, isAnchor) = mvcPattern[i] switch
            {
                "P" when i == 0 => ((byte)3, 5U, true),
                "P" => ((byte)2, 5U, false),
                _ => ((byte)0, 6U, false)
            };
            var mvcSlice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(
                nalRefIdc: mvcRefIdc,
                firstMbInSlice: 0,
                sliceType: mvcSliceType,
                ppsId: 1,
                frameNum: (uint)i,
                nonIdrFlag: !isAnchor,
                viewId: 1,
                anchorPicFlag: isAnchor,
                interViewFlag: true);

            // Place OFMD in packet #2 (i == 1) to exercise NeedsQuickScanMetadata keeping quick-scan alive past packet #1!
            var mvcAu = i switch
            {
                0 => BitWriter.Concat(VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(), mvcSubsetSps, mvcPps, mvcSlice, new byte[360]),
                1 => BitWriter.Concat(VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(), mvcOfmdSei, mvcSlice, new byte[280]),
                _ => BitWriter.Concat(VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(), mvcSlice, new byte[240])
            };

            baseBuilder.AddVideoPes(0x1011, avcAu, pts90k: pts, dts90k: dts, explicitPesPacketLength: 0);
            depBuilder.AddVideoPes(0x1012, mvcAu, pts90k: pts, dts90k: dts, explicitPesPacketLength: 0);

            ssifBuilder.AddVideoPes(0x1011, avcAu, pts90k: pts, dts90k: dts, explicitPesPacketLength: 0);
            ssifBuilder.AddVideoPes(0x1012, mvcAu, pts90k: pts, dts90k: dts, explicitPesPacketLength: 0);
        }

        baseBuilder.AddPcrPacket(10 * 90_000UL);
        depBuilder.AddPcrPacket(10 * 90_000UL);
        ssifBuilder.AddPcrPacket(10 * 90_000UL);

        return (baseBuilder.ToArray(), depBuilder.ToArray(), ssifBuilder.ToArray());
    }
}
