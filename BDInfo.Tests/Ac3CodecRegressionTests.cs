using System.Buffers.Binary;
using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class Ac3CodecRegressionTests
{
    private const ushort DefaultAudioPid = 0x1100;

    [Fact]
    public void Scan_StandardAc3Variants_Detects51And51ExAndDolbySurroundAndDualMono()
    {
        // 1. Standard 5.1 AC-3 (bsid = 8, 48 kHz, 640 kbps, DN -27 dB)
        var ac351Frame = BuildAc3Frame(bsid: 8, srCode: 0, frameSizeCode: 36, acMod: 7, lfeOn: true, dialNorm: 27);
        var stream51 = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        string? tag = null;
        TSCodecAC3.Scan(stream51, TestBufferHelper.CreateReadBuffer(ac351Frame), ref tag);

        Assert.True(stream51.IsInitialized);
        Assert.Equal(48000, stream51.SampleRate);
        Assert.Equal(5, stream51.ChannelCount);
        Assert.Equal(1, stream51.LFE);
        Assert.Equal(640_000, stream51.BitRate);
        Assert.Equal(-27, stream51.DialNorm);
        Assert.Equal(TSAudioMode.Unknown, stream51.AudioMode);
        Assert.Equal("Dolby Digital Audio", stream51.CodecName);

        // 2. 5.1 Dolby Digital EX (bsid = 6, xbsi2 dsurexmod = 2)
        var ac3ExFrame = BuildAc3Frame(
            bsid: 6,
            srCode: 0,
            frameSizeCode: 36,
            acMod: 7,
            lfeOn: true,
            dialNorm: 31,
            dsurexmod: 2);
        var streamEx = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(streamEx, TestBufferHelper.CreateReadBuffer(ac3ExFrame), ref tag);

        Assert.True(streamEx.IsInitialized);
        Assert.Equal(TSAudioMode.Extended, streamEx.AudioMode);
        Assert.Equal("Dolby Digital EX Audio", streamEx.CodecName);
        Assert.Equal("5.1-EX", streamEx.ChannelDescription);
        Assert.Equal(-31, streamEx.DialNorm);

        // 3. 2.0 Dolby Surround (acmod = 2, dsurmod = 2, 192 kbps)
        var ac3SurroundFrame = BuildAc3Frame(
            bsid: 8,
            srCode: 0,
            frameSizeCode: 20, // index 10 -> 192 kbps
            acMod: 2,
            lfeOn: false,
            dialNorm: 24,
            dsurmod: 2);
        var streamSurround = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(streamSurround, TestBufferHelper.CreateReadBuffer(ac3SurroundFrame), ref tag);

        Assert.True(streamSurround.IsInitialized);
        Assert.Equal(2, streamSurround.ChannelCount);
        Assert.Equal(0, streamSurround.LFE);
        Assert.Equal(192_000, streamSurround.BitRate);
        Assert.Equal(TSAudioMode.Surround, streamSurround.AudioMode);
        Assert.Contains("Dolby Surround", streamSurround.Description);

        // 4. 1+1 Dual Mono (acmod = 0, 44.1 kHz odd frameSizeCode = 21 -> 418 words = 836 bytes)
        var ac3DualMonoFrame = BuildAc3Frame(
            bsid: 8,
            srCode: 1,
            frameSizeCode: 21,
            acMod: 0,
            lfeOn: false,
            dialNorm: 27);
        Assert.Equal(836, ac3DualMonoFrame.Length);
        var streamDualMono = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(streamDualMono, TestBufferHelper.CreateReadBuffer(ac3DualMonoFrame), ref tag);

        Assert.True(streamDualMono.IsInitialized);
        Assert.Equal(44100, streamDualMono.SampleRate);
        Assert.Equal(2, streamDualMono.ChannelCount);
        Assert.Equal(TSAudioMode.DualMono, streamDualMono.AudioMode);
        Assert.Contains("Dual Mono", streamDualMono.Description);
    }

    [Theory]
    [InlineData((byte)8, (byte)6, false, (ushort)0x1A00, 7, 1)] // bsid=8 core + 4-ch Ls/Rs/LrsRrs (acmod=6) -> 7.1
    [InlineData((byte)8, (byte)6, false, (ushort)0x0240, 7, 1)] // bsid=8 core + 4-ch Lsd/Rsd + Lrs/Rrs (acmod=6) -> 7.1 (not 9.1!)
    [InlineData((byte)6, (byte)1, false, (ushort)0x0100, 6, 1)] // bsid=6 EX core + 1-ch discrete Cs (acmod=1) -> 6.1
    [InlineData((byte)8, (byte)2, true, (ushort)0x0202, 7, 2)]  // bsid=8 core + 2.1-ch Lrs/Rrs + LFE2 (acmod=2, lfeon=1) -> 7.2
    public void Scan_BluRayDdPlusCoreAndDependent_BothSamePesAndSplitPes_ReconstructsLayoutAndBitrate(
        byte coreBsid,
        byte depAcMod,
        bool depLfeOn,
        ushort dependentChanMap,
        int expectedFullRange,
        int expectedLfe)
    {
        var coreFrame = BuildAc3Frame(
            bsid: coreBsid,
            srCode: 0,
            frameSizeCode: 36, // 640 kbps, 2560 bytes
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            dsurexmod: coreBsid == 6 ? (byte)2 : (byte)0);

        // Dependent E-AC-3 substream: 768 kbps @ 6 blocks (3072 bytes = frmsiz 1535)
        var depFrame = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 3072,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: depAcMod,
            lfeOn: depLfeOn,
            dialNorm: 25,
            customChanMap: dependentChanMap);

        string? tag = null;

        // Mode A: Core + Dependent concatenated in the SAME PES buffer
        var combinedPesStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_PLUS_AUDIO, LanguageCode = "eng" };
        var combinedBuffer = TestBufferHelper.CreateReadBuffer(BitWriter.Concat(coreFrame, depFrame));
        TSCodecAC3.Scan(combinedPesStream, combinedBuffer, ref tag);

        Assert71StreamProperties(combinedPesStream, coreBsid, expectedFullRange, expectedLfe);

        // Mode B: Core in PES 1 (0x71), Dependent in PES 2 (0x72)
        var splitPesStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_PLUS_AUDIO, LanguageCode = "eng" };
        TSCodecAC3.Scan(splitPesStream, TestBufferHelper.CreateReadBuffer(coreFrame), ref tag);
        Assert.False(splitPesStream.IsInitialized);

        TSCodecAC3.Scan(splitPesStream, TestBufferHelper.CreateReadBuffer(depFrame), ref tag);
        Assert71StreamProperties(splitPesStream, coreBsid, expectedFullRange, expectedLfe);

        // Mode C: Mid-stream start where Dependent PES arrives before Core PES
        var reverseSplitStream = new TSAudioStream { PID = DefaultAudioPid, StreamType = TSStreamType.AC3_PLUS_AUDIO, LanguageCode = "eng" };
        TSCodecAC3.Scan(reverseSplitStream, TestBufferHelper.CreateReadBuffer(depFrame), ref tag);
        Assert.False(reverseSplitStream.IsInitialized);
        Assert.Null(reverseSplitStream.CoreStream);

        TSCodecAC3.Scan(reverseSplitStream, TestBufferHelper.CreateReadBuffer(coreFrame), ref tag);
        Assert71StreamProperties(reverseSplitStream, coreBsid, expectedFullRange, expectedLfe);
    }

    private static void Assert71StreamProperties(TSAudioStream stream, byte coreBsid, int expectedFullRange, int expectedLfe)
    {
        Assert.True(stream.IsInitialized);
        Assert.Null(stream.ExtendedData);
        Assert.Equal(48000, stream.SampleRate);
        Assert.Equal(expectedFullRange, stream.ChannelCount);
        Assert.Equal(expectedLfe, stream.LFE);
        Assert.Equal(640_000 + 768_000, stream.BitRate);
        Assert.Equal(-25, stream.DialNorm);
        Assert.Equal(TSAudioMode.Unknown, stream.AudioMode);

        Assert.NotNull(stream.CoreStream);
        Assert.Equal(TSStreamType.AC3_AUDIO, stream.CoreStream.StreamType);
        Assert.Equal(5, stream.CoreStream.ChannelCount);
        Assert.Equal(1, stream.CoreStream.LFE);
        Assert.Equal(640_000, stream.CoreStream.BitRate);
        Assert.Equal(-27, stream.CoreStream.DialNorm);
        Assert.Equal(coreBsid == 6 ? TSAudioMode.Extended : TSAudioMode.Unknown, stream.CoreStream.AudioMode);
        Assert.Contains("(AC3 Core: 5.1", stream.Description);
    }

    [Fact]
    public void Scan_DependentWithoutChanMap_PreservesCoreLfeAndMultiSubstreamsDoNotDoubleCountRepeatedBlocks()
    {
        var coreFrame = BuildAc3Frame(bsid: 8, srCode: 0, frameSizeCode: 36, acMod: 7, lfeOn: true, dialNorm: 27);

        // Dependent substream 0 without custom chanmap (chanmape = 0, lfeon = 0), 3 blocks (numblkscod = 2) @ 1152 kbps -> 2304 bytes/frame.
        // Two 3-block D0 frames appear in one 32 ms PES alongside one 3-block D1 frame (384 kbps -> 768 bytes/frame, Vhl/Vhr 0x0010).
        var depD0BlockA = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 2304,
            fscod: 0,
            numBlksCodOrFscod2: 2,
            acMod: 2,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: null);
        var depD1BlockA = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 1,
            frameSizeBytes: 768,
            fscod: 0,
            numBlksCodOrFscod2: 2,
            acMod: 2,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0010); // Vhl/Vhr (+2)
        var depD0BlockB = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 2304,
            fscod: 0,
            numBlksCodOrFscod2: 2,
            acMod: 2,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: null);

        var stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        var pes = BitWriter.Concat(coreFrame, depD0BlockA, depD1BlockA, depD0BlockB);
        TSCodecAC3.Scan(stream, TestBufferHelper.CreateReadBuffer(pes), ref tag);

        Assert.True(stream.IsInitialized);
        Assert.Equal(7, stream.ChannelCount);
        Assert.Equal(1, stream.LFE); // Core LFE preserved even when D0 had chanmape=0 and lfeon=0
        Assert.Equal(640_000 + 1_152_000 + 384_000, stream.BitRate);

        // Also verify substream-grouped ordering [Core][D0_a][D0_b (with Atmos)][D1] captures D1 and D0_b's Atmos flag!
        var depD0BlockBWithAtmos = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 2304,
            fscod: 0,
            numBlksCodOrFscod2: 2,
            acMod: 2,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: null,
            addbsiPayload: [0x01, 12]);
        var groupedStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        var groupedPes = BitWriter.Concat(coreFrame, depD0BlockA, depD0BlockBWithAtmos, depD1BlockA);
        TSCodecAC3.Scan(groupedStream, TestBufferHelper.CreateReadBuffer(groupedPes), ref tag);

        Assert.True(groupedStream.IsInitialized);
        Assert.True(groupedStream.HasExtensions);
        Assert.Equal(7, groupedStream.ChannelCount);
        Assert.Equal(1, groupedStream.LFE);
        Assert.Equal(640_000 + 1_152_000 + 384_000, groupedStream.BitRate);
    }

    [Theory]
    [InlineData((byte)0, (byte)0, 512, 48000, 768_000)]   // 1 block (256 samples): previously divided by zero -> long.MinValue!
    [InlineData((byte)0, (byte)1, 1024, 48000, 768_000)]  // 2 blocks (512 samples)
    [InlineData((byte)0, (byte)2, 3072, 48000, 1_536_000)] // 3 blocks (768 samples): high-bitrate 1536 kbps BD DD+!
    [InlineData((byte)0, (byte)3, 3072, 48000, 768_000)]  // 6 blocks (1536 samples)
    [InlineData((byte)3, (byte)0, 1536, 24000, 192_000)]  // fscod=3, fscod2=0 -> 24 kHz, implicit 6 blocks
    [InlineData((byte)3, (byte)1, 1536, 22050, 176_400)]  // fscod=3, fscod2=1 -> 22.05 kHz, implicit 6 blocks
    [InlineData((byte)3, (byte)2, 1536, 16000, 128_000)]  // fscod=3, fscod2=2 -> 16 kHz, implicit 6 blocks
    public void Scan_Eac3BlockCountsAndReducedSampleRates_ComputesExactBitrateAndDialNorm(
        byte fscod,
        byte numBlksCodOrFscod2,
        int frameSizeBytes,
        int expectedSampleRate,
        long expectedBitRate)
    {
        var eac3Frame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: frameSizeBytes,
            fscod: fscod,
            numBlksCodOrFscod2: numBlksCodOrFscod2,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);

        var primaryStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        // First standalone independent packet populates metadata and waits one packet for any dependent substream.
        TSCodecAC3.Scan(primaryStream, TestBufferHelper.CreateReadBuffer(eac3Frame), ref tag);
        Assert.False(primaryStream.IsInitialized);
        Assert.Equal(expectedSampleRate, primaryStream.SampleRate);
        Assert.Equal(expectedBitRate, primaryStream.BitRate);
        Assert.Equal(-27, primaryStream.DialNorm);

        // Second independent packet confirms no dependent substream follows and finalizes initialization.
        TSCodecAC3.Scan(primaryStream, TestBufferHelper.CreateReadBuffer(eac3Frame), ref tag);
        Assert.True(primaryStream.IsInitialized);
        Assert.Null(primaryStream.ExtendedData);

        // Secondary DD+ audio (0xA1) intentionally omits DialNorm in BDInfo reports.
        var secondaryStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_SECONDARY_AUDIO };
        TSCodecAC3.Scan(secondaryStream, TestBufferHelper.CreateReadBuffer(eac3Frame), ref tag);
        Assert.True(secondaryStream.IsInitialized);
        Assert.Equal(0, secondaryStream.DialNorm);
    }

    [Fact]
    public void Scan_Eac3AddbsiAtmosAndInfomdateSurround_DetectsWithoutEmdfPayload()
    {
        // 1. ETSI TS 103 420 addbsi signaling (flag_ec3_extension_type_a = 1, complexity_index_type_a = 16)
        var addbsiAtmosFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 3072,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16]);

        var atmosStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        TSCodecAC3.Scan(atmosStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(addbsiAtmosFrame, addbsiAtmosFrame)), ref tag);

        Assert.True(atmosStream.IsInitialized);
        Assert.True(atmosStream.HasExtensions);
        Assert.Equal("Dolby Digital Plus/Atmos Audio", atmosStream.CodecName);

        // Clone() must preserve HasExtensions for playlist / angle streams!
        var cloned = Assert.IsType<TSAudioStream>(atmosStream.Clone());
        Assert.True(cloned.HasExtensions);
        Assert.Equal("Dolby Digital Plus/Atmos Audio", cloned.CodecName);

        // 2. E-AC-3 2.0 Dolby Surround signaled via infomdate (dsurmod = 2)
        var eac3SurroundFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1024,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 2,
            lfeOn: false,
            dialNorm: 27,
            includeInfomdate: true,
            dsurmod: 2);

        var surroundStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(surroundStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(eac3SurroundFrame, eac3SurroundFrame)), ref tag);

        Assert.True(surroundStream.IsInitialized);
        Assert.False(surroundStream.HasExtensions);
        Assert.Equal(TSAudioMode.Surround, surroundStream.AudioMode);
    }

    [Fact]
    public void Scan_EmdfAtmosWithFalseEarlierSyncWordsLargeVariableBitsPayloadsAndFirstPayloadJoc_Succeeds()
    {
        // Case 1: False 0x5838 patterns in audio blocks + 300-byte OAMD payload (variable_bits(8) >= 256)
        // + 280-byte JOC payload with 1 object (joc_num_objects_bits == 0) and duration/groupid config flags!
        var emdfWriter = new BitWriter();
        // Inject two false 0x5838 syncwords inside simulated MDCT audio data before the real EMDF container:
        emdfWriter.WriteBytes([0x12, 0x58, 0x38, 0xFF, 0xFF, 0x00, 0x58, 0x38, 0x00, 0x04, 0x00, 0x00]);

        var realEmdf = BuildEmdfContainer(
            (PayloadId: 11U, IncludeDurationAndGroup: true, PayloadBytes: new byte[300]), // 300-byte OAMD (> 255 bytes!)
            (PayloadId: 14U, IncludeDurationAndGroup: true, PayloadBytes: BuildJocPayload(dmxConfigIdx: 1, numObjectsBits: 0, totalBytes: 280)));
        emdfWriter.WriteBytes(realEmdf);

        var atmosFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1536,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            rawBodyAfterBsi: emdfWriter.ToArray());

        var stream1 = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        TSCodecAC3.Scan(stream1, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(atmosFrame, atmosFrame)), ref tag);
        Assert.True(stream1.IsInitialized);
        Assert.True(stream1.HasExtensions);
        Assert.Equal(0, stream1.AtmosObjectCount); // Dummy all-zero OAMD is invalid; JOC joc_num_objects must not be used as fallback
        Assert.Equal("5.1", stream1.ChannelDescription);
        Assert.StartsWith("5.1 / 48 kHz", stream1.Description);

        // Case 2: JOC (payload_id = 14) is the FIRST and ONLY payload in the EMDF container (no OAMD -> AtmosObjectCount stays 0)
        var firstJocEmdf = BuildEmdfContainer(
            (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 15, totalBytes: 32)));
        var firstJocFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 512,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            rawBodyAfterBsi: firstJocEmdf);

        var stream2 = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(stream2, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(firstJocFrame, firstJocFrame)), ref tag);
        Assert.True(stream2.IsInitialized);
        Assert.True(stream2.HasExtensions);
        Assert.Equal(0, stream2.AtmosObjectCount);
        Assert.StartsWith("5.1 / 48 kHz", stream2.Description);

        // Case 3: EMDF container ends with payload_id = 0 (no JOC); bytes after EMDF that resemble payload 14 must NOT trigger Atmos
        var nonAtmosTail = BitWriter.Concat(
            BuildEmdfContainer((PayloadId: 1U, IncludeDurationAndGroup: false, PayloadBytes: [1, 2, 3, 4])),
            [0x71, 0x00, 0x0F, 0x00]); // trailing bytes outside EMDF container
        var nonAtmosFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 512,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            rawBodyAfterBsi: nonAtmosTail);

        var stream3 = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(stream3, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(nonAtmosFrame, nonAtmosFrame)), ref tag);
        Assert.True(stream3.IsInitialized);
        Assert.False(stream3.HasExtensions);
    }

    [Fact]
    public void Scan_InvalidHeadersTruncatedBuffersAndSimulatedMlpCollision_AreRejectedWhileValidMidBufferSyncRecovers()
    {
        string? tag = null;

        // 1. Truncated 6-byte AC-3 prefix must NOT fabricate a 2.0 Dual Mono stream
        byte[] truncated6 = [0x0B, 0x77, 0x00, 0x00, 0x00, 0x40];
        var truncStream = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(truncStream, TestBufferHelper.CreateReadBuffer(truncated6), ref tag);
        Assert.False(truncStream.IsInitialized);
        Assert.Equal(0, truncStream.ChannelCount);

        // 2. Invalid bsid = 0, bsid = 9, bsid = 20, AC-3 fscod = 3, AC-3 frmsizecod = 38, E-AC-3 strmtyp = 3
        byte[][] invalidFrames =
        [
            [0x0B, 0x77, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], // bsid = 0
            [0x0B, 0x77, 0x00, 0x00, 0x00, 9 << 3, 0x00, 0x00, 0x00, 0x00], // bsid = 9
            [0x0B, 0x77, 0x00, 0x00, 0x00, 20 << 3, 0x00, 0x00, 0x00, 0x00], // bsid = 20
            [0x0B, 0x77, 0x00, 0x00, 0xC0, 8 << 3, 0x00, 0x00, 0x00, 0x00], // AC-3 fscod = 3 (reserved)
            [0x0B, 0x77, 0x00, 0x00, 38, 8 << 3, 0x00, 0x00, 0x00, 0x00], // AC-3 frmsizecod = 38 (invalid)
            [0x0B, 0x77, 0xC0, 0x1F, 0x0F, 16 << 3, 0x00, 0x00, 0x00, 0x00] // E-AC-3 strmtyp = 3 (reserved)
        ];

        foreach (var invalid in invalidFrames)
        {
            var s = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
            TSCodecAC3.Scan(s, TestBufferHelper.CreateReadBuffer(invalid), ref tag);
            Assert.False(s.IsInitialized);
        }

        // 3. Simulated TrueHD non-major-sync MLP packet starting with 0x0B77 (bad CRC-16 + non-padding trailing MLP bytes)
        var fakeMlp = new byte[512];
        fakeMlp[0] = 0x0B;
        fakeMlp[1] = 0x77;
        fakeMlp[4] = 0x00; // fscod=0, frmsizecod=0 -> 128-byte nominal AC-3 frame
        fakeMlp[5] = 8 << 3;
        for (var i = 6; i < fakeMlp.Length; i++)
        {
            fakeMlp[i] = (byte)((i * 37 + 13) | 1);
        }

        var coreCandidate = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(coreCandidate, TestBufferHelper.CreateReadBuffer(fakeMlp), ref tag);
        Assert.False(coreCandidate.IsInitialized);

        // 4. Unaligned leading bytes + corrupted CRC frame is rejected, while unaligned leading bytes + valid CRC frame recovers
        var validAc3 = BuildAc3Frame(bsid: 8, srCode: 0, frameSizeCode: 16, acMod: 2, lfeOn: false, dialNorm: 27); // 128 kbps -> 512 bytes
        var corruptedAc3 = (byte[])validAc3.Clone();
        corruptedAc3[^1] ^= 0xFF;

        var badMidSync = BitWriter.Concat([0x99, 0xAA, 0x0B, 0x11], corruptedAc3);
        var badMidStream = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(badMidStream, TestBufferHelper.CreateReadBuffer(badMidSync), ref tag);
        Assert.False(badMidStream.IsInitialized);

        var goodMidSync = BitWriter.Concat([0x99, 0xAA, 0x0B, 0x11], validAc3);
        var goodMidStream = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(goodMidStream, TestBufferHelper.CreateReadBuffer(goodMidSync), ref tag);
        Assert.True(goodMidStream.IsInitialized);
        Assert.Equal(128_000, goodMidStream.BitRate);
    }

    [Fact]
    public void M2tsScan_SinglePacketAc3CoreIn0x84AndSplitPes71Atmos_InitializesCleanly()
    {
        var coreFrame = BuildAc3Frame(bsid: 8, srCode: 0, frameSizeCode: 36, acMod: 7, lfeOn: true, dialNorm: 27);

        // 1. Single-packet M2TS clip with 0x84 containing only 1 AC-3 core frame -> CompleteStreamAtEof finalizes IsInitialized
        var singlePktM2TS = new M2tsBuilder();
        singlePktM2TS.AddPatPacket();
        singlePktM2TS.AddPmtPacket((DefaultAudioPid, TSStreamType.AC3_PLUS_AUDIO, null));
        singlePktM2TS.AddPcrPacket(90_000);
        singlePktM2TS.AddAudioPes(DefaultAudioPid, coreFrame, pts90k: 90_000);

        var singlePlaylist = M2tsBuilder.CreatePlaylistForStreams((DefaultAudioPid, TSStreamType.AC3_PLUS_AUDIO));
        var singleFile = new TSStreamFile(new MemoryFileInfo("00010.M2TS", singlePktM2TS.ToArray()));
        singleFile.Scan([singlePlaylist], isFullScan: false);

        var singleClipAudio = Assert.IsType<TSAudioStream>(singleFile.Streams[DefaultAudioPid]);
        Assert.True(singleClipAudio.IsInitialized);
        Assert.Null(singleClipAudio.ExtendedData);
        Assert.Equal(5, singleClipAudio.ChannelCount);
        Assert.Equal(640_000, singleClipAudio.BitRate);

        // 2. Multi-packet M2TS clip with split-PES 7.1 DD+ Atmos (PES 1 = bsid 8 AC-3 Core, PES 2 = E-AC-3 Dependent + addbsi Atmos)
        var depAtmosFrame = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 3072,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 6,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0240,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16]);

        var atmosM2TS = new M2tsBuilder();
        atmosM2TS.AddPatPacket();
        atmosM2TS.AddPmtPacket((DefaultAudioPid, TSStreamType.AC3_PLUS_AUDIO, null));
        atmosM2TS.AddPcrPacket(90_000);
        atmosM2TS.AddAudioPes(DefaultAudioPid, coreFrame, pts90k: 90_000);
        atmosM2TS.AddAudioPes(DefaultAudioPid, depAtmosFrame, pts90k: 90_000);

        var atmosPlaylist = M2tsBuilder.CreatePlaylistForStreams((DefaultAudioPid, TSStreamType.AC3_PLUS_AUDIO));
        var atmosFile = new TSStreamFile(new MemoryFileInfo("00011.M2TS", atmosM2TS.ToArray()));
        atmosFile.Scan([atmosPlaylist], isFullScan: false);

        var clipAtmos = Assert.IsType<TSAudioStream>(atmosFile.Streams[DefaultAudioPid]);
        Assert.True(clipAtmos.IsInitialized);
        Assert.True(clipAtmos.HasExtensions);
        Assert.Equal(7, clipAtmos.ChannelCount);
        Assert.Equal(1, clipAtmos.LFE);
        Assert.Equal(1_408_000, clipAtmos.BitRate);
        Assert.NotNull(clipAtmos.CoreStream);
        Assert.Equal(640_000, clipAtmos.CoreStream.BitRate);
    }

    [Fact]
    public void Scan_StrictSpecValidation_RejectsInvalidJocMismatchedChanMapTruncated10ByteAc3AndHandlesSplitEac3Core()
    {
        string? tag = null;

        // 1. JOC validation (ETSI TS 103 420 §6.2 / §6.3.2.4):
        // - joc_num_objects_bits = 16 (> 15 max) must be rejected.
        // - 0..5-byte payloads declaring 16 objects (< 46 mandatory joc_header + joc_info bits) must ALL be rejected.
        // - 0..3-byte payloads declaring 1 object (< 31 mandatory joc_header + joc_info bits) must ALL be rejected.
        // - Payloads with b_joc_object_present = 1 but truncated before mandatory joc_data() bits must be rejected.
        var invalidJocPayloads = new List<byte[]>
        {
            BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 16, totalBytes: 16)
        };

        for (var len = 0; len <= 5; len++)
        {
            invalidJocPayloads.Add(BuildTruncatedOrPaddedJocBytes(dmxConfigIdx: 0, numObjectsBits: 15, byteLength: len));
        }

        for (var len = 0; len <= 3; len++)
        {
            invalidJocPayloads.Add(BuildTruncatedOrPaddedJocBytes(dmxConfigIdx: 0, numObjectsBits: 0, byteLength: len));
        }

        // 16 objects where object 0 is active (matrix mode, 7 bands -> 5 * 7 = 35 joc_data bits -> 46 + 6 + 35 = 87 bits = 11 bytes), truncated to 10 bytes:
        invalidJocPayloads.Add(BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 15, totalBytes: 10, firstObjectActiveBandsIdx: 3, truncateToTotalBytes: true));

        foreach (var badPayload in invalidJocPayloads)
        {
            var badEmdf = BuildEmdfContainer(
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: badPayload));
            var frame = BuildEac3Frame(
                strmTyp: 0,
                substreamId: 0,
                frameSizeBytes: 512,
                fscod: 0,
                numBlksCodOrFscod2: 3,
                acMod: 7,
                lfeOn: true,
                dialNorm: 27,
                rawBodyAfterBsi: badEmdf);

            var stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
            TSCodecAC3.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(frame, frame)), ref tag);
            Assert.True(stream.IsInitialized);
            Assert.False(stream.HasExtensions);
        }

        // Valid minimal JOC payloads:
        // - 4 bytes (32 bits >= 31 mandatory bits) for 1 object (b_joc_object_present = 0)
        // - 6 bytes (48 bits >= 46 mandatory bits) for 16 objects (b_joc_object_present = 0)
        // - 11 bytes (88 bits >= 87 mandatory bits) for 16 objects with active matrix-coded object 0 (7 bands)
        byte[][] validJocPayloads =
        [
            BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 0, totalBytes: 4),
            BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 15, totalBytes: 6),
            BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 15, totalBytes: 11, firstObjectActiveBandsIdx: 3)
        ];

        foreach (var goodPayload in validJocPayloads)
        {
            var validEmdf = BuildEmdfContainer(
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: goodPayload));
            var validJocFrame = BuildEac3Frame(
                strmTyp: 0,
                substreamId: 0,
                frameSizeBytes: 512,
                fscod: 0,
                numBlksCodOrFscod2: 3,
                acMod: 7,
                lfeOn: true,
                dialNorm: 27,
                rawBodyAfterBsi: validEmdf);
            var validJocStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
            TSCodecAC3.Scan(validJocStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(validJocFrame, validJocFrame)), ref tag);
            Assert.True(validJocStream.IsInitialized);
            Assert.True(validJocStream.HasExtensions);
        }

        // 2. Channel-map validation (ETSI TS 102 366 §E.1.3.1.8): mismatched chanmap vs (acmod, lfeon) must be rejected.
        var bad4ChMapIn2ChSubstream = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 1024,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 2, // 2 coded channels
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0240); // 4 mapped channels -> invalid!
        var badLfeInNoLfeSubstream = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 1024,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 2,
            lfeOn: false, // 0 coded LFE
            dialNorm: 27,
            customChanMap: 0x0202); // 1 mapped LFE2 -> invalid!

        var eac3IndepCore = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 2048, // 512 kbps
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27);

        foreach (var badDep in new[] { bad4ChMapIn2ChSubstream, badLfeInNoLfeSubstream })
        {
            var s = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
            TSCodecAC3.Scan(s, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(eac3IndepCore, badDep)), ref tag);
            Assert.False(s.IsInitialized);
            Assert.Null(s.CoreStream);

            // Also rejected when arriving as a separate PES packet, leaving the valid 5.1 core intact:
            TSCodecAC3.Scan(s, TestBufferHelper.CreateReadBuffer(badDep), ref tag);
            Assert.False(s.IsInitialized);
            Assert.Null(s.CoreStream);

            TSCodecAC3.Scan(s, TestBufferHelper.CreateReadBuffer(eac3IndepCore), ref tag);
            Assert.True(s.IsInitialized);
            Assert.Null(s.CoreStream);
            Assert.Equal(5, s.ChannelCount);
            Assert.Equal(1, s.LFE);
            Assert.Equal(512_000, s.BitRate);
        }

        // 3. Truncated 10-byte AC-3 header declaring a 2,304-byte frame (576 kbps @ 48 kHz, frameSizeCode = 34) must be rejected.
        var full576Ac3 = BuildAc3Frame(bsid: 6, srCode: 0, frameSizeCode: 34, acMod: 7, lfeOn: true, dialNorm: 27, dsurexmod: 2);
        Assert.Equal(2304, full576Ac3.Length);
        var trunc10Stream = new TSAudioStream { StreamType = TSStreamType.AC3_AUDIO };
        TSCodecAC3.Scan(trunc10Stream, TestBufferHelper.CreateReadBuffer(full576Ac3.AsSpan(0, 10)), ref tag);
        Assert.False(trunc10Stream.IsInitialized);
        Assert.Equal(0, trunc10Stream.ChannelCount);
        Assert.Equal(0, trunc10Stream.BitRate);

        // 4. Split-PES E-AC-3 independent frame (PES 1) followed by separate E-AC-3 dependent frame (PES 2).
        var validDep = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 1536, // 384 kbps
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 6, // 4 coded channels matching 0x0240
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0240,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16]);

        var splitEac3Stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(splitEac3Stream, TestBufferHelper.CreateReadBuffer(eac3IndepCore), ref tag);
        Assert.False(splitEac3Stream.IsInitialized); // Must NOT prematurely lock in 5.1 on PES 1!

        TSCodecAC3.Scan(splitEac3Stream, TestBufferHelper.CreateReadBuffer(validDep), ref tag);
        Assert.True(splitEac3Stream.IsInitialized);
        Assert.True(splitEac3Stream.HasExtensions);
        Assert.Equal(7, splitEac3Stream.ChannelCount);
        Assert.Equal(1, splitEac3Stream.LFE);
        Assert.Equal(512_000 + 384_000, splitEac3Stream.BitRate);
        Assert.NotNull(splitEac3Stream.CoreStream);
        Assert.Equal(TSStreamType.AC3_PLUS_AUDIO, splitEac3Stream.CoreStream.StreamType);
        Assert.Contains("DD+ Embedded", splitEac3Stream.Description);
    }

    [Fact]
    public void Scan_Eac3OamdAndJocPayloads_ExtractsDynamicObjectsAcrossIndependentDependent3BlockAndPlaylistMerge()
    {
        string? tag = null;

        // 1. Independent 5.1 DD+ Atmos with BOTH addbsi AND EMDF (OAMD Payload 11: 4-ch ISF + LFE-only bed + 11 objects = 16 elements;
        // JOC Payload 14: 15 JOC objects). Must not short-circuit on addbsi and must prefer OAMD's 11 dynamic objects over JOC's 15!
        var oamd11 = BuildOamdPayload(
            totalObjects: 16,
            dynObjectOnly: false,
            lfeOnlyBed: true,
            isfIndex: 0,
            dynamicObjectCount: 11);
        var emdf11 = BuildEmdfContainer(
            (PayloadId: 11U, IncludeDurationAndGroup: false, PayloadBytes: oamd11),
            (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 14, totalBytes: 32)));
        var indepAtmos11 = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 3072, // 768 kbps
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16],
            rawBodyAfterBsi: emdf11);

        var indepStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(indepStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(indepAtmos11, indepAtmos11)), ref tag);
        Assert.True(indepStream.IsInitialized);
        Assert.True(indepStream.HasExtensions);
        Assert.Equal(11, indepStream.AtmosObjectCount);
        Assert.Equal("5.1", indepStream.ChannelDescription);
        Assert.Equal("Dolby Digital Plus/Atmos Audio", indepStream.CodecName);
        Assert.Equal("5.1+11 objects / 48 kHz /   768 kbps / DN -27dB", indepStream.Description);

        // 2. Blu-ray 7.1 DD+ Atmos (0x84 AC-3 5.1 core @ 640 kbps + E-AC-3 dependent substream @ 768 kbps with 5.1 bed + 10 dynamic objects)
        // scanned through M2TS + CLPI + TSPlaylistFile.Initialize() merge!
        var ac3Core = BuildAc3Frame(bsid: 8, srCode: 0, frameSizeCode: 36, acMod: 7, lfeOn: true, dialNorm: 27);
        var oamd10 = BuildOamdPayload(
            totalObjects: 16,
            dynObjectOnly: false,
            stdBedMask: 0x000F, // L/R (2) + C (1) + LFE (1) + Ls/Rs (2) = 6 bed elements
            dynamicObjectCount: 10);
        var depAtmos10 = BuildEac3Frame(
            strmTyp: 1,
            substreamId: 0,
            frameSizeBytes: 3072, // 768 kbps
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 6,
            lfeOn: false,
            dialNorm: 27,
            customChanMap: 0x0240,
            includeInfomdate: true,
            addbsiPayload: [0x01, 16],
            rawBodyAfterBsi: BuildEmdfContainer(
                (PayloadId: 11U, IncludeDurationAndGroup: false, PayloadBytes: oamd10),
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 1, numObjectsBits: 14, totalBytes: 32))));

        var m2TS = new M2tsBuilder();
        m2TS.AddPatPacket();
        m2TS.AddPmtPacket((DefaultAudioPid, TSStreamType.AC3_PLUS_AUDIO, null));
        m2TS.AddPcrPacket(90_000);
        m2TS.AddAudioPes(DefaultAudioPid, BitWriter.Concat(ac3Core, depAtmos10), pts90k: 90_000);

        var clpiBytes = new byte[96];
        "HDMV0200"u8.CopyTo(clpiBytes);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(12, 4), 40);
        BinaryPrimitives.WriteInt32BigEndian(clpiBytes.AsSpan(40, 4), 32);
        var clipData = clpiBytes.AsSpan(44, 32);
        clipData[8] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(clipData.Slice(10, 2), DefaultAudioPid);
        clipData[12] = 9;
        clipData[13] = (byte)TSStreamType.AC3_PLUS_AUDIO;
        clipData[14] = ((byte)TSChannelLayout.CHANNELLAYOUT_COMBO << 4) | (byte)TSSampleRate.SAMPLERATE_48;
        "eng"u8.CopyTo(clipData.Slice(15, 3));

        var clipInfo = new TSStreamClipFile(new MemoryFileInfo("00020.CLPI", clpiBytes));
        clipInfo.Scan();
        var streamFile = new TSStreamFile(new MemoryFileInfo("00020.M2TS", m2TS.ToArray()));
        var clip = new TSStreamClip(streamFile, clipInfo) { Name = "00020.M2TS", TimeIn = 0.0, TimeOut = 1.0, Length = 1.0 };
        var probePlaylist = new TSPlaylistFile(null!, "00020.MPLS", [clip]);
        streamFile.Scan([probePlaylist], isFullScan: false);

        var mergedPlaylist = new TSPlaylistFile(null!, "00020.MPLS", [clip]);
        mergedPlaylist.Initialize();
        var plDdPlusAtmos = Assert.IsType<TSAudioStream>(mergedPlaylist.Streams[DefaultAudioPid]);
        Assert.Equal("Dolby Digital Plus/Atmos Audio", plDdPlusAtmos.CodecName);
        Assert.Equal("7.1", plDdPlusAtmos.ChannelDescription);
        Assert.Equal(10, plDdPlusAtmos.AtmosObjectCount);
        Assert.Equal(
            "7.1+10 objects / 48 kHz /  1408 kbps / DN -27dB (AC3 Core: 5.1 / 48 kHz /   640 kbps / DN -27dB)",
            plDdPlusAtmos.Description);

        // 3. 2x3-block independent syncframes where block 0 has addbsi-only (0 objects) and block 3 has JOC before OAMD (13 objects),
        // negative validation rejecting OAMD totalObjects > 16 per ETSI TS 103 420 §8.3.2.2, and static bed-only OAMD (0 objects).
        var block0AddbsiOnly = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1536,
            fscod: 0,
            numBlksCodOrFscod2: 2, // 3 blocks
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            addbsiPayload: [0x01, 16]);
        var oamdDyn13 = BuildOamdPayload(totalObjects: 14, dynObjectOnly: true, lfePresentForDynOnly: true);
        var block3JocThenOamd = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1536,
            fscod: 0,
            numBlksCodOrFscod2: 2,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            addbsiPayload: [0x01, 14],
            rawBodyAfterBsi: BuildEmdfContainer(
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 12, totalBytes: 32)),
                (PayloadId: 11U, IncludeDurationAndGroup: false, PayloadBytes: oamdDyn13)));

        var threeBlockStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(threeBlockStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(block0AddbsiOnly, block3JocThenOamd)), ref tag);
        Assert.True(threeBlockStream.IsInitialized);
        Assert.Equal(13, threeBlockStream.AtmosObjectCount);
        Assert.StartsWith("5.1+13 objects / 48 kHz", threeBlockStream.Description);

        var oamdInvalidOver16 = BuildOamdPayload(
            totalObjects: 34, // Exceeds 16-element ETSI TS 103 420 §8.3.2.2 limit -> must be rejected!
            dynObjectOnly: false,
            stdBedMask: 0x003F,
            dynamicObjectCount: 24);
        var extObjFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1536,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            rawBodyAfterBsi: BuildEmdfContainer(
                (PayloadId: 11U, IncludeDurationAndGroup: false, PayloadBytes: oamdInvalidOver16),
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 15, totalBytes: 32))));
        var extObjStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(extObjStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(extObjFrame, extObjFrame)), ref tag);
        Assert.True(extObjStream.HasExtensions);
        Assert.Equal(0, extObjStream.AtmosObjectCount);
        Assert.StartsWith("5.1 / 48 kHz", extObjStream.Description);

        var oamdStaticBedOnly = BuildOamdPayload(
            totalObjects: 10,
            dynObjectOnly: false,
            stdBedMask: 0x003F); // 9.1 static bed, 0 dynamic objects
        var staticBedFrame = BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 1536,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 27,
            rawBodyAfterBsi: BuildEmdfContainer(
                (PayloadId: 11U, IncludeDurationAndGroup: false, PayloadBytes: oamdStaticBedOnly),
                (PayloadId: 14U, IncludeDurationAndGroup: false, PayloadBytes: BuildJocPayload(dmxConfigIdx: 0, numObjectsBits: 8, totalBytes: 32))));
        var staticBedStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(staticBedStream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(staticBedFrame, staticBedFrame)), ref tag);
        Assert.True(staticBedStream.HasExtensions);
        Assert.Equal(0, staticBedStream.AtmosObjectCount);
        Assert.Equal("5.1 / 48 kHz /   384 kbps / DN -27dB", staticBedStream.Description);
    }

    internal static byte[] BuildAc3Frame(
        byte bsid,
        byte srCode,
        byte frameSizeCode,
        byte acMod,
        bool lfeOn,
        byte dialNorm,
        byte dsurmod = 0,
        byte dsurexmod = 0)
    {
        ReadOnlySpan<ushort> bitrates =
        [
            32, 40, 48, 56, 64, 80, 96, 112, 128, 160,
            192, 224, 256, 320, 384, 448, 512, 576, 640
        ];
        ReadOnlySpan<ushort> words441 =
        [
            69, 70, 87, 88, 104, 105, 121, 122, 139, 140,
            174, 175, 208, 209, 243, 244, 278, 279, 348, 349,
            417, 418, 487, 488, 557, 558, 696, 697, 835, 836,
            975, 976, 1114, 1115, 1253, 1254, 1393, 1394
        ];

        var kbps = bitrates[frameSizeCode >> 1];
        var frameWords = srCode switch
        {
            0 => kbps * 2,
            1 => words441[frameSizeCode],
            2 => kbps * 3,
            _ => throw new ArgumentOutOfRangeException(nameof(srCode))
        };
        var frameSizeBytes = frameWords * 2;

        var writer = new BitWriter();
        writer.WriteBits(0x0B77, 16); // syncword
        writer.WriteBits(0, 16);      // crc1 placeholder
        writer.WriteBits(srCode, 2);
        writer.WriteBits(frameSizeCode, 6);
        writer.WriteBits(bsid, 5);
        writer.WriteBits(0, 3);       // bsmod
        writer.WriteBits(acMod, 3);

        if ((acMod & 0x01) != 0 && acMod != 0x01)
        {
            writer.WriteBits(0, 2); // cmixlev
        }

        if ((acMod & 0x04) != 0)
        {
            writer.WriteBits(0, 2); // surmixlev
        }

        if (acMod == 2)
        {
            writer.WriteBits(dsurmod, 2);
        }

        writer.WriteBit(lfeOn);
        writer.WriteBits(dialNorm, 5);
        writer.WriteBit(false); // compre
        writer.WriteBit(false); // langcode
        writer.WriteBit(false); // audprodie

        if (acMod == 0)
        {
            writer.WriteBits(dialNorm, 5); // dialnorm2
            writer.WriteBit(false);        // compr2e
            writer.WriteBit(false);        // langcod2e
            writer.WriteBit(false);        // audprodi2e
        }

        writer.WriteBit(false); // copyrightb
        writer.WriteBit(true);  // origbs
        writer.WriteBit(false); // xbsi1e or timecod1e

        if (bsid == 6)
        {
            writer.WriteBit(dsurexmod != 0);
            if (dsurexmod != 0)
            {
                writer.WriteBits(dsurexmod, 2);
                writer.WriteBits(0, 12); // dheadphonmod (2) + adconvtyp (1) + xbsi2 (8) + encinfo (1)
            }
        }
        else
        {
            writer.WriteBit(false); // timecod2e
        }

        writer.WriteBit(false); // addbsie

        return FinalizeFrameWithCrc16(writer.ToArray(), frameSizeBytes);
    }

    internal static byte[] BuildEac3Frame(
        byte strmTyp,
        byte substreamId,
        int frameSizeBytes,
        byte fscod,
        byte numBlksCodOrFscod2,
        byte acMod,
        bool lfeOn,
        byte dialNorm,
        ushort? customChanMap = null,
        bool includeInfomdate = false,
        byte dsurmod = 0,
        byte dsurexmod = 0,
        byte[]? addbsiPayload = null,
        byte[]? rawBodyAfterBsi = null)
    {
        if (frameSizeBytes < 8 || (frameSizeBytes & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSizeBytes));
        }

        var frmSiz = (uint)(frameSizeBytes / 2 - 1);
        var writer = new BitWriter();
        writer.WriteBits(0x0B77, 16);
        writer.WriteBits(strmTyp, 2);
        writer.WriteBits(substreamId, 3);
        writer.WriteBits(frmSiz, 11);
        writer.WriteBits(fscod, 2);
        writer.WriteBits(numBlksCodOrFscod2, 2);
        writer.WriteBits(acMod, 3);
        writer.WriteBit(lfeOn);
        writer.WriteBits(16, 5); // bsid = 16
        writer.WriteBits(dialNorm, 5);
        writer.WriteBit(false);  // compre = 0

        if (acMod == 0)
        {
            writer.WriteBits(dialNorm, 5);
            writer.WriteBit(false);
        }

        if (strmTyp == 1)
        {
            writer.WriteBit(customChanMap.HasValue);
            if (customChanMap is { } map)
            {
                writer.WriteBits(map, 16);
            }
        }

        writer.WriteBit(false); // mixmdate = 0
        writer.WriteBit(includeInfomdate);
        if (includeInfomdate)
        {
            writer.WriteBits(0, 3); // bsmod
            writer.WriteBit(false); // copyrightb
            writer.WriteBit(true);  // origbs
            switch (acMod)
            {
                case 2:
                    writer.WriteBits(dsurmod, 2);
                    writer.WriteBits(0, 2); // dheadphonmod
                    break;
                case >= 6:
                    writer.WriteBits(dsurexmod, 2);
                    break;
            }

            writer.WriteBit(false); // audprodie
            if (acMod == 0)
            {
                writer.WriteBit(false); // audprodi2e
            }

            if (fscod < 3)
            {
                writer.WriteBit(false); // sourcefscod
            }
        }

        var effectiveNumBlksCod = fscod == 3 ? (byte)3 : numBlksCodOrFscod2;
        if (strmTyp == 0 && effectiveNumBlksCod != 3)
        {
            writer.WriteBit(true); // convsync
        }

        var hasAddbsi = addbsiPayload is { Length: > 0 };
        writer.WriteBit(hasAddbsi); // addbsie
        if (hasAddbsi)
        {
            writer.WriteBits((ulong)(addbsiPayload!.Length - 1), 6);
            writer.WriteBytes(addbsiPayload);
        }

        if (rawBodyAfterBsi is { Length: > 0 })
        {
            writer.WriteBytes(rawBodyAfterBsi);
        }

        return FinalizeFrameWithCrc16(writer.ToArray(), frameSizeBytes);
    }

    internal static byte[] BuildEmdfContainer(
        params (uint PayloadId, bool IncludeDurationAndGroup, byte[] PayloadBytes)[] payloads)
    {
        var body = new BitWriter();
        body.WriteBits(0, 2); // emdf_version = 0
        body.WriteBits(0, 3); // key_id = 0

        foreach (var (payloadId, includeDurAndGroup, payloadBytes) in payloads)
        {
            if (payloadId < 0x1F)
            {
                body.WriteBits(payloadId, 5);
            }
            else
            {
                body.WriteBits(0x1F, 5);
                WriteVariableBits(body, payloadId - 0x1F, 5);
            }

            body.WriteBit(false); // smploffste
            body.WriteBit(includeDurAndGroup); // duratione
            if (includeDurAndGroup)
            {
                WriteVariableBits(body, 1536, 11);
            }

            body.WriteBit(includeDurAndGroup); // groupide
            if (includeDurAndGroup)
            {
                WriteVariableBits(body, 1, 2);
            }

            body.WriteBit(false); // codecdatae
            body.WriteBit(true);  // discard_unknown_payload = 1

            WriteVariableBits(body, (uint)payloadBytes.Length, 8);
            body.WriteBytes(payloadBytes);
        }

        body.WriteBits(0, 5); // emdf_payload_id = 0 (end of payloads)
        body.WriteBits(0, 16); // protection placeholder

        var bodyBytes = body.ToArray();
        var wrapper = new BitWriter();
        wrapper.WriteBits(0x5838, 16);
        wrapper.WriteBits((ulong)bodyBytes.Length, 16);
        wrapper.WriteBytes(bodyBytes);
        return wrapper.ToArray();
    }

    internal static byte[] BuildOamdPayload(
        int totalObjects,
        bool dynObjectOnly,
        bool lfePresentForDynOnly = true,
        ushort? stdBedMask = null,
        bool lfeOnlyBed = false,
        byte? isfIndex = null,
        int? dynamicObjectCount = null)
    {
        var writer = new BitWriter();
        writer.WriteBits(0, 2); // oa_md_version_bits = 0
        if (totalObjects <= 31)
        {
            writer.WriteBits((ulong)(totalObjects - 1), 5);
        }
        else
        {
            writer.WriteBits(0x1F, 5);
            writer.WriteBits((ulong)(totalObjects - 32), 7);
        }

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
                contentDesc |= 0x1UL;
            }

            if (isfIndex.HasValue)
            {
                contentDesc |= 0x2UL;
            }

            if (dynamicObjectCount.HasValue)
            {
                contentDesc |= 0x4UL;
            }

            writer.WriteBits(contentDesc, 4);

            if (lfeOnlyBed)
            {
                writer.WriteBit(false); // b_bed_chan_distribute
                writer.WriteBit(false); // b_multiple_bed_instances_present
                writer.WriteBit(true);  // b_lfe_only
            }
            else if (stdBedMask is { } bedMask)
            {
                writer.WriteBit(false); // b_bed_chan_distribute
                writer.WriteBit(false); // b_multiple_bed_instances_present
                writer.WriteBit(false); // b_lfe_only
                writer.WriteBit(true);  // b_standard_chan_assign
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

    internal static byte[] BuildJocPayload(
        byte dmxConfigIdx,
        byte numObjectsBits,
        int totalBytes,
        byte? firstObjectActiveBandsIdx = null,
        bool truncateToTotalBytes = false)
    {
        var writer = new BitWriter();
        // joc_header() (12 bits)
        writer.WriteBits(dmxConfigIdx, 3);
        writer.WriteBits(numObjectsBits, 6);
        writer.WriteBits(0, 3); // joc_ext_config_idx = 0

        // joc_info() fixed fields (18 bits): joc_clipgain_x_bits (3) + joc_clipgain_y_bits (5) + joc_seq_count_bits (10)
        writer.WriteBits(4, 3); // clipgain = 1.0
        writer.WriteBits(0, 5);
        writer.WriteBits(0, 10);

        var numObjects = Math.Min(16, numObjectsBits + 1);
        for (var obj = 0; obj < numObjects; obj++)
        {
            var isPresent = obj == 0 && firstObjectActiveBandsIdx.HasValue;
            writer.WriteBit(isPresent);
            if (!isPresent)
            {
                continue;
            }

            writer.WriteBits(firstObjectActiveBandsIdx!.Value, 3); // joc_num_bands_idx
            writer.WriteBit(false); // b_joc_sparse = 0 (matrix mode)
            writer.WriteBit(false); // joc_num_quant_idx = 0
            writer.WriteBit(false); // joc_slope_idx = 0 (smooth)
            writer.WriteBit(false); // joc_num_dpoints_bits = 0 (1 data point)
        }

        while (writer.BitLength < totalBytes * 8)
        {
            writer.WriteBit(false);
        }

        var full = writer.ToArray();
        return truncateToTotalBytes && full.Length > totalBytes
            ? full[..totalBytes]
            : full;
    }

    private static byte[] BuildTruncatedOrPaddedJocBytes(byte dmxConfigIdx, byte numObjectsBits, int byteLength)
    {
        if (byteLength == 0)
        {
            return [];
        }

        var full = BuildJocPayload(dmxConfigIdx, numObjectsBits, Math.Max(6, byteLength));
        return full[..byteLength];
    }

    private static void WriteVariableBits(BitWriter writer, uint value, int nBits)
    {
        var radix = 1UL << nBits;
        var remaining = (ulong)value;
        var chunks = new List<uint>();

        while (remaining >= radix)
        {
            chunks.Add((uint)(remaining % radix));
            remaining = remaining / radix - 1UL;
        }

        chunks.Add((uint)remaining);

        for (var i = chunks.Count - 1; i >= 0; i--)
        {
            writer.WriteBits(chunks[i], nBits);
            writer.WriteBit(i > 0);
        }
    }

    private static byte[] FinalizeFrameWithCrc16(byte[] headerAndBody, int frameSizeBytes)
    {
        if (headerAndBody.Length > frameSizeBytes - 2)
        {
            throw new InvalidOperationException("Header/body exceeds target frameSizeBytes minus 2 CRC bytes.");
        }

        var frame = new byte[frameSizeBytes];
        Buffer.BlockCopy(headerAndBody, 0, frame, 0, headerAndBody.Length);

        var crc = TSCodecAC3.ComputeCrc16(frame.AsSpan(2, frameSizeBytes - 4));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frameSizeBytes - 2, 2), crc);
        return frame;
    }
}
