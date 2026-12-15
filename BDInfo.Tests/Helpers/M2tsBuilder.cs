using BDInfoLib.BDROM;

namespace BDInfo.Tests.Helpers;

internal sealed class M2tsBuilder
{
    public const ushort DefaultPmtPid = 0x0100;
    public const ushort DefaultPcrPid = 0x1001;
    public const ushort DefaultVideoPid = 0x1011;

    private readonly List<byte> _m2tsBytes = [];
    private readonly Dictionary<ushort, byte> _continuityCounters = [];
    private uint _arrivalTimeClock;

    public void AddPatPacket(ushort pmtPid = DefaultPmtPid)
    {
        // PAT section: table_id=0x00, section_length=13 (5 header + 4 program entry + 4 CRC)
        var section = new byte[1 + 3 + 5 + 4 + 4];
        section[0] = 0x00; // pointer_field = 0
        section[1] = 0x00; // table_id = 0x00 (PAT)
        section[2] = 0xB0; // section_syntax_indicator=1, '0', reserved='11', section_length[11:8]=0
        section[3] = 13;   // section_length = 13
        section[4] = 0x00; // transport_stream_id[15:8]
        section[5] = 0x01; // transport_stream_id[7:0] = 1
        section[6] = 0xC1; // reserved='11', version=0, current_next_indicator=1
        section[7] = 0x00; // section_number = 0
        section[8] = 0x00; // last_section_number = 0
        section[9] = 0x00; // program_number[15:8]
        section[10] = 0x01; // program_number[7:0] = 1
        section[11] = (byte)(0xE0 | ((pmtPid >> 8) & 0x1F));
        section[12] = (byte)(pmtPid & 0xFF);
        // 4 trailing CRC bytes (not verified by TSStreamFile)
        AddSingleSectionPacket(0x0000, section);
    }

    public void AddPmtPacket(
        params (ushort Pid, TSStreamType StreamType, byte[]? Descriptors)[] streams)
    {
        var streamBytes = new List<byte>();
        foreach (var (pid, streamType, descriptors) in streams)
        {
            var descLen = descriptors?.Length ?? 0;
            streamBytes.Add((byte)streamType);
            streamBytes.Add((byte)(0xE0 | ((pid >> 8) & 0x1F)));
            streamBytes.Add((byte)(pid & 0xFF));
            streamBytes.Add((byte)(0xF0 | ((descLen >> 8) & 0x0F)));
            streamBytes.Add((byte)(descLen & 0xFF));
            if (descriptors is { Length: > 0 })
            {
                streamBytes.AddRange(descriptors);
            }
        }

        // section_length = 9 (fixed PMT header after section_length) + streamBytes.Count + 4 (CRC)
        var sectionLength = 9 + streamBytes.Count + 4;
        var payload = new List<byte>(1 + 3 + sectionLength)
        {
            0x00, // pointer_field = 0
            0x02, // table_id = 0x02 (PMT)
            (byte)(0xB0 | ((sectionLength >> 8) & 0x0F)),
            (byte)(sectionLength & 0xFF),
            0x00,
            0x01, // program_number = 1
            0xC1, // version=0, current_next=1
            0x00, // section_number = 0
            0x00, // last_section_number = 0
            (byte)(0xE0 | ((DefaultPcrPid >> 8) & 0x1F)),
            (byte)(DefaultPcrPid & 0xFF),
            0xF0,
            0x00 // program_info_length = 0
        };
        payload.AddRange(streamBytes);
        payload.AddRange([0x00, 0x00, 0x00, 0x00]); // CRC32 placeholder

        AddSingleSectionPacket(DefaultPmtPid, [.. payload]);
    }

    public void AddPcrPacket(ulong pcr90k, ushort pcrPid = DefaultPcrPid)
    {
        var packet = CreateM2tsFrameHeader(pcrPid, payloadUnitStart: false, adaptionFieldControl: 0x02);
        packet[8] = 183; // adaptation_field_length = 183 (fills remaining TS packet)
        packet[9] = 0x10; // PCR_flag = 1
        WritePcrBase(packet.AsSpan(10, 6), pcr90k);
        for (var i = 16; i < 192; i++)
        {
            packet[i] = 0xFF;
        }

        _m2tsBytes.AddRange(packet);
    }

