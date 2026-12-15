using System.Buffers.Binary;
using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;
using static BDInfo.Tests.DtsCodecRegressionTests;
using static BDInfoLib.BDROM.TSCodecDTSHD.DtsExtensionMask;

namespace BDInfo.Tests;

public sealed class DtsBoundaryVerificationTests
{
    private const ushort Pid = 0x1100;
    private const TSStreamType Ma = TSStreamType.DTS_HD_MASTER_AUDIO;

    private static byte[] Xll(bool objects, out int metadataOffset, int objectCount = 7)
    {
        byte[] presentation = objects ? BuildPrivateMetadataBlockWithObjectCount(objectCount) : [];
        var tail = BitWriter.Concat(presentation, new byte[objects ? 2 : 0], BuildStandardXllXFourHeightExtension());
        return BuildXllFrame(12, 24, 8, XllMask7Point1, new byte[64], tail, out metadataOffset);
    }

    private static byte[] Exss(
        byte[] data,
        int meta = -1,
        int delay = 0,
        int nextSync = 0,
        bool includeStatic = true,
        uint spkrMask = 0x084B) =>
        BuildExssFrame(12, 24, 8, spkrMask, CssCore | ExssXll, data,
            staticFieldsPresent: includeStatic,
            xllSyncPresent: true, xllDelayFrames: delay, xllSyncOffset: nextSync,
            privateXllMetadataOffset: meta, privateXllMetadataElemSize: 2);

    private static TSAudioStream Scan(TSStreamType type, bool full, params byte[][] exssPackets)
    {
        var m = new M2tsBuilder();
        m.AddPatPacket();
        m.AddPmtPacket((Pid, type, null));
        ulong pts = 90_000;
        m.AddPcrPacket(pts);
        foreach (var packet in exssPackets)
        {
            m.AddAudioPes(Pid, BuildDtsCoreFrame(frameSizeBytes: 2012), pts);
            m.AddAudioPes(Pid, packet, pts);
            pts += 960;
        }
        m.AddPcrPacket(pts);
        var file = new TSStreamFile(new MemoryFileInfo("00001.M2TS", m.ToArray()));
        var playlist = M2tsBuilder.CreatePlaylistForStreams((Pid, type));
        file.Scan([playlist], full);
        return Assert.IsType<TSAudioStream>(playlist.Streams[Pid]);
    }

    private static TSAudioStream ScanM2ts(bool full, params byte[][] exssPackets) =>
        Scan(Ma, full, exssPackets);

