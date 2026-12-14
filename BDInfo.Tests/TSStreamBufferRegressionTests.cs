using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class TSStreamBufferRegressionTests
{
    [Fact]
    public void ReadByte_AfterResetAndShorterPacket_DoesNotLeakPreviousPacketBytes()
    {
        var buffer = new TSStreamBuffer();
        buffer.Add([0xAA, 0xBB, 0xCC], 0, 3);
        buffer.Reset();

        buffer.Add([0x11], 0, 1);
        buffer.BeginRead();

        Assert.Equal(1, buffer.Length);
        Assert.Equal(0x11, buffer.ReadByte());
        Assert.Equal(1, buffer.Position);

        // Second ReadByte must not return 0xBB from the prior packet or advance past Length.
        Assert.Equal(0, buffer.ReadByte());
        Assert.Equal(1, buffer.Position);
    }

    [Fact]
    public void ReadByte_WithEmulationPrevention_DoesNotInspectStaleBytesBeyondLogicalLength()
    {
        var buffer = new TSStreamBuffer();
        buffer.Add([0x00, 0x00, 0x03, 0x99], 0, 4);
        buffer.Reset();

        // Only add 0x00, 0x00 (stale byte at index 2 is 0x03 from prior packet).
        buffer.Add([0x00, 0x00], 0, 2);
        buffer.BeginRead();

        Assert.Equal(0x00, buffer.ReadByte(skipH26XEmulationByte: true));
        Assert.Equal(0x00, buffer.ReadByte(skipH26XEmulationByte: true));
        Assert.Equal(2, buffer.Position);
        Assert.Equal(0x00, buffer.ReadByte(skipH26XEmulationByte: true));
        Assert.Equal(2, buffer.Position);
    }

    [Fact]
    public void ReadBits8_ShortReadOnOneByteInput_ReturnsZeroWithoutAdvancingCursor()
    {
        var buffer = new TSStreamBuffer();
        buffer.Add([0xAA, 0xBB, 0xCC, 0xDD, 0xEE], 0, 5);
        buffer.Reset();

        buffer.Add([0xA5], 0, 1);
        buffer.BeginRead();

        Assert.Equal(0UL, buffer.ReadBits8(40));
        Assert.Equal(0, buffer.Position);
        Assert.Equal(8, buffer.DataBitStreamRemain());

        // Subsequent valid 8-bit read still reads the single logical byte cleanly.
        Assert.Equal(0xA5UL, buffer.ReadBits8(8));
        Assert.Equal(1, buffer.Position);
        Assert.Equal(0, buffer.DataBitStreamRemain());
    }

    [Fact]
    public void ReadBits_Unaligned64Bit32BitAnd16BitReads_SucceedWithoutNegativeBitIndexException()
    {
        byte[] nineBytes = [0x80, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF1];
        var buffer = TestBufferHelper.CreateReadBuffer(nineBytes);

        // Consume 1 MSB bit (1 from 0x80).
        Assert.True(buffer.ReadBool());
        Assert.Equal(71, buffer.DataBitStreamRemain());

        // Expected 64 bits: (0x00123456789ABCDE << 1) | (0xF1 >> 7) = 0x002468ACF13579BD.
        var value64 = buffer.ReadBits8(64);
        Assert.Equal(0x0024_68AC_F135_79BDUL, value64);
        Assert.Equal(7, buffer.DataBitStreamRemain());

        // Remaining 7 bits of 0xF1 (0b111_0001 = 0x71).
        Assert.Equal(0x71U, buffer.ReadBits2(7));
        Assert.Equal(0, buffer.DataBitStreamRemain());
        Assert.Equal(9, buffer.Position);

        // Also verify unaligned ReadBits2(16) and ReadBits4(32).
        var buffer5 = TestBufferHelper.CreateReadBuffer([0xFF, 0xAA, 0x55, 0xCC, 0x33]);
        Assert.Equal(0x7U, buffer5.ReadBits2(3));
        Assert.Equal(0xFD52U, buffer5.ReadBits2(16));
        Assert.Equal(0x15CC33U, buffer5.ReadBits4(21));
        Assert.Equal(0, buffer5.DataBitStreamRemain());
    }

    [Fact]
    public void ReadBytes_ExactRemainingByteAndSeekFromLogicalEnd_Succeed()
    {
        var buffer = new TSStreamBuffer();
        buffer.Add([0xDE, 0xAD, 0xBE, 0xEF], 0, 4);
        buffer.Reset();

        buffer.Add([0x10, 0x42], 0, 2);
        buffer.BeginRead();

        Assert.Equal(0x10, buffer.ReadByte());
        Assert.Equal(1, buffer.DataBitStreamRemainBytes());

        var lastByte = buffer.ReadBytes(1);
        Assert.NotNull(lastByte);
        Assert.Single(lastByte!);
        Assert.Equal(0x42, lastByte[0]);
        Assert.Equal(2, buffer.Position);
        Assert.Null(buffer.ReadBytes(1));

        // Seek relative to SeekOrigin.End uses logical _bufferLength (2), not internal 5 MiB capacity.
        buffer.Seek(-1, SeekOrigin.End);
        Assert.Equal(1, buffer.Position);
        Assert.Equal(0x42, buffer.ReadByte());
    }

    [Fact]
    public void Add_ExactCapacityFitsAndOverflowSignalsIsClipped()
    {
        const int maxCapacity = 5 * 1024 * 1024;
        var payload = new byte[maxCapacity];
        payload[0] = 0x5A;
        payload[^1] = 0xA5;

        var buffer = new TSStreamBuffer();
        buffer.Add(payload, 0, payload.Length);

        Assert.Equal(maxCapacity, buffer.Length);
        Assert.Equal(maxCapacity, buffer.TransferLength);
        Assert.False(buffer.IsClipped);

        // Adding 1 extra byte retains 5 MiB, records original TransferLength, and sets IsClipped.
        buffer.Add([0xEE], 0, 1);
        Assert.Equal(maxCapacity, buffer.Length);
        Assert.Equal(maxCapacity + 1, buffer.TransferLength);
        Assert.True(buffer.IsClipped);

        buffer.BeginRead();
        Span<byte> scratch = stackalloc byte[1];
        buffer.Seek(-1, SeekOrigin.End);
        Assert.Equal(1, buffer.Read(scratch));
        Assert.Equal(0xA5, scratch[0]);

        buffer.Reset();
        Assert.False(buffer.IsClipped);
        Assert.Equal(0, buffer.Length);
        Assert.Equal(0, buffer.TransferLength);
    }

    [Fact]
    public void TSCodecAC3_Eac3WithAndWithoutEmdfAndLargePayload_TerminatesCleanly()
    {
        // Build a synthetic E-AC-3 independent 5.1 frame (bsid = 16) without EMDF syncword.
        var plainWriter = new BitWriter();
        plainWriter.WriteBits(0x0B77, 16); // syncword
        plainWriter.WriteBits(0, 2);       // strmtyp = 0 (independent)
        plainWriter.WriteBits(0, 3);       // substreamid = 0
        plainWriter.WriteBits(31, 11);     // frmsiz = 31 -> 64 bytes
        plainWriter.WriteBits(0, 2);       // fscod = 0 (48 kHz)
        plainWriter.WriteBits(3, 2);       // numblkscod = 3 (6 blocks)
        plainWriter.WriteBits(7, 3);       // acmod = 7 (3/2)
        plainWriter.WriteBit(true);        // lfeon = 1
        plainWriter.WriteBits(16, 5);      // bsid = 16 (E-AC-3)
        plainWriter.WriteBits(27, 5);      // dialnorm = -27 dB
        plainWriter.WriteBit(false);       // compre = 0
        while (plainWriter.BitLength < 64 * 8)
        {
            plainWriter.WriteBit(false);
        }

        var plainStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        string? tag = null;
        var plainFrame = plainWriter.ToArray();
        var plainBuffer = TestBufferHelper.CreateReadBuffer(BitWriter.Concat(plainFrame, plainFrame));
        TSCodecAC3.Scan(plainStream, plainBuffer, ref tag);

        Assert.True(plainStream.IsInitialized);
        Assert.Equal(48000, plainStream.SampleRate);
        Assert.Equal(5, plainStream.ChannelCount);
        Assert.Equal(1, plainStream.LFE);
        Assert.False(plainStream.HasExtensions);

        // Build an E-AC-3 frame with EMDF sync 0x5838, a first non-JOC payload > 32 bits (6 bytes = 48 bits),
        // followed by JOC payload ID 14 with joc_num_objects_bits = 15 (16 objects, Dolby Atmos per ETSI TS 103 420).
        var atmosWriter = new BitWriter();
        atmosWriter.WriteBits(0x0B77, 16);
        atmosWriter.WriteBits(0, 2);
        atmosWriter.WriteBits(0, 3);
        atmosWriter.WriteBits(63, 11);     // frmsiz = 63 -> 128 bytes
        atmosWriter.WriteBits(0, 2);
        atmosWriter.WriteBits(3, 2);
        atmosWriter.WriteBits(7, 3);
        atmosWriter.WriteBit(true);
        atmosWriter.WriteBits(16, 5);
        atmosWriter.WriteBits(27, 5);
        atmosWriter.WriteBit(false);

        atmosWriter.WriteBits(0x5838, 16); // EMDF syncword
        atmosWriter.WriteBits(24, 16);     // emdf_container_size = 24 bytes
        atmosWriter.WriteBits(0, 2);       // emdf_version = 0
        atmosWriter.WriteBits(0, 3);       // key_id = 0

        // First payload: ID = 1 (< 16, != 14), EmdfPayloadConfig with discard_unknown_payload = 1, size = 6 bytes (48 bits > 32-bit ReadBits4 limit)
        atmosWriter.WriteBits(1, 5);       // emdf_payload_id = 1
        atmosWriter.WriteBit(false);       // smploffste = 0
        atmosWriter.WriteBit(false);       // duratione = 0
        atmosWriter.WriteBit(false);       // groupide = 0
        atmosWriter.WriteBit(false);       // codecdatae = 0
        atmosWriter.WriteBit(true);        // discard_unknown_payload = 1
        atmosWriter.WriteBits(6, 8);       // emdf_payload_size = 6 bytes (variable_bits(8) value)
        atmosWriter.WriteBit(false);       // variable_bits(8) read_more = 0
        atmosWriter.WriteBits(0, 48);      // 48 payload bits

        // Second payload: ID = 14 (JOC / Atmos), size = 6 bytes (48 bits >= 46 mandatory bits for 16 objects),
        // joc_dmx_config_idx = 0, joc_num_objects_bits = 15 (16 objects)
        atmosWriter.WriteBits(14, 5);      // emdf_payload_id = 14
        atmosWriter.WriteBit(false);
        atmosWriter.WriteBit(false);
        atmosWriter.WriteBit(false);
        atmosWriter.WriteBit(false);
        atmosWriter.WriteBit(true);
        atmosWriter.WriteBits(6, 8);       // emdf_payload_size = 6 bytes (>= 46 bits required for 16 objects)
        atmosWriter.WriteBit(false);       // variable_bits(8) read_more = 0
        atmosWriter.WriteBits(0, 3);       // joc_dmx_config_idx = 0 (5.X)
        atmosWriter.WriteBits(15, 6);      // joc_num_objects_bits = 15 (16 objects, max allowed)
        atmosWriter.WriteBits(0, 39);      // joc_ext_config_idx (3) + joc_info (18 + 16) + 2 padding bits = 39 bits

        while (atmosWriter.BitLength < 128 * 8)
        {
            atmosWriter.WriteBit(false);
        }

        var atmosStream = new TSAudioStream { StreamType = TSStreamType.AC3_PLUS_AUDIO };
        var atmosFrame = atmosWriter.ToArray();
        var atmosBuffer = TestBufferHelper.CreateReadBuffer(BitWriter.Concat(atmosFrame, atmosFrame));
        TSCodecAC3.Scan(atmosStream, atmosBuffer, ref tag);

        Assert.True(atmosStream.IsInitialized);
        Assert.True(atmosStream.HasExtensions);
    }
}