    public void AddVideoPes(
        ushort pid,
        ReadOnlySpan<byte> elementaryPayload,
        ulong pts90k,
        ulong? dts90k = null,
        ushort? explicitPesPacketLength = null,
        bool forceMidPesAdaptationField = false)
    {
        var pesHeader = BuildPesHeader(0xE0, pts90k, dts90k, explicitPesPacketLength);
        var fullPes = new byte[pesHeader.Length + elementaryPayload.Length];
        Buffer.BlockCopy(pesHeader, 0, fullPes, 0, pesHeader.Length);
        elementaryPayload.CopyTo(fullPes.AsSpan(pesHeader.Length));

        PacketizePes(pid, fullPes, forceMidPesAdaptationField);
    }

    public void AddAudioPes(
        ushort pid,
        ReadOnlySpan<byte> elementaryPayload,
        ulong pts90k,
        byte streamId = 0xFD)
    {
        var pesPayloadLength = checked((ushort)(3 + 5 + elementaryPayload.Length));
        var pesHeader = BuildPesHeader(streamId, pts90k, dts90k: null, explicitPesPacketLength: pesPayloadLength);
        var fullPes = new byte[pesHeader.Length + elementaryPayload.Length];
        Buffer.BlockCopy(pesHeader, 0, fullPes, 0, pesHeader.Length);
        elementaryPayload.CopyTo(fullPes.AsSpan(pesHeader.Length));

        PacketizePes(pid, fullPes, forceMidPesAdaptationField: false);
    }

    public byte[] ToArray() => [.. _m2tsBytes];

    public static TSPlaylistFile CreatePlaylistForStreams(params (ushort Pid, TSStreamType StreamType)[] streams)
    {
        var dummyInfo = new MemoryFileInfo("00000.MPLS", []);
        var playlist = new TSPlaylistFile(null!, dummyInfo);
        foreach (var (pid, streamType) in streams)
        {
            TSStream stream = streamType switch
            {
                TSStreamType.AVC_VIDEO or TSStreamType.MVC_VIDEO or TSStreamType.HEVC_VIDEO or TSStreamType.MPEG2_VIDEO or TSStreamType.VC1_VIDEO
                    => new TSVideoStream { PID = pid, StreamType = streamType },
                _ => new TSAudioStream { PID = pid, StreamType = streamType }
            };

            playlist.Streams[pid] = stream;
            playlist.PlaylistStreams[pid] = stream;
            if (stream is TSVideoStream video)
            {
                playlist.VideoStreams.Add(video);
            }
            else if (stream is TSAudioStream audio)
            {
                playlist.AudioStreams.Add(audio);
            }
        }

        return playlist;
    }

    private void AddSingleSectionPacket(ushort pid, ReadOnlySpan<byte> sectionPayload)
    {
        if (sectionPayload.Length > 184)
        {
            throw new ArgumentOutOfRangeException(nameof(sectionPayload), "Section exceeds single TS packet.");
        }

        var packet = CreateM2tsFrameHeader(pid, payloadUnitStart: true, adaptionFieldControl: 0x01);
        sectionPayload.CopyTo(packet.AsSpan(8));
        for (var i = 8 + sectionPayload.Length; i < 192; i++)
        {
            packet[i] = 0xFF;
        }

        _m2tsBytes.AddRange(packet);
    }

    private void PacketizePes(ushort pid, ReadOnlySpan<byte> pesBytes, bool forceMidPesAdaptationField)
    {
        var cursor = 0;
        var packetIndex = 0;

        while (cursor < pesBytes.Length)
        {
            var isFirst = packetIndex == 0;
            var remaining = pesBytes.Length - cursor;

            // Optionally force an adaptation field on the first packet of a multi-packet PES or when remaining < 184.
            var useForcedAdaptation = forceMidPesAdaptationField && remaining > 120 && packetIndex == 0;
            if (useForcedAdaptation)
            {
                const int forcedPayloadLen = 100;
                const int adaptationFieldTotal = 184 - forcedPayloadLen; // length byte + body
                var packet = CreateM2tsFrameHeader(pid, isFirst, adaptionFieldControl: 0x03);
                packet[8] = (byte)(adaptationFieldTotal - 1);
                if (adaptationFieldTotal > 1)
                {
                    packet[9] = 0x00;
                    for (var s = 10; s < 8 + adaptationFieldTotal; s++)
                    {
                        packet[s] = 0xFF;
                    }
                }

                pesBytes.Slice(cursor, forcedPayloadLen).CopyTo(packet.AsSpan(8 + adaptationFieldTotal));
                _m2tsBytes.AddRange(packet);
                cursor += forcedPayloadLen;
                packetIndex++;
                continue;
            }

            if (remaining >= 184)
            {
                var packet = CreateM2tsFrameHeader(pid, isFirst, adaptionFieldControl: 0x01);
                pesBytes.Slice(cursor, 184).CopyTo(packet.AsSpan(8));
                _m2tsBytes.AddRange(packet);
                cursor += 184;
                packetIndex++;
                continue;
            }

            // Stuffing adaptation field so exact `remaining` bytes sit at the end of the 188-byte TS packet.
            var stuffingTotal = 184 - remaining;
            var stuffedPacket = CreateM2tsFrameHeader(pid, isFirst, adaptionFieldControl: 0x03);
            stuffedPacket[8] = (byte)(stuffingTotal - 1);
            if (stuffingTotal >= 2)
            {
                stuffedPacket[9] = 0x00;
                for (var s = 10; s < 8 + stuffingTotal; s++)
                {
                    stuffedPacket[s] = 0xFF;
                }
            }

            pesBytes.Slice(cursor, remaining).CopyTo(stuffedPacket.AsSpan(8 + stuffingTotal));
            _m2tsBytes.AddRange(stuffedPacket);
            cursor += remaining;
            packetIndex++;
        }
    }

