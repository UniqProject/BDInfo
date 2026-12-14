using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class TrueHdCodecRegressionTests
{
    private const ushort DefaultAudioPid = 0x1100;

    [Fact]
    public void Scan_ChannelLayoutsSampleRatesAudioModesAndBitDepth_ParsesAccurately()
    {
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 36,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);

        string? tag = null;

        // 1. 7.1 @ 48 kHz, 24-bit (LR | C | LFE | LRs | LRrs = 0x004F, peakDataRate = 2400 -> 7.2 Mbps = 18.75 bps/ch -> 24-bit)
        var thd71 = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2400,
            substreams: 3,
            substreamInfo: 0x7C);
        var stream71 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO, LanguageCode = "eng" };
        TSCodecTrueHD.Scan(stream71, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(thd71, ac3Core)), ref tag);

        Assert.True(stream71.IsInitialized);
        Assert.Equal("HD", tag);
        Assert.Equal(48_000, stream71.SampleRate);
        Assert.Equal(7, stream71.ChannelCount);
        Assert.Equal(1, stream71.LFE);
        Assert.Equal(24, stream71.BitDepth);
        Assert.True(stream71.IsVBR);
        Assert.False(stream71.HasExtensions);
        Assert.Equal("Dolby TrueHD Audio", stream71.CodecName);

        // 2. 5.1 @ 96 kHz, 16-bit via 6ch fallback when chanAssign8Ch == 0!
        // Previously chanAssign8Ch == 0 left ChannelCount = 0 & LFE = 0, divided by 0 (PositiveInfinity > 14), and falsely reported 24-bit.
        // peakDataRate = 1056 @ 96 kHz -> peakBitrate = 6,336,000 bps -> 6,336,000 / 6 / 96,000 = 11.0 bps/ch <= 14 -> 16-bit.
        var thd5196K16Bit = BuildTrueHdMajorSyncAu(
            rateBits: 1,
            chanAssign6Ch: 0x0F, // LR | C | LFE | LRs
            chanAssign8Ch: 0x0000,
            peakDataRate: 1056,
            substreams: 2,
            substreamInfo: 0x3C);
        var stream51 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(stream51, TestBufferHelper.CreateReadBuffer(thd5196K16Bit), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(stream51);

        Assert.True(stream51.IsInitialized);
        Assert.Equal(96_000, stream51.SampleRate);
        Assert.Equal(5, stream51.ChannelCount);
        Assert.Equal(1, stream51.LFE);
        Assert.Equal(16, stream51.BitDepth);

        // 3. 5.1 @ 192 kHz, 24-bit (high peakDataRate = 1480 -> 17.76 Mbps; tests 64-bit peakDataRate * sampleRate arithmetic)
        var thd51192K = BuildTrueHdMajorSyncAu(
            rateBits: 2,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x0000,
            peakDataRate: 1480,
            substreams: 2,
            substreamInfo: 0x3C,
            modifier6Ch: 2); // Dolby Surround EX modifier on 5.1
        var stream192 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(stream192, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(thd51192K, ac3Core)), ref tag);

        Assert.True(stream192.IsInitialized);
        Assert.Equal(192_000, stream192.SampleRate);
        Assert.Equal(5, stream192.ChannelCount);
        Assert.Equal(1, stream192.LFE);
        Assert.Equal(24, stream192.BitDepth);
        Assert.Equal(TSAudioMode.Extended, stream192.AudioMode);
        var meta192 = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream192.ExtendedData);
        Assert.Equal(17_760_000L, meta192.PeakBitrate);
        Assert.True(meta192.IsBdCompliant);

        // 4. 2.0 Dolby Surround (Lt/Rt: modifier2Ch = 1) and 1.0 Mono fallback (chanAssign6Ch = 0, chanAssign8Ch = 0, modifier2Ch = 3)
        var thd20Surround = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x01, // LR
            chanAssign8Ch: 0x0000,
            peakDataRate: 600,
            substreams: 1,
            substreamInfo: 0x14,
            modifier2Ch: 1);
        var stream20 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(stream20, TestBufferHelper.CreateReadBuffer(thd20Surround), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(stream20);

        Assert.True(stream20.IsInitialized);
        Assert.Equal(2, stream20.ChannelCount);
        Assert.Equal(0, stream20.LFE);
        Assert.Equal(TSAudioMode.Surround, stream20.AudioMode);
        Assert.Contains("Dolby Surround", stream20.Description);

        var thd10Mono = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x00,
            chanAssign8Ch: 0x0000,
            peakDataRate: 300,
            substreams: 1,
            substreamInfo: 0x14,
            modifier2Ch: 3);
        var stream10 = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(stream10, TestBufferHelper.CreateReadBuffer(thd10Mono), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(stream10);

        Assert.True(stream10.IsInitialized);
        Assert.Equal(1, stream10.ChannelCount);
        Assert.Equal(0, stream10.LFE);
    }

    [Fact]
    public void Scan_AtmosVariantsAndNonAtmosExtraChannelMeaning_DistinguishesAccurately()
    {
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 36,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);
        string? tag = null;

        // 1. Standard BD Dolby Atmos: 7.1.2 bed (L/R, C, LFE, Ls/Rs, Ltf/Rtf, Lrs/Rrs = 0b00_0011_1111 = 0x03F -> 9.1 bed)
        // + 6 dynamic objects = 16 coded elements, 4th substream with 0xF1EC restart prefix.
        var bedPlusObjPayload = Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 15,
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x003F, // 9 full-range + 1 LFE
            dynamicObjectCount: 6);
        var atmosBedObjAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC, // Table 16: 4 substreams + extended_substream_info 3 -> 0xFC
            extraChannelMeaningPayload: bedPlusObjPayload,
            includeSubstream3Restart: true);

        var atmosStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO, LanguageCode = "eng" };
        TSCodecTrueHD.Scan(atmosStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(atmosBedObjAu, ac3Core)), ref tag);

        Assert.True(atmosStream.IsInitialized);
        Assert.True(atmosStream.HasExtensions);
        Assert.Equal(6, atmosStream.AtmosObjectCount);
        Assert.Equal("7.1", atmosStream.ChannelDescription);
        Assert.Equal("Dolby TrueHD/Atmos Audio", atmosStream.CodecName);
        Assert.Equal("Dolby Atmos", atmosStream.CodecAltName);
        Assert.Equal("Atmos", atmosStream.CodecShortName);
        Assert.Equal(
            "7.1+6 objects / 48 kHz / 24-bit (AC3 Core: 5.1 / 48 kHz /   640 kbps / DN -27dB)",
            atmosStream.Description);

        var atmosMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(atmosStream.ExtendedData);
        Assert.True(atmosMeta.HasAtmos);
        Assert.Equal(-27, atmosMeta.AtmosDialogueLevel);
        Assert.Equal(15, atmosMeta.AtmosMixLevelCode);
        Assert.Equal(16, atmosMeta.AtmosChannelCount);
        Assert.Equal(6, atmosMeta.AtmosDynamicObjectCount);
        Assert.False(atmosMeta.IsDynamicObjectOnlyProgram);
        Assert.True(atmosMeta.AtmosHasBed);
        Assert.Equal(9, atmosMeta.AtmosBedChannelCount);
        Assert.Equal(1, atmosMeta.AtmosBedLfeCount);
        Assert.True(atmosMeta.AtmosLfePresent);
        Assert.True(atmosMeta.Substream3RestartVerified);
        Assert.True(atmosMeta.HasAc3Core);
        Assert.True(atmosMeta.IsBdCompliant);

        // Clone() preserves HasExtensions, AtmosObjectCount, and immutable TrueHdMetadata
        var cloned = Assert.IsType<TSAudioStream>(atmosStream.Clone());
        Assert.True(cloned.HasExtensions);
        Assert.Equal(6, cloned.AtmosObjectCount);
        Assert.Equal(atmosStream.Description, cloned.Description);
        Assert.Equal(atmosMeta, cloned.ExtendedData);

        // 2. Dynamic-Object-Only Atmos Program (15 dynamic objects + LFE = 16 elements)
        var dynOnlyPayload = Build16ChChannelMeaningPayload(
            dialNorm: 31,
            mixLevelCode: 10,
            codedElements: 16,
            dynObjectOnly: true,
            lfePresentForDynOnly: true);
        var dynOnlyAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3000,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: dynOnlyPayload,
            includeSubstream3Restart: true);

        var dynOnlyStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(dynOnlyStream, TestBufferHelper.CreateReadBuffer(dynOnlyAu), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(dynOnlyStream);

        Assert.True(dynOnlyStream.IsInitialized);
        Assert.True(dynOnlyStream.HasExtensions);
        Assert.Equal(15, dynOnlyStream.AtmosObjectCount);
        Assert.StartsWith("7.1+15 objects / 48 kHz", dynOnlyStream.Description);
        var dynMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(dynOnlyStream.ExtendedData);
        Assert.True(dynMeta.IsDynamicObjectOnlyProgram);
        Assert.True(dynMeta.AtmosLfePresent);
        Assert.Equal(16, dynMeta.AtmosChannelCount);
        Assert.Equal(15, dynMeta.AtmosDynamicObjectCount);
        Assert.False(dynMeta.AtmosHasBed);

        // 3. ISF + Dynamic Objects Atmos Program (isfIdx = 2 -> 10 ISF channels + 6 dynamic objects)
        var isfPayload = Build16ChChannelMeaningPayload(
            dialNorm: 24,
            mixLevelCode: 12,
            codedElements: 16,
            dynObjectOnly: false,
            isfIndex: 2,
            dynamicObjectCount: 6);
        var isfAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2800,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: isfPayload,
            includeSubstream3Restart: true);

        var isfStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(isfStream, TestBufferHelper.CreateReadBuffer(isfAu), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(isfStream);

        Assert.Equal(6, isfStream.AtmosObjectCount);
        Assert.StartsWith("7.1+6 objects / 48 kHz", isfStream.Description);
        var isfMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(isfStream.ExtendedData);
        Assert.True(isfMeta.AtmosHasIsf);
        Assert.Equal(10, isfMeta.AtmosIsfChannelCount);
        Assert.Equal(6, isfMeta.AtmosDynamicObjectCount);

        // 3b. DVDFab-style 7.1+11 objects (4.1 bed [L/R + LFE + Ls/Rs = 5 elements] + 11 dynamic objects = 16 elements, 4620 kbps muxed / 640 kbps core),
        // singular +1 object, and 0-object Atmos (no extra_channel_meaning -> omits "+0 objects").
        var dvdFab11ObjPayload = Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 15,
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x000D,
            dynamicObjectCount: 11);
        var dvdFab11ObjAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: dvdFab11ObjPayload,
            includeSubstream3Restart: true);
        var dvdFabStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO, LanguageCode = "eng" };
        TSCodecTrueHD.Scan(dvdFabStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(dvdFab11ObjAu, ac3Core)), ref tag);
        dvdFabStream.BitRate = 4_620_000;
        Assert.Equal("7.1", dvdFabStream.ChannelDescription);
        Assert.Equal("Dolby Atmos 7.1", $"{dvdFabStream.CodecAltName} {dvdFabStream.ChannelDescription}");
        Assert.Equal(
            "7.1+11 objects / 48 kHz /  3980 kbps / 24-bit (AC3 Core: 5.1 / 48 kHz /   640 kbps / DN -27dB)",
            dvdFabStream.Description);

        var singleObjPayload = Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 15,
            codedElements: 11,
            dynObjectOnly: false,
            stdBedMask: 0x003F,
            dynamicObjectCount: 1);
        var singleObjAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: singleObjPayload,
            includeSubstream3Restart: true);
        var singleObjStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(singleObjStream, TestBufferHelper.CreateReadBuffer(singleObjAu), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(singleObjStream);
        Assert.Equal(1, singleObjStream.AtmosObjectCount);
        Assert.Equal("7.1+1 object / 48 kHz / 24-bit", singleObjStream.Description);

        var zeroObjAtmosAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC);
        var zeroObjAtmosStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(zeroObjAtmosStream, TestBufferHelper.CreateReadBuffer(zeroObjAtmosAu), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(zeroObjAtmosStream);
        Assert.True(zeroObjAtmosStream.HasExtensions);
        Assert.Equal(0, zeroObjAtmosStream.AtmosObjectCount);
        Assert.Equal("7.1 / 48 kHz / 24-bit", zeroObjAtmosStream.Description);

        // 4. Non-Atmos stream carrying extra_channel_meaning without 16ch presentation flag (substreams = 3, substreamInfo = 0x7C)
        // Previously falsely flagged HasExtensions = true simply because extra_channel_meaning had non-zero bytes!
        var nonAtmosWithExtraAu = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2400,
            substreams: 3,
            substreamInfo: 0x7C,
            extraChannelMeaningPayload: [0xFF, 0xA5, 0x5A]);

        var nonAtmosStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(nonAtmosStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(nonAtmosWithExtraAu, ac3Core)), ref tag);

        Assert.True(nonAtmosStream.IsInitialized);
        Assert.False(nonAtmosStream.HasExtensions);
        Assert.Equal("Dolby TrueHD Audio", nonAtmosStream.CodecName);
        var nonAtmosMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(nonAtmosStream.ExtendedData);
        Assert.False(nonAtmosMeta.HasAtmos);
        Assert.True(nonAtmosMeta.IsBdCompliant);

        // 5. Real-world Atmos multi-AU PES where Delta AUs precede Major Sync AU AND extra_substream_word (0x8000) is set!
        var extraWordMajor = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: bedPlusObjPayload,
            includeSubstream3Restart: true,
            includeExtraSubstreamWords: true);
        var extraWordDelta = BuildTrueHdDeltaAu(
            substreams: 4,
            payloadWordsPerSubstream: 10,
            includeExtraSubstreamWords: true);

        var multiAuPesStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        string? deltaTag = null;
        TSCodecTrueHD.Scan(
            multiAuPesStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(extraWordDelta, extraWordDelta)),
            ref deltaTag);
        Assert.Equal("HD", deltaTag);
        Assert.Null(multiAuPesStream.CoreStream);

        string? majorMidPesTag = null;
        TSCodecTrueHD.Scan(
            multiAuPesStream,
            TestBufferHelper.CreateReadBuffer(BitWriter.Concat(extraWordDelta, extraWordMajor, extraWordDelta)),
            ref majorMidPesTag);
        TSCodecTrueHD.CompleteStreamAtEof(multiAuPesStream);

        Assert.Equal("HD", majorMidPesTag);
        Assert.True(multiAuPesStream.IsInitialized);
        Assert.True(multiAuPesStream.HasExtensions);
        var extraWordMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(multiAuPesStream.ExtendedData);
        Assert.True(extraWordMeta.Substream3RestartVerified);
        Assert.Equal(6, extraWordMeta.AtmosDynamicObjectCount);
    }

    [Fact]
    public void Scan_InterleavedTrueHdAndAc3Core_AllOrderingsInitializeImmediatelyAndDeltaFramesTagAsHd()
    {
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 36,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);
        var thdMajor = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2600,
            substreams: 3,
            substreamInfo: 0x7C);
        var thdDelta = BuildTrueHdDeltaAu(substreams: 3, payloadWordsPerSubstream: 12);

        var parentDescriptor = new TSDescriptor(0x05, 4);
        "HDMV"u8.CopyTo(parentDescriptor.Value);

        // Order A: PES 1 = TrueHD Major Sync, PES 2 = TrueHD Delta, PES 3 = AC-3 Core
        // Previously PES 3 returned early after initializing CoreStream without finalizing stream.IsInitialized!
        var streamOrderA = new TSAudioStream
        {
            PID = DefaultAudioPid,
            StreamType = TSStreamType.AC3_TRUE_HD_AUDIO,
            LanguageCode = "eng",
            ChannelLayout = TSChannelLayout.CHANNELLAYOUT_COMBO,
            Descriptors = [parentDescriptor]
        };

        string? tag1 = null;
        TSCodecTrueHD.Scan(streamOrderA, TestBufferHelper.CreateReadBuffer(thdMajor), ref tag1);
        Assert.Equal("HD", tag1);
        Assert.False(streamOrderA.IsInitialized);
        Assert.Null(streamOrderA.CoreStream);
        Assert.Equal(7, streamOrderA.ChannelCount);

        string? tag2 = null;
        TSCodecTrueHD.Scan(streamOrderA, TestBufferHelper.CreateReadBuffer(thdDelta), ref tag2);
        Assert.Equal("HD", tag2); // Delta AU must be tagged "HD", not "CORE", and must not attach a ghost CoreStream
        Assert.False(streamOrderA.IsInitialized);
        Assert.Null(streamOrderA.CoreStream);

        string? tag3 = null;
        TSCodecTrueHD.Scan(streamOrderA, TestBufferHelper.CreateReadBuffer(ac3Core), ref tag3);
        Assert.Equal("CORE", tag3);
        Assert.True(streamOrderA.IsInitialized);
        Assert.NotNull(streamOrderA.CoreStream);
        Assert.Equal(DefaultAudioPid, streamOrderA.CoreStream.PID);
        Assert.Equal("eng", streamOrderA.CoreStream.LanguageCode);
        Assert.Single(streamOrderA.CoreStream.Descriptors);
        Assert.Equal(640_000, streamOrderA.CoreStream.BitRate);

        // Order B: PES 1 = AC-3 Core, PES 2 = TrueHD Delta, PES 3 = TrueHD Major Sync
        var streamOrderB = new TSAudioStream
        {
            PID = DefaultAudioPid,
            StreamType = TSStreamType.AC3_TRUE_HD_AUDIO,
            LanguageCode = "jpn"
        };

        string? tagB1 = null;
        TSCodecTrueHD.Scan(streamOrderB, TestBufferHelper.CreateReadBuffer(ac3Core), ref tagB1);
        Assert.Equal("CORE", tagB1);
        Assert.False(streamOrderB.IsInitialized);
        Assert.NotNull(streamOrderB.CoreStream);
        Assert.True(streamOrderB.CoreStream.IsInitialized);

        string? tagB2 = null;
        TSCodecTrueHD.Scan(streamOrderB, TestBufferHelper.CreateReadBuffer(thdDelta), ref tagB2);
        Assert.Equal("HD", tagB2);
        Assert.False(streamOrderB.IsInitialized);

        string? tagB3 = null;
        TSCodecTrueHD.Scan(streamOrderB, TestBufferHelper.CreateReadBuffer(thdMajor), ref tagB3);
        Assert.Equal("HD", tagB3);
        Assert.True(streamOrderB.IsInitialized);

        // Order C: Combined single buffer [AC-3 Core][TrueHD Major Sync]
        var streamOrderC = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        string? tagC = null;
        TSCodecTrueHD.Scan(streamOrderC, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(ac3Core, thdMajor)), ref tagC);
        Assert.True(streamOrderC.IsInitialized);
        Assert.NotNull(streamOrderC.CoreStream);
        Assert.Equal(7, streamOrderC.ChannelCount);
    }

    [Fact]
    public void CorelessTrueHd_DirectAndM2tsQuickAndFullScan_InitializesCleanlyWithoutGhostCoreOrQuickScanHang()
    {
        var atmosPayload = Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 14,
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x002F, // 7.1 bed (L/R, C, LFE, Ls/Rs, Lrs/Rrs)
            dynamicObjectCount: 8);
        var corelessMajor = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3000,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: atmosPayload,
            includeSubstream3Restart: true);
        var corelessDelta = BuildTrueHdDeltaAu(substreams: 4, payloadWordsPerSubstream: 16);

        // 1. Short M2TS clip with coreless TrueHD Atmos (1 Major Sync PES + 3 Delta PES) across Quick Scan & Full Scan
        var shortM2TS = new M2tsBuilder();
        shortM2TS.AddPatPacket();
        shortM2TS.AddPmtPacket(
            (M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null),
            (DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO, null));
        shortM2TS.AddPcrPacket(90_000);

        var avcSps = VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080);
        var avcPps = VideoBitstreamBuilder.BuildAvcPpsNal();
        var avcIdr = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            avcSps,
            avcPps,
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7));
        var avcP = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, 0, 5, frameNum: 1));

        shortM2TS.AddVideoPes(M2tsBuilder.DefaultVideoPid, avcIdr, pts90k: 90_000);
        shortM2TS.AddAudioPes(DefaultAudioPid, corelessMajor, pts90k: 90_000);
        shortM2TS.AddAudioPes(DefaultAudioPid, corelessDelta, pts90k: 91_440);
        shortM2TS.AddVideoPes(M2tsBuilder.DefaultVideoPid, avcP, pts90k: 93_753);
        shortM2TS.AddAudioPes(DefaultAudioPid, corelessDelta, pts90k: 92_880);
        shortM2TS.AddAudioPes(DefaultAudioPid, corelessDelta, pts90k: 94_320);

        foreach (var isFullScan in new[] { false, true })
        {
            var playlist = M2tsBuilder.CreatePlaylistForStreams(
                (M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO),
                (DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO));
            var streamFile = new TSStreamFile(new MemoryFileInfo("CORELESS_SHORT.M2TS", shortM2TS.ToArray()));
            playlist.StreamClips.Add(new TSStreamClip(streamFile, null!)
            {
                Name = "CORELESS_SHORT.M2TS",
                TimeIn = 0,
                TimeOut = 10
            });

            streamFile.Scan([playlist], isFullScan);

            var clipAudio = Assert.IsType<TSAudioStream>(streamFile.Streams[DefaultAudioPid]);
            Assert.True(clipAudio.IsInitialized);
            Assert.Null(clipAudio.CoreStream);
            Assert.True(clipAudio.HasExtensions);
            Assert.Equal(48_000, clipAudio.SampleRate);
            Assert.Equal(7, clipAudio.ChannelCount);
            Assert.Equal(1, clipAudio.LFE);
            Assert.Equal(24, clipAudio.BitDepth);
            Assert.DoesNotContain("AC3 Embedded", clipAudio.Description);

            var meta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(clipAudio.ExtendedData);
            Assert.True(meta.HasAtmos);
            Assert.Equal(8, meta.AtmosDynamicObjectCount);
            Assert.False(meta.HasAc3Core);
            Assert.False(meta.IsBdCompliant);
        }

        // 2. Long Coreless M2TS (120 audio PES packets + 120 video PES packets):
        // Quick Scan MUST finalize coreless TrueHD at packet threshold (64) and stop scanning early instead of reading all 120 video frames!
        var longM2TS = new M2tsBuilder();
        longM2TS.AddPatPacket();
        longM2TS.AddPmtPacket(
            (M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null),
            (DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO, null));
        longM2TS.AddPcrPacket(90_000);

        for (var i = 0; i < 120; i++)
        {
            var pts = 90_000UL + (ulong)i * 3_753UL;
            var videoAu = i == 0 ? avcIdr : avcP;
            var audioAu = i % 40 == 0 ? corelessMajor : corelessDelta;
            longM2TS.AddVideoPes(M2tsBuilder.DefaultVideoPid, videoAu, pts90k: pts);
            longM2TS.AddAudioPes(DefaultAudioPid, audioAu, pts90k: pts);
        }

        var longPlaylist = M2tsBuilder.CreatePlaylistForStreams(
            (M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO),
            (DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO));
        var longFile = new TSStreamFile(new MemoryFileInfo("CORELESS_LONG.M2TS", longM2TS.ToArray()));
        longFile.Scan([longPlaylist], isFullScan: false);

        var longAudio = Assert.IsType<TSAudioStream>(longFile.Streams[DefaultAudioPid]);
        var longVideo = Assert.IsType<TSVideoStream>(longFile.Streams[M2tsBuilder.DefaultVideoPid]);
        Assert.True(longAudio.IsInitialized);
        Assert.Null(longAudio.CoreStream);

        var avcCtx = Assert.IsType<TSCodecAVC.ExtendedDataSet>(longVideo.ExtendedData);
        Assert.True(avcCtx.PesPacketsScanned < 80, $"Expected Quick Scan early exit, but scanned {avcCtx.PesPacketsScanned} video PES packets.");
    }

    [Fact]
    public void EvaluateBdCompliance_ChecksSampleRateChannelsPeakRateAndCoreRequirements()
    {
        var validCore = new TSAudioStream
        {
            StreamType = TSStreamType.AC3_AUDIO,
            SampleRate = 48_000,
            BitRate = 640_000,
            IsInitialized = true
        };
        var invalid441Core = new TSAudioStream
        {
            StreamType = TSStreamType.AC3_AUDIO,
            SampleRate = 44_100,
            BitRate = 448_000,
            IsInitialized = true
        };

        Assert.True(TSCodecTrueHD.EvaluateBdCompliance(48_000, 7, 1, 15_000_000, hasAtmos: true, validCore));
        Assert.True(TSCodecTrueHD.EvaluateBdCompliance(96_000, 7, 1, 18_000_000, hasAtmos: true, validCore));
        Assert.True(TSCodecTrueHD.EvaluateBdCompliance(192_000, 5, 1, 17_500_000, hasAtmos: false, validCore));

        // Non-BD-compliant cases:
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(44_100, 5, 1, 5_000_000, hasAtmos: false, validCore));   // 44.1 kHz family forbidden on BD
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(88_200, 5, 1, 8_000_000, hasAtmos: false, validCore));   // 88.2 kHz forbidden on BD
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(192_000, 7, 1, 16_000_000, hasAtmos: false, validCore)); // > 5.1 @ 192 kHz forbidden on BD
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(192_000, 5, 1, 16_000_000, hasAtmos: true, validCore));  // Atmos @ 192 kHz forbidden on BD
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(48_000, 7, 1, 18_000_001, hasAtmos: false, validCore));  // > 18 Mbps peak forbidden on BD
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(48_000, 7, 1, 10_000_000, hasAtmos: false, coreStream: null)); // Missing AC-3 core
        Assert.False(TSCodecTrueHD.EvaluateBdCompliance(48_000, 7, 1, 10_000_000, hasAtmos: false, invalid441Core));   // 44.1 kHz AC-3 core
    }

    [Fact]
    public void Scan_InvalidSyncSignatureCrcRateAndMlpFbb_AreRejectedWhileValidMidBufferSyncRecovers()
    {
        string? tag = null;

        // Null guards
        TSCodecTrueHD.Scan(null, null, ref tag);

        var validMajor = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2400,
            substreams: 3,
            substreamInfo: 0x7C);

        // 1. MLP DVD-Audio FBB sync (0xF8726FBB instead of 0xF8726FBA) must be rejected
        var mlpFbb = (byte[])validMajor.Clone();
        mlpFbb[7] = 0xBB;
        FixMajorSyncCrcInAu(mlpFbb, 28);
        var fbbStream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(fbbStream, TestBufferHelper.CreateReadBuffer(mlpFbb), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(fbbStream);
        Assert.False(fbbStream.IsInitialized);
        Assert.Equal(0, fbbStream.ChannelCount);

        // 2. Corrupted signature (!= 0xB752) even with recomputed CRC must be rejected
        var badSig = (byte[])validMajor.Clone();
        badSig[12] = 0x12;
        badSig[13] = 0x34;
        FixMajorSyncCrcInAu(badSig, 28);
        var badSigStream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(badSigStream, TestBufferHelper.CreateReadBuffer(badSig), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(badSigStream);
        Assert.False(badSigStream.IsInitialized);

        // 3. Reserved rateBits (0x7 and 0xF) even with valid signature & CRC must be rejected
        foreach (var badRate in new byte[] { 0x3, 0x7, 0xF })
        {
            var badRateAu = (byte[])validMajor.Clone();
            badRateAu[8] = (byte)((badRate << 4) | (badRateAu[8] & 0x0F));
            FixMajorSyncCrcInAu(badRateAu, 28);

            var badRateStream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
            TSCodecTrueHD.Scan(badRateStream, TestBufferHelper.CreateReadBuffer(badRateAu), ref tag);
            TSCodecTrueHD.CompleteStreamAtEof(badRateStream);
            Assert.False(badRateStream.IsInitialized);
            Assert.Equal(0, badRateStream.SampleRate);
        }

        // 4. Corrupted major_sync_info_CRC must be rejected without mutating stream
        var badCrc = (byte[])validMajor.Clone();
        badCrc[4 + 27] ^= 0x01;
        var badCrcStream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        TSCodecTrueHD.Scan(badCrcStream, TestBufferHelper.CreateReadBuffer(badCrc), ref tag);
        TSCodecTrueHD.CompleteStreamAtEof(badCrcStream);
        Assert.False(badCrcStream.IsInitialized);
        Assert.Equal(0, badCrcStream.ChannelCount);

        // 5. False 0xF8726FBA sync collision + corrupted major sync followed in the same buffer by a valid Major Sync AU MUST recover!
        byte[] falseSyncGarbage = [0xAA, 0xF8, 0x72, 0x6F, 0xBA, 0x00, 0x11, 0x22, 0x33];
        var recoveryBuffer = BitWriter.Concat(falseSyncGarbage, badCrc, validMajor);
        var recoveryStream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        string? recoveryTag = null;
        TSCodecTrueHD.Scan(recoveryStream, TestBufferHelper.CreateReadBuffer(recoveryBuffer), ref recoveryTag);
        TSCodecTrueHD.CompleteStreamAtEof(recoveryStream);

        Assert.True(recoveryStream.IsInitialized);
        Assert.Equal("HD", recoveryTag);
        Assert.Equal(48_000, recoveryStream.SampleRate);
        Assert.Equal(7, recoveryStream.ChannelCount);
        Assert.Equal(1, recoveryStream.LFE);
    }

    [Fact]
    public void FullM2tsAndPlaylistMerge_BdCompliantAtmosAndCorelessTrueHd_PropagatesMetadataAndVbrBitratesCleanly()
    {
        const ushort bdAtmosPid = 0x1100;
        const ushort corelessPid = 0x1101;

        var atmosPayload = Build16ChChannelMeaningPayload(
            dialNorm: 27,
            mixLevelCode: 15,
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x003F,
            dynamicObjectCount: 6);
        var atmosMajor = BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 3200,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: atmosPayload,
            includeSubstream3Restart: true);
        var atmosDelta = BuildTrueHdDeltaAu(substreams: 4, payloadWordsPerSubstream: 24);
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 36, // 640 kbps
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);

        var coreless51Major = BuildTrueHdMajorSyncAu(
            rateBits: 1, // 96 kHz
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x0000, // 6ch fallback
            peakDataRate: 1800,
            substreams: 2,
            substreamInfo: 0x3C);
        var coreless51Delta = BuildTrueHdDeltaAu(substreams: 2, payloadWordsPerSubstream: 20);

        var avcSps = VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080);
        var avcPps = VideoBitstreamBuilder.BuildAvcPpsNal();
        var avcIdr = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            avcSps,
            avcPps,
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, 0, 7));
        var avcP = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, 0, 5, frameNum: 1));

        var m2TS = new M2tsBuilder();
        m2TS.AddPatPacket();
        m2TS.AddPmtPacket(
            (M2tsBuilder.DefaultVideoPid, TSStreamType.AVC_VIDEO, null),
            (bdAtmosPid, TSStreamType.AC3_TRUE_HD_AUDIO, null),
            (corelessPid, TSStreamType.AC3_TRUE_HD_AUDIO, null));
        m2TS.AddPcrPacket(90_000);

        // Step PTS by 2880 ticks (32.0 ms = 1 AC-3 syncframe @ 48 kHz) so the 640 kbps AC-3 core + TrueHD payload exceeds 640 kbps.
        for (var frame = 0; frame < 6; frame++)
        {
            var pts = 90_000UL + (ulong)frame * 2_880UL;
            m2TS.AddVideoPes(M2tsBuilder.DefaultVideoPid, frame == 0 ? avcIdr : avcP, pts90k: pts);
            m2TS.AddAudioPes(bdAtmosPid, frame == 0 ? atmosMajor : atmosDelta, pts90k: pts);
            m2TS.AddAudioPes(bdAtmosPid, ac3Core, pts90k: pts);
            m2TS.AddAudioPes(corelessPid, frame == 0 ? coreless51Major : coreless51Delta, pts90k: pts);
        }

        // Build matching CLPI stream table so TSPlaylistFile.Initialize() -> LoadStreamClips() merges clip streams into playlist streams.
        var clpiBytes = new byte[128];
        "HDMV0200"u8.CopyTo(clpiBytes);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(12, 4), 40);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(40, 4), 60);
        var clipData = clpiBytes.AsSpan(44, 60);
        clipData[8] = 3; // 3 streams

        // Entry 0 at offset 10: AVC video (length = 9 -> next offset = 10 + 2 + 10 = 22)
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(10, 2), M2tsBuilder.DefaultVideoPid);
        clipData[12] = 9;
        clipData[13] = (byte)TSStreamType.AVC_VIDEO;
        clipData[14] = ((byte)TSVideoFormat.VIDEOFORMAT_1080p << 4) | (byte)TSFrameRate.FRAMERATE_24;
        clipData[15] = (byte)TSAspectRatio.ASPECT_16_9 << 4;

        // Entry 1 at offset 22: BD Atmos 0x1100 (length = 9 -> next offset = 34)
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(22, 2), bdAtmosPid);
        clipData[24] = 9;
        clipData[25] = (byte)TSStreamType.AC3_TRUE_HD_AUDIO;
        clipData[26] = ((byte)TSChannelLayout.CHANNELLAYOUT_COMBO << 4) | (byte)TSSampleRate.SAMPLERATE_48;
        "eng"u8.CopyTo(clipData.Slice(27, 3));

        // Entry 2 at offset 34: Coreless TrueHD 0x1101
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(34, 2), corelessPid);
        clipData[36] = 9;
        clipData[37] = (byte)TSStreamType.AC3_TRUE_HD_AUDIO;
        clipData[38] = ((byte)TSChannelLayout.CHANNELLAYOUT_MULTI << 4) | (byte)TSSampleRate.SAMPLERATE_96;
        "deu"u8.CopyTo(clipData.Slice(39, 3));

        var clipInfoFile = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", clpiBytes));
        clipInfoFile.Scan();

        var streamFile = new TSStreamFile(new MemoryFileInfo("00001.M2TS", m2TS.ToArray()));
        var clip = new TSStreamClip(streamFile, clipInfoFile)
        {
            Name = "00001.M2TS",
            TimeIn = 1.0,
            TimeOut = 3.0,
            Length = 2.0
        };

        var tempPlaylist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);

        // 1. Quick scan + playlist initialization
        streamFile.Scan([tempPlaylist], isFullScan: false);
        var playlist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);
        playlist.Initialize();

        // 2. Full scan computes VBR audio bitrates
        streamFile.Scan([playlist], isFullScan: true);

        var plAtmos = Assert.IsType<TSAudioStream>(playlist.Streams[bdAtmosPid]);
        Assert.Equal("Dolby TrueHD/Atmos Audio", plAtmos.CodecName);
        Assert.Equal(7, plAtmos.ChannelCount);
        Assert.Equal(1, plAtmos.LFE);
        Assert.Equal(6, plAtmos.AtmosObjectCount);
        Assert.Equal("7.1", plAtmos.ChannelDescription);
        Assert.True(plAtmos.BitRate > 640_000);
        Assert.NotNull(plAtmos.CoreStream);
        Assert.StartsWith("7.1+6 objects / 48 kHz / ", plAtmos.Description);
        Assert.Contains("AC3 Core: 5.1 / 48 kHz /   640 kbps / DN -27dB", plAtmos.Description);
        var plAtmosMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(plAtmos.ExtendedData);
        Assert.True(plAtmosMeta.IsBdCompliant);
        Assert.True(plAtmosMeta.HasAtmos);
        Assert.Equal(6, plAtmosMeta.AtmosDynamicObjectCount);

        var plCoreless = Assert.IsType<TSAudioStream>(playlist.Streams[corelessPid]);
        Assert.Equal("Dolby TrueHD Audio", plCoreless.CodecName);
        Assert.Equal(5, plCoreless.ChannelCount);
        Assert.Equal(1, plCoreless.LFE);
        Assert.Equal(96_000, plCoreless.SampleRate);
        Assert.True(plCoreless.BitRate > 0);
        Assert.Null(plCoreless.CoreStream);
        Assert.DoesNotContain("AC3 Core", plCoreless.Description);
        var plCorelessMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(plCoreless.ExtendedData);
        Assert.False(plCorelessMeta.IsBdCompliant);
        Assert.False(plCorelessMeta.HasAc3Core);
    }

    // Complete first access units from FFmpeg TrueHD, generated from 48 kHz mono noise
    // quantized to 16, 20 and 24 bits. Decoded s24le samples had 8, 4 and 0 trailing zeros.
    [Theory]
    [InlineData(16,
        "0048FFD8F8726FBA00F16002B752000000008C7F10140000000000000000691A2037F1EA00000000000000F0B580" +
        "000000282085E33E7B87DA064D01DEBB2F44DF57FDEF7884A44034F6196C161D2D6EF20002630A41687A1D1DFEFD" +
        "B32861D04CC0CA809977AC9843F1FA5F0A72B0EED10BCA78539E44C8BAF522812DC9370AD5DE725A11792BCB6578" +
        "1E58A0D66CDF")]
    [InlineData(20,
        "A052FFD8F8726FBA00F16002B752000000008C7F10140000000000000000691A2041F1EA0000000000000093B580" +
        "00000046A085130004955E383C6F99C4FA261C0B81476E5AD3B77BD244034F6896C0B074B4DDE200027B0A401684" +
        "FA1D21DFB0FDADB284C1D020CC06CA7B499667AC6D8431F1FBA5F08272AE0EEBF10BB0A783539E244C82BAF51227" +
        "812DAC9371EAD5B5E71E5A0EB790DBCB0657941E55AA0D0AFEC9")]
    [InlineData(24,
        "E05CFFD8F8726FBA00F16002B752000000008C7F10140000000000000000691A204BF1EA0000000000000017B580" +
        "0000005E208130004B4E63A61E6FD1244F584620393813296E95353DD59BD7A44034F6896C0B074B4DDE200029B0" +
        "A3FE1684C1A1D201DFAF0FDAD5B284C41D01D8CC0624A7B10996487AC6B18431AF1FBAA5F07F272ADD0EEBE610BA" +
        "CAA7833939E2484C8193AF5012276E12DA9E9371DAAD5B11E71D85A0EB1790BDBCAFF6579501E557CA0D09E0E2ED")]
    public void EncodedSignalPrecision(int expected, string hex)
    {
        var stream = ScanPackets(Core(), Convert.FromHexString(hex));
        Assert.Equal(expected, stream.BitDepth);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdenticalStereoChannelsRetain16BitPrecision(bool withCore)
    {
        var tone = Decode(ToneGzip);
        var stream = withCore ? ScanPackets(Core(), tone) : ScanPackets(tone);
        Assert.Equal(16, stream.BitDepth);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    public void SilentIntroCannotEstablish24BitPrecision(int depth)
    {
        var prefix = Convert.FromBase64String(depth == 16 ? LeadingSilence16 : LeadingSilence20);
        Assert.Equal(depth, ScanPackets(prefix[702..]).BitDepth);
        Assert.Equal(depth, ScanPackets(prefix).BitDepth);

        Assert.Equal(depth, ScanPackets(Core(), prefix).BitDepth);
        var multiPesWithCore = ScanPackets(Core(), prefix[..234], prefix[234..468], prefix[468..702], prefix[702..]);
        Assert.Equal(depth, multiPesWithCore.BitDepth);
        Assert.True(Metadata(multiPesWithCore).IsBdCompliant);
    }

    [Fact]
    public void Table20AllowsF1EaInSubstreamOne()
    {
        var frame = Decode(Noise51Gzip);
        Assert.Equal(0xF1EA, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(36)));
        Assert.Equal(0xF1EA, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(240)));
        var audio = ScanWithOptionalCompanion(frame, companion: true);
        Assert.Equal(5, audio.ChannelCount);
        Assert.Equal(1, audio.LFE);
        Assert.Equal(16, audio.BitDepth);
        Assert.True(Metadata(audio).IsBdCompliant);
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(16, false)]
    [InlineData(20, true)]
    [InlineData(20, false)]
    [InlineData(24, true)]
    [InlineData(24, false)]
    public void IncludeActiveChannelsInSecondSubstream(int depth, bool companion)
    {
        var frame = Decode(depth switch { 16 => SilentFrontGzip, 20 => LowFront20Gzip, _ => LowFront24Gzip });
        var audio = ScanWithOptionalCompanion(frame, companion);
        Assert.Equal(depth, audio.BitDepth);
    }

    [Theory]
    [InlineData(16, false, false)]
    [InlineData(16, true, true)]
    [InlineData(20, false, true)]
    [InlineData(20, true, false)]
    public void M2TSScannerReadsActiveAudioAfter640MsSilence(int depth, bool full, bool companion)
    {
        var data = Decode(depth == 16 ? Intro16Gzip : Intro20Gzip);
        Assert.Equal(depth, ScanWithOptionalCompanion(data, companion).BitDepth);
        var audio = ScanTransport(data, full, companion);
        Assert.Equal(depth, audio.BitDepth);
    }

    [Fact]
    public void M2TSPlaylistPropagatesLateBitDepthResolutionFromSilentIntroToFullScan()
    {
        var data = Decode(Intro16Gzip);
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO, null));
        builder.AddPcrPacket(90000);
        ulong time = 90000;
        var nextCore = time;
        for (var p = 0; p < data.Length;)
        {
            if (time >= nextCore)
            {
                builder.AddAudioPes(DefaultAudioPid, Core(), nextCore);
                nextCore += 2880;
            }

            var size = 2 * (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p)) & 4095);
            builder.AddAudioPes(DefaultAudioPid, data.AsSpan(p, size), time);
            p += size;
            time += 75;
        }

        var clpiBytes = new byte[96];
        "HDMV0200"u8.CopyTo(clpiBytes);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(12, 4), 40);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(40, 4), 32);
        var clipData = clpiBytes.AsSpan(44, 32);
        clipData[8] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(10, 2), DefaultAudioPid);
        clipData[12] = 9;
        clipData[13] = (byte)TSStreamType.AC3_TRUE_HD_AUDIO;
        clipData[14] = ((byte)TSChannelLayout.CHANNELLAYOUT_COMBO << 4) | (byte)TSSampleRate.SAMPLERATE_48;
        "eng"u8.CopyTo(clipData.Slice(15, 3));

        var clipInfo = new TSStreamClipFile(new MemoryFileInfo("00001.CLPI", clpiBytes));
        clipInfo.Scan();
        var file = new TSStreamFile(new MemoryFileInfo("00001.M2TS", builder.ToArray()));
        var clip = new TSStreamClip(file, clipInfo) { Name = "00001.M2TS", TimeIn = 0, TimeOut = 2, Length = 2 };

        var probePlaylist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);
        file.Scan([probePlaylist], isFullScan: false);

        var playlist = new TSPlaylistFile(null!, "00000.MPLS", [clip]);
        playlist.Initialize();
        file.Scan([playlist], isFullScan: true);

        var playlistAudio = Assert.IsType<TSAudioStream>(playlist.Streams[DefaultAudioPid]);
        Assert.Equal(16, playlistAudio.BitDepth);
        Assert.True(Metadata(playlistAudio).IsBdCompliant);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ShortIntroControl(bool full, bool companion)
    {
        Assert.Equal(16, ScanTransport(Decode(ShortIntroGzip), full, companion).BitDepth);
    }

    [Fact]
    public void FragmentedTrueHdMajorSyncDeltaAndAc3CoreAcrossPesBoundaries_ReassembleCleanly()
    {
        var major = Convert.FromHexString("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9012FC6F2887E50679B");
        var au = AtmosVerificationTests.WrapMajorInValidAtmosAu(major);
        var delta = BuildTrueHdDeltaAu(substreams: 4, payloadWordsPerSubstream: 10);
        var ac3 = Core();

        foreach (var splitOffset in new[] { 18, 38, 39, 43, 100, au.Length - 1 })
        {
            var part1 = au[..splitOffset];
            var part2 = BitWriter.Concat(au[splitOffset..], ac3);
            var stream = ScanPackets(part1, part2);
            var meta = Metadata(stream);
            Assert.Equal(6, stream.AtmosObjectCount);
            Assert.True(meta.HasAc3Core, $"Missing AC-3 core for splitOffset={splitOffset}");
            Assert.True(meta.Substream3RestartVerified, $"Missing substream 3 restart verification for splitOffset={splitOffset}");
            Assert.True(meta.IsBdCompliant, $"Expected BD compliance for splitOffset={splitOffset}");
        }

        foreach (var splitOffset in new[] { 18, 38, 80 })
        {
            var part1 = BitWriter.Concat(delta, au[..splitOffset]);
            var part2 = BitWriter.Concat(au[splitOffset..], ac3);
            var stream = ScanPackets(part1, part2);
            var meta = Metadata(stream);
            Assert.Equal(6, stream.AtmosObjectCount);
            Assert.True(meta.HasAc3Core);
            Assert.True(meta.Substream3RestartVerified);
            Assert.True(meta.IsBdCompliant);
        }

        var sixMajorSyncsPlusHalfAc3 = BitWriter.Concat(au, au, au, au, au, au, ac3[..120]);
        var remainingAc3 = ac3[120..];
        var splitAc3Stream = ScanPackets(sixMajorSyncsPlusHalfAc3, remainingAc3);
        var splitAc3Meta = Metadata(splitAc3Stream);
        Assert.Equal(6, splitAc3Stream.AtmosObjectCount);
        Assert.True(splitAc3Meta.HasAc3Core);
        Assert.True(splitAc3Meta.Substream3RestartVerified);
        Assert.True(splitAc3Meta.IsBdCompliant);
    }

    [Fact]
    public void IncompleteSecondMajorDoesNotPermanentlyInvalidateReassembledData()
    {
        var first = BuildSyntheticAtmosFrame();
        var second = BuildSyntheticAtmosFrame();
        second[3] ^= 0x20;
        second[0] ^= 0x20; // compensate for the changed timing nibble
        var core = Core();

        Assert.True(Metadata(ScanPackets(first, second, core)).IsBdCompliant);

        for (var split = 1; split < second.Length; split++)
        {
            Assert.True(
                Metadata(ScanPackets(first, second[..split], second[split..], core)).IsBdCompliant,
                $"Expected BD compliance when splitting second AU at byte {split}");
            Assert.True(
                Metadata(ScanPackets(BitWriter.Concat(first, second[..split]), second[split..], core)).IsBdCompliant,
                $"Expected BD compliance when trailing second AU splits at byte {split}");
        }
    }

    [Theory]
    [InlineData(0, 0xCC, true)]
    [InlineData(1, 0xCC, true)]
    [InlineData(2, 0xE8, true)]
    [InlineData(3, 0xFC, true)]
    [InlineData(3, 0xFF, false)]
    [InlineData(3, 0x94, false)]
    public void Table16RoutingFields(int ext, int info, bool expected)
    {
        var method = typeof(TSCodecTrueHD).GetMethod(
            "IsValidSubstreamConfiguration",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(expected, (bool)method.Invoke(null, [(byte)4, (byte)ext, (byte)info])!);
    }

    [Fact]
    public void Table16AllSixteenPermittedFourSubstreamCombinationsAndReservedRejections()
    {
        var method = typeof(TSCodecTrueHD).GetMethod(
            "IsValidSubstreamConfiguration",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        HashSet<(int Ext, int Info)> expectedValid =
        [
            (0, 0xC4), (0, 0xC8), (0, 0xCC),
            (0, 0xD4), (0, 0xD8), (0, 0xDC),
            (0, 0xE4), (0, 0xE8), (0, 0xEC),
            (0, 0xF4), (0, 0xF8), (0, 0xFC),
            (1, 0xC8), (1, 0xCC),
            (2, 0xE8),
            (3, 0xFC)
        ];

        for (var ext = 0; ext < 4; ext++)
        {
            for (var info = 0; info <= 0xFF; info++)
            {
                var actual = (bool)method.Invoke(null, [(byte)4, (byte)ext, (byte)info])!;
                Assert.Equal(expectedValid.Contains((ext, info)), actual);
            }
        }
    }

    [Theory]
    [InlineData(0, 0xEB)]
    [InlineData(2, 0xEA)]
    public void Table20RejectsRestartWordAtWrongIndex(int index, int lowByte)
    {
        var frame = BuildSyntheticAtmosFrame();
        frame[44 + 32 * index + 1] = (byte)lowByte;
        Assert.False(Metadata(ScanPackets(Core(), frame)).IsBdCompliant);
    }

    [Theory]
    [InlineData(2, 0, 0x94)]
    [InlineData(3, 1, 0xBC)]
    [InlineData(3, 2, 0xB4)]
    public void LastSubstreamIsNotAlwaysIndexThree(int count, int ext, int info)
    {
        var frame = BuildSyntheticAtmosFrame(count, ext, info);
        var meta = Metadata(ScanPackets(Core(), frame));
        Assert.False(meta.Substream3RestartVerified);
        Assert.False(meta.IsBdCompliant);
    }

    [Fact]
    public void CorruptedRestartChecksumAndReserved8ChBitWithFlagsBit11RejectCompliance()
    {
        var badRestartCrc = Decode(ToneGzip);
        badRestartCrc[34 + 16] ^= 0x40; // Flip bit inside the 8-bit restart header checksum
        Assert.False(Metadata(ScanPackets(Core(), badRestartCrc)).IsBdCompliant);

        var major = Convert.FromHexString("F8726FBA0067804FB7520800000089FA43FC00354B4FE907E9011FC6BC000000");
        var crc = TSCodecTrueHD.ComputeMajorSyncCrc16(major.AsSpan(0, major.Length - 2));
        BinaryPrimitives.WriteUInt16BigEndian(major.AsSpan(major.Length - 2), crc);
        var reserved8ChFrame = AtmosVerificationTests.WrapMajorInValidAtmosAu(major);

        var reserved8ChMeta = Metadata(ScanPackets(Core(), reserved8ChFrame));
        Assert.Equal(11, reserved8ChMeta.AtmosDynamicObjectCount);
        Assert.False(reserved8ChMeta.IsBdCompliant);
    }

    [Fact]
    public void PrefixAndZerosAreNotAValidRestartHeader()
    {
        var frame = Decode(ToneGzip);
        Assert.True(Metadata(ScanWithOptionalCompanion(frame, companion: true)).IsBdCompliant);
        Array.Clear(frame, 36, frame.Length - 36);
        Assert.False(Metadata(ScanWithOptionalCompanion(frame, companion: true)).IsBdCompliant);
    }

    [Fact]
    public void Table15RejectsZeroEightChannelRoute()
    {
        var frame = Decode(ToneGzip);
        frame[21] = 0x04;
        FixMajorSyncCrcInAu(frame, 28);
        Assert.False(Metadata(ScanWithOptionalCompanion(frame, companion: true)).IsBdCompliant);
    }

    [Theory]
    [InlineData(0x0F)] // Table 12 requires more than six channels for the alternate map.
    [InlineData(0x2F)] // Table 11 reserves bits 5 through 12.
    [InlineData(0x4F)]
    [InlineData(0x8F)]
    [InlineData(0x10F)]
    [InlineData(0x20F)]
    [InlineData(0x40F)]
    [InlineData(0x80F)]
    [InlineData(0x100F)]
    public void RejectInvalidAlternateChannelMaps(int mask)
    {
        var frame = Decode(ToneGzip);
        frame[14] |= 8;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10), (ushort)(0x8000 | mask));
        FixMajorSyncCrcInAu(frame, 28);
        Assert.False(Metadata(ScanWithOptionalCompanion(frame, companion: true)).IsBdCompliant);
    }

    internal static byte[] Build16ChChannelMeaningPayload(
        byte dialNorm = 27,
        byte mixLevelCode = 15,
        int codedElements = 16,
        bool dynObjectOnly = false,
        bool lfePresentForDynOnly = true,
        ushort? stdBedMask = null,
        bool lfeOnlyBed = false,
        byte? isfIndex = null,
        int? dynamicObjectCount = null)
    {
        var writer = new BitWriter();
        writer.WriteBits(dialNorm, 5);
        writer.WriteBits(mixLevelCode, 6);
        writer.WriteBits((ulong)(codedElements - 1), 5);
        writer.WriteBit(dynObjectOnly);

        if (dynObjectOnly)
        {
            writer.WriteBit(lfePresentForDynOnly);
        }
        else
        {
            var contentDesc = 0UL;
            if (stdBedMask.HasValue || lfeOnlyBed)
            {
                contentDesc |= 0x1UL; // content_description bit 0: bed objects
            }

            if (isfIndex.HasValue)
            {
                contentDesc |= 0x2UL; // content_description bit 1: ISF
            }

            if (dynamicObjectCount.HasValue)
            {
                contentDesc |= 0x4UL; // content_description bit 2: dynamic objects
            }

            writer.WriteBits(contentDesc, 4);

            if (lfeOnlyBed)
            {
                writer.WriteBit(false); // b_bed_chan_distribute = 0
                writer.WriteBit(false); // 1-bit reserved field
                writer.WriteBit(true);  // b_lfe_only = 1
            }
            else if (stdBedMask is { } bedMask)
            {
                writer.WriteBit(false); // b_bed_chan_distribute = 0
                writer.WriteBit(false); // 1-bit reserved field
                writer.WriteBit(false); // b_lfe_only = 0
                writer.WriteBit(true);  // reserved = 1 (Dolby TrueHD §3.3.5)
                writer.WriteBits(bedMask, 10);
            }

            if (isfIndex is { } isf)
            {
                writer.WriteBits(isf, 3);
            }

            if (dynamicObjectCount is { } dynCount)
            {
                writer.WriteBits((ulong)(dynCount - 1), 5);
            }
        }

        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false);
        }

        return writer.ToArray();
    }

    internal static byte[] BuildTrueHdMajorSyncAu(
        byte rateBits,
        byte chanAssign6Ch,
        ushort chanAssign8Ch,
        ushort peakDataRate,
        byte substreams,
        byte substreamInfo,
        byte extendedSubstreamInfo = 0,
        byte modifier2Ch = 0,
        byte modifier6Ch = 0,
        byte modifier8Ch = 0,
        bool isVbr = true,
        byte[]? extraChannelMeaningPayload = null,
        bool includeSubstream3Restart = false,
        bool includeExtraSubstreamWords = false,
        ushort inputTiming = 0x1234,
        int payloadWordsPerSubstream = 16)
    {
        var majorWriter = new BitWriter();
        majorWriter.WriteBits(0xF872_6FBAUL, 32); // format_sync
        majorWriter.WriteBits(rateBits, 4);
        majorWriter.WriteBits(0, 4); // 6ch/8ch_multichannel_type + reserved
        majorWriter.WriteBits(modifier2Ch, 2);
        majorWriter.WriteBits(modifier6Ch, 2);
        majorWriter.WriteBits(chanAssign6Ch, 5);
        majorWriter.WriteBits(modifier8Ch, 2);
        majorWriter.WriteBits(chanAssign8Ch, 13);

        majorWriter.WriteBits(0xB752, 16); // signature
        majorWriter.WriteBits(0x8000, 16); // flags
        majorWriter.WriteBits(0x0000, 16); // reserved
        majorWriter.WriteBit(isVbr);
        majorWriter.WriteBits(peakDataRate, 15);

        majorWriter.WriteBits(substreams, 4);
        majorWriter.WriteBits(0, 2); // reserved
        majorWriter.WriteBits(extendedSubstreamInfo, 2);
        majorWriter.WriteBits(substreamInfo, 8);
        majorWriter.WriteBits(0, 63); // channel_meaning

        var hasExtra = extraChannelMeaningPayload is { Length: > 0 };
        majorWriter.WriteBit(hasExtra);

        if (hasExtra)
        {
            // Total extra_channel_meaning block bits = (extraLenCode + 1) * 16, including 4-bit extraLenCode.
            var neededBits = 4 + extraChannelMeaningPayload!.Length * 8;
            var extraWords = Math.Clamp((neededBits + 15) / 16, 1, 16);
            var extraLenCode = extraWords - 1;
            var totalExtraBits = extraWords * 16;

            majorWriter.WriteBits((ulong)extraLenCode, 4);
            var payloadBitsToWrite = Math.Min(extraChannelMeaningPayload.Length * 8, totalExtraBits - 4);
            for (var bitIdx = 0; bitIdx < payloadBitsToWrite; bitIdx++)
            {
                var b = extraChannelMeaningPayload[bitIdx >> 3];
                var bit = ((b >> (7 - (bitIdx & 7))) & 1) != 0;
                majorWriter.WriteBit(bit);
            }

            while (majorWriter.BitLength < 208 + totalExtraBits)
            {
                majorWriter.WriteBit(false);
            }
        }

        var majorWithoutCrc = majorWriter.ToArray();
        var crc = TSCodecTrueHD.ComputeMajorSyncCrc16(majorWithoutCrc);
        majorWriter.WriteBits(crc, 16);
        var majorBytes = majorWriter.ToArray();

        return WrapInAccessUnit(
            majorBytes,
            substreams,
            isRestartFrame: true,
            includeSubstream3Restart: includeSubstream3Restart,
            includeExtraSubstreamWords: includeExtraSubstreamWords,
            inputTiming: inputTiming,
            payloadWordsPerSubstream: payloadWordsPerSubstream);
    }

    internal static byte[] BuildTrueHdDeltaAu(
        byte substreams,
        int payloadWordsPerSubstream = 8,
        ushort inputTiming = 0x125C,
        bool includeExtraSubstreamWords = false)
    {
        return WrapInAccessUnit(
            majorSyncBytes: [],
            substreams: substreams,
            isRestartFrame: false,
            includeSubstream3Restart: false,
            includeExtraSubstreamWords: includeExtraSubstreamWords,
            inputTiming: inputTiming,
            payloadWordsPerSubstream: payloadWordsPerSubstream);
    }

    private static byte[] WrapInAccessUnit(
        ReadOnlySpan<byte> majorSyncBytes,
        byte substreams,
        bool isRestartFrame,
        bool includeSubstream3Restart,
        bool includeExtraSubstreamWords,
        ushort inputTiming,
        int payloadWordsPerSubstream)
    {
        var wordsPerSubstreamDirEntry = includeExtraSubstreamWords ? 2 : 1;
        var substreamDirBytes = substreams * wordsPerSubstreamDirEntry * 2;
        var totalPayloadWords = substreams * payloadWordsPerSubstream;
        var totalBytes = 4 + majorSyncBytes.Length + substreamDirBytes + totalPayloadWords * 2;
        var totalWords = (ushort)(totalBytes / 2);

        var au = new byte[totalBytes];
        majorSyncBytes.CopyTo(au.AsSpan(4));

        var dirOffset = 4 + majorSyncBytes.Length;
        var parityAcc = (ushort)(inputTiming ^ (totalWords & 0x0FFF));
        var dirCursor = dirOffset;

        for (var s = 0; s < substreams; s++)
        {
            var endWords = (ushort)((s + 1) * payloadWordsPerSubstream);
            var extraFlag = includeExtraSubstreamWords ? 0x8000 : 0x0000;
            var restartFlag = isRestartFrame ? 0x0000 : 0x4000;
            var subHdr = (ushort)(extraFlag | restartFlag | 0x2000 | (endWords & 0x0FFF));
            BinaryPrimitives.WriteUInt16BigEndian(au.AsSpan(dirCursor, 2), subHdr);
            parityAcc ^= subHdr;
            dirCursor += 2;

            if (!includeExtraSubstreamWords)
            {
                continue;
            }

            const ushort extraWord = 0xA55A;
            BinaryPrimitives.WriteUInt16BigEndian(au.AsSpan(dirCursor, 2), extraWord);
            parityAcc ^= extraWord;
            dirCursor += 2;
        }

        parityAcc ^= (ushort)(parityAcc >> 8);
        parityAcc ^= (ushort)(parityAcc >> 4);
        var checkNibble = (ushort)((parityAcc ^ 0x0F) & 0x0F);
        var auWord0 = (ushort)((checkNibble << 12) | (totalWords & 0x0FFF));

        BinaryPrimitives.WriteUInt16BigEndian(au.AsSpan(0, 2), auWord0);
        BinaryPrimitives.WriteUInt16BigEndian(au.AsSpan(2, 2), inputTiming);

        if (!isRestartFrame)
        {
            return au;
        }

        var payloadsOffset = dirOffset + substreamDirBytes;
        for (var s = 0; s < substreams; s++)
        {
            var subPayloadStart = payloadsOffset + s * payloadWordsPerSubstream * 2;
            var restartWord = s switch
            {
                0 => (ushort)0xF1EA,
                3 when includeSubstream3Restart => (ushort)0xF1EC,
                _ => (ushort)0xF1EB
            };
            WriteValidMinimalSubstreamRestart(
                au.AsSpan(subPayloadStart, payloadWordsPerSubstream * 2),
                restartWord);
        }

        return au;
    }

    internal static void WriteValidMinimalSubstreamRestart(Span<byte> subPayload, ushort restartWord)
    {
        BinaryPrimitives.WriteUInt16BigEndian(subPayload, restartWord);
        if (subPayload.Length < 18)
        {
            return;
        }

        if (restartWord == 0xF1EC)
        {
            subPayload[15] = 0x01;
            return;
        }

        var crc = TSCodecTrueHD.ComputeRestartHeaderChecksum(subPayload, 119);
        subPayload[15] = (byte)(crc >> 1);
        subPayload[16] = (byte)((crc << 7) | 0x60);
        subPayload[17] = 0x20;
    }

    private static void FixMajorSyncCrcInAu(Span<byte> au, int majorSyncLength)
    {
        var majorSpan = au.Slice(4, majorSyncLength);
        var crc = TSCodecTrueHD.ComputeMajorSyncCrc16(majorSpan[..^2]);
        BinaryPrimitives.WriteUInt16BigEndian(majorSpan[^2..], crc);
    }

    private static byte[] BuildSyntheticAtmosFrame(int count = 4, int ext = 3, int info = 0xFC, string extra = "1FC6BC00")
    {
        var major = Convert.FromHexString("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E901" + extra + "0000");
        major[16] = (byte)((count << 4) | ext);
        major[17] = (byte)info;
        var crc = TSCodecTrueHD.ComputeMajorSyncCrc16(major.AsSpan(0, major.Length - 2));
        BinaryPrimitives.WriteUInt16BigEndian(major.AsSpan(major.Length - 2), crc);

        var directory = new byte[count * 2];
        var payload = new byte[count * 32];
        for (var i = 0; i < count; i++)
        {
            directory[i * 2 + 1] = (byte)(16 * (i + 1));
            var restartWord = i == 0 ? (ushort)0xF1EA : i == count - 1 ? (ushort)0xF1EC : (ushort)0xF1EB;
            WriteValidMinimalSubstreamRestart(payload.AsSpan(i * 32, 32), restartWord);
        }

        byte[] header = [0, (byte)((4 + major.Length + directory.Length + payload.Length) / 2), 0x44, 0x67];
        var parity = BitWriter.Concat(header, directory)
            .Aggregate(15, static (acc, value) => acc ^ (value >> 4) ^ (value & 15));
        header[0] = (byte)(parity << 4);
        return BitWriter.Concat(header, major, directory, payload);
    }

    private static TSAudioStream ScanTransport(byte[] data, bool full, bool companion)
    {
        var builder = new M2tsBuilder();
        builder.AddPatPacket();
        builder.AddPmtPacket((DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO, null));
        builder.AddPcrPacket(90000);
        ulong time = 90000;
        var nextCore = time;
        for (var p = 0; p < data.Length;)
        {
            if (companion && time >= nextCore)
            {
                builder.AddAudioPes(DefaultAudioPid, Core(), nextCore);
                nextCore += 2880;
            }

            var size = 2 * (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p)) & 4095);
            builder.AddAudioPes(DefaultAudioPid, data.AsSpan(p, size), time);
            p += size;
            time += 75; // 40 samples per TrueHD AU at 48 kHz
        }

        var playlist = M2tsBuilder.CreatePlaylistForStreams((DefaultAudioPid, TSStreamType.AC3_TRUE_HD_AUDIO));
        var file = new TSStreamFile(new MemoryFileInfo("00001.M2TS", builder.ToArray()));
        playlist.StreamClips.Add(new TSStreamClip(file, null!)
            { Name = "00001.M2TS", TimeIn = 0, TimeOut = 2 });
        file.Scan([playlist], full);
        var audio = Assert.IsType<TSAudioStream>(file.Streams[DefaultAudioPid]);
        Assert.True(audio.IsInitialized);
        Assert.Equal(companion, audio.CoreStream != null);
        return audio;
    }

    private static TSAudioStream ScanWithOptionalCompanion(byte[] frame, bool companion) =>
        companion ? ScanPackets(Core(), frame) : ScanPackets(frame);

    private static TSAudioStream ScanPackets(params byte[][] data)
    {
        var stream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        string? tag = null;
        foreach (var packet in data)
        {
            TSCodecTrueHD.Scan(stream, TestBufferHelper.CreateReadBuffer(packet), ref tag);
        }

        TSCodecTrueHD.CompleteStreamAtEof(stream);
        Assert.True(stream.IsInitialized);
        return stream;
    }

    private static TSCodecTrueHD.TrueHdMetadata Metadata(TSAudioStream stream) =>
        Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData);

    private static byte[] Core() => Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 27);

    private static byte[] Decode(string compressed)
    {
        using var encoded = new MemoryStream(Convert.FromBase64String(compressed));
        using var gzip = new GZipStream(encoded, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gzip.CopyTo(raw);
        return raw.ToArray();
    }

    // Stereo streams with 40 ms of silence followed by independently generated quantized noise (ends after first non-silent major AU at offset 702).
    private const string LeadingSilence16 =
        "QCj/2Phyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/HqAAABEAAAAAEIQAAAAANqggSAAQMgAECAACRAMdR0AgAABjqO" +
        "gEAAAIAAYs6gBwAAYASRQIAQAgDq2kAFAChgAkAA6R2wBQBQYAJAAOkdEAUAeGACQADpHUAFAKBgAkAA6R2gBQDIYAJAAOkd" +
        "EAUA8GACQADpHWAFARhgAkAA6R2wBQFAYAJAAOkdEAUBaGACQADpHWAFAZBgAkAA6R3ABQG4YAJAAOkdEAUB4GACQADpHUAF" +
        "AghgAkAA6R3wBQIwYAJAAOkd4CgCWPhyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/HqAoABEAAAAAEIQAAAAAP4ggSA" +
        "AQMgAECAACRAMdR0AgAABjqOgEAAAIAAcoAABwKAYASRQIAQAgDq2uAFAqhgAkAA6R0QBQLQYAJAAOkdsAUC+GACQADpHfAF" +
        "AyBgAkAA6R0QBQNIYAJAAOkdoAUDcGACQADpHcAFA5hgAkAA6R0QBQPAYAJAAOkdsAUD6GACQADpHbAFBBBgAkAA6R0QBQQ4" +
        "YAJAAOkdwAUEYGACQADpHaAFBIhgAkAA6R0QBQSwYAJAAOkdACgE2Phyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/Hq" +
        "BQABEAAAAAEIQAAAAAJOggSAAQMgAECAACRAMdR0AgAABjqOgEAAAIAAQlLwBwUAYASRQIAQAgDq2hAFBShgAkAA6R3gBQVQ" +
        "YAJAAOkdQAUFeGACQADpHRAFBaBgAkAA6R3wBQXIYAJAAOkdQAUF8GACQADpHRAFBhhgAkAA6R3ABQZAYAJAAOkdYAUGaGAC" +
        "QADpHRAFBpBgAkAA6R2wBQa4YAJAAOkdYAUG4GACQADpHRAFBwhgAkAA6R2gBQcwYAJAAOkdcHkHWPhyb7oAUKABt1IAAAAA" +
        "jH8QFAAAAAAAAAAANCggaPHqB4ABEAAAAO+1gAAAAAKCgiIi+i7xCf8YPkObzCXEREPsBHykPMAzQptaozFIP+k8zTfoJ8BC" +
        "lS8H/ukQDf3DzF7ZRxbvI70xe+sgIAAH4+woRkAATEQbEYlM3BO0NhIsPFB7ZfifYXBy2QpNsSeNzcfI1IGSAjsfMfOUWlGI" +
        "RJR1B26j5PO7qn3Ws4KunR9/tLaph+DQ0UAhiYcEAusGIoU0WxQtZNEUSc+MK8eHHA0OMUUIvZWLnaxdEn8LmDmSi/jtEe5y" +
        "lrmsGluApH4=";

    private const string LeadingSilence20 =
        "QCj/2Phyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/HqAAABEAAAAAEIQAAAAANqggSAAQMgAECAACRAMdR0AgAABjqO" +
        "gEAAAIAAYs6gBwAAYASRQIAQAgDq2kAFAChgAkAA6R2wBQBQYAJAAOkdEAUAeGACQADpHUAFAKBgAkAA6R2gBQDIYAJAAOkd" +
        "EAUA8GACQADpHWAFARhgAkAA6R2wBQFAYAJAAOkdEAUBaGACQADpHWAFAZBgAkAA6R3ABQG4YAJAAOkdEAUB4GACQADpHUAF" +
        "AghgAkAA6R3wBQIwYAJAAOkd4CgCWPhyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/HqAoABEAAAAAEIQAAAAAP4ggSA" +
        "AQMgAECAACRAMdR0AgAABjqOgEAAAIAAcoAABwKAYASRQIAQAgDq2uAFAqhgAkAA6R0QBQLQYAJAAOkdsAUC+GACQADpHfAF" +
        "AyBgAkAA6R0QBQNIYAJAAOkdoAUDcGACQADpHcAFA5hgAkAA6R0QBQPAYAJAAOkdsAUD6GACQADpHbAFBBBgAkAA6R0QBQQ4" +
        "YAJAAOkdwAUEYGACQADpHaAFBIhgAkAA6R0QBQSwYAJAAOkdACgE2Phyb7oAUKABt1IAAAAAjH8QFAAAAAAAAAAANCggF/Hq" +
        "BQABEAAAAAEIQAAAAAJOggSAAQMgAECAACRAMdR0AgAABjqOgEAAAIAAQlLwBwUAYASRQIAQAgDq2hAFBShgAkAA6R3gBQVQ" +
        "YAJAAOkdQAUFeGACQADpHRAFBaBgAkAA6R3wBQXIYAJAAOkdQAUF8GACQADpHRAFBhhgAkAA6R3ABQZAYAJAAOkdYAUGaGAC" +
        "QADpHRAFBpBgAkAA6R2wBQa4YAJAAOkdYAUG4GACQADpHRAFBwhgAkAA6R2gBQcwYAJAAOkdkI0HWPhyb7oAUKABt1IAAAAA" +
        "jH8QFAAAAAAAAAAANCggfPHqB4ABEAAAAJK1gAAAAAO6giIj+iiJ8XhKXLlPEuNCI0H2BiPmfB5iAZqcTa2VG+ikHv90HmcJ" +
        "wcgT8gIV+peCv//JEA39w8xO2YcV7ye9IXurISAACWPtCEUgACeRBUxGdlMrcFENDeBItg8Tse2MfiK9hbwcn2Qsk25Enhdz" +
        "cx8jFSA6R/aOwnzIrOUdaUoiESJR7UHSuo7JPN7upp9x2s54q8B0hd/tgtrSYf6DQz5QAYYmGcD/C6xRiLIU0cbE5LWLtEVR" +
        "Juvi8q8eQcd4NDmMUKwi22VfrnajFzxJ/QLmMOZIov3DtCR7kspabmtgaWzAALAq";

    // Gzip-compressed FFmpeg TrueHD access units encoded from generated PCM.
    private const string ToneGzip =
        "H4sIAAAAAAACCltg9f/Gj6L8XQwBCxi3BzEAQU+9gAgDFJhoKGh+fMXAwCgA5LxY6wAkme41KTFs2X0ghYFDkvnDAiXWopB4" +
        "v5L7Yi/thBQkXlkxMjAw11S4Se6Ufx7AsiHkvkijvQCDQOmst2/Trp7eGff1WnbYdQALM4xQdAAAAA==";

    private const string Noise51Gzip =
        "H4sIAAAAAAACCgFuApH9kTf/2Phyb7oAB4APt1IAAAAAjH8gPAAAAAAAAAAA5NEgZiEl8eoAAAEQAAAA77WAAAAAAzSCF3iM" +
        "g0yZIKmHiS091B5xQsL6hb5XmkixltoRIDmEVuxhZbQDDYkQDb3AqyC4RDzKR+dEAggACZp7RVDKO+G2fRAAA8H0sayrfwz6" +
        "lxJ8BrYQdqHqKMZ9Vd28294k8h24QBorSNcpSW5Hid3FGhgQmH5RmDpdp5xukA4LuNUiQTWEkDnLjX6ecpGFKI7sbMTfSmJ2" +
        "yywYnXrsHJ9Bp/wshqVltG4zHIkltGL1pKR8aw0apBLWJtyAAJY38eoAACVQAAAA77WAAAAAAhBiCwqCF3d3eIiIjPNOVz72" +
        "lc/AxXP9AHsvtCyxEadFgv8S+pS1BdQaWBGwmfd2UQ0fxvPhP2OcD1d0c+1QTjg4yMJR/BjgB19k2yIkjNGzAkQDP1qIgGo7" +
        "kAATMfYFaSAAJm/uG7B7pbp2rvyr8CN5KQAAr09w+BRjBF7SkyAAJg2UUHIB8hz17tg9r7NOaCbmjEtBox+1V3B6fp4DOEha" +
        "UEq7+OXzgRMGVdQeprHg9MGAz6C6I2CZViU9iB9lnbUQeB5WoHl3JTnmpYb7RAUotZdEzcuuT9AcS/swoKt1QXAKb8G6O8SR" +
        "6w5QMdhVRsdfPANShnadMvUt2MG0HF24WmszWlRGKAYU1FQJ0m8IolIi+mkaE22eLup7CH6wM+8AhZjJJD0L2exJjPcBzb3W" +
        "lTq6JWzjfl4ZB6qP2O8qjdRH8A8NLSRVUvVAGyrMj7KvH5RXAyqmZFDdcEOTF4VxqH4PITS2D76T7wAhcHhRM+xuAgAA";

    private const string SilentFrontGzip =
        "H4sIAAAAAAACCnO48P/Gj6L8XQzsDfzbgxiAoKdewYYBCp5cVBBX2PfxFQMDowCQy8jhACSZs5pYGhiZFRgcGhhUHAyvlDAx" +
        "MLBZ9TUA5RoYks6BVKsGANW9XQoygkkgiftHkwB7eQVDR08ja7BCeNsJ68zgXyZZ8h0uNbsUmMTu/9+0XqOvyMX3qUxK5ZPf" +
        "PGK2/gf8QlqUFh4U2x0apM3ouGbR9ummbYpTOtjsNjV6MLBa/GL2ZGAwzy9gvX7p4Ld2nSdym4UYmMLqLnC91fUoaWCQampi" +
        "TI8NmPqtoeOdpJDXiof7L0w48HXVimUmfNant03jOuhqyh9u8fR6xOzCe8mbw3iiOo9Xvz7jpXRBUWLP0psb3QrD3T0i1cOK" +
        "Qg2MGdmLc0/YNJi5X1VjFjDpZDDJ4XF+lZ5YNovvR0ui4im9G9+P+P8waW+zqI/wV7h+4+uHqyWmiS+EalnedDixvr1o2JRx" +
        "KWTWmrVlqjuenTn/1ffoqpBiVRbn64re2xYuZWHiNY3WeNDMsOC4xYsjS1/UrApaqV/09tJH8x/Rd1mkLzgdYPjcCwDbp771" +
        "oAEAAA==";

    private const string LowFront20Gzip =
        "H4sIAAAAAAACCgEkAtv98RL/2Phyb7oAB4APt1IAAAAAjH8gPAAAAAAAAAAA5NEgUyEA8eoAAAEQAAAA7aUAAAAAAn6CF3iM" +
        "gJ4bP+XGmaw9O8dV4f4+ZleuPco71PCH5aBRXCLYpEAx9pRnkAADcfULrIAAG6ZSXg4VEPL9aGQTItbuv8RKv5Ei2aGwDFOI" +
        "+jcIZ8zmN8Uxus+Z6w4bNMuTYHRNaSUktGpWw6gD9tsMev527gni5QZo24SK4IG+/34ltyE5kjL6QdUjCgGYFFETm83RLQBl" +
        "GPHqAAAlUAAAAOylAAAAAAIQYgqAghd0REiIAASA8RkgAmTIGLkz/khfhnmV+1G8segN+HzQCFqkgJFN3SpGLUSh5H3A/6pr" +
        "AD6LdIsucwf8N16YN7x06RISRAMfUWfIAAGa+4fkX0aIemQd4sQABJ29oQIbN9gY4S9W7NIAAk7+4F6xiFyz5oZVsWRXxBAA" +
        "EnZG65tiUoMRTz3zhwai8tgoKoorO4rIPqTTT+4G+frq/Ss9ClKwQ7SEWai5LVeuGKO5hR4/gb57ankJXIziP/j4vtqT0p1J" +
        "d9yubJwhEE9Y7eBwITYzgE8nqJDRevaTj8zXkKCkTSXcakUwnHrGMrvebVXQs/DAdVF2Bk3hRj40pvTTMMiG3VprsD2AnQdn" +
        "CkkF1blOdc9EHJaDW/zIO5VUkpLZ0nFVYcwvVSP05BNBfWN/Bx6K6VzuXLg6LtE1i0iVE3kKm+tAM16GuogNJAIAAA==";

    private const string LowFront24Gzip =
        "H4sIAAAAAAACCgEkAtv98RL/2Phyb7oAB4APt1IAAAAAjH8gPAAAAAAAAAAA5NEgUyEA8eoAAAEQAAAA7aUAAAAAAn6CF3iM" +
        "gJ4bP+XGmaw9O8dV4f4+ZleuPco71PCH5aBRXCLYpEAx9pRnkAADcfULrIAAG6ZSXg4VEPL9aGQTItbuv8RKv5Ei2aGwDFOI" +
        "+jcIZ8zmN8Uxus+Z6w4bNMuTYHRNaSUktGpWw6gD9tsMev527gni5QZo24SK4IG+/34ltyE5kjL6QdUjCgGYFFETm83RLQBl" +
        "GPHqAAAlUAAAAOylAAAAAAIQYgqAghdwAAiIAASA8RkgAmTIGLkz/khfhnmV+1G8segN+HzQCFqkgJFN3SpGLUSh5H3A/6pr" +
        "AD6LdIsucwf8N16YN7x06RISRAMfUWfIAAGa+4fkX0aIemQd4sQABJ29oQIbN9gY4S9W7NIAAk7+4F6xiFyz5oZVsWRXxBAA" +
        "EnZG65tiUoMRTz3zhwai8tgoKoorO4rIPqTTT+4G+frq/Ss9ClKwQ7SEWai5LVeuGKO5hR4/gb57ankJXIziP/j4vtqT0p1J" +
        "d9yubJwhEE9Y7eBwITYzgE8nqJDRevaTj8zXkKCkTSXcakUwnHrGMrvebVXQs/DAdVF2Bk3hRj40pvTTMMiG3VprsD2AnQdn" +
        "CkkF1blOdc9EHJaDW/zIO5VUkpLZ0nFVYcwvVSP05BNBfWN/Bx6K6VzuXLg6LtE1i0iVE3kKm+tAMxDcQwstJAIAAA==";

    private const string ShortIntroGzip =
        "H4sIAAAAAAACCnPQ+H/jR1H+LoaABYzbgxiAoKdeQIQBCkw0FMQ/vmJgYBQAchg5HIAkc1YTSwMjswKDQwODioPhlRImBgY2" +
        "q74GoFwDQ9K5BewMDAksEx0aBJgYXt1yYGXQSGByYHgpu4GVIQDCEmBlqICwgLILIKwFrAwn4LIfIKwEVkYJmF5GB5gsYwZc" +
        "dgKEdYCVcQdc9gHMZCYOCOsDK5MBhPVAgymCkE+ZGpB9+gOPT4saGNiZGhA+fcDKtALmCqYLMHcz/YC5glkBJsvsAfMzcwHM" +
        "B8wz4LIHYHqZX8BYLAIwWRYLmA6WBJgpLB1w2Q0QFoMGC8E4ZUWOUyY/PD51CvrAzooUpwKsrNA4fcDKGgALb9YKmCtYF8D8" +
        "zHoCLvsBJssmAfMBmwMsJtky4LITYH5m2wGXfQCTZeeA+ZkdGqcFeez44zT24yt2SJy+Wwv26Z8mJab1eh8kX5Xq1b3vU9RN" +
        "vXuq43SaRpy22he2Xf5/td+dO7FiegXrBNVUJcb+LVpfGhjC+6dcaWCQkShzezKlcr9/x4GvZdft709b9/BE19XWpju/rdOy" +
        "18cZeG2UtStZwmN28MCdtKy8N2VHb/QkSqVunWdq5GOcf+/Efh2uIgWVrA4GnrdlCut/zr+tolrpkptTI9aj7xYklh7PGRb7" +
        "ZfqeFPH73w3dIzIWXWNYcA4A9osq1ZoDAAA=";

    private const string Intro16Gzip =
        "H4sIAAAAAAACCoWaf0yU9x3HH9DzQUQ9FPH46YmgjwhyICog4gGKp4g+oggiPw4EPH6IJ7+kybJd2nVhTdOyrmvZPx3pmoX9" +
        "0ZX9ylizrNcmS8i6NWTptmbt1uvWLNRt3TVxK8u2bGbc57X7/vM8/mGufvI9v+/n/Xxfvnl/6zX+887a2J1XNXM+4QfN2sNf" +
        "T37OmabFfpUb7t2f3Ne0BOfD/0hI8j78fcPQoxtDCRvcmjek5XtL355I1LRNVU+FHs5CWu9b87qm+Td+yRtyJmr3f+N1aIY/" +
        "0at9lLPo0Mz1T06HNr3+6eF0fv3TvENbZhpd/+R3JLhkbYJXpgkBprPrn8KOhCWmEfnmxKT1T1FHomf9U8RIbLNTmhiKV7pm" +
        "oXQspOmJof8rjTgSF2QXiSuy78Q12cUGt0w3+ETzhqAo2DDHNCxrN6zKp41OmW6skBUb/fItG2eYLq5/0oyNtp464j1NvGih" +
        "tK45qjviPHU6HDFPIw6HKc/bMS27cMyLZscy06hMN7lEwSavOLkpwHRWNG9aYhqRqZ4kmvWYp4uGbuupHu9p4nsWSpuzTV2P" +
        "83TRoS+IAn1FNOtr8mdJbtlPkk/2mBTzNOhImmMa81RzJK2Kqs1OeQ6bK2TtZr+s3TzDNObpirHZ1tNk5Zy6LJRmbtH0ZC3+" +
        "7U02ZBfJpniQPC2ak+dFQfIy06jscYtL1m7xynRLgOmsaN6yxDQizyYlSdameOTtTbH1NEU5pz+2UFr1x4ieEuep5khZkPcz" +
        "Jeap6UhZk11sdct0q0983hrz1O3YOsc0LGu3rsrabU7Rt61CNG/zy5PbNsM05um8sc3W0+3KOa22Uvq8qW/X4t/e7YYo2G6K" +
        "k9unZRfb50XB9mWmsNcJe52w1wl7nbDXCXudEZmmxjxdcaTGPA0bqbaepirnNM9C6au73HpqnKdhR2rMU48jNebprCMV9u6A" +
        "vTtg7w7YuwP27oC9O1ZFwU6nnMmdFbJ2p1/W7pxhGvPUb+y09TRNOadPWSh95kBUT1PYmwZ702BvGuxNg71psDctKs9ml0vW" +
        "7vLKdFeA6aw8uV1LTGFvOuxNh73ptp6mK+c020Lpo4Omnq6wNx32psPe9DXZxW63THf7RPPuoCjYPcc0LGt3w14X7HXBXhfs" +
        "dcFeF+x12XqaoZzTNyyU/uIFt56hxb+9GYZ4kGGKgoxp2UXGvNAnY5kp7M2EvZmwNxP2ZsLeTNibGZFpVpJozvLI25tl62mW" +
        "ck5NC6VvrIT0rDhP/Y6sBVGQtSKas2BvNuzNhr3ZsDcb9mbD3uxV+ZYcp3xzToWszfHL2pwZpjFPQ0aOrae5yjn9l4XS+783" +
        "9VyFvbmwNxf25sLeXNibC3tzo7LHPS5Zu8cr0z0BprOiec8SU3Kvm9zrJve6bT11K57WWSj90wNNdyu5103udZN73bB3L+zd" +
        "C3v3wt69sHcv7N27KmvznPKU8mKehhx5ftGcN8M05qnXyLP1dJ/iadhK6eOL+r44T03HPkMU7DPlX/V907KLffOiYN8yU3Jv" +
        "Prk3n9ybT+7NJ/fmk3vzYW8B7C2AvQW2nhYo7B2wUPpmwNQLFPYWwN4C2FuwJh7sd8se9/vk38n9QVGwf45pWDTvXxUFB5zy" +
        "bA5UyNoDfll7YIZpzFOnccDWU0Nh74sWSh/7nKYbSu41yL0Gudcg9xrkXoPca8Deg7D3IOw9CHsPwt6DsPdgRL65MEnem0KP" +
        "vL2Ftp4WKufUY6H0y6XzemEo/ifxwgXZReGK7LtwTXZxyC3TQz7RfCgoCg7NMQ3L2kPk3iJybxG5t4jcW0TuLSL3Ftl6Wqyc" +
        "0y9YKP36H0y9WGFvMewthr3FsLcY9hbD3uKoTA+7RMFhrzh5OMB0VjQfXmIakWlJkmgu8cjbW2LraYlyTtMslH735aheEopP" +
        "gyULoqBkRTSXwF4P7PXAXg/s9cBeD+z1kHtLyb2l5N5Scm8pubeU3Ftq62mZck41C6Unoot6mcLeMthbBnvLYG8Z7C2DvWVR" +
        "2eMRl6w94pXpkQDTWdF8ZIkp7C2HveWwt9zW03LlnH7DQmlWjqmXK+wth73lsLec3HuU3HuU3HuU3HuU3HuU3HsU9h6Dvcdg" +
        "7zHYewz2HoO9x2w9Pa6c03wrpSMR/bgW/5P4cUMUHDfFyePTsovj86Lg+DJT2FsBeytgbwXsrYC9FbC3gtxbSe6tJPdW2npa" +
        "qZzT+xZKb7wU0iuV3FtJ7q0k91bC3irYWwV7q2BvFeytgr1Vq6LghFOcPFEha0/4Ze2JGaaL8pP4CVtPq5Vz2mChdPw5U69W" +
        "2FsNe6thbzXsrYa91bC3mtx7ktx7ktx7ktx7ktx7ktx7EvbWwN4a2Ftj62mNck7ftlB6852oXqOwtwb21sDemjXZxSm3TE/5" +
        "RPOpoCg4Ncc0LGtP0fd66Xu99L1e+l4vfa+Xvtdr62mtck6t2HsuP6rXKp1DLZ1DLZ1DLZ1DLZ1DLZ1DLbm3jtxbR+6tI/fW" +
        "kXvryL11sLce9tbD3npbT+uVc/qMhdLrQ6Zer7C3HvbWw976NVFw2i0/T572yVt5OijqT88xDUtSPr0q33LGKd98pkLWnvHL" +
        "2jMzTGOemsYZW08blHNaY6H0bltIb9DiidRgyC4aTHkrG6bFg4Z5UdCwzDQqezzrkrVnvTI9G2A6K5rPLjGl7/XR9/roe322" +
        "nvqUcxq1UFo6G9F9St/ro+/10ff66BzO0Tmco3M4R+dwjs7hHJ3DOXLveXLveXLveXLveXLveXLveVtPG5VzOmal9ANTb1TY" +
        "2wh7G2FvI+xthL2NsLcxKvouuETzBa94fyHAdFbWXlhiGpFpU5L8vU0eeXubbD1tUs6pFXtTUxb1plB8GmxakPepaUWed9Oa" +
        "eHDRLXu86JM38GJQFFycYxoWzRdXRcElpzybSxWy9pJf1l6aYRrzNGpcsvXUVM6pVefw1ctR3VTYa8JeE/aasNeEvSbsNel7" +
        "L9P3XqbvvUzfe5m+9zJ972XY2wx7m2Fvs62nzco5bbZQ+sU9pt6ssLcZ9jbD3mZy7xVy7xVy7xVy7xVy7xVy7xXYexX2XoW9" +
        "V2HvVdh7FfZetfW0RTmnH1oo/eHP5/UW5U68hTvxFu7EW7gTb+FOvIU78RbYew32XoO912DvNdh7DfZeoxtspRtspRtstfW0" +
        "VTmnUxZKv/mYprcq3WAr3WAr3WAr7G2DvW2wtw32tsHeNtjbRt97nb73On3vdfre6/S91+l7r9t62q6c0+9YKP3gWVNvV9jb" +
        "DnvbYW877G2Hve2wt53ce4Pce4Pce4Pce4Pce4PcewP2dsDeDtjbYetph3JOrTqH1x9Z1DsU9nbA3g7Y28GdeCd34p3ciXdy" +
        "J97JnXgnd+KdsLcL9nbB3i7Y2wV7u2Bvl62n3co5fc5KaZKmdyvdYDfdYDfdYDfdYDfdYDfdYDe510/u9ZN7/eReP7nXT+71" +
        "w94e2NsDe3tsPe1RPDUslIZzTb1HYW8P7O2BvT30vb30vb30vb30vb30vb30vb10DjfpHG7SOdykc7hJ53CTzuGmrad9iqef" +
        "t1C6WhTS+5Tc20fu7SP39pF7+8i9feTePtjbD3v7YW8/7O2Hvf2wt5878QHuxAe4Ex+w9XRAYW+6hdK1Xrc+oNyJD3AnPsCd" +
        "+MCa7OKWW6a3fKL5VlAU3JpjGpa1t8i9AXJvgNwbIPcGyL0Bcm/A1tNBhb3LFkoXvmLqgwp7B2HvIOwdhL2DsHcQ9g7S9w7R" +
        "9w7R9w7R9w7R9w7R9w7ROQzTOQzTOQzbejqsnNN2C6VL70b1YaVzGKZzGKZzGCb3jpB7R8i9I+TeEXLvCLl3BPbehr23Ye9t" +
        "2Hsb9t6GvbdtPR1VzunfLZTOfuTWR5U78VHuxEe5Ex/lTnyUO/FR7sRHo7LHOy5Ze8cr0zsBprOi+c4SU9gbhL1B2Bu09TSo" +
        "nNNVC6XOYVMPKuwNwt4g7A2Se++Se++Se++Se++Se++Se+/C3jHYOwZ7x2DvGOwdg71jtp6OK+fU6v8FdWZG9HGl7x2n7x2n" +
        "7x2n7x2n7x2n7x2HvROwdwL2TsDeCdg7AXsnyL2T5N5Jcu+kraeTyjn9mYVSz6eaPqnk3kly7yS5dxL2TsHeKdg7BXunYO8U" +
        "7J3iTvwed+L3uBO/x534Pe7E70nuHb1n7WnnJ/en1z39+OX/vb3Go3mJrxyOZtyfPPzZvz61t7j/tz+deXPA6Dq0/8GmVy/9" +
        "+9DHby0vPD/tmC3oz0t4+nuFD0Ja69PPvh3Ssl1TDR8++8hrl2bCf5v69an3n/vWB8tP/PLxR9/754mB4Ve6POe/nVMz8VLK" +
        "sdfD7w0Mjf556ifvPNmT2f/9F46WXThy53fLrxUlj7nzh2a0lL9MuV/5x9fezS945PTtkc+kP1nS0Jx+q3vztc4Hz/+ob/f7" +
        "n5aebQu8+CvtiY//C4p4qbG8LAAA";

    private const string Intro20Gzip =
        "H4sIAAAAAAACCoWabVBU1x3GL+B6EVEXRVxexBVBrwiyEBRExAUUVxG9IsiLCAsCLq+ugEqnbbJj0pRMkxTTmpIvKdOmLfmQ" +
        "KUlnWppOUpovZSZNynQymUySmZDWyaCdtptMmjLTTFOn7P/XPV/u9YOz8T9nPc997vn58Jx4ja/eWxm5+qpmTsf8ql578OvJ" +
        "R5zJWuRXseHe9ul9TYtxPviPmHjvg9/j+m+tCcXEuTVvSMv2Fr4zFqtpa8ueDj2YhbSut6d1TfOvue0NOWO1++97HZrhj/Vq" +
        "97bPOjRz9ZPToY2vfnownV79NO3QFpiGVz/5HTEuWRvjlWlMgOnk6qd5R8wc0yX55tj41U9hR6xn9dOSEdtspzQ2FK10xULp" +
        "SEjTY0P/V7rkiJ2RXcQuyr5jV2QXcW6ZxvlEc1xQFMRNMZ2XtXHL8mmNU6ZrSmXFGr98y5oJprOrnzRjja2njmhPY89YKK2q" +
        "D+uOKE+dDkfE0yWHw5Tn7RiXXTimRbNjgWlYpmtdomCtV5xcG2A6KZrXzjFdkqkeL5r1iKezhm7rqR7taeyHFkrrM0xdj/J0" +
        "1qHPiAJ9UTTrK/Jn8W7ZT7xP9hgf8TToiJ9iGvFUc8Qvi6p1TnkO60pl7Tq/rF03wTTi6aKxztbTBOWcuiyUpq3X9AQt+u1N" +
        "MGQXCaZ4kDAumhOmRUHCAtOw7HG9S9au98p0fYDppGheP8d0SZ5NYrysTfTI25to62mick5ft1Ba9smSnhjlqeZInJH3MzHi" +
        "qelIXJFdbHDLdINPfN4Q8dTt2DDFdF7WbliWtRudom9jqWje6Jcnt3GCacTTaWOjraeblHNabqX0B6a+SYt+ezcZomCTKU5u" +
        "GpddbJoWBZsWmMJeJ+x1wl4n7HXCXifsdS7JNCni6aIjKeLpvJFk62mSck6zLJS+utWtJ0V5Ou9IinjqcSRFPJ10JMHezbB3" +
        "M+zdDHs3w97NsHfzsijY4pQzuaVU1m7xy9otE0wjnvqNLbaeJivn9GkLpc/sCevJCnuTYW8y7E2GvcmwNxn2Jofl2Wx1ydqt" +
        "XpluDTCdlCe3dY4p7E2BvSmwN8XW0xTlnGZYKL3VZ+opCntTYG8K7E1ZkV1sc8t0m080bwuKgm1TTOdl7TbY64K9Ltjrgr0u" +
        "2OuCvS5bT1OVc/qGhdI/Pe/WU7XotzfVEA9STVGQOi67SJ0W+qQuMIW9abA3Dfamwd402JsGe9OWZJoeL5rTPfL2ptt6mq6c" +
        "U9NC6RuLIT09ylO/I31GFKQviuZ02JsBezNgbwbszYC9GbA3Y1m+ZbtTvnl7qazd7pe12yeYRjwNGdttPc1UzumXFkrv/9nU" +
        "MxX2ZsLeTNibCXszYW8m7M0Myx53uGTtDq9MdwSYTormHXNMyb1ucq+b3Ou29dSteFplofSvn2u6W8m9bnKvm9zrhr07Ye9O" +
        "2LsT9u6EvTth785lWZvllKeUFfE05Mjyi+asCaYRT71Glq2nuxRP562UfmtW3xXlqenYZYiCXab8q75rXHaxa1oU7FpgSu7N" +
        "Jvdmk3uzyb3Z5N5scm827M2BvTmwN8fW0xyFvb0WSt8MmHqOwt4c2JsDe3NWxIPdbtnjbp/8O7k7KAp2TzGdF827l0XBHqc8" +
        "mz2lsnaPX9bumWAa8dRp7LH11FDY+yMLpY8+oumGknsNcq9B7jXIvQa51yD3GrB3L+zdC3v3wt69sHcv7N27JN+cGy/vTa5H" +
        "3t5cW09zlXPqsVD6vcJpPTcU/ZN47ozsIndR9p27IrvY55bpPp9o3hcUBfummM7L2n3k3jxybx65N4/cm0fuzSP35tl6mq+c" +
        "08ctlP74L6aer7A3H/bmw9582JsPe/Nhb35YpvtdomC/V5zcH2A6KZr3zzFdkmlBvGgu8MjbW2DraYFyTpMtlP7ipbBeEIpO" +
        "gwUzoqBgUTQXwF4P7PXAXg/s9cBeD+z1kHsLyb2F5N5Ccm8hubeQ3Fto62mRck41C6WHw7N6kcLeIthbBHuLYG8R7C2CvUVh" +
        "2eNDLln7kFemDwWYTormh+aYwt5i2FsMe4ttPS1WzulPLZSmbzf1YoW9xbC3GPYWk3sPkHsPkHsPkHsPkHsPkHsPwN6DsPcg" +
        "7D0Iew/C3oOw96CtpyXKOc22Ujq4pJdo0T+JlxiioMQUJ0vGZRcl06KgZIEp7C2FvaWwtxT2lsLeUthbSu49RO49RO49ZOvp" +
        "IeWc3rdQevGFkH5Iyb2HyL2HyL2HYG8Z7C2DvWWwtwz2lsHesmVRcNgpTh4ulbWH/bL28ATTWflJ/LCtp+XKOa2xUDr6rKmX" +
        "K+wth73lsLcc9pbD3nLYW07uPULuPULuPULuPULuPULuPQJ7K2BvBeytsPW0Qjmn71govfxeWK9Q2FsBeytgb8WK7OKoW6ZH" +
        "faL5aFAUHJ1iOi9rj9L3eul7vfS9XvpeL32vl77Xa+tppXJOrdh7MjusVyqdQyWdQyWdQyWdQyWdQyWdQyW5t4rcW0XurSL3" +
        "VpF7q8i9VbC3GvZWw95qW0+rlXP6jIXSln5Tr1bYWw17q2Fv9YooOOaWnyeP+eStPBYU9cemmM5LUj62LN9y3CnffLxU1h73" +
        "y9rjE0wjnprGcVtPa5RzWmGh9FpzSK/RoolUY8guakx5K2vGxYOaaVFQs8A0LHs84ZK1J7wyPRFgOimaT8wxpe/10ff66Ht9" +
        "tp76lHMatlBaOLmk+5S+10ff66Pv9dE5nKRzOEnncJLO4SSdw0k6h5Pk3lPk3lPk3lPk3lPk3lPk3lO2ntYq53TESunHpl6r" +
        "sLcW9tbC3lrYWwt7a2FvbVj0nXaJ5tNe8f50gOmkrD09x3RJpnXx8vfWeeTtrbP1tE45p1bsTUqc1etC0Wmwbkbep7pFed51" +
        "K+LBGbfs8YxP3sAzQVFwZorpvGg+sywKzjrl2ZwtlbVn/bL27ATTiKdh46ytp6ZyTq06h+fOhXVTYa8Je03Ya8JeE/aasNek" +
        "7z1H33uOvvccfe85+t5z9L3nYG897K2HvfW2ntYr57TeQukTO0y9XmFvPeyth7315N7z5N7z5N7z5N7z5N7z5N7zsLcB9jbA" +
        "3gbY2wB7G2Bvg62njco5vWuh9NdvTeuNyp14I3fijdyJN3In3sideCN34o2w9wLsvQB7L8DeC7D3Auy9QDfYRDfYRDfYZOtp" +
        "k3JOb1goffFRTW9SusEmusEmusEm2NsMe5thbzPsbYa9zbC3mb63hb63hb63hb63hb63hb63xdbTVuWcvmKh9OPvm3qrwt5W" +
        "2NsKe1thbyvsbYW9reTei+Tei+Tei+Tei+Tei+Tei7C3Dfa2wd42W0/blHNq1Tn87muzepvC3jbY2wZ727gTv8Sd+CXuxC9x" +
        "J36JO/FL3Ilfgr3tsLcd9rbD3nbY2w5722097VDO6bNWSuM1vUPpBjvoBjvoBjvoBjvoBjvoBjvIvX5yr5/c6yf3+sm9fnKv" +
        "H/Z2wt5O2Ntp62mn4qlhoXQ+09Q7FfZ2wt5O2NtJ39tF39tF39tF39tF39tF39tF53CZzuEyncNlOofLdA6X6Rwu23rarXj6" +
        "mIXS5byQ3q3k3m5ybze5t5vc203u7Sb3dsPeHtjbA3t7YG8P7O2BvT3cifdyJ97LnXivrae9CntTLJSudLn1XuVOvJc78V7u" +
        "xHtXZBdX3DK94hPNV4Ki4MoU03lZe4XcGyD3Bsi9AXJvgNwbIPcGbD3tU9i7YKF05o6p9yns7YO9fbC3D/b2wd4+2NtH39tP" +
        "39tP39tP39tP39tP39tP5zBA5zBA5zBg6+mAck5bLZTOfRDWB5TOYYDOYYDOYYDcO0juHST3DpJ7B8m9g+TeQdg7BHuHYO8Q" +
        "7B2CvUOwd8jW02HlnH5hoXTynlsfVu7Eh7kTH+ZOfJg78WHuxIe5Ex8Oyx6vumTtVa9MrwaYTormq3NMYW8Q9gZhb9DW06By" +
        "TpctlDoHTD2osDcIe4OwN0juvUbuvUbuvUbuvUbuvUbuvQZ7R2DvCOwdgb0jsHcE9o7YejqqnFOr/xfUmbakjyp97yh97yh9" +
        "7yh97yh97yh97yjsHYO9Y7B3DPaOwd4x2DtG7r1O7r1O7r1u6+l15Zz+wUKp51+afl3JvdfJvdfJvddh7w3YewP23oC9N2Dv" +
        "Ddh7gzvxm9yJ3+RO/CZ34je5E78p7B26ae1p26f3x1c9ferJ/ynNu5UV93PjiX8eyX34H09N3u55++7EW68st995+vO4tj/+" +
        "585nb7/TUDIe+/uf9GTFfPel3M+0mAsV5x988aDnXvqLxidf/jA97v7fPvzqt7m/efT2vqaEf4/+8uZzP2tfmb/TPfblvcni" +
        "oW/Hjb/14mvvfbDt5dTHGt589xv9fZ5PPvr6zoeDxl3v7TtOrfD9lVsfffFIr+/O3YkPXg7nu17Le6Hl+dcdLYfvty8vfPTN" +
        "v/dsDy5+p/nxd/8LB02CvLosAAA=";
}
