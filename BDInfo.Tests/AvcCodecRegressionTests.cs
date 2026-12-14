using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class AvcCodecRegressionTests
{
    [Fact]
    public void Scan_BaselineProgressiveMultiSliceAndInterlacedTff_MatchExpectedMetadata()
    {
        // Progressive x264 High 4.1, 4 slices/frame, VBR HRD, 24000/1001 fps, 16:9
        var progStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var progAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080, levelIdc: 41, includeNalHrd: true),
            VideoBitstreamBuilder.BuildAvcPpsNal(picScalingMatrixPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, VideoBitstreamBuilder.BuildX264UserDataPayload())),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 2040, sliceType: 7),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 4080, sliceType: 7),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 6120, sliceType: 7));

        string? tag = null;
        TSCodecAVC.Scan(progStream, TestBufferHelper.CreateReadBuffer(progAu), ref tag, isFullScan: false, isEndOfStream: true);

        Assert.True(progStream.IsInitialized);
        Assert.Equal("I", tag);
        Assert.Equal(1920, progStream.Width);
        Assert.Equal(1080, progStream.Height);
        Assert.False(progStream.IsInterlaced);
        Assert.Equal(24000, progStream.FrameRateEnumerator);
        Assert.Equal(1001, progStream.FrameRateDenominator);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, progStream.AspectRatio);
        Assert.True(progStream.IsVBR);
        Assert.Equal("High Profile 4.1", progStream.EncodingProfile);

        var progCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(progStream.ExtendedData);
        Assert.True(progCtx.IsX264);
        Assert.StartsWith("x264 - core", progCtx.EncoderInfo);
        // Encoder identity stays internal so standard BDInfo Description format remains unchanged.
        Assert.DoesNotContain("x264", progStream.Description);

        // Interlaced High 4.1 top-field-first (frame_mbs_only_flag = 0, pic_struct = 3, 25 fps)
        var interStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var interAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSpsNal(
                width: 1920,
                height: 1080,
                frameMbsOnlyFlag: false,
                numUnitsInTick: 1,
                timeScale: 50,
                includeNalHrd: true,
                picStructPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcPpsNal(),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (1U, VideoBitstreamBuilder.BuildAvcPicTimingPayload(picStruct: 3))),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7, fieldPicFlag: false));

        string? interTag = null;
        TSCodecAVC.Scan(interStream, TestBufferHelper.CreateReadBuffer(interAu), ref interTag, isFullScan: false, isEndOfStream: true);

        Assert.True(interStream.IsInitialized);
        Assert.Equal(1920, interStream.Width);
        Assert.Equal(1080, interStream.Height);
        Assert.True(interStream.IsInterlaced);
        Assert.Equal(25, interStream.FrameRateEnumerator);
        Assert.Equal(1, interStream.FrameRateDenominator);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, interStream.AspectRatio);

        var interCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(interStream.ExtendedData);
        Assert.Equal((byte)3, interCtx.PicStruct);
    }

    [Fact]
    public void Scan_TruncatedSpsPrefix_NeitherInitializesStreamNorOverwritesExistingValidSps()
    {
        var fullSpsNal = VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080, includeNalHrd: true);
        Assert.True(fullSpsNal.Length > 20);
        var truncatedSpsNal = fullSpsNal[..14];

        var ppsNal = VideoBitstreamBuilder.BuildAvcPpsNal();
        var sliceNal = VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7);

        // 1. Truncated 14-byte SPS fragment must not initialize the stream.
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? tag = null;
        TSCodecAVC.Scan(
            stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(truncatedSpsNal, ppsNal, sliceNal)),
            ref tag,
            isFullScan: true);

        Assert.False(stream.IsInitialized);
        var ctx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Null(ctx.SeqParameterSets[0]);

        // 2. Valid SPS initializes stream with VUI timing (24000/1001) and HRD (IsVBR = true).
        TSCodecAVC.Scan(
            stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(fullSpsNal, ppsNal, sliceNal)),
            ref tag,
            isFullScan: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal(24000, stream.FrameRateEnumerator);
        Assert.Equal(1001, stream.FrameRateDenominator);
        Assert.True(stream.IsVBR);
        Assert.NotNull(ctx.SeqParameterSets[0]?.Vui.NalHrd);

        // 3. Repeating the 14-byte truncated SPS fragment afterwards must not erase VUI timing or HRD data.
        TSCodecAVC.Scan(
            stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(truncatedSpsNal, sliceNal)),
            ref tag,
            isFullScan: true);

        Assert.Equal(24000, stream.FrameRateEnumerator);
        Assert.Equal(1001, stream.FrameRateDenominator);
        Assert.True(stream.IsVBR);
        Assert.NotNull(ctx.SeqParameterSets[0]?.Vui.NalHrd);
    }

    [Fact]
    public void Scan_TruncatedSeiPayloadOrMissingStopByte_IsRejectedWithoutLockingPartialEncoderInfo()
    {
        var fullX264Payload = VideoBitstreamBuilder.BuildX264UserDataPayload("cabac=1 ref=5 crf=18.0");
        // First 28 bytes of payload ("x264 - core\0" prefix) while declaring full 764-byte payload size.
        var partialX264 = fullX264Payload.AsSpan(0, 28);
        var truncatedSei = VideoBitstreamBuilder.BuildAvcTruncatedSeiNal(
            payloadType: 5,
            declaredPayloadSize: 764,
            partialPayload: partialX264,
            appendTrailingStopByte: true);
        var missingStopByteSei = VideoBitstreamBuilder.BuildAvcSeiNal(
            appendTrailingStopByte: false,
            (5U, fullX264Payload));

        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? tag = null;
        var initAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcSpsNal(),
            VideoBitstreamBuilder.BuildAvcPpsNal(),
            truncatedSei,
            missingStopByteSei,
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7));

        TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(initAu), ref tag, isFullScan: true);

        var ctx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.False(ctx.IsX264);
        Assert.Equal(string.Empty, ctx.EncoderInfo);

        // Subsequent complete SEI unit populates full encoder info cleanly.
        var validSeiAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (5U, fullX264Payload)),
            VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, 0, 5, frameNum: 1));
        TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(validSeiAu), ref tag, isFullScan: true);

        Assert.True(ctx.IsX264);
        Assert.Contains("crf=18.0", ctx.EncoderInfo);
    }

    [Fact]
    public void Scan_HighProfilePpsWithScalingMatricesAnd444OutOfOrder_ValidatesFullPpsSyntax()
    {
        // Truncated PPS without RBSP trailing bits is rejected.
        var badStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? tag = null;
        var badPps = VideoBitstreamBuilder.BuildAvcPpsNal(
            picScalingMatrixPresentFlag: true,
            appendTrailingBits: false);
        TSCodecAVC.Scan(
            badStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(VideoBitstreamBuilder.BuildAvcSpsNal(), badPps)),
            ref tag,
            isFullScan: true);
        var badCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(badStream.ExtendedData);
        Assert.Null(badCtx.PicParameterSets[0]);

        // Out-of-order High 4:4:4 Predictive PPS (12 scaling lists) arriving before its 4:4:4 SPS succeeds.
        var stream444 = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var pps444 = VideoBitstreamBuilder.BuildAvcPpsNal(
            ppsId: 0,
            spsId: 0,
            transform8X8ModeFlag: true,
            picScalingMatrixPresentFlag: true,
            chromaFormatIdc: 3,
            secondChromaQpIndexOffset: 1);
        var sps444 = VideoBitstreamBuilder.BuildAvcSpsNal(
            spsId: 0,
            profileIdc: 244,
            chromaFormatIdc: 3,
            width: 1920,
            height: 1080);
        var slice444 = VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7);

        TSCodecAVC.Scan(
            stream444,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(pps444, sps444, slice444)),
            ref tag,
            isFullScan: true);

        var ctx444 = Assert.IsType<TSCodecAVC.ExtendedDataSet>(stream444.ExtendedData);
        Assert.NotNull(ctx444.PicParameterSets[0]);
        Assert.True(stream444.IsInitialized);
    }

    [Fact]
    public void Scan_DynamicParameterSwitchAndContainerProvenance_UpdateBitstreamFieldsAndPreserveContainerValues()
    {
        var clipStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var bitstreamPlaylistStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        var containerPlaylistStream = new TSVideoStream
        {
            PID = 0x1011,
            StreamType = TSStreamType.AVC_VIDEO,
            VideoFormat = TSVideoFormat.VIDEOFORMAT_1080p,
            FrameRate = TSFrameRate.FRAMERATE_23_976,
            AspectRatio = TSAspectRatio.ASPECT_16_9
        };

        // Initial 1080p23.976 High 4.1
        string? tag = null;
        var au1080 = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcSpsNal(spsId: 0, levelIdc: 41, width: 1920, height: 1080, numUnitsInTick: 1001, timeScale: 48000),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 0, spsId: 0),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7, ppsId: 0));
        TSCodecAVC.Scan(clipStream, TestBufferHelper.CreateReadBuffer(au1080), ref tag, isFullScan: false);
        TSCodecAVC.SyncToPlaylistStream(clipStream, bitstreamPlaylistStream);
        TSCodecAVC.SyncToPlaylistStream(clipStream, containerPlaylistStream);

        Assert.Equal(1920, clipStream.Width);
        Assert.Equal(1080, bitstreamPlaylistStream.Height);

        // Mid-stream switch to 720p50 High 3.2 on SPS 0
        var au720 = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcSpsNal(spsId: 0, levelIdc: 32, width: 1280, height: 720, numUnitsInTick: 1, timeScale: 100),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 0, spsId: 0),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7, ppsId: 0));
        TSCodecAVC.Scan(clipStream, TestBufferHelper.CreateReadBuffer(au720), ref tag, isFullScan: true);
        TSCodecAVC.SyncToPlaylistStream(clipStream, bitstreamPlaylistStream);
        TSCodecAVC.SyncToPlaylistStream(clipStream, containerPlaylistStream);

        Assert.Equal(1280, clipStream.Width);
        Assert.Equal(720, clipStream.Height);
        Assert.Equal(50, clipStream.FrameRateEnumerator);
        Assert.Equal(1, clipStream.FrameRateDenominator);
        Assert.Equal("High Profile 3.2", clipStream.EncodingProfile);

        // Bitstream-derived playlist stream updates atomically; container-assigned Height/FrameRate stay preserved
        // while Width (not carried by VideoFormat) updates from the bitstream.
        Assert.Equal(1280, bitstreamPlaylistStream.Width);
        Assert.Equal(720, bitstreamPlaylistStream.Height);
        Assert.Equal(50, bitstreamPlaylistStream.FrameRateEnumerator);
        Assert.Equal(1280, containerPlaylistStream.Width);
        Assert.Equal(1080, containerPlaylistStream.Height);
        Assert.Equal(24000, containerPlaylistStream.FrameRateEnumerator);

        var clipCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(clipStream.ExtendedData);
        var plCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(bitstreamPlaylistStream.ExtendedData);
        Assert.Equal(1, clipCtx.FormatChangeCount);
        Assert.Equal(1, plCtx.FormatChangeCount);
    }

    [Fact]
    public void Scan_FullScanCapturesLateSeiPastLeaderWindow()
    {
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? tag = null;

        // Packet 1: initialize without any SEI.
        var initAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcSpsNal(picStructPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcPpsNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7));
        TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(initAu), ref tag, isFullScan: false);
        Assert.True(stream.IsInitialized);

        //Packets 2..310: plain P-slices without SEI (past the 300-packet leader sampling limit).
        var plainSlice = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, 0, 5, frameNum: 1));
        for (var i = 0; i < 310; i++)
        {
            TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(plainSlice), ref tag, isFullScan: false);
        }

        // Packet 312: SEI placed after 6 KiB of filler/slices (past FastScanChunkBytes = 4096 and past 300 packets).
        var lateSeiAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, 0, 5, frameNum: 2),
            new byte[6000],
            VideoBitstreamBuilder.BuildAvcSeiNal(
                true,
                (5U, VideoBitstreamBuilder.BuildX264UserDataPayload("late_full_scan=1")),
                (1U, VideoBitstreamBuilder.BuildAvcPicTimingPayload(picStruct: 0))));

        // Quick scan (isFullScan: false) skips late metadata past packet 300.
        TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(lateSeiAu), ref tag, isFullScan: false);
        var ctx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.False(ctx.IsX264);

        // Full scan (isFullScan: true) inspects the full PES buffer and captures both SEIs.
        TSCodecAVC.Scan(stream, TestBufferHelper.CreateReadBuffer(lateSeiAu), ref tag, isFullScan: true);
        Assert.True(ctx.IsX264);
        Assert.Contains("late_full_scan=1", ctx.EncoderInfo);
        Assert.Equal((byte)0, ctx.PicStruct);
    }
}
