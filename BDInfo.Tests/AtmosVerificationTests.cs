using System.Buffers.Binary;
using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class AtmosVerificationTests
{
    // Fixed major sync bytes and independently calculated CRC. The common prefix
    // and dynamic-only control come from the FFmpeg FATE truehd/atmos.thd header.
    private const string Prefix = "F8726FBA0067804FB7521000000089FA43FC00354B4FE907E901";
    private const string DynamicOnly = "1FC6BC003EA4";

    [Theory]
    [InlineData(DynamicOnly, 11)]         // 12 total, one LFE
    [InlineData("2FC6D3880C8298D0", 2)]   // Dolby 4.4, C + LFE + 10 ISF + 2 dynamic
    [InlineData("2FC6F2887E50679B", 6)]   // assignment 0x03F, 10 bed + 6 dynamic
    [InlineData("2FC6A29480000B82", 10)]  // LFE only + 10 dynamic
    [InlineData("1FC691201384", 0)]       // 10 ISF channels only
    public void ReadDynamicObjectsFromTrueHdMajorSync(string suffix, int expected)
    {
        var stream = ScanTrueHd(BuildAccessUnit(suffix));
        Assert.True(stream.HasExtensions);
        Assert.Equal(expected, stream.AtmosObjectCount);
    }

    [Fact]
    public void FourthSubstreamStartsWithTwoPresenceBitsAnd14BitSync()
    {
        var stream = ScanTrueHd(BuildAccessUnit(DynamicOnly));
        var meta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData);
        Assert.True(meta.Substream3RestartVerified);
    }

    [Fact]
    public void TrueHdIgnoresEac3AsCompanion()
    {
        var stream = ScanTrueHd(AtmosFrame(0), BuildAccessUnit(DynamicOnly));
        Assert.Null(stream.CoreStream);
        Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData).IsBdCompliant);

        // Reverse order (Major Sync PES followed by E-AC-3 PES) must also reject E-AC-3 as core.
        var reverseStream = ScanTrueHd(BuildAccessUnit(DynamicOnly), AtmosFrame(0));
        Assert.Null(reverseStream.CoreStream);
        Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(reverseStream.ExtendedData).IsBdCompliant);
    }

    [Fact]
    public void CoreBetweenTwoMajorSyncsInOneBufferIsFound()
    {
        var au = BuildAccessUnit(DynamicOnly);
        var ac3 = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 27);
        var stream = ScanTrueHd(BitWriter.Concat(au, ac3, au));
        var meta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData);
        Assert.True(meta.HasAc3Core);
        Assert.True(meta.IsBdCompliant);
    }

    [Fact]
    public void SecondIndependentProgramDoesNotChangeStereoProgram()
    {
        var stereo = Ac3CodecRegressionTests.BuildEac3Frame(0, 0, 768, 0, 3, 2, false, 31);
        var stream = ScanDdPlus(stereo, AtmosFrame(1));
        Assert.Equal(2, stream.ChannelCount);
        Assert.False(stream.HasExtensions);
        Assert.Equal(0, stream.AtmosObjectCount);

        // Legacy AC-3 Program 0 followed by E-AC-3 Independent Program 1 (substreamid = 1) must also remain non-Atmos 5.1.
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 31);
        var ac3PlusProg1 = ScanDdPlus(ac3Core, AtmosFrame(1));
        Assert.Equal(5, ac3PlusProg1.ChannelCount);
        Assert.False(ac3PlusProg1.HasExtensions);
        Assert.Equal(0, ac3PlusProg1.AtmosObjectCount);
    }

    [Fact]
    public void DdPlusObjectTotalCannotExceed16()
    {
        // Negative case. OAMD claims 31 elements, addbsi signals 16.
        var frame = AtmosFrame(0, [0x3D, 0x80]);
        var stream = ScanDdPlus(frame, frame);
        Assert.InRange(stream.AtmosObjectCount, 0, 16);
        Assert.Equal(0, stream.AtmosObjectCount);
    }

    [Fact]
    public void DdPlusDynamicOnlyWithLfe()
    {
        var frame = AtmosFrame(0);
        Assert.Equal(15, ScanDdPlus(frame, frame).AtmosObjectCount);
    }

    [Fact]
    public void DdPlusMixedBedMissingOamdAndUnknownOamdVersion_DoNotFallBackToJocElementCount()
    {
        // 1. Valid 5.1 bed (0x00F = 6 elements) + 10 dynamic objects = 16 elements in OAMD, with 15 JOC objects -> reports 10 (not 15!)
        var validOamd10 = Ac3CodecRegressionTests.BuildOamdPayload(
            totalObjects: 16,
            dynObjectOnly: false,
            stdBedMask: 0x000F,
            dynamicObjectCount: 10);
        var validMixedFrame = AtmosFrame(0, validOamd10);
        var validMixedStream = ScanDdPlus(validMixedFrame, validMixedFrame);
        Assert.True(validMixedStream.HasExtensions);
        Assert.Equal(10, validMixedStream.AtmosObjectCount);
        Assert.StartsWith("5.1+10 objects / 48 kHz", validMixedStream.Description);

        // 2. Missing OAMD payload (only JOC Payload 14 with 15 JOC elements) -> HasExtensions = true, AtmosObjectCount = 0
        var jocOnlyFrame = Ac3CodecRegressionTests.BuildEac3Frame(
            strmTyp: 0,
            substreamId: 0,
            frameSizeBytes: 2560,
            fscod: 0,
            numBlksCodOrFscod2: 3,
            acMod: 7,
            lfeOn: true,
            dialNorm: 19,
            addbsiPayload: [1, 16],
            rawBodyAfterBsi: Ac3CodecRegressionTests.BuildEmdfContainer(
                (14U, false, Ac3CodecRegressionTests.BuildJocPayload(0, 14, 32))));
        var jocOnlyStream = ScanDdPlus(jocOnlyFrame, jocOnlyFrame);
        Assert.True(jocOnlyStream.HasExtensions);
        Assert.Equal(0, jocOnlyStream.AtmosObjectCount);

        // 3. Unknown oa_md_version (oa_md_version_bits = 1) -> rejected without JOC fallback (AtmosObjectCount = 0)
        byte[] unknownVerOamd = [0x5F, 0x80]; // version = 1 (01), object_count_bits = 15, dyn_only = 1, lfe = 1
        var unknownVerFrame = AtmosFrame(0, unknownVerOamd);
        var unknownVerStream = ScanDdPlus(unknownVerFrame, unknownVerFrame);
        Assert.True(unknownVerStream.HasExtensions);
        Assert.Equal(0, unknownVerStream.AtmosObjectCount);
    }

    [Fact]
    public void TrueHdValidation_RejectsReservedIsfMismatchedCountsBadParityAndTruncatedAu_AndReassemblesSplitMajorSync()
    {
        var ac3 = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 31);

        // 1. Reserved TrueHD ISF indices (5, 6, 7) and mismatched codedElements must be rejected
        foreach (var reservedIsf in new byte[] { 5, 6, 7 })
        {
            var badIsfPayload = TrueHdCodecRegressionTests.Build16ChChannelMeaningPayload(
                codedElements: 16,
                dynObjectOnly: false,
                isfIndex: reservedIsf,
                dynamicObjectCount: 2);
            var badIsfAu = TrueHdCodecRegressionTests.BuildTrueHdMajorSyncAu(
                rateBits: 0,
                chanAssign6Ch: 0x0F,
                chanAssign8Ch: 0x004F,
                peakDataRate: 2554,
                substreams: 4,
                extendedSubstreamInfo: 3,
                substreamInfo: 0xFC,
                extraChannelMeaningPayload: badIsfPayload,
                includeSubstream3Restart: true);
            var badIsfStream = ScanTrueHd(badIsfAu, ac3);
            Assert.Equal(0, badIsfStream.AtmosObjectCount);
            Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(badIsfStream.ExtendedData).IsBdCompliant);
        }

        // Mismatched element total (10 bed + 4 dynamic = 14 != declared 16)
        var mismatchPayload = TrueHdCodecRegressionTests.Build16ChChannelMeaningPayload(
            codedElements: 16,
            dynObjectOnly: false,
            stdBedMask: 0x003F,
            dynamicObjectCount: 4);
        var mismatchAu = TrueHdCodecRegressionTests.BuildTrueHdMajorSyncAu(
            rateBits: 0,
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0x004F,
            peakDataRate: 2554,
            substreams: 4,
            extendedSubstreamInfo: 3,
            substreamInfo: 0xFC,
            extraChannelMeaningPayload: mismatchPayload,
            includeSubstream3Restart: true);
        var mismatchStream = ScanTrueHd(mismatchAu, ac3);
        Assert.Equal(0, mismatchStream.AtmosObjectCount);
        Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(mismatchStream.ExtendedData).IsBdCompliant);

        // 2. Bad AU parity nibble -> IsBdCompliant must be false even with valid AC-3 core
        var badParityAu = BuildAccessUnit(DynamicOnly);
        badParityAu[0] ^= 0x10; // Flip AU header check nibble
        var badParityStream = ScanTrueHd(badParityAu, ac3);
        Assert.Equal(11, badParityStream.AtmosObjectCount);
        Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(badParityStream.ExtendedData).IsBdCompliant);

        // 3. Truncated AU (good major sync CRC, but AU truncated before declared access_unit_length) -> IsBdCompliant must be false
        var truncatedAu = BuildAccessUnit(DynamicOnly)[..64];
        var truncatedStream = ScanTrueHd(truncatedAu, ac3);
        Assert.Equal(11, truncatedStream.AtmosObjectCount);
        Assert.False(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(truncatedStream.ExtendedData).IsBdCompliant);

        // 4. First Major Sync AU split across two PES packets + AC-3 core -> reassembles cleanly and reports IsBdCompliant = true
        var fullAu = BuildAccessUnit(DynamicOnly);
        var splitPart1 = fullAu[..18]; // Split right inside major_sync_info!
        var splitPart2 = BitWriter.Concat(fullAu[18..], ac3);
        var splitStream = ScanTrueHd(splitPart1, splitPart2);
        Assert.Equal(11, splitStream.AtmosObjectCount);
        var splitMeta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(splitStream.ExtendedData);
        Assert.True(splitMeta.HasAc3Core);
        Assert.True(splitMeta.Substream3RestartVerified);
        Assert.True(splitMeta.IsBdCompliant);
    }

    [Fact]
    public void TrueHdBitDepth_ExtractsExactPrecisionFromCrcVerifiedSubstreamRestartAndDecodingHeaders()
    {
        // 1. FFmpeg-style 16-bit 2.0 @ 48 kHz with high peak_data_rate = 3199 (peak = 9,597,000 bps -> heuristic would misreport 24-bit!)
        var tone16Au = BuildEncodedAccessUnitWithRestartBlock(
            rateBits: 0,          // 48 kHz
            chanAssign6Ch: 0,
            chanAssign8Ch: 0,     // 2.0 stereo
            peakDataRate: 3199,   // 9,597,000 bps
            maxChannel: 1,
            quantStepSize: 8);    // 24 - 8 = 16-bit
        var tone16Stream = ScanTrueHd(tone16Au);
        Assert.Equal(2, tone16Stream.ChannelCount);
        Assert.Equal(16, tone16Stream.BitDepth);

        // 2. FFmpeg-style 24-bit 5.1 @ 192 kHz low-amplitude signal with peak_data_rate = 799 (peak = 9,588,000 bps -> heuristic misreported 16-bit!)
        var lowAmp192Au = BuildEncodedAccessUnitWithRestartBlock(
            rateBits: 2,          // 192 kHz
            chanAssign6Ch: 0x0F,  // 5.1
            chanAssign8Ch: 0,
            peakDataRate: 799,    // 9,588,000 bps (8.32 bits/ch/sample peak heuristic!)
            maxChannel: 5,
            quantStepSize: 0);    // 24 - 0 = 24-bit precision in decoded samples
        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 31);
        var lowAmp192Stream = ScanTrueHd(lowAmp192Au, ac3Core);
        Assert.Equal(192_000, lowAmp192Stream.SampleRate);
        Assert.Equal(5, lowAmp192Stream.ChannelCount);
        Assert.Equal(1, lowAmp192Stream.LFE);
        Assert.Equal(24, lowAmp192Stream.BitDepth);
        Assert.True(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(lowAmp192Stream.ExtendedData).IsBdCompliant);

        // 3. 20-bit stream (quant_step_size = 4 -> 24 - 4 = 20-bit)
        var thd20Au = BuildEncodedAccessUnitWithRestartBlock(
            rateBits: 1,          // 96 kHz
            chanAssign6Ch: 0x0F,
            chanAssign8Ch: 0,
            peakDataRate: 1599,
            maxChannel: 5,
            quantStepSize: 4);
        var thd20Stream = ScanTrueHd(thd20Au);
        Assert.Equal(20, thd20Stream.BitDepth);

        // 4. FFmpeg stereo 16-bit fractional rematrixing (output_shift = [7, 7], quant_step_size = [1, 0], matrix_out_ch = 1, frac_bits = 14)
        var stereoTone16Au = BuildEncodedAccessUnitWithRestartBlock(
            rateBits: 0,
            chanAssign6Ch: 0,
            chanAssign8Ch: 0,
            peakDataRate: 3199,
            maxChannel: 1,
            quantStepSize: 0,
            includeFractionalStereoMatrix: true,
            perChannelOutputShift: [7, 7],
            perChannelQuantStep: [1, 0]);
        var stereoTone16Stream = ScanTrueHd(stereoTone16Au);
        Assert.Equal(16, stereoTone16Stream.BitDepth);

        // 5. TrueHD+Atmos clamps 17..20 effective bits (Dolby encoder legacy bed LSB truncation) to 24-bit, while 16-bit stays 16-bit.
        var atmos20BedAu = BuildAtmosAccessUnitWithQuantStep(quantStepSize: 4); // 20 effective bits in legacy beds -> 24-bit Atmos
        var atmos20BedStream = ScanTrueHd(atmos20BedAu, ac3Core);
        Assert.True(atmos20BedStream.HasExtensions);
        Assert.Equal(24, atmos20BedStream.BitDepth);
        Assert.True(Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(atmos20BedStream.ExtendedData).IsBdCompliant);

        var atmos16BedAu = BuildAtmosAccessUnitWithQuantStep(quantStepSize: 8); // 16 effective bits across all beds -> 16-bit Atmos
        var atmos16BedStream = ScanTrueHd(atmos16BedAu, ac3Core);
        Assert.True(atmos16BedStream.HasExtensions);
        Assert.Equal(16, atmos16BedStream.BitDepth);
    }

    // TrueHD major syncs with fixed CRC.
    [Theory]
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9012FC6F390A0009773")] // ISF 0
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9012FC6F3138000A184")] // ISF 1
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9011FC6A228208C")] // content description 4
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E90083FF")] // 16ch without channel meaning
    [InlineData("F8726FBA0067804FB7521000000089FA439400354B4FE907E9012FC6F2887E503B40")] // extended 3 with info 0x94
    public void ReservedOrInconsistentLayoutCannotEstablishCompliance(string hex)
    {
        Assert.False(ParseMajor(hex).IsBdCompliant);
    }

    [Theory]
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9012FC6F2887E50679B")]
    [InlineData("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9012FC6F2A87E50623B")]
    public void IgnoreReservedBitAfterChanDistribute(string hex)
    {
        Assert.Equal(6, ParseMajor(hex).AtmosDynamicObjectCount);
    }

    [Fact]
    public void TrueHdZeroDialnormMeansMinus31()
    {
        Assert.Equal(-31, ParseMajor("F8726FBA0067804FB7521000000089FA43FC00354B4FE907E9011046BC008309").AtmosDialogueLevel);
    }

    [Fact]
    public void Reject17BitAssignmentInTrueHd()
    {
        // Reserved zero where Dolby section 3.3.5 requires one, then E-AC-3's 17-bit mask.
        var major = Convert.FromHexString(Prefix + "3FC6F28000FD2000" + "0000");
        var crc = TSCodecTrueHD.ComputeMajorSyncCrc16(major.AsSpan(0, major.Length - 2));
        BinaryPrimitives.WriteUInt16BigEndian(major.AsSpan(major.Length - 2), crc);

        var ac3Core = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 27);
        var stream = ScanTrueHd(ac3Core, WrapMajorInValidAtmosAu(major));
        var meta = Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData);
        Assert.False(meta.IsBdCompliant);
        Assert.Equal(0, meta.AtmosDynamicObjectCount);
    }

    [Theory]
    [InlineData("1E5103D200")]     // 5.1 bed plus 10 dynamic
    [InlineData("1ED103D2200000")] // Same layout plus a four-bit size and two reserved bytes
    public void Eac3OamdWithOptionalReservedData(string hex)
    {
        var body = Ac3CodecRegressionTests.BuildEmdfContainer(
            (11U, false, Convert.FromHexString(hex)),
            (14U, false, Ac3CodecRegressionTests.BuildJocPayload(0, 14, 32)));
        var frame = Ac3CodecRegressionTests.BuildEac3Frame(
            0, 0, 2560, 0, 3, 7, true, 31, addbsiPayload: [1, 16], rawBodyAfterBsi: body);
        var stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        TSCodecAC3.Scan(stream, TestBufferHelper.CreateReadBuffer(frame), ref tag);
        TSCodecAC3.CompleteStreamAtEof(stream);
        Assert.True(stream.HasExtensions);
        Assert.Equal(10, stream.AtmosObjectCount);
    }

    [Fact]
    public void Eac3OamdTotalObjectsMustEqualAddbsiComplexityIndexWhenPresent()
    {
        // OAMD declares 12 total objects (5.1 bed [6] + 6 dynamic = 12), while addbsi complexity_index_type_a declares 16.
        var mismatchedOamd = Ac3CodecRegressionTests.BuildOamdPayload(
            totalObjects: 12,
            dynObjectOnly: false,
            stdBedMask: 0x000F,
            dynamicObjectCount: 6);
        var body = Ac3CodecRegressionTests.BuildEmdfContainer(
            (11U, false, mismatchedOamd),
            (14U, false, Ac3CodecRegressionTests.BuildJocPayload(0, 11, 32)));
        var frame = Ac3CodecRegressionTests.BuildEac3Frame(
            0, 0, 2560, 0, 3, 7, true, 31, addbsiPayload: [1, 16], rawBodyAfterBsi: body);

        var stream = ScanDdPlus(frame, frame);
        Assert.True(stream.HasExtensions);
        Assert.Equal(0, stream.AtmosObjectCount);
    }

    // ETSI TS 103 420 section 8.2 Table 56. Both payloads need the same group ID.
    // The extension flag may still identify Atmos if the object count is unknown.
    [Theory]
    [InlineData(0, 0, 15)]
    [InlineData(1, 1, 15)]
    [InlineData(1, 0, 0)]
    public void Eac3DoesNotPairUnrelatedEmdfPayloads(int oamdGroup, int jocGroup, int expected)
    {
        var body = new BitWriter();
        body.WriteBits(0, 5);
        Payload(11, oamdGroup, [0x1F, 0x80]);
        Payload(14, jocGroup, Ac3CodecRegressionTests.BuildJocPayload(1, 14, 32));
        body.WriteBits(0, 21);
        var bodyBytes = body.ToArray();
        var wrapper = new BitWriter();
        wrapper.WriteBits(0x5838, 16);
        wrapper.WriteBits((uint)bodyBytes.Length, 16);
        wrapper.WriteBytes(bodyBytes);
        var frame = Ac3CodecRegressionTests.BuildEac3Frame(
            0, 0, 2560, 0, 3, 7, true, 31, addbsiPayload: [1, 16], rawBodyAfterBsi: wrapper.ToArray());
        var stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        TSCodecAC3.Scan(stream, TestBufferHelper.CreateReadBuffer(frame), ref tag);
        TSCodecAC3.CompleteStreamAtEof(stream);
        Assert.True(stream.HasExtensions);
        Assert.Equal(expected, stream.AtmosObjectCount);
        return;

        void Payload(uint id, int group, byte[] bytes)
        {
            body.WriteBits(id, 5);
            body.WriteBits(1, 3); // no offset, no duration, group ID present
            body.WriteBits((uint)group, 2);
            body.WriteBit(false);
            body.WriteBit(true);
            body.WriteBits(0, 8); // codec data
            body.WriteBit(false); // discard_unknown_payload
            body.WriteBit(true);  // frame aligned
            body.WriteBits(0, 9);
            body.WriteBits((uint)bytes.Length, 8);
            body.WriteBit(false);
            body.WriteBytes(bytes);
        }
    }

    private static byte[] AtmosFrame(byte id, byte[]? oamd = null) =>
        Ac3CodecRegressionTests.BuildEac3Frame(0, id, 2560, 0, 3, 7, true, 19,
            addbsiPayload: [1, 16],
            rawBodyAfterBsi: Ac3CodecRegressionTests.BuildEmdfContainer(
                (11U, false, oamd ?? [0x1F, 0x80]),
                (14U, false, Ac3CodecRegressionTests.BuildJocPayload(0, 14, 32))));

    private static TSAudioStream ScanDdPlus(byte[] first, byte[] second)
    {
        string? tag = null;
        var stream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        TSCodecAC3.Scan(stream, TestBufferHelper.CreateReadBuffer(BitWriter.Concat(first, second)), ref tag);
        TSCodecAC3.CompleteStreamAtEof(stream);
        Assert.True(stream.IsInitialized);
        return stream;
    }

    private static TSAudioStream ScanTrueHd(params byte[][] packets)
    {
        string? tag = null;
        var stream = new TSAudioStream { StreamType = TSStreamType.AC3_TRUE_HD_AUDIO };
        foreach (var packet in packets)
        {
            TSCodecTrueHD.Scan(stream, TestBufferHelper.CreateReadBuffer(packet), ref tag);
        }

        TSCodecTrueHD.CompleteStreamAtEof(stream);
        Assert.True(stream.IsInitialized);
        return stream;
    }

    private static TSCodecTrueHD.TrueHdMetadata ParseMajor(string hex)
    {
        var ac3 = Ac3CodecRegressionTests.BuildAc3Frame(8, 0, 36, 7, true, 27);
        var stream = ScanTrueHd(ac3, WrapMajorInValidAtmosAu(Convert.FromHexString(hex)));
        return Assert.IsType<TSCodecTrueHD.TrueHdMetadata>(stream.ExtendedData);
    }

    private static byte[] BuildAccessUnit(string suffix) =>
        WrapMajorInValidAtmosAu(Convert.FromHexString(Prefix + suffix));

    internal static byte[] WrapMajorInValidAtmosAu(byte[] major)
    {
        // Four synthetic segments of 16 words each, with CRC-8 valid restart headers.
        byte[] directory = [0, 16, 0, 32, 0, 48, 0, 64];
        var payload = new byte[128];
        TrueHdCodecRegressionTests.WriteValidMinimalSubstreamRestart(payload.AsSpan(0, 32), 0xF1EA);
        TrueHdCodecRegressionTests.WriteValidMinimalSubstreamRestart(payload.AsSpan(32, 32), 0xF1EB);
        TrueHdCodecRegressionTests.WriteValidMinimalSubstreamRestart(payload.AsSpan(64, 32), 0xF1EB);
        TrueHdCodecRegressionTests.WriteValidMinimalSubstreamRestart(payload.AsSpan(96, 32), 0xF1EC);
        var words = (byte)((4 + major.Length + directory.Length + payload.Length) / 2);
        byte[] header = [0, words, 0x44, 0x67];
        var parity = ComputeHeaderAndDirectoryParity(header, directory);
        header[0] = (byte)(parity << 4);
        return BitWriter.Concat(header, major, directory, payload);
    }

    private static byte[] BuildAtmosAccessUnitWithQuantStep(byte quantStepSize)
    {
        var major = Convert.FromHexString(Prefix + DynamicOnly);
        byte[] directory = [0, 16, 0, 32, 0, 48, 0, 64];
        var payload = new byte[128];

        for (var s = 0; s < 3; s++)
        {
            var subWriter = new BitWriter();
            subWriter.WriteBit(true);
            subWriter.WriteBit(true);
            subWriter.WriteBits(s == 0 ? 0x31EAUL : 0x31EBUL, 14);
            subWriter.WriteBits(0, 16); // output_timestamp
            subWriter.WriteBits(0, 4);  // min_channel = 0
            subWriter.WriteBits(1, 4);  // max_channel = 1
            subWriter.WriteBits(1, 4);  // max_matrix_channel = 1
            subWriter.WriteBits(0, 4);  // noise_shift
            subWriter.WriteBits(0x12345, 23);
            subWriter.WriteBits(0, 19);
            subWriter.WriteBit(false);
            subWriter.WriteBits(0, 8);
            subWriter.WriteBits(0, 16);
            subWriter.WriteBits(0, 6);
            subWriter.WriteBits(1, 6);

            var restartBitSize = subWriter.BitLength - 2;
            var restartCrc = TSCodecTrueHD.ComputeRestartHeaderChecksum(subWriter.ToArray(), restartBitSize);
            subWriter.WriteBits(restartCrc, 8);

            subWriter.WriteBit(false); // PARAM_PRESENCE unchanged (0xFF)
            subWriter.WriteBit(false); // PARAM_BLOCKSIZE unchanged
            subWriter.WriteBit(false); // PARAM_MATRIX unchanged
            subWriter.WriteBit(false); // PARAM_OUTSHIFT unchanged
            subWriter.WriteBit(true);  // PARAM_QUANTSTEP present
            subWriter.WriteBits(quantStepSize, 4);
            subWriter.WriteBits(quantStepSize, 4);

            while (subWriter.BitLength < 32 * 8)
            {
                subWriter.WriteBit(false);
            }

            subWriter.ToArray().CopyTo(payload, s * 32);
        }

        TrueHdCodecRegressionTests.WriteValidMinimalSubstreamRestart(payload.AsSpan(96, 32), 0xF1EC);

        var words = (byte)((4 + major.Length + directory.Length + payload.Length) / 2);
        byte[] header = [0, words, 0x44, 0x67];
        var parity = ComputeHeaderAndDirectoryParity(header, directory);
        header[0] = (byte)(parity << 4);
        return BitWriter.Concat(header, major, directory, payload);
    }

    private static byte[] BuildEncodedAccessUnitWithRestartBlock(
        byte rateBits,
        byte chanAssign6Ch,
        ushort chanAssign8Ch,
        ushort peakDataRate,
        byte maxChannel,
        byte quantStepSize,
        bool includeFractionalStereoMatrix = false,
        byte[]? perChannelOutputShift = null,
        byte[]? perChannelQuantStep = null)
    {
        var majorWriter = new BitWriter();
        majorWriter.WriteBits(0xF872_6FBAUL, 32);
        majorWriter.WriteBits(rateBits, 4);
        majorWriter.WriteBits(0, 4);
        majorWriter.WriteBits(0, 2);
        majorWriter.WriteBits(0, 2);
        majorWriter.WriteBits(chanAssign6Ch, 5);
        majorWriter.WriteBits(0, 2);
        majorWriter.WriteBits(chanAssign8Ch, 13);
        majorWriter.WriteBits(0xB752, 16);
        majorWriter.WriteBits(0x1000, 16);
        majorWriter.WriteBits(0x0000, 16);
        majorWriter.WriteBit(true);
        majorWriter.WriteBits(peakDataRate, 15);
        majorWriter.WriteBits(1, 4); // 1 substream
        majorWriter.WriteBits(0, 4);
        majorWriter.WriteBits(0x14, 8); // Table 16: 1 substream non-Atmos requires 0x14
        majorWriter.WriteBits(0, 64); // channel_meaning (63) + extra_channel_meaning_present (1 = false)
        var majorNoCrc = majorWriter.ToArray();
        majorWriter.WriteBits(TSCodecTrueHD.ComputeMajorSyncCrc16(majorNoCrc), 16);
        var majorBytes = majorWriter.ToArray();

        // Build CRC-8 verified TrueHD 0x31EA restart header + first block decoding_params.
        var subWriter = new BitWriter();
        subWriter.WriteBit(true);  // block_header_present
        subWriter.WriteBit(true);  // restart_header_present
        subWriter.WriteBits(0x31EA, 14); // 13-bit sync + noise_type = 0
        subWriter.WriteBits(0, 16);      // output_timestamp
        subWriter.WriteBits(0, 4);       // min_channel = 0
        subWriter.WriteBits(maxChannel, 4);
        subWriter.WriteBits(maxChannel, 4); // max_matrix_channel = maxChannel
        subWriter.WriteBits(0, 4);          // noise_shift
        subWriter.WriteBits(0x12345, 23);   // noisegen_seed
        subWriter.WriteBits(0, 19);         // max_shift / max_lsbs / max_bits
        subWriter.WriteBit(false);          // data_check_present
        subWriter.WriteBits(0, 8);          // lossless_check
        subWriter.WriteBits(0, 16);         // reserved
        for (byte ch = 0; ch <= maxChannel; ch++)
        {
            subWriter.WriteBits(ch, 6);     // ch_assign
        }

        var restartBitSize = subWriter.BitLength - 2;
        var tempRestartBytes = subWriter.ToArray();
        var restartCrc = TSCodecTrueHD.ComputeRestartHeaderChecksum(tempRestartBytes, restartBitSize);
        subWriter.WriteBits(restartCrc, 8);

        // read_decoding_params() starts immediately after the 8-bit restart checksum with PARAM_PRESENCE.
        subWriter.WriteBit(false); // keep default param_presence_flags = 0xFF
        subWriter.WriteBit(false); // PARAM_BLOCKSIZE unchanged

        if (includeFractionalStereoMatrix)
        {
            subWriter.WriteBit(true);    // PARAM_MATRIX present
            subWriter.WriteBits(1, 4);   // num_primitive_matrices = 1
            subWriter.WriteBits(1, 4);   // matrix_out_ch = 1
            subWriter.WriteBits(14, 4);  // frac_bits = 14
            subWriter.WriteBit(false);   // lsb_bypass = 0
            for (var ch = 0; ch <= maxChannel + 2; ch++)
            {
                subWriter.WriteBit(false); // coeff_present = 0
            }
        }
        else
        {
            subWriter.WriteBit(false); // PARAM_MATRIX unchanged
        }

        if (perChannelOutputShift is { Length: > 0 })
        {
            subWriter.WriteBit(true); // PARAM_OUTSHIFT present
            for (byte ch = 0; ch <= maxChannel; ch++)
            {
                subWriter.WriteBits(perChannelOutputShift[ch], 4);
            }
        }
        else
        {
            subWriter.WriteBit(false); // PARAM_OUTSHIFT unchanged
        }

        subWriter.WriteBit(true); // PARAM_QUANTSTEP present
        for (byte ch = 0; ch <= maxChannel; ch++)
        {
            var qStep = perChannelQuantStep is { Length: > 0 } ? perChannelQuantStep[ch] : quantStepSize;
            subWriter.WriteBits(qStep, 4);
        }

        while (subWriter.BitLength < 32 * 8)
        {
            subWriter.WriteBit(false);
        }

        var payload = subWriter.ToArray();
        byte[] directory = [0, (byte)(payload.Length / 2)];
        var totalWords = (ushort)((4 + majorBytes.Length + directory.Length + payload.Length) / 2);
        byte[] header = [0, (byte)totalWords, 0x12, 0x34];
        var parity = ComputeHeaderAndDirectoryParity(header, directory);
        header[0] = (byte)((parity << 4) | ((totalWords >> 8) & 0x0F));
        return BitWriter.Concat(header, majorBytes, directory, payload);
    }

    private static int ComputeHeaderAndDirectoryParity(ReadOnlySpan<byte> header, ReadOnlySpan<byte> directory)
    {
        var parity = 15;
        foreach (var value in header)
        {
            parity ^= (value >> 4) ^ (value & 15);
        }

        foreach (var value in directory)
        {
            parity ^= (value >> 4) ^ (value & 15);
        }

        return parity;
    }
}