    // Replace a field with zero bits, preserving the descriptor size by adjusting zero padding.
    private static void ReplaceHeaderField(byte[] packet, int at, int remove, int insert)
    {
        var headerBytes = (((packet[5] & 31) << 3) | (packet[6] >> 5)) + 1;
        var body = packet.AsSpan(0, headerBytes - 2);
        var original = body.ToArray();
        var writer = new BitWriter();
        for (int bit = 0; bit < body.Length * 8; bit++)
        {
            var src = bit < at ? bit : bit - insert + remove;
            bool zero = (bit >= at && bit < at + insert) || src >= body.Length * 8;
            writer.WriteBit(!zero && (original[src / 8] & (0x80 >> (src & 7))) != 0);
        }
        writer.ToArray().CopyTo(body);
        var crc = TSCodecDTS.ComputeCrc16Ccitt(body[5..]);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(headerBytes - 2), crc);
        Assert.True(TSCodecDTS.VerifyCrc16Ccitt(packet.AsSpan(5, headerBytes - 5)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ObjectCountSurvivesPacketOrder(bool objectFrameFirst, bool full)
    {
        var withObjects = Exss(Xll(true, out var offset), offset);
        var layoutOnly = Exss(Xll(false, out _));
        var s = objectFrameFirst
            ? ScanM2ts(full, withObjects, layoutOnly)
            : ScanM2ts(full, layoutOnly, withObjects);
        Assert.StartsWith("7.1.4+7 objects", s.Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PbrPreservesPrivateNavigationFromFirstPacket(bool full)
    {
        var frame = Xll(true, out var offset);
        var cut = offset + 8;
        var first = Exss(frame[..cut], offset, delay: 1);
        var second = Exss(BitWriter.Concat(frame[cut..], Xll(false, out _)), nextSync: frame.Length - cut);
        var s = ScanM2ts(full, first, second);
        Assert.StartsWith("7.1.4+7 objects", s.Description);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CountWhenNavigationPointsIntoContinuation(bool full, bool splitBeforeMetadata)
    {
        var frame = Xll(true, out var offset);
        var cut = splitBeforeMetadata ? offset - 8 : offset + 8;
        var first = Exss(frame[..cut], splitBeforeMetadata ? -1 : offset, delay: 1, spkrMask: 0x004F);
        var second = Exss(BitWriter.Concat(frame[cut..], Xll(false, out _)),
            splitBeforeMetadata ? offset - cut : -1, nextSync: frame.Length - cut, spkrMask: 0x004F);
        var stream = Scan(Ma, full, first, second);
        Assert.StartsWith("7.1.4+7 objects", stream.Description);
    }

    [Theory]
    [InlineData(true, 8)]
    [InlineData(false, 8)]
    [InlineData(true, 0)] // Exact metadata start boundary (offset - 0 == offset)
    public void CountWhenNavigationPointsIntoContinuationAtCommonHeaderOrExactMetadataStart(bool full, int fixedCut)
    {
        var frame = Xll(true, out var offset);
        var cut = fixedCut > 0 ? fixedCut : offset;
        var first = Exss(frame[..cut], -1, delay: 1, spkrMask: 0x004F);
        var second = Exss(BitWriter.Concat(frame[cut..], Xll(false, out _)),
            offset - cut, nextSync: frame.Length - cut, spkrMask: 0x004F);
        var stream = Scan(Ma, full, first, second);
        Assert.StartsWith("7.1.4+7 objects", stream.Description);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public void PbrSplitThroughCommonHeader(int cut)
    {
        var frame = Xll(false, out _);
        var first = Exss(frame[..cut], delay: 1);
        var second = Exss(BitWriter.Concat(frame[cut..], frame), nextSync: frame.Length - cut);
        var s = ScanM2ts(true, first, second);
        Assert.StartsWith("7.1.4", s.Description);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    public void CountWithInheritedSpeakerMask(bool full, bool omitStatic, bool retainMaskNavBits)
    {
        var first = Exss(Xll(false, out _), spkrMask: 0x004F);
        var second = Exss(Xll(true, out var offset), offset, includeStatic: !omitStatic, spkrMask: 0x004F);
        if (omitStatic && retainMaskNavBits)
        {
            // The first asset enabled the speaker mask. As in MediaInfo's DtsX_AssetHeader,
            // retain its two private navigation bits in the next frame.
            const int nav = 68 + 16 + 12 + 16 + 16 + 1 + 4 + 5 + 4 + 16 + 6;
            ReplaceHeaderField(second, nav, 0, 2);
        }
        var stream = Scan(Ma, full, first, second);
        Assert.StartsWith("7.1.4+7 objects", stream.Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoverLfeFromVerifiedXllMask(bool omitExssMask)
    {
        var packet = Exss(Xll(false, out _), spkrMask: 0x004F);
        if (omitExssMask)
        {
            // bSpkrMaskEnabled, 2-bit mask size and 16-bit mask become a single zero flag.
            const int maskFlag = 90 + 16 + 12 + 3 + 5 + 4 + 8 + 1 + 2;
            ReplaceHeaderField(packet, maskFlag, 19, 1);
        }
        var stream = Scan(Ma, true, packet);
        var metadata = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream.ExtendedData);
        Assert.Equal(0x004FU, metadata.SpeakerActivityMask);
        Assert.StartsWith("7.1.4", stream.Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IgnoreFalseXchSyncInsideX96Core(bool pseudoSync)
    {
        var frame = BuildDtsCoreFrame(frameSizeBytes: 2012, extAudioPresent: true,
            extAudioId: 2, extensionPayload: BuildCoreX96Extension(128));
        if (pseudoSync)
        {
            // ETSI TS 102 114 section 6.3.1. Neither 127 nor 128 equals the 1500 bytes remaining.
            BuildCoreXChExtension(128).AsSpan(0, 6).CopyTo(frame.AsSpan(512));
        }
        var stream = new TSAudioStream { StreamType = TSStreamType.DTS_AUDIO, PID = Pid };
        string? tag = null;
        TSCodecDTS.Scan(stream, TestBufferHelper.CreateReadBuffer(frame), 0, ref tag);
        Assert.Equal(96_000, stream.SampleRate);
        Assert.Equal("5.1", stream.ChannelDescription);
    }

    [Fact]
    public void HraWithCorruptXxchHeaderCrcFailsCompliance()
    {
        // XXCH header with its final CRC bit inverted.
        byte[] component = new byte[688];
        Convert.FromHexString("47004A032AA029EC4E51E2").CopyTo(component, 0);
        Assert.True(TSCodecDTS.VerifyCrc16Ccitt(component.AsSpan(4, 7)));
        component[10] ^= 1;
        Assert.False(TSCodecDTS.VerifyCrc16Ccitt(component.AsSpan(4, 7)));
        var ext = BuildExssFrame(12, 24, 8, 0x084B, CssCore | ExssXxch, component);
        var s = new TSAudioStream { PID = Pid, StreamType = TSStreamType.DTS_HD_AUDIO };
        string? tag = null;
        TSCodecDTSHD.Scan(s, TestBufferHelper.CreateReadBuffer(
            BitWriter.Concat(BuildDtsCoreFrame(frameSizeBytes: 2012), ext)), 0, ref tag);
        Assert.False(s.ExtendedData is TSCodecDTSHD.DtsHdMetadata { IsBdCompliant: true });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void FullScanIncludesLaterXxchHeaderErrors(bool badFirst, bool badSecond)
    {
        static byte[] Hra(bool corrupt)
        {
            var xxch = new byte[688];
            Convert.FromHexString("47004A032AA029EC4E51E2").CopyTo(xxch, 0);
            if (corrupt) xxch[10] ^= 1;
            Assert.Equal(!corrupt, TSCodecDTS.VerifyCrc16Ccitt(xxch.AsSpan(4, 7)));
            return BuildExssFrame(12, 24, 8, 0x084B, CssCore | ExssXxch, xxch);
        }
        var stream = Scan(TSStreamType.DTS_HD_AUDIO, true, Hra(badFirst), Hra(badSecond));
        var metadata = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream.ExtendedData);
        Assert.Equal(!badFirst && !badSecond, metadata.IsBdCompliant);
    }

    [Theory]
    [InlineData(5)] // 2/2
    [InlineData(6)] // 3/1
    public void FourOutputDownmixKeepsChannelMask(int downmixCode)
    {
        // ETSI TS 102 114 table 8-8. Both types have four output channels.
        // Retain the common header and NAVI from the existing single-set test writer.
        var original = BuildXllFrame(12, 24, 8, XllMask7Point1, new byte[64], []);
        var reader = new DtsBitReader(original);
        var writer = new BitWriter();
        for (int i = 0; i < 112; i++)
        {
            if (i == 49)
            {
                writer.WriteBits((ulong)(original.Length + 36 - 1), 16);
                reader.TrySkipBits(16);
                i += 15;
                continue;
            }
            reader.TryReadBool(out var bit);
            writer.WriteBit(bit);
        }

        static byte[] WithCrc(byte[] body, int start)
        {
            var crc = TSCodecDTS.ComputeCrc16Ccitt(body.AsSpan(start));
            return [..body, (byte)(crc >> 8), (byte)crc];
        }

        var common = WithCrc(writer.ToArray(), 4);
        var set = new BitWriter();
        set.WriteBits(47, 10); // 48-byte header
        set.WriteBits(7, 4);
        set.WriteBits(0, 8);
        set.WriteBits(23, 5);
        set.WriteBits(23, 5);
        set.WriteBits(12, 4);
        set.WriteBits(0, 4);
        set.WriteBit(true);
        set.WriteBit(true);
        set.WriteBit(false);
        set.WriteBits((ulong)downmixCode, 3);
        set.WriteBit(false);
        for (int i = 0; i < 4 * 8; i++) set.WriteBits(0, 9);
        set.WriteBit(true);
        set.WriteBits(XllMask7Point1, 16);
        while (set.BitLength < 46 * 8) set.WriteBit(false);
        var xll = BitWriter.Concat(common, WithCrc(set.ToArray(), 0), original[28..]);
        var exss = BuildExssFrame(12, 24, 8, 0x4F, CssCore | ExssXll, xll, staticFieldsPresent: false);
        var s = ScanM2ts(true, exss);
        Assert.Equal("7.1", s.ChannelDescription);
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(28, true)]
    [InlineData(64, true)]
    [InlineData(64, false)]
    public void OmittedMaskAndPbr(int cut, bool omitNextStatic)
    {
        var frame = Xll(true, out var offset);
        var first = Exss(frame[..cut], delay: 1, spkrMask: 0x004F);
        // Replace the ExSS mask flag, its width code and the 16-bit mask with a single zero.
        const int maskFlag = 90 + 16 + 12 + 3 + 5 + 4 + 8 + 1 + 2;
        ReplaceHeaderField(first, maskFlag, 19, 1);
        var second = Exss(
            BitWriter.Concat(frame[cut..], Xll(false, out _)),
            offset - cut,
            nextSync: frame.Length - cut,
            includeStatic: !omitNextStatic,
            spkrMask: 0x004F);
        var stream = Scan(Ma, true, first, second);
        Assert.StartsWith("7.1.4+7 objects", stream.Description);
    }

    [Fact]
    public void OmittedMaskAndPbrSplitBetweenTwoChannelSetsRecoversFull71Mask()
    {
        // Two-set 7.1 XLL frame: CommonHeader (16B) + ChSet0 5.1 (12B) + ChSet1 2.0 (32B) -> cut=36 splits inside ChSet1.
        var twoSet71 = BuildTwoSetHierarchical71XllFrame(12, 24);
        const int cut = 36;
        var first = Exss(twoSet71[..cut], delay: 1, spkrMask: 0x004F);
        const int maskFlag = 90 + 16 + 12 + 3 + 5 + 4 + 8 + 1 + 2;
        ReplaceHeaderField(first, maskFlag, 19, 1);
        var second = Exss(
            BitWriter.Concat(twoSet71[cut..], twoSet71),
            nextSync: twoSet71.Length - cut,
            includeStatic: false,
            spkrMask: 0x004F);
        var stream = Scan(Ma, true, first, second);
        var meta = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(stream.ExtendedData);
        Assert.True(meta.IsBdCompliant);
        Assert.Equal(0x004FU, meta.SpeakerActivityMask);
        Assert.Equal("7.1", stream.ChannelDescription);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(1756)]
    public void PseudoSyncX96(int pos)
    {
        var frame = BuildDtsCoreFrame(
            frameSizeBytes: 2012,
            extAudioPresent: true,
            extAudioId: 2,
            extensionPayload: BuildCoreX96Extension(128));
        // Neither candidate ends at the declared core boundary. The second ends right at the X96 sync.
        BuildCoreXChExtension(128).AsSpan(0, 6).CopyTo(frame.AsSpan(pos));
        string? tag = null;
        var stream = new TSAudioStream { StreamType = TSStreamType.DTS_AUDIO, PID = Pid };
        TSCodecDTS.Scan(stream, TestBufferHelper.CreateReadBuffer(frame), 0, ref tag);
        Assert.Equal(96_000, stream.SampleRate);
        Assert.Equal("5.1", stream.ChannelDescription);
    }

    private static byte[] BuildSyntheticAlternateType241Extension(int count, bool heights, bool corrupt, out int prefixSize)
    {
        var b = new BitWriter();
        b.WriteBits(0xF14000D, 28);
        b.WriteBits((ulong)(count - 1), 4);
        if (heights)
        {
            b.WriteBits(0x30284B00, 32); // 7.1 reference mask (0x084B)
        }
        else
        {
            b.WriteBits(0x300F00, 24); // 5.1 reference mask (0x000F)
        }

        for (var i = 0; i < count; ++i)
        {
            b.WriteBits(heights ? 7UL : 5UL, 3);
            b.WriteBits((ulong)i, 3);
            b.WriteBits(1, 2);
            b.WriteBits(0, 10);
        }

        for (var i = 0; i < count; ++i)
        {
            b.WriteBits(0, 3);
            b.WriteBits(0x20, 7);
            b.WriteBits(12, 4);
            b.WriteBits(61, 6);
            b.WriteBits(63, 6);
            b.WriteBits(120, 8);
            b.WriteBits(60, 7);
            b.WriteBits(0, 3);
        }

        b.WriteBit(false);
        var layout = heights
            ? Convert.FromHexString("03000881F4E21AC4047F4025BFA049BFA881BFB101BFA0")
            : [];
        var body = BitWriter.Concat(b.ToArray(), layout);
        var crc = TSCodecDTS.ComputeCrc16Ccitt(body);
        var tail = heights
            ? BuildAlternateDtsXWithFourChannelHeightSet(TSCodecDTSHD.SyncWordDtsX3)[6..]
            : Convert.FromHexString("0134388C4F00B200000000000000");
        var packet = BitWriter.Concat(body, [(byte)(crc >> 8), (byte)crc], tail);
        prefixSize = body.Length + 2;
        if (corrupt)
        {
            packet[body.Length] ^= 1;
        }

        Assert.Equal(!corrupt, TSCodecDTS.VerifyCrc16Ccitt(packet.AsSpan(0, prefixSize)));
        return packet;
    }

    [Theory]
    [InlineData(1, true, false, false)]
    [InlineData(1, true, false, true)]
    [InlineData(2, true, false, false)]
    [InlineData(2, true, false, true)]
    [InlineData(4, true, false, false)]
    [InlineData(5, true, false, false)]
    [InlineData(5, true, false, true)]
    [InlineData(1, false, false, false)]
    [InlineData(1, false, false, true)]
    [InlineData(1, true, true, false)]
    [InlineData(4, true, true, false)]
    [InlineData(5, true, true, false)]
    public void AlternateObjectDeclarations(int count, bool heights, bool corrupt, bool withPrivateNav)
    {
        var tail = BuildSyntheticAlternateType241Extension(count, heights, corrupt, out var prefixSize);
        var channels = heights ? 8 : 6;
        var xll = BuildXllFrame(12, 24, channels, heights ? 0x7A7U : XllMask5Point1, new byte[64], tail, out var metaOffset);
        var exss = BuildExssFrame(
            12,
            24,
            channels,
            heights ? 0x84BU : 0xFU,
            CssCore | ExssXll,
            xll,
            xllSyncPresent: true,
            privateXllMetadataOffset: withPrivateNav ? metaOffset : -1,
            privateXllMetadataElemSize: (byte)(prefixSize - 4));
        var s = Scan(Ma, true, exss);
        var m = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(s.ExtendedData);
        Assert.True(m.HasDtsX);
        Assert.Equal(count <= 2, m.IsImaxEnhanced);
        Assert.Equal(heights && !corrupt ? 4 : 0, m.SupplementalChannels);
        Assert.Equal(corrupt ? 0 : count, m.DynamicObjectCount);
    }

    [Fact]
    public void AlternateImaxD0ComponentFormReportsSingleDynamicObject()
    {
        // TYPE241_COMPONENT_FORM (optionalFields = 4) under D0 IMAX marker: 1 declared object transmitted as 3 waveforms.
        var b = new BitWriter();
        b.WriteBits(0xF14000D0U, 32);
        b.WriteBits(0x30284B04U, 32); // 9-bit ref hdr + 3-bit width + 12-bit 0x84B + optionalFields = 0x04
        b.WriteBit(true);
        b.WriteBits(1, 2);
        b.WriteBits(0x81000UL, 20);
        b.WriteBits(0x00940UL, 20);
        b.WriteBits(3, 4);
        b.WriteBits(0x20, 7);
        b.WriteBits(3, 2);
        b.WriteBits(0, 2);
        b.WriteBits(61, 6);
        b.WriteBits(63, 6);
        b.WriteBits(120, 8);
        b.WriteBits(60, 7);
        b.WriteBit(false);
        b.WriteBits(0, 2); // end component list
        var layout = Convert.FromHexString("03000881F4E21AC4047F4025BFA049BFA881BFB101BFA0");
        var body = BitWriter.Concat(b.ToArray(), layout);
        var crc = TSCodecDTS.ComputeCrc16Ccitt(body);
        var tail = BitWriter.Concat(
            body,
            [(byte)(crc >> 8), (byte)crc],
            BuildAlternateDtsXWithFourChannelHeightSet(TSCodecDTSHD.SyncWordDtsXImax0)[6..]);

        var xll = BuildXllFrame(12, 24, 8, 0x7A7U, new byte[64], tail, out var metaOffset);
        foreach (var withNav in new[] { false, true })
        {
            var exss = BuildExssFrame(
                12,
                24,
                8,
                0x84BU,
                CssCore | ExssXll,
                xll,
                xllSyncPresent: true,
                privateXllMetadataOffset: withNav ? metaOffset : -1,
                privateXllMetadataElemSize: (byte)(body.Length - 2));
            var s = Scan(Ma, true, exss);
            var m = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(s.ExtendedData);
            Assert.True(m.IsBdCompliant);
            Assert.True(m.IsImaxEnhanced);
            Assert.Equal(4, m.SupplementalChannels);
            Assert.Equal(1, m.DynamicObjectCount);
            Assert.StartsWith("7.1.4-IMAX+1 object / 48 kHz", s.Description);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void LaterExssHeaderCrc(bool badFirst, bool badSecond)
    {
        var first = Exss(Xll(false, out _), spkrMask: 0x004F);
        var second = Exss(Xll(true, out var offset), offset, spkrMask: 0x004F);
        var firstHdrSize = (((first[5] & 31) << 3) | (first[6] >> 5)) + 1;
        var secondHdrSize = (((second[5] & 31) << 3) | (second[6] >> 5)) + 1;
        if (badFirst) first[firstHdrSize - 1] ^= 1;
        if (badSecond) second[secondHdrSize - 1] ^= 1;
        Assert.Equal(!badFirst, TSCodecDTS.VerifyCrc16Ccitt(first.AsSpan(5, firstHdrSize - 5)));
        Assert.Equal(!badSecond, TSCodecDTS.VerifyCrc16Ccitt(second.AsSpan(5, secondHdrSize - 5)));
        var s = Scan(Ma, true, first, second);
        var m = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(s.ExtendedData);
        Assert.Equal(badSecond ? 0 : 7, m.DynamicObjectCount);
        Assert.Equal(!badFirst && !badSecond, m.IsBdCompliant);
    }

    [Theory]
    [InlineData(true, 12, 48_000, true)]
    [InlineData(false, 12, 48_000, true)]
    [InlineData(true, 13, 96_000, false)]
    [InlineData(false, 13, 96_000, false)]
    public void HraComplianceIsIndependentOfFirstDtsXFrame(
        bool full,
        byte rateIndex,
        int sampleRate,
        bool expectedDtsXCompliant)
    {
        byte[] Frame(bool includeDtsX) =>
            BuildExssFrame(
                rateIndex,
                24,
                8,
                0x004F,
                CssCore | (sampleRate == 48_000 ? ExssXbr : ExssX96),
                BuildHraComponentPayload(
                    sampleRate == 48_000 ? TSCodecDTSHD.SyncWordXbr : TSCodecDTSHD.SyncWordX96,
                    688),
                postAssetPayload: includeDtsX ? BuildPostAssetHra714Extension() : [],
                exactExssFrameSizeBytes: 2596);

        var plain = Frame(false);
        var withDtsX = Frame(true);
        var control = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(TSStreamType.DTS_HD_AUDIO, full, plain, plain).ExtendedData);
        var early = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(TSStreamType.DTS_HD_AUDIO, full, withDtsX, plain).ExtendedData);
        var late = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(TSStreamType.DTS_HD_AUDIO, full, plain, withDtsX).ExtendedData);

        Assert.True(control.IsBdCompliant);
        Assert.False(control.HasDtsX);
        Assert.True(early.HasDtsX);
        Assert.True(late.HasDtsX);
        Assert.Equal(sampleRate, early.SampleRate);
        Assert.Equal(sampleRate, late.SampleRate);
        Assert.Equal(4, early.SupplementalChannels);
        Assert.Equal(4, late.SupplementalChannels);
        Assert.Equal(expectedDtsXCompliant, early.IsBdCompliant);
        Assert.Equal(early.IsBdCompliant, late.IsBdCompliant);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MasterAudio192KhzComplianceIsIndependentOfFirstDtsXFrame(bool full)
    {
        byte[] Ma192Frame(bool includeDtsX) =>
            BuildExssFrame(
                14, // 192 kHz
                24,
                6,
                0x000F,
                CssCore | ExssXll,
                BuildXllFrame(
                    14,
                    24,
                    6,
                    XllMask5Point1,
                    new byte[64],
                    includeDtsX ? BuildTrailingSyncMarker(TSCodecDTSHD.SyncWordDtsX) : []));

        var plain = Ma192Frame(false);
        var withDtsX = Ma192Frame(true);
        var control = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(Ma, full, plain, plain).ExtendedData);
        var early = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(Ma, full, withDtsX, plain).ExtendedData);
        var late = Assert.IsType<TSCodecDTSHD.DtsHdMetadata>(Scan(Ma, full, plain, withDtsX).ExtendedData);

        Assert.True(control.IsBdCompliant);
        Assert.False(control.HasDtsX);
        Assert.True(early.HasDtsX);
        Assert.True(late.HasDtsX);
        Assert.False(early.IsBdCompliant);
        Assert.Equal(early.IsBdCompliant, late.IsBdCompliant);
    }
}
