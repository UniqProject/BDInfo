using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class CodecBoundaryFuzzRegressionTests
{
    [Fact]
    public void AvcAndHevc_TruncatedPrefixesAndBoundaryCrossings_NeverThrowOrExceedBufferLength()
    {
        var avcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080, includeNalHrd: true),
            VideoBitstreamBuilder.BuildAvcPpsNal(picScalingMatrixPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcSeiNal(
                true,
                (5U, VideoBitstreamBuilder.BuildX264UserDataPayload()),
                (1U, VideoBitstreamBuilder.BuildAvcPicTimingPayload(picStruct: 0))),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7));

        // Sweep every prefix length 0..avcAu.Length across cold and warm paths.
        for (var len = 0; len <= avcAu.Length; len++)
        {
            var coldStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
            var buffer = TestBufferHelper.CreateReadBuffer(avcAu.AsSpan(0, len));
            string? tag = null;
            TSCodecAVC.Scan(coldStream, buffer, ref tag, isFullScan: false);
            Assert.InRange(buffer.Position, 0, buffer.Length);
        }

        var hevcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcVpsNal(vpsTimingInfoPresent: true, hrdCount: 2, secondHrdInheritsCommon: true),
            VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160, includeHrd: true),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (4U, VideoBitstreamBuilder.BuildHevcHdr10PlusItuTt35Payload()),
                (5U, VideoBitstreamBuilder.BuildX265UserDataPayload()),
                (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
                (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400))),
            VideoBitstreamBuilder.BuildValidDolbyVisionRpuNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        for (var len = 0; len <= hevcAu.Length; len++)
        {
            var coldStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
            var buffer = TestBufferHelper.CreateReadBuffer(hevcAu.AsSpan(0, len));
            string? tag = null;
            TSCodecHEVC.Scan(coldStream, buffer, ref tag, isFullScan: false);
            Assert.InRange(buffer.Position, 0, buffer.Length);
        }

        // Shift Annex B start codes directly across the 64, 512, 2048, and 4096-byte fast-path boundaries on warm streams.
        var warmAvc = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? initAvcTag = null;
        TSCodecAVC.Scan(warmAvc, TestBufferHelper.CreateReadBuffer(avcAu), ref initAvcTag, isFullScan: false);
        Assert.True(warmAvc.IsInitialized);

        var warmHevc = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? initHevcTag = null;
        TSCodecHEVC.Scan(warmHevc, TestBufferHelper.CreateReadBuffer(hevcAu), ref initHevcTag, isFullScan: false, isEndOfStream: true);
        Assert.True(warmHevc.IsInitialized);

        var avcSlice = VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, firstMbInSlice: 0, sliceType: 5, frameNum: 1);
        var hevcSlice = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1);

        int[] boundaries = [64, 512, 2048, 4096];
        foreach (var boundary in boundaries)
        {
            for (var shift = -6; shift <= 6; shift++)
            {
                var padLen = Math.Max(0, boundary + shift);
                var avcShifted = BitWriter.Concat(new byte[padLen], avcSlice, new byte[64]);
                var avcBuf = TestBufferHelper.CreateReadBuffer(avcShifted);
                string? avcTag = null;
                TSCodecAVC.Scan(warmAvc, avcBuf, ref avcTag, isFullScan: false);
                Assert.Equal("P", avcTag);
                Assert.InRange(avcBuf.Position, 0, avcBuf.Length);

                var hevcShifted = BitWriter.Concat(new byte[padLen], hevcSlice, new byte[64]);
                var hevcBuf = TestBufferHelper.CreateReadBuffer(hevcShifted);
                string? hevcTag = null;
                TSCodecHEVC.Scan(warmHevc, hevcBuf, ref hevcTag, isFullScan: false);
                Assert.Equal("P", hevcTag);
                Assert.InRange(hevcBuf.Position, 0, hevcBuf.Length);
            }
        }

        var mvcNestedOfmd = VideoBitstreamBuilder.BuildMvcScalableNestingPayload(
            operationPointFlag: false,
            allViewComponentsInAu: false,
            viewIds: [1],
            nestedMessages:
            [
                (5U, VideoBitstreamBuilder.BuildBlurayOfmdUserDataPayload(
                    sequenceCount: 8,
                    framesInGop: 4,
                    planeOffsets: new Dictionary<int, sbyte[]> { [0] = [4, 5, -2, 0] }))
            ]);
        var mvcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildMvcDependentDelimiterNal(),
            VideoBitstreamBuilder.BuildMvcSubsetSpsNal(spsId: 1, width: 1920, height: 1080),
            VideoBitstreamBuilder.BuildAvcPpsNal(ppsId: 1, spsId: 1, picScalingMatrixPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcSeiNal(true, (37U, mvcNestedOfmd)),
            VideoBitstreamBuilder.BuildMvcSliceExtensionNal(3, firstMbInSlice: 0, sliceType: 5, ppsId: 1, nonIdrFlag: false, anchorPicFlag: true));

        for (var len = 0; len <= mvcAu.Length; len++)
        {
            var coldMvc = new TSVideoStream { PID = 0x1012, StreamType = TSStreamType.MVC_VIDEO };
            var buffer = TestBufferHelper.CreateReadBuffer(mvcAu.AsSpan(0, len));
            string? tag = null;
            TSCodecMVC.Scan(coldMvc, buffer, ref tag, isFullScan: false);
            Assert.InRange(buffer.Position, 0, buffer.Length);
        }

        var warmMvc = new TSVideoStream { PID = 0x1012, StreamType = TSStreamType.MVC_VIDEO };
        string? initMvcTag = null;
        TSCodecMVC.Scan(warmMvc, TestBufferHelper.CreateReadBuffer(mvcAu), ref initMvcTag, isFullScan: false);
        Assert.True(warmMvc.IsInitialized);

        var mvcSlice = VideoBitstreamBuilder.BuildMvcSliceExtensionNal(2, firstMbInSlice: 0, sliceType: 6, ppsId: 1, frameNum: 1);
        foreach (var boundary in boundaries)
        {
            for (var shift = -6; shift <= 6; shift++)
            {
                var padLen = Math.Max(0, boundary + shift);
                var mvcShifted = BitWriter.Concat(new byte[padLen], mvcSlice, new byte[64]);
                var mvcBuf = TestBufferHelper.CreateReadBuffer(mvcShifted);
                string? mvcTag = null;
                TSCodecMVC.Scan(warmMvc, mvcBuf, ref mvcTag, isFullScan: false);
                Assert.Equal("B", mvcTag);
                Assert.InRange(mvcBuf.Position, 0, mvcBuf.Length);
            }
        }
    }

    [Fact]
    public void Ac3AndEac3_TruncatedPrefixesUnalignedOffsetsAndMaliciousVariableBits_NeverThrowOrExceedBufferLength()
    {
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 6,
            srCode: 0,
            frameSizeCode: 36,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            dsurexmod: 2);
        var eac3DepAtmos = Ac3CodecRegressionTests.BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 1024,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 6,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0240,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16],
            rawBodyAfterBsi: Ac3CodecRegressionTests.BuildEmdfContainer(
                (11U, true, Ac3CodecRegressionTests.BuildOamdPayload(
                    totalObjects: 16,
                    dynObjectOnly: false,
                    stdBedMask: 0x003F,
                    dynamicObjectCount: 6)),
                (12U, true, new byte[260]),
                (14U, false, Ac3CodecRegressionTests.BuildJocPayload(1, 15, 32))));

        var combinedAu = BitWriter.Concat(ac3Core, eac3DepAtmos);

        // Sweep every prefix length 0..combinedAu.Length across AC3_AUDIO and AC3_PLUS_AUDIO.
        for (var len = 0; len <= combinedAu.Length; len += len < 128 ? 1 : 17)
        {
            foreach (var streamType in new[] { TSStreamType.AC3_AUDIO, TSStreamType.AC3_PLUS_AUDIO })
            {
                var stream = new TSAudioStream { PID = 0x1100, StreamType = streamType };
                var buffer = TestBufferHelper.CreateReadBuffer(combinedAu.AsSpan(0, len));
                string? tag = null;
                TSCodecAC3.Scan(stream, buffer, ref tag);
                Assert.InRange(buffer.Position, 0, buffer.Length);
            }
        }

        // Sweep unaligned leading garbage + malicious EMDF syncwords followed by all-0xFF variable_bits overflow attempts.
        var malicious = new byte[256];
        malicious.AsSpan().Fill(0xFF);
        malicious[0] = 0x0B;
        malicious[1] = 0x77;
        malicious[2] = 0x00;
        malicious[3] = 0x7F; // frmsiz = 127 -> 256 bytes
        malicious[4] = 0x3F; // fscod = 0, numblkscod = 3, acmod = 7, lfeon = 1
        malicious[5] = (16 << 3) | 0x07; // bsid = 16
        malicious[12] = 0x58;
        malicious[13] = 0x38;
        malicious[14] = 0x00;
        malicious[15] = 0x80; // emdf_container_size = 128, followed by all 0xFF variable_bits

        for (var len = 0; len <= malicious.Length; len++)
        {
            var stream = new TSAudioStream { PID = 0x1100, StreamType = TSStreamType.AC3_PLUS_AUDIO };
            var buffer = TestBufferHelper.CreateReadBuffer(malicious.AsSpan(0, len));
            string? tag = null;
            TSCodecAC3.Scan(stream, buffer, ref tag);
            Assert.InRange(buffer.Position, 0, buffer.Length);
            Assert.False(stream.HasExtensions);
        }
    }

    [Fact]
    public void TrueHd_TruncatedPrefixesUnalignedOffsetsAndMaliciousExtensions_NeverThrowOrExceedBufferLength()
    {
        var atmosPayload = TrueHdCodecRegressionTests.Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 15,
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x0006,
            isfIndex: 2,
            dynamicObjectCount: 4);
        var thdAtmosAu = TrueHdCodecRegressionTests.BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: atmosPayload,
            includeSubstream3Restart: true);
        var thdDeltaAu = TrueHdCodecRegressionTests.BuildTrueHdDeltaAu(substreams: 4);
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 16,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);

        var combined = BitWriter.Concat([0x99, 0xF8, 0x72], thdAtmosAu, thdDeltaAu, ac3Core);

        // Sweep every prefix length across cold TrueHD + Core combined stream and EOF finalization.
        for (var len = 0; len <= combined.Length; len += len < 160 ? 1 : 13)
        {
            var stream = new TSAudioStream { PID = 0x1100, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
            var buffer = TestBufferHelper.CreateReadBuffer(combined.AsSpan(0, len));
            string? tag = null;
            TSCodecTrueHD.Scan(stream, buffer, ref tag);
            Assert.InRange(buffer.Position, 0, buffer.Length);
            TSCodecTrueHD.CompleteStreamAtEof(stream);
        }

        // Sweep malicious 0xF8726FBA major sync with max extra_channel_meaning_length = 15 (32 extra bytes) and all-0xFF payload.
        var malicious = new byte[128];
        malicious.AsSpan().Fill(0xFF);
        malicious[0] = 0xF8;
        malicious[1] = 0x72;
        malicious[2] = 0x6F;
        malicious[3] = 0xBA;
        malicious[4] = 0x00; // ratebits = 0
        malicious[8] = 0xB7;
        malicious[9] = 0x52; // signature = 0xB752

        for (var len = 0; len <= malicious.Length; len++)
        {
            var stream = new TSAudioStream { PID = 0x1100, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
            var buffer = TestBufferHelper.CreateReadBuffer(malicious.AsSpan(0, len));
            string? tag = null;
            TSCodecTrueHD.Scan(stream, buffer, ref tag);
            Assert.InRange(buffer.Position, 0, buffer.Length);
            Assert.False(stream.IsInitialized);
            Assert.False(stream.HasExtensions);
        }
    }

    [Fact]
    public void DtsAndDtsHd_TruncatedPrefixesUnalignedOffsetsAndMaliciousHeaders_NeverThrowOrInitializeCorruptState()
    {
        var dtsCore = DtsCodecRegressionTests.BuildDtsCoreFrame(
            amode: 9,
            srCode: 13,
            rateCode: 24,
            lfeFlag: 1,
            pcmRes: 6,
            vernum: 6,
            rawDialNorm: 11,
            crcPresent: true,
            extAudioPresent: true,
            extAudioId: 0,
            extensionPayload: DtsCodecRegressionTests.BuildCoreXChExtension(96));
        var xllImax = DtsCodecRegressionTests.BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: 0x01BF,
            bandPayload: new byte[48],
            trailingExtraData: DtsCodecRegressionTests.BuildAlternateDtsXExtension(TSCodecDTSHD.SyncWordDtsXImax0));
        var exss = DtsCodecRegressionTests.BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllImax);

        var combined = BitWriter.Concat([0x7F, 0xFE, 0x64, 0x58], dtsCore, exss);

        // Sweep every prefix length across DTS_AUDIO, DTS_HD_AUDIO, DTS_HD_MASTER_AUDIO, and DTS_HD_SECONDARY_AUDIO.
        TSStreamType[] dtsTypes =
        [
            TSStreamType.DTS_AUDIO,
            TSStreamType.DTS_HD_AUDIO,
            TSStreamType.DTS_HD_MASTER_AUDIO,
            TSStreamType.DTS_HD_SECONDARY_AUDIO
        ];

        for (var len = 0; len <= combined.Length; len += len < 180 ? 1 : 11)
        {
            foreach (var streamType in dtsTypes)
            {
                var stream = new TSAudioStream { PID = 0x1100, StreamType = streamType };
                var buffer = TestBufferHelper.CreateReadBuffer(combined.AsSpan(0, len));
                string? tag = null;
                if (streamType == TSStreamType.DTS_AUDIO)
                {
                    TSCodecDTS.Scan(stream, buffer, 0, ref tag);
                    Assert.InRange(buffer.Position, 0, buffer.Length);
                    TSCodecDTS.CompleteStreamAtEof(stream);
                }
                else
                {
                    TSCodecDTSHD.Scan(stream, buffer, 0, ref tag);
                    Assert.InRange(buffer.Position, 0, buffer.Length);
                    TSCodecDTSHD.CompleteStreamAtEof(stream);
                }

                if (stream.IsInitialized)
                {
                    Assert.True(stream.SampleRate > 0);
                    Assert.True(stream.ChannelCount > 0);
                    Assert.True(stream.BitDepth > 0);
                }
            }
        }

        // Sweep malicious syncwords followed by all-0xFF / bad-CRC bytes: must never throw, exceed bounds, or initialize.
        var malicious = new byte[128];
        malicious.AsSpan().Fill(0xFF);
        malicious[0] = 0x7F;
        malicious[1] = 0xFE;
        malicious[2] = 0x80;
        malicious[3] = 0x01;
        malicious[32] = 0x64;
        malicious[33] = 0x58;
        malicious[34] = 0x20;
        malicious[35] = 0x25;
        malicious[64] = 0x41;
        malicious[65] = 0xA2;
        malicious[66] = 0x95;
        malicious[67] = 0x47;

        for (var len = 0; len <= malicious.Length; len++)
        {
            var coreStream = new TSAudioStream { PID = 0x1100, StreamType = TSStreamType.DTS_AUDIO };
            var coreBuf = TestBufferHelper.CreateReadBuffer(malicious.AsSpan(0, len));
            string? tag1 = null;
            TSCodecDTS.Scan(coreStream, coreBuf, 0, ref tag1);
            Assert.InRange(coreBuf.Position, 0, coreBuf.Length);
            Assert.False(coreStream.IsInitialized);

            var hdStream = new TSAudioStream { PID = 0x1100, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
            var hdBuf = TestBufferHelper.CreateReadBuffer(malicious.AsSpan(0, len));
            string? tag2 = null;
            TSCodecDTSHD.Scan(hdStream, hdBuf, 0, ref tag2);
            Assert.InRange(hdBuf.Position, 0, hdBuf.Length);
            Assert.False(hdStream.IsInitialized);
            Assert.False(hdStream.HasExtensions);
            Assert.Null(hdStream.CoreStream);
        }
    }
}
