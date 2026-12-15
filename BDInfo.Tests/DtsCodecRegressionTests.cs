using System.Buffers.Binary;
using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class DtsCodecRegressionTests
{
    private const ushort DefaultAudioPid = 0x1100;

    // ETSI TS 102 114 Table 8-7 / DCASpeakerMask individual per-channel masks for XLL ChSetHeader.
    internal const uint XllMaskStereo = 0x0000_0006U; // L, R (2 bits)
    internal const uint XllMask5Point1 = 0x0000_003FU; // C, L, R, Ls, Rs, LFE1 (6 bits)
    internal const uint XllMask7Point1 = 0x0000_01BFU; // C, L, R, Ls, Rs, LFE1, Lsr, Rsr (8 bits)

    [Fact]
    public void ScanCore_StandardModesDialNormVernumRate16AndExtensions_ParseAccurately()
    {
        string? tag = null;

        // 1. Standard BD-compliant 5.1 / 48 kHz / 1509 kbps / 24-bit DTS Core (VERNUM = 7, DialNorm = 0)
        var core51 = BuildDtsCoreFrame(
            amode: 9,
            srCode: 13,
            rateCode: 24,
            lfeFlag: 1,
            pcmRes: 6,
            vernum: 7,
            rawDialNorm: 0);
        var stream51 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(stream51, TestBufferHelper.CreateReadBuffer(core51), 0, ref tag);

        Assert.True(stream51.IsInitialized);
        Assert.Equal("CORE", tag);
        Assert.Equal("DTS Audio", stream51.CodecName);
        Assert.Equal("DTS", stream51.CodecShortName);
        Assert.Equal(5, stream51.ChannelCount);
        Assert.Equal(1, stream51.LFE);
        Assert.Equal(48_000, stream51.SampleRate);
        Assert.Equal(24, stream51.BitDepth);
        Assert.Equal(1_509_000, stream51.BitRate);
        Assert.False(stream51.IsVBR);
        Assert.Equal(0, stream51.DialNorm);
        Assert.Equal("5.1 / 48 kHz /  1509 kbps / 24-bit", stream51.Description);
        var meta51 = Assert.IsType<TSCodecDTS.DtsCoreMetadata>(stream51.ExtendedData);
        Assert.True(meta51.IsBdCompliant);

        // 2. ETSI TS 102 114 Table 5-7 RATE index 16 must report 960 kbps (1280-byte frame @ 48 kHz / 512 samples), not 896 kbps!
        var coreRate16 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 16, lfeFlag: 1, pcmRes: 6, frameSizeBytes: 1280, pcmBlocks: 16);
        var streamRate16 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamRate16, TestBufferHelper.CreateReadBuffer(coreRate16), 0, ref tag);
        Assert.Equal(960_000, streamRate16.BitRate);
        Assert.Equal("5.1 / 48 kHz /   960 kbps / 24-bit", streamRate16.Description);
        Assert.True(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(streamRate16.ExtendedData).IsBdCompliant);

        // 3. VERNUM 6 (-(16 + raw)) vs VERNUM 7 (-raw) vs VERNUM 5 (UNSPEC -> must be ignored, DialNorm == 0)
        var coreVer6 = BuildDtsCoreFrame(amode: 2, srCode: 13, rateCode: 15, lfeFlag: 0, pcmRes: 0, vernum: 6, rawDialNorm: 11, crcPresent: true);
        var streamVer6 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamVer6, TestBufferHelper.CreateReadBuffer(coreVer6), 0, ref tag);
        Assert.Equal(-27, streamVer6.DialNorm);
        Assert.Equal("2.0 / 48 kHz /   768 kbps / 16-bit / DN -27dB", streamVer6.Description);

        var coreVer5 = BuildDtsCoreFrame(amode: 1, srCode: 13, rateCode: 15, lfeFlag: 0, pcmRes: 2, vernum: 5, rawDialNorm: 12);
        var streamVer5 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamVer5, TestBufferHelper.CreateReadBuffer(coreVer5), 0, ref tag);
        Assert.Equal(0, streamVer5.DialNorm);
        Assert.Equal(TSAudioMode.DualMono, streamVer5.AudioMode);
        Assert.Equal("2.0 / 48 kHz /   768 kbps / 20-bit / Dual Mono", streamVer5.Description);

        // 4. 2.0 Lt/Rt Surround (AMODE = 4) prints "Surround" (not "Dolby Surround") on DTS streams
        var coreLtRt = BuildDtsCoreFrame(amode: 4, srCode: 13, rateCode: 15, lfeFlag: 0, pcmRes: 6);
        var streamLtRt = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamLtRt, TestBufferHelper.CreateReadBuffer(coreLtRt), 0, ref tag);
        Assert.Equal(TSAudioMode.Surround, streamLtRt.AudioMode);
        Assert.Equal("2.0 / 48 kHz /   768 kbps / 24-bit / Surround", streamLtRt.Description);

        // 5. DTS 96/24 (EXT_AUDIO = 1, EXT_AUDIO_ID = 2 + X96k 0x1D95F262): must report 5.1 @ 96 kHz, NOT 6.1 @ 48 kHz!
        var x96Ext = BuildCoreX96Extension(128);
        var core9624 = BuildDtsCoreFrame(
            amode: 9,
            srCode: 13,
            rateCode: 24,
            lfeFlag: 1,
            pcmRes: 6,
            extAudioPresent: true,
            extAudioId: 2,
            extensionPayload: x96Ext);
        var stream9624 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(stream9624, TestBufferHelper.CreateReadBuffer(core9624), 0, ref tag);
        Assert.Equal(5, stream9624.ChannelCount);
        Assert.Equal(1, stream9624.LFE);
        Assert.Equal(96_000, stream9624.SampleRate);
        Assert.Equal("5.1 / 96 kHz /  1509 kbps / 24-bit", stream9624.Description);
        Assert.True(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(stream9624.ExtendedData).IsBdCompliant);

        // 6. DTS-ES Matrix (5.1-ES via odd PCMR = 5) vs DTS-ES Discrete 6.1 (XCh 0x5A5A5A5A with even PCMR = 6) vs Core XXCh 7.1
        var coreEsMatrix = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 5);
        var streamEsMatrix = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamEsMatrix, TestBufferHelper.CreateReadBuffer(coreEsMatrix), 0, ref tag);
        Assert.Equal("DTS-ES Audio", streamEsMatrix.CodecName);
        Assert.Equal("DTS-ES", streamEsMatrix.CodecShortName);
        Assert.Equal("5.1-ES", streamEsMatrix.ChannelDescription);

        var xchExt = BuildCoreXChExtension(128);
        var coreEsDiscrete = BuildDtsCoreFrame(
            amode: 9,
            srCode: 13,
            rateCode: 24,
            lfeFlag: 1,
            pcmRes: 6,
            extAudioPresent: true,
            extAudioId: 0,
            extensionPayload: xchExt);
        var streamEsDiscrete = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamEsDiscrete, TestBufferHelper.CreateReadBuffer(coreEsDiscrete), 0, ref tag);
        Assert.Equal("DTS-ES Audio", streamEsDiscrete.CodecName);
        Assert.Equal("6.1-ES", streamEsDiscrete.ChannelDescription);
        Assert.True(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(streamEsDiscrete.ExtendedData).IsBdCompliant);

        var xxchExt = BuildCoreXXChExtension(addedChannels: 2);
        var coreXxch71 = BuildDtsCoreFrame(
            amode: 9,
            srCode: 13,
            rateCode: 24,
            lfeFlag: 1,
            pcmRes: 6,
            extAudioPresent: true,
            extAudioId: 6,
            extensionPayload: xxchExt);
        var streamXxch71 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamXxch71, TestBufferHelper.CreateReadBuffer(coreXxch71), 0, ref tag);
        Assert.Equal(7, streamXxch71.ChannelCount);
        Assert.Equal(1, streamXxch71.LFE);
        Assert.False(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(streamXxch71.ExtendedData).IsBdCompliant);

        // Corrupted Core XXCH header CRC must be rejected (remains 5.1 Core).
        var corruptCoreXxchExt = (byte[])xxchExt.Clone();
        corruptCoreXxchExt[11] ^= 0x01;
        var coreBadXxch = BuildDtsCoreFrame(
            amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6,
            extAudioPresent: true, extAudioId: 6, extensionPayload: corruptCoreXxchExt);
        var streamBadXxch = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamBadXxch, TestBufferHelper.CreateReadBuffer(coreBadXxch), 0, ref tag);
        Assert.Equal(5, streamBadXxch.ChannelCount);
        Assert.False(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(streamBadXxch.ExtendedData).IsBdCompliant);

        // 7. ETSI Core compliance rejections: 192-sample (6*32) normal frame and non-zero FixedBit must both mark IsBdCompliant = false.
        var core6BlocksNormal = BuildDtsCoreFrame(pcmBlocks: 6, frameSizeBytes: 752);
        var stream6Blocks = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(stream6Blocks, TestBufferHelper.CreateReadBuffer(core6BlocksNormal), 0, ref tag);
        Assert.False(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(stream6Blocks.ExtendedData).IsBdCompliant);

        var coreFixedBitSet = BuildDtsCoreFrame(fixedBit: true);
        var streamFixedBit = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(streamFixedBit, TestBufferHelper.CreateReadBuffer(coreFixedBitSet), 0, ref tag);
        Assert.False(Assert.IsType<TSCodecDTS.DtsCoreMetadata>(streamFixedBit.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void ScanCore_OpenVariableLosslessRatesAndInvalidHeaders_NeverLeaveSentinelBitratesOrInitializeGarbage()
    {
        string? tag = null;

        foreach (byte vbrCode in new byte[] { 30, 31 })
        {
            var vbrCore = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: vbrCode, lfeFlag: 1, pcmRes: 6);
            var vbrStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
            TSCodecDTS.Scan(vbrStream, TestBufferHelper.CreateReadBuffer(vbrCore), 0, ref tag);
            Assert.True(vbrStream.IsInitialized);
            Assert.True(vbrStream.IsVBR);
            Assert.Equal(0, vbrStream.BitRate);
            Assert.DoesNotContain("0 kbps", vbrStream.Description);
        }

        var openCore = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 29, lfeFlag: 1, pcmRes: 6, frameSizeBytes: 1024, pcmBlocks: 16);
        var openStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(openStream, TestBufferHelper.CreateReadBuffer(openCore), 0, ref tag);
        Assert.True(openStream.IsInitialized);
        Assert.False(openStream.IsVBR);
        Assert.Equal(768_000, openStream.BitRate);

        var badSfreq = BuildDtsCoreFrame(amode: 9, srCode: 14, rateCode: 24, lfeFlag: 1, pcmRes: 6);
        var badPcmr = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 4);
        var badLff = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 3, pcmRes: 6);
        var badFsize = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6, frameSizeBytes: 60);
        var validCore = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 15, lfeFlag: 1, pcmRes: 0);

        var combined = BitWriter.Concat(badSfreq, badPcmr, badLff, badFsize, validCore);
        var recoveredStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(recoveredStream, TestBufferHelper.CreateReadBuffer(combined), 0, ref tag);
        Assert.True(recoveredStream.IsInitialized);
        Assert.Equal(48_000, recoveredStream.SampleRate);
        Assert.Equal(768_000, recoveredStream.BitRate);
        Assert.Equal(16, recoveredStream.BitDepth);
    }

    [Theory]
    [InlineData(TSCodecDTSHD.SyncWordDtsX, false, 4, 0, "7.1.4")]
    [InlineData(TSCodecDTSHD.SyncWordDtsX, false, 0, 0, "7.1-X")]
    [InlineData(TSCodecDTSHD.SyncWordDtsXImax0, true, 0, 0, "7.1-IMAX")]
    [InlineData(TSCodecDTSHD.SyncWordDtsXImax1, true, 0, 0, "7.1-IMAX")]
    [InlineData(TSCodecDTSHD.SyncWordDtsX2, false, 0, 0, "7.1-X")]
    [InlineData(TSCodecDTSHD.SyncWordDtsX3, false, 0, 0, "7.1-X")]
    [InlineData(TSCodecDTSHD.SyncWordDtsX4, false, 0, 0, "7.1-X")]
    public void ScanDtsHd_StandardDtsXAndImaxSignatures_ClassifyPerFfmpegAndReportHeightsAndObjects(
        uint dtsXSyncWord,
        bool expectedImax,
        int expectedHeights,
        int expectedObjects,
        string expectedChannelTag)
    {
        string? tag = null;
        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6);
        var tail = dtsXSyncWord == TSCodecDTSHD.SyncWordDtsX
            ? expectedHeights == 4
                ? BuildStandardXllXFourHeightExtension()
                : BuildTrailingSyncMarker(dtsXSyncWord)
            : BuildAlternateDtsXExtension(dtsXSyncWord);

        var xll71X = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[64],
            trailingExtraData: tail);
        var exss = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xll71X);

        var stream = new TSAudioStream
        {
            PID = DefaultAudioPid,
            StreamType = TSStreamType.DTS_HD_MASTER_AUDIO,
            LanguageCode = "eng"
        };

        TSCodecDTSHD.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exss)), 0, ref tag);
        stream.BitRate = 4_845_000;

        var expectedCodecName = expectedImax ? "IMAX DTS:X Master Audio" : "DTS:X Master Audio";
        var expectedAltName = expectedImax ? "IMAX DTS:X Master" : "DTS:X Master";
        var expectedShortName = expectedImax ? "IMAX DTS:X MA" : "DTS:X MA";

        Assert.True(stream.IsInitialized);
        Assert.True(stream.HasExtensions);
        Assert.Equal(expectedCodecName, stream.CodecName);
        Assert.Equal(expectedAltName, stream.CodecAltName);
        Assert.Equal(expectedShortName, stream.CodecShortName);
        Assert.Equal("7.1", stream.ChannelDescription);
        Assert.Equal($"{expectedAltName} 7.1", $"{stream.CodecAltName} {stream.ChannelDescription}");
        Assert.Equal(
            $"{expectedChannelTag} / 48 kHz /  4845 kbps / 24-bit (DTS Core: 5.1 / 48 kHz /  1509 kbps / 24-bit)",
            stream.Description);

        var cloned = Assert.IsType<TSAudioStream>(stream.Clone());
        Assert.Equal(expectedCodecName, cloned.CodecName);
        Assert.Equal(stream.Description, cloned.Description);

        var meta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream.ExtendedData);
        Assert.True(meta.HasDtsX);
        Assert.Equal(expectedImax, meta.IsImaxEnhanced);
        Assert.Equal(expectedHeights, meta.SupplementalChannels);
        Assert.Equal(expectedObjects, meta.DynamicObjectCount);
        Assert.True(meta.HasCoreStream);
        Assert.True(meta.IsBdCompliant);
    }

    [Theory]
    [InlineData(false, 4, 0, "7.1.4")]
    [InlineData(false, 4, 1, "7.1.4+1 object")]
    [InlineData(false, 4, 4, "7.1.4+4 objects")]
    [InlineData(false, 4, 16, "7.1.4+16 objects")]
    [InlineData(true, 4, 0, "7.1.4-IMAX")]
    [InlineData(true, 4, 5, "7.1.4-IMAX+5 objects")]
    public void ScanDtsHd_ExssPrivateMetadataAndAlternateFourHeightSet_ReportConfirmedHeightsAndDynamicObjects(
        bool isImax,
        int expectedHeights,
        int objectCount,
        string expectedChannelTag)
    {
        string? tag = null;
        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6);

        byte[] tail;
        var includePrivateMeta = objectCount > 0;
        if (isImax)
        {
            tail = BuildAlternateDtsXWithFourChannelHeightSet(TSCodecDTSHD.SyncWordDtsXImax0);
        }
        else
        {
            tail = BuildStandardXllXFourHeightExtension();
        }

        byte[] privateMetaBlock = [];
        if (includePrivateMeta)
        {
            privateMetaBlock = BuildPrivateMetadataBlockWithObjectCount(objectCount);
            var padLen = (4 - (privateMetaBlock.Length & 3)) & 3;
            tail = BitWriter.Concat(privateMetaBlock, new byte[padLen], tail);
        }

        var bandPayload = new byte[64];
        var xll = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: bandPayload,
            trailingExtraData: tail,
            out var bandEndOffsetInXll);

        var exss = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x084B,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xll,
            privateXllMetadataOffset: includePrivateMeta ? bandEndOffsetInXll : -1,
            privateXllMetadataElemSize: includePrivateMeta ? (byte)(privateMetaBlock.Length - 4) : (byte)0);

        var stream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exss)), 0, ref tag);
        stream.BitRate = 5_091_000;

        Assert.True(stream.IsInitialized);
        Assert.Equal(isImax ? "IMAX DTS:X Master Audio" : "DTS:X Master Audio", stream.CodecName);
        Assert.StartsWith($"{expectedChannelTag} / 48 kHz /  5091 kbps / 24-bit", stream.Description);
        var meta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream.ExtendedData);
        Assert.Equal(expectedHeights, meta.SupplementalChannels);
        Assert.Equal(objectCount, meta.DynamicObjectCount);
        Assert.True(meta.IsBdCompliant);
    }

    [Fact]
    public void ScanDtsHd_PbrSplitXllFrameAcrossTwoExssPackets_PreservesDtsXInDirectAndM2tsQuickAndFullScans()
    {
        var core1 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6, frameSizeBytes: 512);
        var core2 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6, frameSizeBytes: 512);

        var xll1 = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[600],
            trailingExtraData: BuildStandardXllXFourHeightExtension());
        var xll2 = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[400],
            trailingExtraData: BuildStandardXllXFourHeightExtension());

        // Split xll1 mid-band so its DTS:X extension sits exclusively in ExSS packet 2 ahead of xll2!
        const int splitPoint = 350;
        var pbrSlice1 = xll1[..splitPoint];
        var pbrSlice2 = BitWriter.Concat(xll1[splitPoint..], xll2);

        var exss1 = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x084B,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: pbrSlice1,
            xllSyncPresent: true,
            xllDelayFrames: 1,
            xllSyncOffset: 0);
        var exss2 = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x084B,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: pbrSlice2,
            xllSyncPresent: true,
            xllDelayFrames: 0,
            xllSyncOffset: xll1.Length - splitPoint);

        var au1 = BitWriter.Concat(core1, exss1);
        var au2 = BitWriter.Concat(core2, exss2);

        // 1. Separate Scan calls vs Combined Scan call must produce identical DTS:X 7.1.4 results.
        var separated = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        string? tag = null;
        TSCodecDTSHD.Scan(separated, TestBufferHelper.CreateReadBuffer(au1), 0, ref tag);
        Assert.False(separated.IsInitialized); // Deferred until PBR frame completes!
        TSCodecDTSHD.Scan(separated, TestBufferHelper.CreateReadBuffer(au2), 0, ref tag);
        Assert.True(separated.IsInitialized);
        Assert.Equal("DTS:X Master Audio", separated.CodecName);
        Assert.StartsWith("7.1.4 / 48 kHz / 24-bit", separated.Description);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(separated.ExtendedData).IsBdCompliant);

        var combined = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(combined, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(au1, au2)), 0, ref tag);
        Assert.True(combined.IsInitialized);
        Assert.Equal(separated.CodecName, combined.CodecName);
        Assert.Equal(separated.Description, combined.Description);

        // 2. Both Quick Scan (isFullScan: false) and Full Scan (isFullScan: true) over M2TS PES packets must preserve DTS:X 7.1.4!
        foreach (var isFullScan in new[] { false, true })
        {
            var m2ts = new M2tsBuilder();
            m2ts.AddPatPacket();
            m2ts.AddPmtPacket((DefaultAudioPid, TSStreamType.DTS_HD_MASTER_AUDIO, null));
            m2ts.AddPcrPacket(90_000);
            m2ts.AddAudioPes(DefaultAudioPid, core1, 90_000);
            m2ts.AddAudioPes(DefaultAudioPid, exss1, 90_000);
            m2ts.AddAudioPes(DefaultAudioPid, core2, 90_960);
            m2ts.AddAudioPes(DefaultAudioPid, exss2, 90_960);
            m2ts.AddPcrPacket(91_920);

            var streamFile = new TSStreamFile(new MemoryFileInfo("00001.M2TS", m2ts.ToArray()));
            var playlist = M2tsBuilder.CreatePlaylistForStreams((DefaultAudioPid, TSStreamType.DTS_HD_MASTER_AUDIO));
            streamFile.Scan([playlist], isFullScan);

            var plAudio = Assert.IsType<TSAudioStream>(playlist.Streams[DefaultAudioPid]);
            Assert.Equal("DTS:X Master Audio", plAudio.CodecName);
            Assert.StartsWith("7.1.4 / 48 kHz / ", plAudio.Description);
            var plMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plAudio.ExtendedData);
            Assert.True(plMeta.HasDtsX);
            Assert.Equal(4, plMeta.SupplementalChannels);
            Assert.True(plMeta.IsBdCompliant);
        }
    }

    [Fact]
    public void ScanDtsHd_DtsXPatternInsideCompressedBandOrHraComponents_AndCorruptedCrc_NeverFalsePositiveOrPassCompliance()
    {
        string? tag = null;
        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6);

        // 1. Magic DTS:X / IMAX markers inside XLL NAVI-bounded compressed band residuals -> plain DTS-HD MA 7.1
        var bandResidualsWithMagicBytes = new byte[48];
        BinaryPrimitives.WriteUInt32BigEndian(bandResidualsWithMagicBytes.AsSpan(12, 4), TSCodecDTSHD.SyncWordDtsX);
        BinaryPrimitives.WriteUInt32BigEndian(bandResidualsWithMagicBytes.AsSpan(28, 4), TSCodecDTSHD.SyncWordDtsXImax0);

        var xllPlain71 = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: bandResidualsWithMagicBytes,
            trailingExtraData: []);
        var exss = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllPlain71);

        var stream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exss)), 0, ref tag);

        Assert.True(stream.IsInitialized);
        Assert.False(stream.HasExtensions);
        Assert.Equal("DTS-HD Master Audio", stream.CodecName);
        Assert.Equal("7.1 / 48 kHz / 24-bit (DTS Core: 5.1 / 48 kHz /  1509 kbps / 24-bit)", stream.Description);

        // 2. Corrupted XLL ChSetHeader CRC -> IsBdCompliant MUST be false and must not scan band residuals for DTS:X!
        var xllCorruptCrc = (byte[])xllPlain71.Clone();
        xllCorruptCrc[18] ^= 0x08; // Flip bit inside ChSetHeader
        var exssCorruptXll = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllCorruptCrc);
        var badCrcStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(badCrcStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exssCorruptXll)), 0, ref tag);
        Assert.True(badCrcStream.IsInitialized);
        Assert.False(badCrcStream.HasExtensions);
        Assert.False(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(badCrcStream.ExtendedData).IsBdCompliant);

        // 3. Magic DTS:X syncword injected INSIDE compressed HRA XXCH / XBR component data -> must remain plain DTS-HD High-Res Audio!
        var xxchWithEmbeddedMarker = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXXCh, 688);
        BinaryPrimitives.WriteUInt32BigEndian(xxchWithEmbeddedMarker.AsSpan(331, 4), TSCodecDTSHD.SyncWordDtsX);
        var exssHraInComponent = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x084B,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXxch,
            assetPayload: xxchWithEmbeddedMarker,
            exactExssFrameSizeBytes: 716);
        var hraFalsePosStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_AUDIO };
        TSCodecDTSHD.Scan(hraFalsePosStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exssHraInComponent)), 0, ref tag);
        Assert.True(hraFalsePosStream.IsInitialized);
        Assert.False(hraFalsePosStream.HasExtensions);
        Assert.Equal("DTS-HD High-Res Audio", hraFalsePosStream.CodecName);
        Assert.StartsWith("7.1 / 48 kHz /  2046 kbps / 24-bit", hraFalsePosStream.Description);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(hraFalsePosStream.ExtendedData).IsBdCompliant);

        // 4. Corrupted HRA XBR component header CRC -> IsBdCompliant MUST be false!
        var corruptXbr = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXbr, 680);
        corruptXbr[7] ^= 0x01;
        var exssCorruptXbr = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXbr,
            assetPayload: corruptXbr,
            exactExssFrameSizeBytes: 716);
        var badXbrStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_AUDIO };
        TSCodecDTSHD.Scan(badXbrStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exssCorruptXbr)), 0, ref tag);
        Assert.True(badXbrStream.IsInitialized);
        Assert.False(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(badXbrStream.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void ScanDtsHd_ActiveExSsMaskStaticlessHierarchicalXllAndLittleEndianLbr_ExtractExactChannelLayouts()
    {
        string? tag = null;
        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6);
        var xll96k = BuildXllFrame(
            sampleRateIndex: 13, // 96 kHz
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[32],
            trailingExtraData: []);

        // 1. nuExtSSIndex = 1, 2 audio presentations with nuActiveExSsMask = [0b10, 0b11] + DialNorm = -24 dB.
        var multiPresExss = BuildExssFrame(
            sampleRateIndex: 13,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xll96k,
            extSsIndex: 1,
            activeExSsMasks: [0b10U, 0b11U],
            dialNormCode: 24);

        var streamMultiPres = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(streamMultiPres, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, multiPresExss)), 0, ref tag);
        Assert.True(streamMultiPres.IsInitialized);
        Assert.Equal(96_000, streamMultiPres.SampleRate);
        Assert.Equal(24, streamMultiPres.BitDepth);
        Assert.Equal(7, streamMultiPres.ChannelCount);
        Assert.Equal(1, streamMultiPres.LFE);
        Assert.Equal(-24, streamMultiPres.DialNorm);

        // 2. bStaticFieldsPresent == false on 5.1 (0x003F) and hierarchical 2-set 7.1 (5.1 primary + 2.0 secondary with embedded downmix):
        // must report 5.1 and 7.1 (NOT 6.0 or 8.0)!
        var xll51 = BuildXllFrame(12, 24, 6, XllMask5Point1, new byte[32], []);
        var staticless51Exss = BuildExssFrame(12, 24, 6, 0x000F, TSCodecDTSHD.DtsExtensionMask.ExssXll, xll51, staticFieldsPresent: false);
        var stream51Staticless = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(stream51Staticless, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, staticless51Exss)), 0, ref tag);
        Assert.Equal(5, stream51Staticless.ChannelCount);
        Assert.Equal(1, stream51Staticless.LFE);
        Assert.Equal(0x000FU, Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream51Staticless.ExtendedData).SpeakerActivityMask);

        var xllHier71 = BuildTwoSetHierarchical71XllFrame(sampleRateIndex: 13, bitResolution: 24);
        var staticless71Exss = BuildExssFrame(13, 24, 8, 0x004F, TSCodecDTSHD.DtsExtensionMask.ExssXll, xllHier71, staticFieldsPresent: false);
        var stream71Staticless = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(stream71Staticless, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, staticless71Exss)), 0, ref tag);
        Assert.True(stream71Staticless.IsInitialized);
        Assert.Equal(96_000, stream71Staticless.SampleRate);
        Assert.Equal(7, stream71Staticless.ChannelCount);
        Assert.Equal(1, stream71Staticless.LFE);
        var meta71 = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream71Staticless.ExtendedData);
        Assert.Equal(0x004FU, meta71.SpeakerActivityMask);
        Assert.True(meta71.IsBdCompliant);

        // 3. ETSI Clause 9.2 Little-Endian LBR FormatInfoHeader with bStaticFieldsPresent == false:
        // 0A801921 02 0C 0F00(LE=0x000F=5.1) 0008 00 22 00EE(LE=0xEE00 -> 0x2EE00=192,000 bps) 00EE
        var rawLeLbr = Convert.FromHexString("0A801921020C0F000008002200EE00EE0000000000000000");
        var staticlessLbrExss = BuildExssFrame(12, 16, 6, 0x000F, TSCodecDTSHD.DtsExtensionMask.ExssLbr, rawLeLbr, staticFieldsPresent: false);
        var leLbrStream = new TSAudioStream { PID = 0x1A00, StreamType = TSStreamType.DTS_HD_SECONDARY_AUDIO };
        TSCodecDTSHD.Scan(leLbrStream, TestBufferHelper.CreateReadBuffer(staticlessLbrExss), 0, ref tag);
        Assert.True(leLbrStream.IsInitialized);
        Assert.Equal(5, leLbrStream.ChannelCount);
        Assert.Equal(1, leLbrStream.LFE);
        Assert.Equal(192_000, leLbrStream.BitRate);
        Assert.Equal("5.1 / 48 kHz /   192 kbps / 16-bit", leLbrStream.Description);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(leLbrStream.ExtendedData).IsBdCompliant);

        // 4. Signaled ExssLbr with zero-filled invalid payload must NOT pass IsBdCompliant!
        var invalidLbrExss = BuildExssFrame(
            12, 16, 2, 0x0002, TSCodecDTSHD.DtsExtensionMask.ExssLbr, new byte[100], durationCode: 1, exactExssFrameSizeBytes: 512);
        var invalidLbrStream = new TSAudioStream { PID = 0x1A00, StreamType = TSStreamType.DTS_HD_SECONDARY_AUDIO };
        TSCodecDTSHD.Scan(invalidLbrStream, TestBufferHelper.CreateReadBuffer(invalidLbrExss), 0, ref tag);
        Assert.False(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(invalidLbrStream.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void ScanDtsHd_AllCoreAndExssOrderingsFragmentedFramesPostAssetHraAndDtsExpress_InitializeAccurately()
    {
        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6);
        var xllDtsX = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[40],
            trailingExtraData: BuildAlternateDtsXExtension(TSCodecDTSHD.SyncWordDtsXImax0));
        var exssMa = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllDtsX);

        // 1. ExSS PES arrives BEFORE Core PES
        var orderExssFirst = new TSAudioStream
        {
            PID = DefaultAudioPid,
            StreamType = TSStreamType.DTS_HD_MASTER_AUDIO,
            LanguageCode = "jpn",
            Descriptors = [new TSDescriptor(0x05, 4)]
        };
        string? tag1 = null;
        TSCodecDTSHD.Scan(orderExssFirst, TestBufferHelper.CreateReadBuffer(exssMa), 0, ref tag1);
        Assert.Equal("HD", tag1);
        Assert.False(orderExssFirst.IsInitialized);
        Assert.Null(orderExssFirst.CoreStream);

        string? tag2 = null;
        TSCodecDTSHD.Scan(orderExssFirst, TestBufferHelper.CreateReadBuffer(core51), 0, ref tag2);
        Assert.Equal("CORE", tag2);
        Assert.True(orderExssFirst.IsInitialized);
        Assert.NotNull(orderExssFirst.CoreStream);
        Assert.Equal(DefaultAudioPid, orderExssFirst.CoreStream!.PID);
        Assert.Equal("jpn", orderExssFirst.CoreStream.LanguageCode);
        Assert.Single(orderExssFirst.CoreStream.Descriptors);
        Assert.True(orderExssFirst.HasExtensions);

        // 2. Fragmented ExSS + XLL + IMAX DTS:X split across 3 PES packets, followed by split Core across 2 PES packets
        var fragmented = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        string? fTag = null;
        TSCodecDTSHD.Scan(fragmented, TestBufferHelper.CreateReadBuffer(exssMa.AsSpan(0, 7)), 0, ref fTag);
        Assert.False(fragmented.IsInitialized);
        TSCodecDTSHD.Scan(fragmented, TestBufferHelper.CreateReadBuffer(exssMa.AsSpan(7, 25)), 0, ref fTag);
        Assert.False(fragmented.IsInitialized);
        TSCodecDTSHD.Scan(fragmented, TestBufferHelper.CreateReadBuffer(exssMa.AsSpan(32)), 0, ref fTag);
        Assert.False(fragmented.IsInitialized);
        TSCodecDTSHD.Scan(fragmented, TestBufferHelper.CreateReadBuffer(core51.AsSpan(0, 10)), 0, ref fTag);
        Assert.False(fragmented.IsInitialized);
        TSCodecDTSHD.Scan(fragmented, TestBufferHelper.CreateReadBuffer(core51.AsSpan(10)), 0, ref fTag);
        Assert.True(fragmented.IsInitialized);
        Assert.True(fragmented.HasExtensions);
        Assert.NotNull(fragmented.CoreStream);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(fragmented.ExtendedData).IsImaxEnhanced);

        // 3. DTS-HD High-Res (0x85) + post-asset DTS:X (3A429B0A0011 + CRC-valid 7.1.4 fold matrix) and + post-asset IMAX DTS:X
        var xxchPayload = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXXCh, 688);
        var postAssetDtsX = BuildPostAssetHra714Extension();
        var exssHra = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x084B,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXxch,
            assetPayload: xxchPayload,
            postAssetPayload: postAssetDtsX,
            exactExssFrameSizeBytes: 2596); // 2596 * 8 * 48000 / 512 = 1,947,000 bps + 1,509,000 Core = 3,456,000 bps

        var hraStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_AUDIO };
        string? hraTag = null;
        TSCodecDTSHD.Scan(hraStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exssHra)), 9_999_000, ref hraTag);
        Assert.True(hraStream.IsInitialized);
        Assert.False(hraStream.IsVBR);
        Assert.Equal(3_456_000, hraStream.BitRate);
        Assert.Equal("DTS:X High-Res Audio", hraStream.CodecName);
        Assert.Equal("DTS:X Hi-Res", hraStream.CodecAltName);
        Assert.Equal("DTS:X HR", hraStream.CodecShortName);
        Assert.Equal(
            "7.1.4 / 48 kHz /  3456 kbps / 24-bit (DTS Core: 5.1 / 48 kHz /  1509 kbps / 24-bit)",
            hraStream.Description);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(hraStream.ExtendedData).IsBdCompliant);

        var xbrPayload = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXbr, 640);
        var postAssetImax = BitWriter.Concat(
            [0x3A, 0x42, 0x9B, 0x0A, 0x00, 0x11],
            BuildAlternateDtsXExtension(TSCodecDTSHD.SyncWordDtsXImax0));
        var exssHraImax = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXbr,
            assetPayload: xbrPayload,
            postAssetPayload: postAssetImax,
            exactExssFrameSizeBytes: 716);

        var hraImaxStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_AUDIO };
        TSCodecDTSHD.Scan(hraImaxStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(core51, exssHraImax)), 0, ref hraTag);
        Assert.True(hraImaxStream.IsInitialized);
        Assert.Equal("IMAX DTS:X High-Res Audio", hraImaxStream.CodecName);
        Assert.Equal("IMAX DTS:X Hi-Res", hraImaxStream.CodecAltName);
        Assert.Equal("IMAX DTS:X HR", hraImaxStream.CodecShortName);
        Assert.Equal("7.1", hraImaxStream.ChannelDescription);
        Assert.Equal(
            "7.1-IMAX / 48 kHz /  2046 kbps / 24-bit (DTS Core: 5.1 / 48 kHz /  1509 kbps / 24-bit)",
            hraImaxStream.Description);
        var hraImaxMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(hraImaxStream.ExtendedData);
        Assert.True(hraImaxMeta.HasDtsX);
        Assert.True(hraImaxMeta.IsImaxEnhanced);
        Assert.True(hraImaxMeta.IsBdCompliant);

        // 4. DTS Express / Secondary Audio (0xA2): coreless ExSS + little-endian LBR (0x0A801921), 192 kbps stereo
        var lbrPayload = BuildLbrPayload(sampleRateIndex: 12, spkrMask: 0x0002, bitrateBps: 192_000, totalBytes: 220);
        var exssLbr = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 16,
            totalChannels: 2,
            spkrMask: 0x0002,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.ExssLbr,
            assetPayload: lbrPayload,
            durationCode: 1,
            exactExssFrameSizeBytes: 512);

        var expressStream = new TSAudioStream { PID = 0x1A00, StreamType = TSStreamType.DTS_HD_SECONDARY_AUDIO };
        string? expTag = null;
        TSCodecDTSHD.Scan(expressStream, TestBufferHelper.CreateReadBuffer(new byte[32]), 0, ref expTag);
        Assert.Null(expressStream.CoreStream);
        TSCodecDTSHD.Scan(expressStream, TestBufferHelper.CreateReadBuffer(exssLbr), 0, ref expTag);
        Assert.True(expressStream.IsInitialized);
        Assert.Null(expressStream.CoreStream);
        Assert.Equal("DTS Express", expressStream.CodecName);
        Assert.Equal(192_000, expressStream.BitRate);
        Assert.Equal("2.0 / 48 kHz /   192 kbps / 16-bit", expressStream.Description);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(expressStream.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void FullM2tsAndPlaylistMerge_ExssFirstDtsXImaxHraExpressAndCorelessDtsHd_PropagateMetadataAndBitratesCleanly()
    {
        const ushort dtsXPid = 0x1100;
        const ushort imaxMaPid = 0x1101;
        const ushort hraPid = 0x1102;
        const ushort imaxHraPid = 0x1103;
        const ushort corelessPid = 0x1104;
        const ushort expressPid = 0x1A00;

        var core51 = BuildDtsCoreFrame(amode: 9, srCode: 13, rateCode: 24, lfeFlag: 1, pcmRes: 6, vernum: 6, rawDialNorm: 11);
        var xllDtsX = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[120],
            trailingExtraData: BuildStandardXllXFourHeightExtension());
        var exssDtsX = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllDtsX);

        var xllImax = BuildXllFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            channelsInSet: 8,
            chMask: XllMask7Point1,
            bandPayload: new byte[120],
            trailingExtraData: BuildAlternateDtsXWithFourChannelHeightSet(TSCodecDTSHD.SyncWordDtsXImax0));
        var exssImaxMa = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllImax);

        var xbrPayload = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXbr, 680);
        var exssHra = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXbr,
            assetPayload: xbrPayload,
            exactExssFrameSizeBytes: 716);

        var xbrImaxPayload = BuildHraComponentPayload(TSCodecDTSHD.SyncWordXbr, 640);
        var postAssetImax1 = BitWriter.Concat(
            [0x3A, 0x42, 0x9B, 0x0A, 0x00, 0x11],
            BuildAlternateDtsXExtension(TSCodecDTSHD.SyncWordDtsXImax1));
        var exssImaxHra = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 8,
            spkrMask: 0x004F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.CssCore | TSCodecDTSHD.DtsExtensionMask.ExssXbr,
            assetPayload: xbrImaxPayload,
            postAssetPayload: postAssetImax1,
            exactExssFrameSizeBytes: 716);

        var xllCoreless51 = BuildXllFrame(
            sampleRateIndex: 13,
            bitResolution: 24,
            channelsInSet: 6,
            chMask: XllMask5Point1,
            bandPayload: new byte[100],
            trailingExtraData: []);
        var exssCoreless = BuildExssFrame(
            sampleRateIndex: 13,
            bitResolution: 24,
            totalChannels: 6,
            spkrMask: 0x000F,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.ExssXll,
            assetPayload: xllCoreless51);

        var lbrPayload = BuildLbrPayload(sampleRateIndex: 12, spkrMask: 0x0002, bitrateBps: 192_000, totalBytes: 220);
        var exssLbr = BuildExssFrame(
            sampleRateIndex: 12,
            bitResolution: 16,
            totalChannels: 2,
            spkrMask: 0x0002,
            extensionMask: TSCodecDTSHD.DtsExtensionMask.ExssLbr,
            assetPayload: lbrPayload,
            durationCode: 1,
            exactExssFrameSizeBytes: 512);

        var m2ts = new M2tsBuilder();
        m2ts.AddPatPacket();
        m2ts.AddPmtPacket(
            (M2tsBuilder.DefaultVideoPid, TSStreamType.HEVC_VIDEO, null),
            (dtsXPid, TSStreamType.DTS_HD_MASTER_AUDIO, null),
            (imaxMaPid, TSStreamType.DTS_HD_MASTER_AUDIO, null),
            (hraPid, TSStreamType.DTS_HD_AUDIO, null),
            (imaxHraPid, TSStreamType.DTS_HD_AUDIO, null),
            (corelessPid, TSStreamType.DTS_HD_MASTER_AUDIO, null),
            (expressPid, TSStreamType.DTS_HD_SECONDARY_AUDIO, null));
        m2ts.AddPcrPacket(90_000);

        var vps = VideoBitstreamBuilder.BuildHevcVpsNal();
        var sps = VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160, numUnitsInTick: 1, timeScale: 24);
        var pps = VideoBitstreamBuilder.BuildHevcPpsNal();
        var idr = VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2);
        var pSlice = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1);

        m2ts.AddVideoPes(M2tsBuilder.DefaultVideoPid, BitWriter.Concat(vps, sps, pps, idr), pts90k: 90_000);

        for (var i = 0; i < 8; i++)
        {
            var pts = 90_000UL + (ulong)i * 18_000UL;
            m2ts.AddAudioPes(dtsXPid, exssDtsX, pts90k: pts);
            m2ts.AddAudioPes(dtsXPid, core51, pts90k: pts);

            m2ts.AddAudioPes(imaxMaPid, exssImaxMa, pts90k: pts);
            m2ts.AddAudioPes(imaxMaPid, core51, pts90k: pts);

            m2ts.AddAudioPes(hraPid, exssHra, pts90k: pts);
            m2ts.AddAudioPes(hraPid, core51, pts90k: pts);

            m2ts.AddAudioPes(imaxHraPid, exssImaxHra, pts90k: pts);
            m2ts.AddAudioPes(imaxHraPid, core51, pts90k: pts);

            m2ts.AddAudioPes(corelessPid, exssCoreless, pts90k: pts);
            m2ts.AddAudioPes(expressPid, exssLbr, pts90k: pts);
        }

        m2ts.AddVideoPes(M2tsBuilder.DefaultVideoPid, pSlice, pts90k: 180_000);
        m2ts.AddVideoPes(M2tsBuilder.DefaultVideoPid, pSlice, pts90k: 270_000);
        m2ts.AddPcrPacket(270_000);

        var clpiBytes = new byte[224];
        "HDMV0300"u8.CopyTo(clpiBytes);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(12, 4), 40);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(40, 4), 152);
        var clipData = clpiBytes.AsSpan(44, 152);
        clipData[8] = 7;

        var offset = 10;
        WriteClpiVideoEntry(clipData, ref offset, M2tsBuilder.DefaultVideoPid);
        WriteClpiAudioEntry(clipData, ref offset, dtsXPid, TSStreamType.DTS_HD_MASTER_AUDIO, "eng");
        WriteClpiAudioEntry(clipData, ref offset, imaxMaPid, TSStreamType.DTS_HD_MASTER_AUDIO, "eng");
        WriteClpiAudioEntry(clipData, ref offset, hraPid, TSStreamType.DTS_HD_AUDIO, "fra");
        WriteClpiAudioEntry(clipData, ref offset, imaxHraPid, TSStreamType.DTS_HD_AUDIO, "spa");
        WriteClpiAudioEntry(clipData, ref offset, corelessPid, TSStreamType.DTS_HD_MASTER_AUDIO, "deu");
        WriteClpiAudioEntry(clipData, ref offset, expressPid, TSStreamType.DTS_HD_SECONDARY_AUDIO, "eng");

        var clipInfoFile = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", clpiBytes));
        clipInfoFile.Scan();

        var streamFile = new TSStreamFile(new MemoryFileInfo("00001.M2TS", m2ts.ToArray()));
        var clip = new TSStreamClip(streamFile, clipInfoFile)
        {
            Name = "00001.M2TS",
            TimeIn = 1.0,
            TimeOut = 3.0,
            Length = 2.0
        };

        var tempPlaylist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);
        streamFile.Scan([tempPlaylist], isFullScan: false);

        var playlist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);
        playlist.Initialize();
        streamFile.Scan([playlist], isFullScan: true);

        var plDtsX = Assert.IsType<TSAudioStream>(playlist.Streams[dtsXPid]);
        Assert.Equal("DTS:X Master Audio", plDtsX.CodecName);
        Assert.Equal("7.1", plDtsX.ChannelDescription);
        Assert.True(plDtsX.HasExtensions);
        Assert.True(plDtsX.BitRate > 0);
        Assert.NotNull(plDtsX.CoreStream);
        Assert.StartsWith("7.1.4 / 48 kHz / ", plDtsX.Description);
        Assert.Contains("(DTS Core: 5.1 / 48 kHz /  1509 kbps / 24-bit / DN -27dB)", plDtsX.Description);
        var plDtsXMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plDtsX.ExtendedData);
        Assert.True(plDtsXMeta.IsBdCompliant);
        Assert.True(plDtsXMeta.HasDtsX);
        Assert.False(plDtsXMeta.IsImaxEnhanced);
        Assert.Equal(4, plDtsXMeta.SupplementalChannels);

        var plImaxMa = Assert.IsType<TSAudioStream>(playlist.Streams[imaxMaPid]);
        Assert.Equal("IMAX DTS:X Master Audio", plImaxMa.CodecName);
        Assert.Equal("7.1", plImaxMa.ChannelDescription);
        Assert.StartsWith("7.1.4-IMAX / 48 kHz / ", plImaxMa.Description);
        var plImaxMaMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plImaxMa.ExtendedData);
        Assert.True(plImaxMaMeta.IsBdCompliant);
        Assert.True(plImaxMaMeta.IsImaxEnhanced);
        Assert.Equal(4, plImaxMaMeta.SupplementalChannels);

        var plHra = Assert.IsType<TSAudioStream>(playlist.Streams[hraPid]);
        Assert.Equal("DTS-HD High-Res Audio", plHra.CodecName);
        Assert.Equal(2_046_000, plHra.BitRate);
        Assert.StartsWith("7.1 / 48 kHz /  2046 kbps / 24-bit", plHra.Description);
        Assert.NotNull(plHra.CoreStream);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plHra.ExtendedData).IsBdCompliant);

        var plImaxHra = Assert.IsType<TSAudioStream>(playlist.Streams[imaxHraPid]);
        Assert.Equal("IMAX DTS:X High-Res Audio", plImaxHra.CodecName);
        Assert.Equal(2_046_000, plImaxHra.BitRate);
        Assert.StartsWith("7.1-IMAX / 48 kHz /  2046 kbps / 24-bit", plImaxHra.Description);
        var plImaxHraMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plImaxHra.ExtendedData);
        Assert.True(plImaxHraMeta.IsBdCompliant);
        Assert.True(plImaxHraMeta.IsImaxEnhanced);

        var plCoreless = Assert.IsType<TSAudioStream>(playlist.Streams[corelessPid]);
        Assert.Equal("DTS-HD Master Audio", plCoreless.CodecName);
        Assert.Equal(96_000, plCoreless.SampleRate);
        Assert.Null(plCoreless.CoreStream);
        Assert.DoesNotContain("DTS Core", plCoreless.Description);
        var plCorelessMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plCoreless.ExtendedData);
        Assert.False(plCorelessMeta.IsBdCompliant);
        Assert.False(plCorelessMeta.HasCoreStream);

        var plExpress = Assert.IsType<TSAudioStream>(playlist.Streams[expressPid]);
        Assert.Equal("DTS Express", plExpress.CodecName);
        Assert.Equal(192_000, plExpress.BitRate);
        Assert.Null(plExpress.CoreStream);
        Assert.True(Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(plExpress.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void EvaluateBdCompliance_AndPbrSyncOffsetAndHeadphoneX_ValidateAllBluRayConstraints()
    {
        string? tag = null;
        var validCoreStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_AUDIO };
        TSCodecDTS.Scan(validCoreStream, TestBufferHelper.CreateReadBuffer(BuildDtsCoreFrame()), 0, ref tag);
        Assert.True(validCoreStream.IsInitialized);

        Assert.True(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_MASTER_AUDIO, 192_000, 5, 1, 24, 12_000_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXll, isXllVerified: true, isLbrVerified: false, hasDtsX: false, validCoreStream));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_MASTER_AUDIO, 192_000, 7, 1, 24, 12_000_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXll, isXllVerified: true, isLbrVerified: false, hasDtsX: false, validCoreStream));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_MASTER_AUDIO, 192_000, 5, 1, 24, 12_000_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXll, isXllVerified: true, isLbrVerified: false, hasDtsX: true, validCoreStream));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_MASTER_AUDIO, 48_000, 7, 1, 24, 25_000_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXll, isXllVerified: true, isLbrVerified: false, hasDtsX: true, validCoreStream));

        Assert.True(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_AUDIO, 96_000, 7, 1, 24, 3_840_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXbr, isXllVerified: false, isLbrVerified: false, hasDtsX: false, validCoreStream));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_AUDIO, 48_000, 7, 1, 24, 6_500_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXbr, isXllVerified: false, isLbrVerified: false, hasDtsX: false, validCoreStream));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_AUDIO, 48_000, 7, 1, 24, 2_046_000,
            TSCodecDTSHD.DtsExtensionMask.ExssXbr, isXllVerified: false, isLbrVerified: false, hasDtsX: false, null));

        Assert.True(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_SECONDARY_AUDIO, 48_000, 2, 0, 16, 192_000,
            TSCodecDTSHD.DtsExtensionMask.ExssLbr, isXllVerified: false, isLbrVerified: true, hasDtsX: false, null));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_SECONDARY_AUDIO, 48_000, 2, 0, 16, 192_000,
            TSCodecDTSHD.DtsExtensionMask.ExssLbr, isXllVerified: false, isLbrVerified: false, hasDtsX: false, null));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_SECONDARY_AUDIO, 48_000, 2, 0, 16, 384_000,
            TSCodecDTSHD.DtsExtensionMask.ExssLbr, isXllVerified: false, isLbrVerified: true, hasDtsX: false, null));
        Assert.False(TSCodecDTSHD.EvaluateBdCompliance(
            TSStreamType.DTS_HD_SECONDARY_AUDIO, 48_000, 2, 0, 16, 192_000,
            TSCodecDTSHD.DtsExtensionMask.ExssLbr, isXllVerified: false, isLbrVerified: true, hasDtsX: false, validCoreStream));

        // Mid-stream PBR entry where previous XLL frame's CRC-validated DTS:X tail precedes nuExSSXLLSyncOffset + Headphone:X representationType=3
        var prevTail = BuildStandardXllXFourHeightExtension();
        var nextXll = BuildXllFrame(12, 24, 2, XllMaskStereo, new byte[24], trailingExtraData: []);
        var pbrPayload = BitWriter.Concat(prevTail, nextXll);
        var pbrHeadphoneExss = BuildExssFrameWithCustomRepresentation(
            sampleRateIndex: 12,
            bitResolution: 24,
            totalChannels: 2,
            representationType: 3, // Lh/Rh Headphone:X
            xllPayload: pbrPayload,
            xllSyncOffset: prevTail.Length);

        var hpStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.DTS_HD_MASTER_AUDIO };
        TSCodecDTSHD.Scan(hpStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(BuildDtsCoreFrame(), pbrHeadphoneExss)), 0, ref tag);
        Assert.True(hpStream.IsInitialized);
        Assert.True(hpStream.HasExtensions);
        var hpMeta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(hpStream.ExtendedData);
        Assert.True(hpMeta.IsHeadphoneX);
        Assert.True(hpMeta.HasDtsX);
    }

    internal static byte[] BuildDtsCoreFrame(
        byte amode = 9,
        byte srCode = 13,
        byte rateCode = 24,
        byte lfeFlag = 1,
        byte pcmRes = 6,
        byte vernum = 7,
        byte rawDialNorm = 0,
        bool crcPresent = false,
        bool extAudioPresent = false,
        byte extAudioId = 0,
        int frameSizeBytes = 128,
        int pcmBlocks = 16,
        byte deficitSamplesMinus1 = 31,
        bool fixedBit = false,
        ReadOnlySpan<byte> extensionPayload = default)
    {
        var totalBytes = Math.Max(frameSizeBytes, 32 + extensionPayload.Length);
        var bw = new BitWriter();
        bw.WriteBits(TSCodecDTS.CoreSyncWord, 32);
        bw.WriteBit(true); // FTYPE = 1 (normal)
        bw.WriteBits(deficitSamplesMinus1, 5);
        bw.WriteBit(crcPresent);
        bw.WriteBits((ulong)(pcmBlocks - 1), 7);
        bw.WriteBits((ulong)(totalBytes - 1), 14);
        bw.WriteBits(amode, 6);
        bw.WriteBits(srCode, 4);
        bw.WriteBits(rateCode, 5);
        bw.WriteBit(fixedBit); // FixedBit (must be 0 in compliant ETSI TS 102 114 streams)
        bw.WriteBits(0, 4);    // DYNF, TIMEF, AUXF, HDCD
        bw.WriteBits(extAudioId, 3);
        bw.WriteBit(extAudioPresent);
        bw.WriteBit(false); // ASPF
        bw.WriteBits(lfeFlag, 2);
        bw.WriteBit(false); // HFLAG
        if (crcPresent)
        {
            bw.WriteBits(0x1234, 16); // HCRC
        }

        bw.WriteBit(false); // FILTS
        bw.WriteBits(vernum, 4);
        bw.WriteBits(0, 2); // CHIST
        bw.WriteBits(pcmRes, 3);
        bw.WriteBits(0, 2); // SUMF, SUMS
        bw.WriteBits(rawDialNorm, 4);

        var headerBytes = bw.ToArray();
        var frame = new byte[totalBytes];
        headerBytes.CopyTo(frame, 0);
        if (!extensionPayload.IsEmpty)
        {
            extensionPayload.CopyTo(frame.AsSpan(totalBytes - extensionPayload.Length));
        }

        return frame;
    }

    internal static byte[] BuildCoreXChExtension(int sizeBytes)
    {
        var total = Math.Max(sizeBytes, 96);
        var bw = new BitWriter();
        bw.WriteBits(TSCodecDTS.SyncWordXCh, 32);
        bw.WriteBits((ulong)(total - 1), 10);
        bw.WriteBits(1, 4);
        var hdr = bw.ToArray();
        var buf = new byte[total];
        hdr.CopyTo(buf, 0);
        return buf;
    }

    internal static byte[] BuildCoreX96Extension(int sizeBytes)
    {
        var total = Math.Max(sizeBytes, 96);
        var bw = new BitWriter();
        bw.WriteBits(TSCodecDTS.SyncWordX96, 32);
        bw.WriteBits((ulong)(total - 1), 12);
        bw.WriteBits(0, 4);
        var hdr = bw.ToArray();
        var buf = new byte[total];
        hdr.CopyTo(buf, 0);
        return buf;
    }

    internal static byte[] BuildCoreXXChExtension(int addedChannels)
    {
        const int hdrSize = 12;
        var hdrBw = new BitWriter();
        hdrBw.WriteBits(TSCodecDTS.SyncWordXXCh, 32);
        hdrBw.WriteBits(hdrSize - 1, 6);
        hdrBw.WriteBit(false);
        hdrBw.WriteBits(16 - 1, 5);
        hdrBw.WriteBits(0, 2);
        hdrBw.WriteBits(32 - 1, 14);
        var hdrBytes = new byte[hdrSize];
        hdrBw.ToArray().CopyTo(hdrBytes, 0);
        WriteTrailingCrc16(hdrBytes, startOffset: 4);

        var csBw = new BitWriter();
        csBw.WriteBits(8 - 1, 7);
        csBw.WriteBits((ulong)(addedChannels - 1), 3);
        var csBytes = csBw.ToArray();

        var total = new byte[hdrSize + 32];
        hdrBytes.CopyTo(total, 0);
        csBytes.CopyTo(total, hdrSize);
        return total;
    }

    internal static byte[] BuildHraComponentPayload(uint syncWord, int totalBytes)
    {
        const int hdrSize = 8;
        var buf = new byte[Math.Max(totalBytes, 16)];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), syncWord);
        buf[4] = (hdrSize - 1) << 2;
        WriteTrailingCrc16(buf.AsSpan(0, hdrSize), startOffset: 4);
        return buf;
    }

    internal static byte[] BuildTrailingSyncMarker(uint syncWord)
    {
        var tail = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(tail.AsSpan(0, 4), syncWord);
        return tail;
    }

    internal static byte[] BuildFourChannelHeightXllHeader()
    {
        const int headerSize = 12;
        var bw = new BitWriter();
        bw.WriteBits(headerSize - 1, 10);
        bw.WriteBits(4 - 1, 4);   // 4 height channels
        bw.WriteBits(0xF, 4);     // independent full-coded signals
        bw.WriteBits(24 - 1, 5);  // 24-bit PCM
        bw.WriteBits(24 - 1, 5);  // 24-bit storage
        bw.WriteBits(12, 4);      // 48 kHz
        bw.WriteBits(0, 2);       // nuSampFreqInterp = 0
        bw.WriteBits(0, 2);       // nuReplacementSet = 0
        bw.WriteBit(false);       // no custom speaker mapping coefficients
        var hdr = new byte[headerSize];
        bw.ToArray().CopyTo(hdr, 0);
        WriteTrailingCrc16(hdr, startOffset: 0);
        return hdr;
    }

    internal static byte[] BuildStandardXllXFourHeightExtension()
    {
        // 22-byte CRC-protected type-2 7.1.4 fold matrix (from FATE dtsx_7.1.4_24bit.dts) + CRC-valid 4-channel XLL height header.
        var wrapper20 = Convert.FromHexString("02000850284BFA710D6202FA02DC13710DC8373C");
        var wrapper22 = new byte[22];
        wrapper20.CopyTo(wrapper22, 0);
        WriteTrailingCrc16(wrapper22, startOffset: 0);
        return BitWriter.Concat(wrapper22, BuildFourChannelHeightXllHeader(), new byte[4]);
    }

    internal static byte[] BuildPostAssetHra714Extension()
    {
        var wrapper20 = Convert.FromHexString("02000850284BFA710D6202FA02DC13710DC8373C");
        var wrapper22 = new byte[22];
        wrapper20.CopyTo(wrapper22, 0);
        WriteTrailingCrc16(wrapper22, startOffset: 0);
        return BitWriter.Concat([0x3A, 0x42, 0x9B, 0x0A, 0x00, 0x11], wrapper22);
    }

    internal static byte[] BuildAlternateDtsXExtension(uint syncWord)
    {
        var prefix = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(0, 4), syncWord);
        WriteTrailingCrc16(prefix, startOffset: 0);
        return BitWriter.Concat(prefix, [0x03, 0x34, 0x38, 0x8C, 0x4F, 0x00, 0x00, 0x00, 0x00, 0x00]);
    }

    internal static byte[] BuildAlternateDtsXWithFourChannelHeightSet(uint syncWord)
    {
        var prefix = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(0, 4), syncWord);
        WriteTrailingCrc16(prefix, startOffset: 0);
        ReadOnlySpan<byte> outerSuffix = [0x03, 0x34, 0x38, 0x8C, 0x4F, 0x00];

        // 8-byte C5 control block: tag=0xC5 (8 bits), bit 8=0, encodedSpan=4 (10 bits at bits 9..18),
        // followed at commonBit=23 by 13-bit geometry (segLog2=1 -> 2 segs, segSampleLog2=8 -> 256 smpls, navSizeMinus1=9 -> 10 bits).
        var ctrlBw = new BitWriter();
        ctrlBw.WriteBits(0xC5, 8);
        ctrlBw.WriteBit(false);
        ctrlBw.WriteBits(4, 9); // encodedSpan = 4 (bits 9..17 -> commonBit = 23 -> width = 23 - 14 = 9 bits)
        ctrlBw.WriteBits(0, 5); // bits 18..22 non-geometry
        ctrlBw.WriteBits(1, 4); // segLog2 = 1 (2 segments)
        ctrlBw.WriteBits(8, 4); // segSampleLog2 = 8 (256 samples -> 2*256 = 512)
        ctrlBw.WriteBits(9, 5); // navSizeMinus1 = 9 (10 bits)
        var ctrlRaw = ctrlBw.ToArray();
        var control = new byte[8];
        ctrlRaw.CopyTo(control, 0);

        // controlStart = 6 + 6 = 12; nominal = encodedSpan(4) * 2 + 12 + 12 = 32.
        var preHeaderLen = 32;
        var payload = new byte[preHeaderLen + 16];
        prefix.CopyTo(payload, 0);
        outerSuffix.CopyTo(payload.AsSpan(6));
        control.CopyTo(payload.AsSpan(12));
        BuildFourChannelHeightXllHeader().CopyTo(payload.AsSpan(preHeaderLen));
        return payload;
    }

    internal static byte[] BuildPrivateMetadataBlockWithObjectCount(int objectCount)
    {
        // Type-241 primary presentation header for AssociationMode=1:
        // byte 0 = 0xF1, byte 1 = 0x40 (Primary=true, ShortForm=false),
        // 10 bits skipped = 0, hasExtraFlag=0, hasObjects=1, 4-bit countMinus1 = objectCount - 1.
        var elemBw = new BitWriter();
        elemBw.WriteBits(0xF1, 8);
        elemBw.WriteBits(0x40, 8);
        elemBw.WriteBits(0, 10);
        elemBw.WriteBit(false);
        elemBw.WriteBit(true);
        elemBw.WriteBits((ulong)(objectCount - 1), 4);
        var elemBytes = elemBw.ToArray(); // 4 bytes total (2-byte header + 2-byte payload -> ElementSize = 2)

        var block = new byte[elemBytes.Length + 2];
        elemBytes.CopyTo(block, 0);
        WriteTrailingCrc16(block, startOffset: 0);
        return block;
    }

    internal static byte[] BuildXllFrame(
        byte sampleRateIndex,
        int bitResolution,
        int channelsInSet,
        uint chMask,
        ReadOnlySpan<byte> bandPayload,
        ReadOnlySpan<byte> trailingExtraData) =>
        BuildXllFrame(sampleRateIndex, bitResolution, channelsInSet, chMask, bandPayload, trailingExtraData, out _);

    internal static byte[] BuildXllFrame(
        byte sampleRateIndex,
        int bitResolution,
        int channelsInSet,
        uint chMask,
        ReadOnlySpan<byte> bandPayload,
        ReadOnlySpan<byte> trailingExtraData,
        out int bandEndOffset)
    {
        var bandLen = Math.Max(1, bandPayload.Length);

        // 1. Channel Set Sub-Header (ETSI TS 102 114 Table 8-6, including bHierChSet and per-channel DCASpeakerMask)
        const int csHeaderSize = 12;
        var csBw = new BitWriter();
        csBw.WriteBits(csHeaderSize - 1, 10);
        csBw.WriteBits((ulong)(channelsInSet - 1), 4);
        csBw.WriteBits(0, channelsInSet); // nuResidualChEncode
        csBw.WriteBits((ulong)(bitResolution - 1), 5);
        csBw.WriteBits((ulong)(bitResolution - 1), 5);
        csBw.WriteBits(sampleRateIndex, 4);
        csBw.WriteBits(0, 2); // nuSampFreqInterp
        csBw.WriteBits(0, 2); // nuReplacementSet = 0
        csBw.WriteBit(true);  // bPrimaryChSet
        csBw.WriteBit(false); // bDownmixCoeffCodeEmbedded
        csBw.WriteBit(false); // bHierChSet (single channel set)
        csBw.WriteBit(true);  // bChMaskEnabled
        csBw.WriteBits(chMask, 16);
        var csRaw = csBw.ToArray();
        var csBytes = new byte[csHeaderSize];
        csRaw.CopyTo(csBytes, 0);
        WriteTrailingCrc16(csBytes, startOffset: 0);

        // 2. NAVI Table (1 or 2 frequency bands depending on sampleRateIndex > 13, 1 segment, 1 channel set)
        var nBands = sampleRateIndex > 13 ? 2 : 1;
        var naviBw = new BitWriter();
        for (var b = 0; b < nBands; b++)
        {
            var segLen = b == 0 ? bandLen : 4;
            naviBw.WriteBits((ulong)(segLen - 1), 16);
        }
        var naviPayload = naviBw.ToArray();
        var naviBytes = new byte[naviPayload.Length + 2];
        naviPayload.CopyTo(naviBytes, 0);
        WriteTrailingCrc16(naviBytes, startOffset: 0);

        var totalBandBytes = bandLen + (nBands == 2 ? 4 : 0);
        const int commonHeaderSize = 16;
        bandEndOffset = ((commonHeaderSize + csBytes.Length + naviBytes.Length + totalBandBytes + 3) & ~3);
        var alignPad = bandEndOffset - (commonHeaderSize + csBytes.Length + naviBytes.Length + totalBandBytes);

        // 3. Common Header (16 bytes total including 4-byte syncword and 2-byte CRC-16 over bytes 4..15)
        var totalXllFrameSize = bandEndOffset + trailingExtraData.Length;
        var cmnBw = new BitWriter();
        cmnBw.WriteBits(TSCodecDTSHD.SyncWordXll, 32);
        cmnBw.WriteBits(0, 4);
        cmnBw.WriteBits(commonHeaderSize - 1, 8);
        cmnBw.WriteBits(16 - 1, 5);
        cmnBw.WriteBits((ulong)(totalXllFrameSize - 1), 16);
        cmnBw.WriteBits(0, 4);      // nNumChSetsInFrame = 1
        cmnBw.WriteBits(0, 4);      // nSegmentsInFrame = 1
        cmnBw.WriteBits(9, 4);      // nSmplInSeg = 512
        cmnBw.WriteBits(16 - 1, 5); // nBits4SSize = 16
        cmnBw.WriteBits(0, 2);
        cmnBw.WriteBit(false);
        cmnBw.WriteBits(16 - 1, 5); // nBits4ChMask = 16
        var cmnBytes = new byte[commonHeaderSize];
        cmnBw.ToArray().CopyTo(cmnBytes, 0);
        WriteTrailingCrc16(cmnBytes, startOffset: 4);

        var bandArray = new byte[totalBandBytes + alignPad];
        bandPayload.CopyTo(bandArray);

        return BitWriter.Concat(cmnBytes, csBytes, naviBytes, bandArray, trailingExtraData.ToArray());
    }

    internal static byte[] BuildTwoSetHierarchical71XllFrame(byte sampleRateIndex, int bitResolution)
    {
        // Primary ChSet 0: 6 channels (5.1, XllMask5Point1 = 0x003F), bHierChSet = true
        const int cs0Size = 12;
        var cs0Bw = new BitWriter();
        cs0Bw.WriteBits(cs0Size - 1, 10);
        cs0Bw.WriteBits(6 - 1, 4);
        cs0Bw.WriteBits(0, 6);
        cs0Bw.WriteBits((ulong)(bitResolution - 1), 5);
        cs0Bw.WriteBits((ulong)(bitResolution - 1), 5);
        cs0Bw.WriteBits(sampleRateIndex, 4);
        cs0Bw.WriteBits(0, 2);
        cs0Bw.WriteBits(0, 2);
        cs0Bw.WriteBit(true);  // bPrimaryChSet = true
        cs0Bw.WriteBit(false); // bDownmixCoeffCodeEmbedded = false
        cs0Bw.WriteBit(true);  // bHierChSet = true (hierOfs becomes 6)
        cs0Bw.WriteBit(true);  // bChMaskEnabled = true
        cs0Bw.WriteBits(XllMask5Point1, 16);
        var cs0 = new byte[cs0Size];
        cs0Bw.ToArray().CopyTo(cs0, 0);
        WriteTrailingCrc16(cs0, 0);

        // Secondary ChSet 1: 2 channels (Lsr + Rsr = 0x0180), bPrimaryChSet = false, bDownmixCoeffCodeEmbedded = true (6 * (2 + 1) * 9 = 162 bits)
        const int cs1Size = 32;
        var cs1Bw = new BitWriter();
        cs1Bw.WriteBits(cs1Size - 1, 10);
        cs1Bw.WriteBits(2 - 1, 4);
        cs1Bw.WriteBits(3, 2);
        cs1Bw.WriteBits((ulong)(bitResolution - 1), 5);
        cs1Bw.WriteBits((ulong)(bitResolution - 1), 5);
        cs1Bw.WriteBits(sampleRateIndex, 4);
        cs1Bw.WriteBits(0, 2);
        cs1Bw.WriteBits(0, 2);
        cs1Bw.WriteBit(false); // bPrimaryChSet = false
        cs1Bw.WriteBit(true);  // bDownmixCoeffCodeEmbedded = true
        cs1Bw.WriteBit(true);  // bDownmixEmbedded = true
        cs1Bw.WriteBit(true);  // bHierChSet = true
        for (var row = 0; row < 6 * 3; row++)
        {
            cs1Bw.WriteBits(0, 9); // 6 rows * (1 scale + 2 coeffs) * 9 bits
        }
        cs1Bw.WriteBit(true);  // bChMaskEnabled = true
        cs1Bw.WriteBits(0x0180U, 16); // Lsr | Rsr
        var cs1 = new byte[cs1Size];
        cs1Bw.ToArray().CopyTo(cs1, 0);
        WriteTrailingCrc16(cs1, 0);

        // NAVI table: 1 band, 1 segment, 2 channel sets -> 2 x 16-bit sizes + 2-byte CRC = 6 bytes
        var navi = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(navi.AsSpan(0, 2), 15); // 16 bytes
        BinaryPrimitives.WriteUInt16BigEndian(navi.AsSpan(2, 2), 15); // 16 bytes
        WriteTrailingCrc16(navi, 0);

        const int cmnSize = 16;
        var totalSize = cmnSize + cs0Size + cs1Size + navi.Length + 32;
        var cmnBw = new BitWriter();
        cmnBw.WriteBits(TSCodecDTSHD.SyncWordXll, 32);
        cmnBw.WriteBits(0, 4);
        cmnBw.WriteBits(cmnSize - 1, 8);
        cmnBw.WriteBits(16 - 1, 5);
        cmnBw.WriteBits((ulong)(totalSize - 1), 16);
        cmnBw.WriteBits(2 - 1, 4); // nNumChSetsInFrame = 2
        cmnBw.WriteBits(0, 4);
        cmnBw.WriteBits(9, 4);
        cmnBw.WriteBits(16 - 1, 5);
        cmnBw.WriteBits(0, 2);
        cmnBw.WriteBit(false);
        cmnBw.WriteBits(16 - 1, 5);
        var cmn = new byte[cmnSize];
        cmnBw.ToArray().CopyTo(cmn, 0);
        WriteTrailingCrc16(cmn, 4);

        return BitWriter.Concat(cmn, cs0, cs1, navi, new byte[32]);
    }

    internal static byte[] BuildLbrPayload(byte sampleRateIndex, ushort spkrMask, int bitrateBps, int totalBytes)
    {
        var buf = new byte[Math.Max(totalBytes, 24)];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), TSCodecDTSHD.SyncWordLbr);
        buf[4] = 2; // LBR_HDRCODE_DECODERINIT
        buf[5] = sampleRateIndex;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), spkrMask);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0x0800); // version (LE)
        buf[10] = 0;
        var msNibble = (bitrateBps >> 16) & 0x0F;
        buf[11] = (byte)((msNibble << 4) | msNibble);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), (ushort)(bitrateBps & 0xFFFF));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), (ushort)(bitrateBps & 0xFFFF));
        return buf;
    }

    internal static byte[] BuildExssFrame(
        byte sampleRateIndex,
        int bitResolution,
        int totalChannels,
        uint spkrMask,
        TSCodecDTSHD.DtsExtensionMask extensionMask,
        ReadOnlySpan<byte> assetPayload,
        byte extSsIndex = 0,
        uint[]? activeExSsMasks = null,
        bool staticFieldsPresent = true,
        byte durationCode = 0,
        byte dialNormCode = 0,
        int exactExssFrameSizeBytes = 0,
        ReadOnlySpan<byte> postAssetPayload = default,
        bool xllSyncPresent = false,
        int xllDelayFrames = 0,
        int xllSyncOffset = 0,
        int privateXllMetadataOffset = -1,
        byte privateXllMetadataElemSize = 0)
    {
        var masks = activeExSsMasks ?? [1U];

        var descBw = new BitWriter();
        if (staticFieldsPresent)
        {
            descBw.WriteBit(false);
            descBw.WriteBit(false);
            descBw.WriteBit(false);
            descBw.WriteBits((ulong)(bitResolution - 1), 5);
            descBw.WriteBits(sampleRateIndex, 4);
            descBw.WriteBits((ulong)(totalChannels - 1), 8);
            descBw.WriteBit(true);
            if (totalChannels > 2) descBw.WriteBit(false);
            if (totalChannels > 6) descBw.WriteBit(false);
            descBw.WriteBit(true);
            descBw.WriteBits(3, 2);
            descBw.WriteBits(spkrMask, 16);
            descBw.WriteBits(0, 3);
        }

        descBw.WriteBit(false);
        descBw.WriteBit(dialNormCode > 0);
        if (dialNormCode > 0)
        {
            descBw.WriteBits(dialNormCode, 5);
        }

        descBw.WriteBits(0, 2);
        descBw.WriteBits((ushort)extensionMask, 12);

        if ((extensionMask & TSCodecDTSHD.DtsExtensionMask.ExssXbr) != 0)
        {
            descBw.WriteBits((ulong)(assetPayload.Length - 1), 14);
        }

        if ((extensionMask & TSCodecDTSHD.DtsExtensionMask.ExssXxch) != 0)
        {
            descBw.WriteBits((ulong)(assetPayload.Length - 1), 14);
        }

        if ((extensionMask & TSCodecDTSHD.DtsExtensionMask.ExssX96) != 0)
        {
            descBw.WriteBits((ulong)(assetPayload.Length - 1), 12);
        }

        if ((extensionMask & TSCodecDTSHD.DtsExtensionMask.ExssLbr) != 0)
        {
            descBw.WriteBits((ulong)(assetPayload.Length - 1), 14);
            descBw.WriteBit(false);
        }

        if ((extensionMask & TSCodecDTSHD.DtsExtensionMask.ExssXll) != 0)
        {
            descBw.WriteBits((ulong)(assetPayload.Length - 1), 16);
            descBw.WriteBit(xllSyncPresent);
            if (xllSyncPresent)
            {
                descBw.WriteBits(4, 4);
                descBw.WriteBits(4 - 1, 5);
                descBw.WriteBits((ulong)xllDelayFrames, 4);
                descBw.WriteBits((ulong)xllSyncOffset, 16);
            }
        }

        if (privateXllMetadataOffset >= 0)
        {
            descBw.WriteBits(0, 3); // 3 bits
            descBw.WriteBit(false); // 1 bit
            descBw.WriteBit(false); // extraNavFlag = 0
            descBw.WriteBit(false); // 1 bit
            if (staticFieldsPresent)
            {
                descBw.WriteBits(0, 2); // spkrMaskEnabled -> 2 bits
            }
            descBw.WriteBit(true);  // xllMetadataPresent = true
            descBw.WriteBit(false); // xllObjectMetadataPresent = false
            descBw.WriteBits((ulong)privateXllMetadataOffset, 16);
            descBw.WriteBits(0, 4); // 1 element
            descBw.WriteBits(privateXllMetadataElemSize, 8);
        }

        var descBodyBits = descBw.BitLength;
        var totalDescBytes = (12 + descBodyBits + 7) / 8;

        var fullDescBw = new BitWriter();
        fullDescBw.WriteBits((ulong)(totalDescBytes - 1), 9);
        fullDescBw.WriteBits(0, 3);
        AppendBits(fullDescBw, descBw);
        while ((fullDescBw.BitLength & 7) != 0)
        {
            fullDescBw.WriteBit(false);
        }

        var fullDescBytes = fullDescBw.ToArray();

        var staticBw = new BitWriter();
        staticBw.WriteBit(staticFieldsPresent);
        if (staticFieldsPresent)
        {
            staticBw.WriteBits(2, 2);
            staticBw.WriteBits(durationCode, 3);
            staticBw.WriteBit(false);
            staticBw.WriteBits((ulong)(masks.Length - 1), 3);
            staticBw.WriteBits(0, 3);
            foreach (var m in masks)
            {
                staticBw.WriteBits(m, extSsIndex + 1);
            }

            foreach (var m in masks)
            {
                for (var j = 0; j <= extSsIndex; j++)
                {
                    if (((m >> j) & 1U) != 0)
                    {
                        staticBw.WriteBits(0x01, 8);
                    }
                }
            }

            staticBw.WriteBit(false);
        }

        var prefixFixedBits = 32 + 8 + 2 + 1 + 8 + 16;
        var preCrcBits = prefixFixedBits + staticBw.BitLength + 16 + fullDescBytes.Length * 8;
        var headerSizeBytes = (preCrcBits + 7) / 8 + 2;
        var declaredAssetBytes = assetPayload.Length;
        var minFrameSizeBytes = headerSizeBytes + declaredAssetBytes + postAssetPayload.Length;
        var frameSizeBytes = Math.Max(minFrameSizeBytes, exactExssFrameSizeBytes);
        var effectiveAssetBytes = postAssetPayload.IsEmpty
            ? frameSizeBytes - headerSizeBytes
            : declaredAssetBytes;

        var hdrBw = new BitWriter();
        hdrBw.WriteBits(TSCodecDTSHD.ExssSyncWord, 32);
        hdrBw.WriteBits(0x00, 8);
        hdrBw.WriteBits(extSsIndex, 2);
        hdrBw.WriteBit(false);
        hdrBw.WriteBits((ulong)(headerSizeBytes - 1), 8);
        hdrBw.WriteBits((ulong)(frameSizeBytes - 1), 16);
        AppendBits(hdrBw, staticBw);
        hdrBw.WriteBits((ulong)(effectiveAssetBytes - 1), 16);
        hdrBw.WriteBytes(fullDescBytes);
        while ((hdrBw.BitLength & 7) != 0)
        {
            hdrBw.WriteBit(false);
        }

        var hdrBytes = new byte[headerSizeBytes];
        hdrBw.ToArray().CopyTo(hdrBytes, 0);
        WriteTrailingCrc16(hdrBytes, startOffset: 5);

        var frame = new byte[frameSizeBytes];
        hdrBytes.CopyTo(frame, 0);
        assetPayload.CopyTo(frame.AsSpan(headerSizeBytes));
        if (!postAssetPayload.IsEmpty)
        {
            postAssetPayload.CopyTo(frame.AsSpan(headerSizeBytes + effectiveAssetBytes));
        }

        return frame;
    }

    private static byte[] BuildExssFrameWithCustomRepresentation(
        byte sampleRateIndex,
        int bitResolution,
        int totalChannels,
        byte representationType,
        ReadOnlySpan<byte> xllPayload,
        int xllSyncOffset)
    {
        var descBw = new BitWriter();
        descBw.WriteBit(false);
        descBw.WriteBit(false);
        descBw.WriteBit(false);
        descBw.WriteBits((ulong)(bitResolution - 1), 5);
        descBw.WriteBits(sampleRateIndex, 4);
        descBw.WriteBits((ulong)(totalChannels - 1), 8);
        descBw.WriteBit(false);
        descBw.WriteBits(representationType, 3);
        descBw.WriteBit(false);
        descBw.WriteBit(false);
        descBw.WriteBits(1, 2);
        descBw.WriteBits((ulong)(xllPayload.Length - 1), 16);
        descBw.WriteBit(true);
        descBw.WriteBits(4, 4);
        descBw.WriteBits(4 - 1, 5);
        descBw.WriteBits(1, 4);
        descBw.WriteBits((ulong)xllSyncOffset, 16);

        var totalDescBytes = (12 + descBw.BitLength + 7) / 8;
        var fullDescBw = new BitWriter();
        fullDescBw.WriteBits((ulong)(totalDescBytes - 1), 9);
        fullDescBw.WriteBits(0, 3);
        AppendBits(fullDescBw, descBw);
        while ((fullDescBw.BitLength & 7) != 0)
        {
            fullDescBw.WriteBit(false);
        }

        var fullDescBytes = fullDescBw.ToArray();
        var staticBw = new BitWriter();
        staticBw.WriteBit(true);
        staticBw.WriteBits(2, 2);
        staticBw.WriteBits(0, 3);
        staticBw.WriteBit(false);
        staticBw.WriteBits(0, 3);
        staticBw.WriteBits(0, 3);
        staticBw.WriteBits(1, 1);
        staticBw.WriteBits(1, 8);
        staticBw.WriteBit(false);

        var prefixFixedBits = 32 + 8 + 2 + 1 + 8 + 16;
        var preCrcBits = prefixFixedBits + staticBw.BitLength + 16 + fullDescBytes.Length * 8;
        var headerSizeBytes = (preCrcBits + 7) / 8 + 2;
        var frameSizeBytes = headerSizeBytes + xllPayload.Length;

        var hdrBw = new BitWriter();
        hdrBw.WriteBits(TSCodecDTSHD.ExssSyncWord, 32);
        hdrBw.WriteBits(0, 8);
        hdrBw.WriteBits(0, 2);
        hdrBw.WriteBit(false);
        hdrBw.WriteBits((ulong)(headerSizeBytes - 1), 8);
        hdrBw.WriteBits((ulong)(frameSizeBytes - 1), 16);
        AppendBits(hdrBw, staticBw);
        hdrBw.WriteBits((ulong)(xllPayload.Length - 1), 16);
        hdrBw.WriteBytes(fullDescBytes);
        while ((hdrBw.BitLength & 7) != 0)
        {
            hdrBw.WriteBit(false);
        }

        var hdrBytes = new byte[headerSizeBytes];
        hdrBw.ToArray().CopyTo(hdrBytes, 0);
        WriteTrailingCrc16(hdrBytes, startOffset: 5);

        var frame = new byte[frameSizeBytes];
        hdrBytes.CopyTo(frame, 0);
        xllPayload.CopyTo(frame.AsSpan(headerSizeBytes));
        return frame;
    }

    private static void WriteTrailingCrc16(Span<byte> buffer, int startOffset)
    {
        var crc = TSCodecDTS.ComputeCrc16Ccitt(buffer.Slice(startOffset, buffer.Length - startOffset - 2));
        BinaryPrimitives.WriteUInt16BigEndian(buffer[^2..], crc);
    }

    private static void AppendBits(BitWriter target, BitWriter source)
    {
        var srcBytes = source.ToArray();
        for (var bit = 0; bit < source.BitLength; bit++)
        {
            var b = srcBytes[bit >> 3];
            var isSet = ((b >> (7 - (bit & 7))) & 1) != 0;
            target.WriteBit(isSet);
        }
    }

    private static void WriteClpiVideoEntry(Span<byte> clipData, ref int offset, ushort pid)
    {
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(offset, 2), pid);
        clipData[offset + 2] = 9;
        clipData[offset + 3] = (byte)TSStreamType.HEVC_VIDEO;
        clipData[offset + 4] = ((byte)TSVideoFormat.VIDEOFORMAT_2160p << 4) | (byte)TSFrameRate.FRAMERATE_24;
        clipData[offset + 5] = (byte)TSAspectRatio.ASPECT_16_9 << 4;
        offset += 2 + 9 + 1;
    }

    private static void WriteClpiAudioEntry(Span<byte> clipData, ref int offset, ushort pid, TSStreamType type, ReadOnlySpan<char> lang)
    {
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(offset, 2), pid);
        clipData[offset + 2] = 9;
        clipData[offset + 3] = (byte)type;
        clipData[offset + 4] = ((byte)TSChannelLayout.CHANNELLAYOUT_MULTI << 4) | (byte)TSSampleRate.SAMPLERATE_48;
        clipData[offset + 5] = (byte)lang[0];
        clipData[offset + 6] = (byte)lang[1];
        clipData[offset + 7] = (byte)lang[2];
        offset += 2 + 9 + 1;
    }
}