    private byte[] CreateM2tsFrameHeader(ushort pid, bool payloadUnitStart, byte adaptionFieldControl)
    {
        var packet = new byte[192];
        _arrivalTimeClock += 1000;

        // 4-byte BDAV TP_extra_header (2-bit copy_permission_indicator = 0, 30-bit arrival_time_stamp)
        var tpHeader = _arrivalTimeClock & 0x3FFF_FFFFU;
        packet[0] = (byte)((tpHeader >> 24) & 0x3F);
        packet[1] = (byte)((tpHeader >> 16) & 0xFF);
        packet[2] = (byte)((tpHeader >> 8) & 0xFF);
        packet[3] = (byte)(tpHeader & 0xFF);

        var cc = _continuityCounters.TryGetValue(pid, out var prevCc) ? prevCc : (byte)0;
        if ((adaptionFieldControl & 0x01) != 0)
        {
            _continuityCounters[pid] = (byte)((cc + 1) & 0x0F);
        }

        packet[4] = 0x47;
        packet[5] = (byte)((payloadUnitStart ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
        packet[6] = (byte)(pid & 0xFF);
        packet[7] = (byte)(((adaptionFieldControl & 0x03) << 4) | (cc & 0x0F));
        return packet;
    }

    private static byte[] BuildPesHeader(
        byte streamId,
        ulong pts90k,
        ulong? dts90k,
        ushort? explicitPesPacketLength)
    {
        var hasDts = dts90k.HasValue;
        var headerDataLen = (byte)(hasDts ? 10 : 5);
        var pesLength = explicitPesPacketLength ?? 0;
        var header = new byte[9 + headerDataLen];

        header[0] = 0x00;
        header[1] = 0x00;
        header[2] = 0x01;
        header[3] = streamId;
        header[4] = (byte)((pesLength >> 8) & 0xFF);
        header[5] = (byte)(pesLength & 0xFF);
        header[6] = 0x84; // '10', data_alignment_indicator=1
        header[7] = (byte)(hasDts ? 0xC0 : 0x80); // PTS_DTS_flags
        header[8] = headerDataLen;

        WritePtsDtsStamp(header.AsSpan(9, 5), hasDts ? (byte)0x03 : (byte)0x02, pts90k);
        if (dts90k is { } dts)
        {
            WritePtsDtsStamp(header.AsSpan(14, 5), 0x01, dts);
        }

        return header;
    }

    private static void WritePtsDtsStamp(Span<byte> dest, byte guardNibble, ulong ticks90k)
    {
        var v = ticks90k & 0x1_FFFF_FFFFUL;
        dest[0] = (byte)(((guardNibble & 0x0F) << 4) | (((int)(v >> 30) & 0x07) << 1) | 0x01);
        dest[1] = (byte)((v >> 22) & 0xFF);
        dest[2] = (byte)((((int)(v >> 15) & 0x7F) << 1) | 0x01);
        dest[3] = (byte)((v >> 7) & 0xFF);
        dest[4] = (byte)((((int)v & 0x7F) << 1) | 0x01);
    }

    private static void WritePcrBase(Span<byte> dest, ulong pcrBase90k)
    {
        var base33 = pcrBase90k & 0x1_FFFF_FFFFUL;
        dest[0] = (byte)((base33 >> 25) & 0xFF);
        dest[1] = (byte)((base33 >> 17) & 0xFF);
        dest[2] = (byte)((base33 >> 9) & 0xFF);
        dest[3] = (byte)((base33 >> 1) & 0xFF);
        dest[4] = (byte)((((int)base33 & 0x01) << 7) | 0x7E);
        dest[5] = 0x00;
    }
}
