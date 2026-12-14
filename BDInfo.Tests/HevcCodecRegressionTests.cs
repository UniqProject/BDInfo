using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class HevcCodecRegressionTests
{
    [Fact]
    public void Scan_BaselineMain10High51Hdr10WithX265Info_MatchesExpectedReportAndInternalEncoderInfo()
    {
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var au = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcVpsNal(profileIdc: 2, tierFlag: true, levelIdc: 153),
            VideoBitstreamBuilder.BuildHevcSpsNal(
                profileIdc: 2,
                tierFlag: true,
                levelIdc: 153,
                width: 3840,
                height: 2160,
                bitDepthLumaMinus8: 2,
                colourPrimaries: 9,
                transferCharacteristics: 16,
                matrixCoefficients: 9,
                numUnitsInTick: 1001,
                timeScale: 24000),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (5U, VideoBitstreamBuilder.BuildX265UserDataPayload()),
                (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
                (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400))),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        string? tag = null;
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(au), ref tag, isFullScan: true, isEndOfStream: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal("I", tag);
        Assert.Equal(3840, stream.Width);
        Assert.Equal(2160, stream.Height);
        Assert.False(stream.IsInterlaced);
        Assert.Equal(24000, stream.FrameRateEnumerator);
        Assert.Equal(1001, stream.FrameRateDenominator);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, stream.AspectRatio);
        Assert.Equal("Main 10 @ Level 5.1 @ High", stream.EncodingProfile);

        var desc = stream.Description;
        Assert.Contains("2160p", desc);
        Assert.Contains("23.976 fps", desc);
        Assert.Contains("10 bits", desc);
        Assert.Contains("BT.2020", desc);
        Assert.Contains("HDR10", desc);
        Assert.Contains("Display P3", desc);
        Assert.Contains("1000nits", desc);
        Assert.Contains("Maximum Content Light Level: 1000 cd / m2", desc);
        Assert.Contains("Maximum Frame-Average Light Level: 400 cd/m2", desc);
        Assert.DoesNotContain("x265", desc);

        var ctx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.True(ctx.IsX265);
        Assert.StartsWith("x265 (build", ctx.EncoderInfo);
    }

    [Fact]
    public void Scan_DualSpsWithUnused4kHdrPreceding1080pSdr_SelectsReferencedSpsAtFirstValidSlice()
    {
        // Mirrors `dual-sps.hevc` from the audit report:
        // Unused SPS 1 (3840x2160 Main 10 HDR10) arrives before SPS 0 (1920x1080 Main 8-bit BT.709 SDR).
        // PPS 0 -> SPS 0; first slice -> PPS 0.
        var unusedSps1 = VideoBitstreamBuilder.BuildHevcSpsNal(
            spsId: 1,
            profileIdc: 2,
            tierFlag: true,
            levelIdc: 153,
            width: 3840,
            height: 2160,
            bitDepthLumaMinus8: 2,
            colourPrimaries: 9,
            transferCharacteristics: 16,
            matrixCoefficients: 9);

        var activeSps0 = VideoBitstreamBuilder.BuildHevcSpsNal(
            spsId: 0,
            profileIdc: 1,
            tierFlag: false,
            levelIdc: 120,
            width: 1920,
            height: 1080,
            bitDepthLumaMinus8: 0,
            colourPrimaries: 1,
            transferCharacteristics: 1,
            matrixCoefficients: 1);

        var vps = VideoBitstreamBuilder.BuildHevcVpsNal(profileIdc: 1, tierFlag: false, levelIdc: 120);
        var pps0 = VideoBitstreamBuilder.BuildHevcPpsNal(ppsId: 0, spsId: 0);
        var slice0 = VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2, ppsId: 0);
        var slice1 = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1, ppsId: 0);

        // Test multi-PES arrival where unused SPS 1 even arrives in an earlier PES before SPS 0 + PPS 0 + slice.
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? tag = null;
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(vps, unusedSps1)), ref tag, isFullScan: false);
        Assert.False(stream.IsInitialized);

        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(activeSps0, pps0, slice0)), ref tag, isFullScan: false);
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(slice1), ref tag, isFullScan: false);

        Assert.True(stream.IsInitialized);
        Assert.Equal(1920, stream.Width);
        Assert.Equal(1080, stream.Height);
        Assert.Equal("Main @ Level 4 @ Main", stream.EncodingProfile);
        Assert.Contains("1080p", stream.Description);
        Assert.Contains("BT.709", stream.Description);
        Assert.DoesNotContain("HDR10", stream.Description);

        var ctx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.Equal(0, ctx.ActiveSpsId);
    }

    [Fact]
    public void Scan_DynamicHevcSpsReplacement_UpdatesStreamAndSyncedPlaylistAtomically()
    {
        var clipStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var playlistStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? tag = null;

        // Initial 2160p23.976 HDR10
        var vps = VideoBitstreamBuilder.BuildHevcVpsNal();
        var sps2160 = VideoBitstreamBuilder.BuildHevcSpsNal(
            spsId: 0,
            profileIdc: 2,
            tierFlag: true,
            levelIdc: 153,
            width: 3840,
            height: 2160,
            bitDepthLumaMinus8: 2,
            numUnitsInTick: 1001,
            timeScale: 24000);
        var pps0 = VideoBitstreamBuilder.BuildHevcPpsNal(ppsId: 0, spsId: 0);
        var idrSlice = VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2, ppsId: 0);
        var trailSlice = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1, ppsId: 0);

        TSCodecHEVC.Scan(clipStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(vps, sps2160, pps0, idrSlice)), ref tag, isFullScan: true);
        TSCodecHEVC.Scan(clipStream, TestBufferHelper.CreateReadBuffer(trailSlice), ref tag, isFullScan: true);
        TSCodecHEVC.SyncToPlaylistStream(clipStream, playlistStream);

        Assert.True(clipStream.IsInitialized);
        Assert.Equal(3840, playlistStream.Width);
        Assert.Equal(24000, playlistStream.FrameRateEnumerator);
        Assert.Equal(1001, playlistStream.FrameRateDenominator);

        // Replacement SPS 0 for 1080p24 SDR
        var sps1080 = VideoBitstreamBuilder.BuildHevcSpsNal(
            spsId: 0,
            profileIdc: 1,
            tierFlag: false,
            levelIdc: 120,
            width: 1920,
            height: 1080,
            bitDepthLumaMinus8: 0,
            colourPrimaries: 1,
            transferCharacteristics: 1,
            matrixCoefficients: 1,
            numUnitsInTick: 1,
            timeScale: 24);

        TSCodecHEVC.Scan(clipStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(sps1080, pps0, idrSlice)), ref tag, isFullScan: true);
        TSCodecHEVC.SyncToPlaylistStream(clipStream, playlistStream);

        Assert.Equal(1920, clipStream.Width);
        Assert.Equal(1080, clipStream.Height);
        Assert.Equal(24, clipStream.FrameRateEnumerator);
        Assert.Equal(1, clipStream.FrameRateDenominator);
        Assert.Equal(1920, playlistStream.Width);
        Assert.Equal(1080, playlistStream.Height);
        Assert.Equal(24, playlistStream.FrameRateEnumerator);
        Assert.Equal(1, playlistStream.FrameRateDenominator);
        Assert.Contains("BT.709", playlistStream.Description);

        var ctx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(clipStream.ExtendedData);
        Assert.Equal(1, ctx.FormatChangeCount);
    }

    [Fact]
    public void Scan_AnamorphicSarAndTimingMultipliersAndVpsTimingFallback_Report16By9And24Fps()
    {
        // Anamorphic 1440x1080 with 4:3 SAR (Table E.1 aspect_ratio_idc = 14) and 48 Hz clock with 2 ticks/POC diff -> 16:9 @ 24 fps.
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var anamorphicAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcVpsNal(profileIdc: 1, tierFlag: false, levelIdc: 120),
            VideoBitstreamBuilder.BuildHevcSpsNal(
                profileIdc: 1,
                tierFlag: false,
                levelIdc: 120,
                width: 1440,
                height: 1080,
                bitDepthLumaMinus8: 0,
                aspectRatioInfoPresent: true,
                aspectRatioIdc: 14, // 4:3 SAR => (1440 * 4) / (1080 * 3) = 16 / 9
                colourPrimaries: 1,
                transferCharacteristics: 1,
                matrixCoefficients: 1,
                timingInfoPresent: true,
                numUnitsInTick: 1,
                timeScale: 48,
                pocProportionalToTiming: true,
                numTicksPocDiffOneMinus1: 1), // 2 ticks per frame => 48 / 2 = 24 fps
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        string? tag = null;
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(anamorphicAu), ref tag, isFullScan: true, isEndOfStream: true);

        Assert.True(stream.IsInitialized);
        Assert.Equal(1440, stream.Width);
        Assert.Equal(1080, stream.Height);
        Assert.Equal(TSAspectRatio.ASPECT_16_9, stream.AspectRatio);
        Assert.Equal(24, stream.FrameRateEnumerator);
        Assert.Equal(1, stream.FrameRateDenominator);
        Assert.Contains("24 fps", stream.Description);
        Assert.Contains("16:9", stream.Description);

        // VPS timing fallback when SPS VUI omits timing_info_present_flag.
        var vpsFallbackStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var vpsFallbackAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcVpsNal(
                vpsTimingInfoPresent: true,
                numUnitsInTick: 1001,
                timeScale: 48000,
                pocProportionalToTiming: true,
                numTicksPocDiffOneMinus1: 1),
            VideoBitstreamBuilder.BuildHevcSpsNal(width: 1920, height: 1080, timingInfoPresent: false),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        TSCodecHEVC.Scan(vpsFallbackStream, TestBufferHelper.CreateReadBuffer(vpsFallbackAu), ref tag, isFullScan: true, isEndOfStream: true);
        Assert.Equal(24000, vpsFallbackStream.FrameRateEnumerator);
        Assert.Equal(1001, vpsFallbackStream.FrameRateDenominator);
    }

    [Fact]
    public void Scan_RpsOverflowTrailingBitGapsVpsHrdInheritanceAndSeiFields_AreValidatedAndRetained()
    {
        string? tag = null;

        // 1. RPS unsigned addition wrap-around: 0xFFFF_FFFE (leadingZeroBits == 31, valid in TryReadUe) + 4 == 2 in 32-bit uint,
        // which wrapped under MaxDpbSize (16) before widening to ulong.
        var rpsStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var wrappedRpsSps = VideoBitstreamBuilder.BuildHevcSpsNal(
            customShortTermRps: (NumNegativePics: 0xFFFF_FFFEU, NumPositivePics: 4U, WrittenEntryCount: 2U));
        TSCodecHEVC.Scan(rpsStream, TestBufferHelper.CreateReadBuffer(wrappedRpsSps), ref tag, isFullScan: true);
        var rpsCtx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(rpsStream.ExtendedData);
        Assert.Null(rpsCtx.SeqParameterSets[0]);

        // 2. Parameter sets without RBSP trailing stop bits are rejected.
        var truncStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var badVps = VideoBitstreamBuilder.BuildHevcVpsNal(appendTrailingBits: false);
        var badSps = VideoBitstreamBuilder.BuildHevcSpsNal(appendTrailingBits: false);
        var badPps = VideoBitstreamBuilder.BuildHevcPpsNal(appendTrailingBits: false);
        TSCodecHEVC.Scan(
            truncStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(badVps, badSps, badPps)),
            ref tag,
            isFullScan: true);
        var truncCtx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(truncStream.ExtendedData);
        Assert.Null(truncCtx.VideoParamSets[0]);
        Assert.Null(truncCtx.SeqParameterSets[0]);
        Assert.Null(truncCtx.PicParameterSets[0]);

        // 3. VPS with 2 HRD entries where entry 1 has cprms_present_flag[1] == 0 inherits common HRD fields cleanly,
        // and PIC_TIMING + RECOVERY_POINT SEIs retain their parsed values.
        var validStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var multiHrdVps = VideoBitstreamBuilder.BuildHevcVpsNal(
            vpsTimingInfoPresent: true,
            hrdCount: 2,
            secondHrdInheritsCommon: true);
        var validSps = VideoBitstreamBuilder.BuildHevcSpsNal(frameFieldInfoPresentFlag: true);
        var validPps = VideoBitstreamBuilder.BuildHevcPpsNal();
        var sei = VideoBitstreamBuilder.BuildHevcSeiNal(
            39,
            true,
            (1U, VideoBitstreamBuilder.BuildHevcPicTimingPayload(picStruct: 3, sourceScanType: 0, duplicateFlag: true)),
            (6U, VideoBitstreamBuilder.BuildHevcRecoveryPointPayload(recoveryPocCnt: -4, exactMatchFlag: true, brokenLinkFlag: false)));
        var slice = VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2);

        TSCodecHEVC.Scan(
            validStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(multiHrdVps, validSps, validPps, sei, slice)),
            ref tag,
            isFullScan: true,
            isEndOfStream: true);

        var validCtx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(validStream.ExtendedData);
        Assert.NotNull(validCtx.VideoParamSets[0]);
        Assert.Equal((byte)3, validCtx.PicStruct);
        Assert.Equal((byte)0, validCtx.SourceScanType);
        Assert.True(validCtx.DuplicateFlag);
        Assert.True(validCtx.HasOpenGopRecoveryPoints);
        Assert.Equal(-4, validCtx.LastRecoveryPocCnt);
        Assert.True(validCtx.RecoveryExactMatchFlag);
        Assert.False(validCtx.RecoveryBrokenLinkFlag);
    }

    [Fact]
    public void Scan_HeaderOnlyUnspec63AndTruncatedRpu_DoNotTriggerFalseDolbyVisionDetection()
    {
        var baseAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcVpsNal(),
            VideoBitstreamBuilder.BuildHevcSpsNal(),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        // Header-only type 63 NAL (00 00 00 01 7E 01) and truncated 6-byte type 62 RPU NAL
        byte[] headerOnlyUnspec63 = [0x00, 0x00, 0x00, 0x01, 0x7E, 0x01];
        var validRpu = VideoBitstreamBuilder.BuildValidDolbyVisionRpuNal();
        var truncatedRpu = validRpu[..11]; // header + 5 bytes (< 10 RBSP bytes and missing trailing CRC/stop bit)

        var sdrOrHdr10Stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? tag = null;
        TSCodecHEVC.Scan(
            sdrOrHdr10Stream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(baseAu, headerOnlyUnspec63, truncatedRpu)),
            ref tag,
            isFullScan: true,
            isEndOfStream: true);

        var ctx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(sdrOrHdr10Stream.ExtendedData);
        Assert.False(ctx.IsDolbyVision);
        Assert.False(ctx.HasDolbyVisionEnhancementLayer);
        Assert.DoesNotContain("Dolby Vision", sdrOrHdr10Stream.Description);

        // Valid RPU + UNSPEC63 wrapping a valid inner EL SPS accurately enables Dolby Vision + Enhancement Layer.
        var dvStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        var innerElSps = VideoBitstreamBuilder.BuildHevcSpsNal(width: 1920, height: 1080);
        var validUnspec63 = VideoBitstreamBuilder.BuildDolbyVisionEnhancementNal(innerElSps);

        TSCodecHEVC.Scan(
            dvStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(baseAu, validUnspec63, validRpu)),
            ref tag,
            isFullScan: true,
            isEndOfStream: true);

        var dvCtx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(dvStream.ExtendedData);
        Assert.True(dvCtx.IsDolbyVision);
        Assert.True(dvCtx.HasDolbyVisionEnhancementLayer);
        Assert.Contains("Dolby Vision", dvStream.Description);
    }

    [Fact]
    public void Scan_FullScanCapturesMetadataAtPacket301PlusAndWarmFastPathAllocatesZeroBytes()
    {
        var stream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? tag = null;

        // Initialize across 2 packets without HDR SEI or x265 SEI.
        var initAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcVpsNal(),
            VideoBitstreamBuilder.BuildHevcSpsNal(),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(initAu), ref tag, isFullScan: false);

        var warmPacket = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1),
            new byte[8192]);

        // Advance past packet 300.
        for (var i = 0; i < 305; i++)
        {
            tag = null;
            TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(warmPacket), ref tag, isFullScan: false);
        }

        Assert.True(stream.IsInitialized);

        // Verify zero managed heap allocations across 200 warm 8 KiB fast-path packet scans after packet 300.
        var reusableBuffer = new TSStreamBuffer();
        reusableBuffer.Add(warmPacket, 0, warmPacket.Length);

        // Warm JIT before measuring thread allocations.
        for (var i = 0; i < 10; i++)
        {
            tag = null;
            reusableBuffer.BeginRead();
            TSCodecHEVC.Scan(stream, reusableBuffer, ref tag, isFullScan: false);
        }

        // Measure two consecutive 100-call windows and take the minimum so a one-time ArrayPool.Shared
        // bucket refill caused by parallel xUnit test threads cannot produce a false positive.
        static long MeasureWarmWindow(TSVideoStream targetStream, TSStreamBuffer buffer)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                string? iterTag = null;
                buffer.BeginRead();
                TSCodecHEVC.Scan(targetStream, buffer, ref iterTag, isFullScan: false);
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var allocatedDelta = Math.Min(
            MeasureWarmWindow(stream, reusableBuffer),
            MeasureWarmWindow(stream, reusableBuffer));
        tag = null;
        reusableBuffer.BeginRead();
        TSCodecHEVC.Scan(stream, reusableBuffer, ref tag, isFullScan: false);
        Assert.Equal(0L, allocatedDelta);
        Assert.Equal("P", tag);

        // Now place mastering display, MaxCLL/MaxFALL, and x265 SEI past packet 300 AND in the middle of a 12 KiB PES
        // (outside both the 4 KiB prefix and 2 KiB tail windows).
        var lateHdrPacket = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1),
            new byte[5500],
            VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (5U, VideoBitstreamBuilder.BuildX265UserDataPayload("late_packet=515")),
                (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
                (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400))),
            new byte[5500]);

        // Quick scan after packet 300 intentionally skips full-buffer metadata sampling.
        tag = null;
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(lateHdrPacket), ref tag, isFullScan: false);
        var ctx = Assert.IsType<TSCodecHEVC.ExtendedDataSet>(stream.ExtendedData);
        Assert.False(ctx.LightLevelAvailable);
        Assert.False(ctx.IsX265);

        // Full scan inspects the entire PES and captures all three metadata items.
        tag = null;
        TSCodecHEVC.Scan(stream, TestBufferHelper.CreateReadBuffer(lateHdrPacket), ref tag, isFullScan: true);
        Assert.True(ctx.LightLevelAvailable);
        Assert.Equal(1000U, ctx.MaximumContentLightLevel);
        Assert.Equal(400U, ctx.MaximumFrameAverageLightLevel);
        Assert.Equal("Display P3", ctx.MasteringDisplayColorPrimaries);
        Assert.True(ctx.IsX265);
        Assert.Contains("late_packet=515", ctx.EncoderInfo);
    }
}
