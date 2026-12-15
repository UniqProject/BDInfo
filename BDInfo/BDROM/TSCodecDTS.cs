//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

#nullable enable

using System.Buffers.Binary;

namespace BDInfoLib.BDROM;

public static class TSCodecDTS
{
    internal const uint CoreSyncWord = 0x7FFE_8001U;
    internal const uint ExssSyncWord = 0x6458_2025U;
    internal const uint SyncWordXCh = 0x5A5A_5A5AU;
    internal const uint SyncWordXXCh = 0x4700_4A03U;
    internal const uint SyncWordX96 = 0x1D95_F262U;

    internal const ushort Crc16CcittPolynomial = 0x1021;
    internal const ushort Crc16CcittSeed = 0xFFFF;

    internal const int MinCoreFrameSizeBytes = 96;
    internal const int MinCoreHeaderBytesNoCrc = 13;
    internal const int MinCoreHeaderBytesWithCrc = 15;
    internal const long BdMaxCoreBitrate = 1_524_000L;

    private const int MaxInitPesPackets = 32;
    private const int MaxCarryOverBytes = 16_384;

    private const byte ExtAudioIdXCh = 0;
    private const byte ExtAudioIdX96 = 2;
    private const byte ExtAudioIdXXCh = 6;

    private const byte RateCodeOpen = 29;
    private const byte RateCodeVariable = 30;
    private const byte RateCodeLossless = 31;

    // ETSI TS 102 114 Table 5-5 Core Audio Sampling Frequency (indices 14 and 15 are invalid in Core).
    private static ReadOnlySpan<int> CoreSampleRates =>
    [
        0, 8_000, 16_000, 32_000, 0, 0, 11_025, 22_050,
        44_100, 0, 0, 12_000, 24_000, 48_000, 0, 0
    ];

    // ETSI TS 102 114 Table 5-4 Audio Channel Arrangement (AMODE 0..15).
    private static ReadOnlySpan<byte> AmodeChannels =>
    [
        1, 2, 2, 2, 2, 3, 3, 4,
        4, 5, 6, 6, 6, 7, 8, 8
    ];

    // ETSI TS 102 114 Table 5-7 Targeted Transmission Bit Rate (indices 0..28; 29=open, 30=variable, 31=lossless).
    // Index 24 is kept at 1_509_000 to match standard BDInfo / DVDFab BDInfo reporting ("1509 kbps").
    private static ReadOnlySpan<int> CoreBitRates =>
    [
        32_000, 56_000, 64_000, 96_000, 112_000, 128_000,
        192_000, 224_000, 256_000, 320_000, 384_000,
        448_000, 512_000, 576_000, 640_000, 768_000,
        960_000, 1_024_000, 1_152_000, 1_280_000, 1_344_000,
        1_408_000, 1_411_200, 1_472_000, 1_509_000, 1_920_000,
        2_048_000, 3_072_000, 3_840_000, 0, 0, 0
    ];

    // ETSI TS 102 114 Table 5-17 Source PCM Resolution (indices 4 and 7 are invalid).
    private static ReadOnlySpan<byte> PcmResBitDepths =>
    [
        16, 16, 20, 20, 0, 24, 24, 0
    ];

    public sealed record DtsCoreMetadata(
        int SampleRate,
        int BaseSampleRate,
        int ChannelCount,
        int LfeCount,
        int BitDepth,
        int DialNorm,
        long BitRate,
        bool IsVbr,
        bool HasEsMatrix,
        bool HasXCh,
        bool HasXXCh,
        bool HasX96,
        bool IsBdCompliant);

    internal readonly record struct ParsedCoreFrame(
        int FrameOffset,
        int FrameSizeBytes,
        int FrameSamples,
        int PcmBlocks,
        bool IsNormalFrame,
        bool HasNonZeroFixedBit,
        int SampleRate,
        int BaseSampleRate,
        int ChannelCount,
        int LfeCount,
        int BitDepth,
        int DialNorm,
        byte RateCode,
        long NominalBitRate,
        bool IsVbr,
        bool IsOpenBitRate,
        TSAudioMode AudioMode,
        bool HasEsMatrix,
        bool HasXCh,
        bool HasXXCh,
        bool HasX96,
        bool HasInvalidExtension = false);

    private sealed class PendingCoreState
    {
        public int PesPacketsScanned;
        public ParsedCoreFrame? ParsedFrame;
        public byte[]? CarryOverBytes;
    }

    public static void Scan(TSAudioStream? stream, TSStreamBuffer? buffer, long bitrate, ref string? tag)
    {
        if (stream is null || buffer is null || stream.IsInitialized)
        {
            return;
        }

        buffer.BSResetBits();
        var initialPos = (int)buffer.Position;
        var data = buffer.UnreadSpan;
        if (data.IsEmpty)
        {
            return;
        }

        var state = stream.ExtendedData as PendingCoreState;
        if (state is not null)
        {
            state.PesPacketsScanned++;
        }

        var carryLen = 0;
        var searchSpan = data;
        if (state is { CarryOverBytes: { Length: > 0 } carry })
        {
            carryLen = carry.Length;
            var combined = new byte[carryLen + data.Length];
            carry.CopyTo(combined, 0);
            data.CopyTo(combined.AsSpan(carryLen));
            searchSpan = combined;
        }

        if (TryParseCoreFrame(searchSpan, out var frame, out var isTruncated))
        {
            tag = "CORE";
            var frameEnd = frame.FrameOffset + frame.FrameSizeBytes;

            // If EXT_AUDIO is signaled and the core frame tail is split across PES packets, wait for the rest
            // of the core frame (once) so core extensions (XXCh / combo XCh+X96) in the tail can be inspected.
            if (isTruncated && (state is null || state.PesPacketsScanned < MaxInitPesPackets))
            {
                state ??= CreateAndAttachState(stream);
                state.ParsedFrame = frame;
                ApplyCoreFrame(stream, in frame, bitrate, allowFinalize: false);
                SaveCarryOver(state, searchSpan[frame.FrameOffset..]);
                buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
                buffer.BSResetBits();
                return;
            }

            if (state is not null)
            {
                state.CarryOverBytes = null;
                state.ParsedFrame = frame;
            }

            ApplyCoreFrame(stream, in frame, bitrate, allowFinalize: true);
            var consumedData = Math.Clamp(frameEnd - carryLen, 0, data.Length);
            buffer.Seek(initialPos + consumedData, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        if (isTruncated && (state is null || state.PesPacketsScanned < MaxInitPesPackets))
        {
            state ??= CreateAndAttachState(stream);
            SaveCarryOver(state, searchSpan);
            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        // Preserve up to the last 14 bytes in case a syncword or core header straddles a PES packet boundary.
        if (state is null || state.PesPacketsScanned < MaxInitPesPackets)
        {
            state ??= CreateAndAttachState(stream);
            var tailKeep = Math.Min(searchSpan.Length, MinCoreHeaderBytesWithCrc);
            SaveCarryOver(state, searchSpan[^tailKeep..]);
            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        if (state is { ParsedFrame: { } pending })
        {
            ApplyCoreFrame(stream, in pending, bitrate, allowFinalize: true);
        }
        else if (stream.ExtendedData is PendingCoreState)
        {
            stream.ExtendedData = null;
        }
    }

    internal static void CompleteStreamAtEof(TSAudioStream? stream)
    {
        if (stream is not { StreamType: TSStreamType.DTS_AUDIO, IsInitialized: false })
        {
            return;
        }

        if (stream.ExtendedData is not PendingCoreState state)
        {
            return;
        }

        if (state.ParsedFrame is { } frame)
        {
            ApplyCoreFrame(stream, in frame, fallbackBitrate: 0, allowFinalize: true);
        }
        else
        {
            stream.ExtendedData = null;
        }
    }

    internal static void SyncToPlaylistStream(TSAudioStream clipStream, TSAudioStream playlistStream)
    {
        if (!clipStream.IsInitialized || clipStream.ExtendedData is PendingCoreState)
        {
            return;
        }

        if (clipStream.SampleRate > 0)
        {
            playlistStream.SampleRate = clipStream.SampleRate;
        }

        if (clipStream.ChannelCount > 0)
        {
            playlistStream.ChannelCount = clipStream.ChannelCount;
        }

        playlistStream.LFE = Math.Max(playlistStream.LFE, clipStream.LFE);
        if (clipStream.BitDepth > 0)
        {
            playlistStream.BitDepth = clipStream.BitDepth;
        }

        if (clipStream.DialNorm != 0)
        {
            playlistStream.DialNorm = clipStream.DialNorm;
        }

        if (clipStream.AudioMode != TSAudioMode.Unknown)
        {
            playlistStream.AudioMode = clipStream.AudioMode;
        }

        playlistStream.IsVBR = clipStream.IsVBR;
        if (!clipStream.IsVBR && clipStream.BitRate > playlistStream.BitRate)
        {
            playlistStream.BitRate = clipStream.BitRate;
        }

        if (clipStream.ExtendedData is DtsCoreMetadata meta)
        {
            playlistStream.ExtendedData = meta;
        }
    }

    internal static bool TryScanCore(
        TSAudioStream coreStream,
        ReadOnlySpan<byte> data,
        long fallbackBitrate,
        out ParsedCoreFrame parsedFrame,
        out int consumedEndOffset)
    {
        consumedEndOffset = 0;
        if (!TryParseCoreFrame(data, out parsedFrame, out _))
        {
            return false;
        }

        ApplyCoreFrame(coreStream, in parsedFrame, fallbackBitrate, allowFinalize: true, attachExtendedMetadata: true);
        consumedEndOffset = Math.Min(data.Length, parsedFrame.FrameOffset + parsedFrame.FrameSizeBytes);
        return coreStream.IsInitialized;
    }

    internal static bool TryParseCoreFrame(
        ReadOnlySpan<byte> data,
        out ParsedCoreFrame frame,
        out bool isTruncated)
    {
        frame = default;
        isTruncated = false;

        if (data.Length < 4)
        {
            isTruncated = !data.IsEmpty && data[^1] is 0x7F or 0xFE or 0x80;
            return false;
        }

        var cursor = 0;
        while (cursor <= data.Length - 4)
        {
            var rel = data[cursor..].IndexOf((byte)0x7F);
            if (rel < 0)
            {
                break;
            }

            var pos = cursor + rel;
            cursor = pos + 1;

            if (pos + 4 > data.Length)
            {
                isTruncated = true;
                return false;
            }

            if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4)) != CoreSyncWord)
            {
                continue;
            }

            var remaining = data.Length - pos;
            if (remaining < MinCoreHeaderBytesNoCrc)
            {
                isTruncated = true;
                return false;
            }

            var reader = new DtsBitReader(data[pos..]);
            _ = reader.TrySkipBits(32); // SYNC = 0x7FFE8001

            if (!reader.TryReadBits(1, out var ftype) ||
                !reader.TryReadBits(5, out var deficitSamplesMinus1) ||
                !reader.TryReadBool(out var crcPresent) ||
                !reader.TryReadBits(7, out var npcmblocksMinus1) ||
                !reader.TryReadBits(14, out var frameSizeMinus1) ||
                !reader.TryReadBits(6, out var amode) ||
                !reader.TryReadBits(4, out var srCode) ||
                !reader.TryReadBits(5, out var brCode))
            {
                isTruncated = true;
                return false;
            }

            var minHeaderBytes = crcPresent ? MinCoreHeaderBytesWithCrc : MinCoreHeaderBytesNoCrc;
            if (remaining < minHeaderBytes)
            {
                isTruncated = true;
                return false;
            }

            // Validate core framing invariants (ETSI TS 102 114 Clause 5.4.1):
            // Normal frames (FTYPE == 1) must have SHORT == 31 (32 samples); NBLKS >= 5; FSIZE >= 95 (96 bytes).
            if ((ftype == 1 && deficitSamplesMinus1 != 31) ||
                npcmblocksMinus1 < 5 ||
                frameSizeMinus1 < MinCoreFrameSizeBytes - 1 ||
                amode >= (uint)AmodeChannels.Length)
            {
                continue;
            }

            var baseSampleRate = CoreSampleRates[(int)srCode];
            if (baseSampleRate <= 0 || brCode >= (uint)CoreBitRates.Length)
            {
                continue;
            }

            // FixedBit (1, must be 0 in ETSI TS 102 114 §5.4.1), then DYNF (1), TIMEF (1), AUXF (1), HDCD (1) = 4 bits.
            if (!reader.TryReadBool(out var fixedBit) ||
                !reader.TrySkipBits(4) ||
                !reader.TryReadBits(3, out var extAudioId) ||
                !reader.TryReadBool(out var extAudioPresent) ||
                !reader.TrySkipBits(1) || // ASPF
                !reader.TryReadBits(2, out var lfeFlag) ||
                !reader.TrySkipBits(1))   // HFLAG
            {
                isTruncated = true;
                return false;
            }

            // LFF == 3 is invalid per ETSI TS 102 114 Table 5-11.
            if (lfeFlag == 3)
            {
                continue;
            }

            if (crcPresent && !reader.TrySkipBits(16)) // HCRC (not checked per ETSI TS 102 114 §5.4.1)
            {
                isTruncated = true;
                return false;
            }

            if (!reader.TrySkipBits(1) || // FILTS
                !reader.TryReadBits(4, out var vernum) ||
                !reader.TrySkipBits(2) || // CHIST
                !reader.TryReadBits(3, out var pcmRes) ||
                !reader.TrySkipBits(2) || // SUMF (1), SUMS (1)
                !reader.TryReadBits(4, out var rawDialNorm))
            {
                isTruncated = true;
                return false;
            }

            var bitDepth = PcmResBitDepths[(int)pcmRes];
            if (bitDepth == 0)
            {
                continue;
            }

            var pcmBlocks = (int)npcmblocksMinus1 + 1;
            var frameSizeBytes = (int)frameSizeMinus1 + 1;
            var frameSamples = pcmBlocks * 32;
            int channelCount = AmodeChannels[(int)amode];
            var lfeCount = lfeFlag > 0 ? 1 : 0;

            var audioMode = amode switch
            {
                0 => TSAudioMode.Mono,
                1 => TSAudioMode.DualMono,
                2 or 3 => TSAudioMode.Stereo,
                4 => TSAudioMode.Surround,
                _ => TSAudioMode.Unknown
            };

            var hasEsMatrix = (pcmRes & 1U) != 0;
            if (hasEsMatrix && channelCount >= 5)
            {
                audioMode = TSAudioMode.Extended;
            }

            // ETSI TS 102 114 Table 5-20 Dialog Normalization Gain.
            var dialNorm = vernum switch
            {
                6 => -(16 + (int)rawDialNorm),
                7 => rawDialNorm > 0 ? -(int)rawDialNorm : 0,
                _ => 0
            };

            var sampleRate = baseSampleRate;
            var hasXCh = false;
            var hasXXCh = false;
            var hasX96 = false;
            var hasInvalidExtension = false;

            if (extAudioPresent)
            {
                var availableFrameBytes = Math.Min(frameSizeBytes, remaining);
                if (availableFrameBytes > minHeaderBytes + 4)
                {
                    var coreBody = data.Slice(pos + minHeaderBytes, availableFrameBytes - minHeaderBytes);
                    InspectCoreExtensions(
                        coreBody,
                        minHeaderBytes,
                        frameSizeBytes,
                        ref hasXCh,
                        ref hasXXCh,
                        ref hasX96,
                        out var xxchAddedChannels);

                    if (hasXXCh && xxchAddedChannels > 0)
                    {
                        channelCount += xxchAddedChannels;
                    }
                    else if (hasXCh)
                    {
                        channelCount += 1;
                    }
                }

                if (extAudioId == ExtAudioIdXXCh && remaining >= frameSizeBytes && !hasXXCh)
                {
                    hasInvalidExtension = true;
                }

                if (hasXCh && channelCount >= 6)
                {
                    audioMode = TSAudioMode.Extended;
                }

                if (hasX96)
                {
                    sampleRate = baseSampleRate * 2;
                }

                if (remaining < frameSizeBytes && extAudioId is ExtAudioIdXCh or ExtAudioIdXXCh or ExtAudioIdX96)
                {
                    isTruncated = true;
                }
            }

            var rateCode = (byte)brCode;
            var isVbr = rateCode is RateCodeVariable or RateCodeLossless;
            var isOpen = rateCode == RateCodeOpen;
            long nominalBitRate = rateCode < RateCodeOpen ? CoreBitRates[rateCode] : 0L;

            frame = new ParsedCoreFrame(
                FrameOffset: pos,
                FrameSizeBytes: frameSizeBytes,
                FrameSamples: frameSamples,
                PcmBlocks: pcmBlocks,
                IsNormalFrame: ftype == 1,
                HasNonZeroFixedBit: fixedBit,
                SampleRate: sampleRate,
                BaseSampleRate: baseSampleRate,
                ChannelCount: channelCount,
                LfeCount: lfeCount,
                BitDepth: bitDepth,
                DialNorm: dialNorm,
                RateCode: rateCode,
                NominalBitRate: nominalBitRate,
                IsVbr: isVbr,
                IsOpenBitRate: isOpen,
                AudioMode: audioMode,
                HasEsMatrix: hasEsMatrix,
                HasXCh: hasXCh,
                HasXXCh: hasXXCh,
                HasX96: hasX96,
                HasInvalidExtension: hasInvalidExtension);
            return true;
        }

        // Check if the buffer ends with a partial 0x7FFE8001 syncword prefix.
        isTruncated = HasTrailingSyncPrefix(data, 0x7F, 0xFE, 0x80);
        return false;
    }

    internal static bool EvaluateBdCompliance(in ParsedCoreFrame frame)
    {
        // ETSI TS 102 114 Clause 5.4.1 / Table 5-2: FixedBit must be 0, and normal frames (FTYPE == 1)
        // only allow 8, 16, 32, 64, or 128 PCM sample blocks (256..4096 samples).
        if (frame.HasNonZeroFixedBit || frame.HasInvalidExtension)
        {
            return false;
        }

        if (frame.IsNormalFrame && frame.PcmBlocks is not (8 or 16 or 32 or 64 or 128))
        {
            return false;
        }

        if (frame.BaseSampleRate != 48_000 || frame.SampleRate is not (48_000 or 96_000))
        {
            return false;
        }

        var totalChannels = frame.ChannelCount + frame.LfeCount;
        var maxChannels = frame.HasXCh ? 7 : 6;
        if (totalChannels < 1 || totalChannels > maxChannels)
        {
            return false;
        }

        if (frame.IsVbr || frame.IsOpenBitRate)
        {
            return false;
        }

        return frame.NominalBitRate is > 0 and <= BdMaxCoreBitrate;
    }

    internal static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data)
    {
        var crc = Crc16CcittSeed;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ Crc16CcittPolynomial)
                    : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    internal static bool VerifyCrc16Ccitt(ReadOnlySpan<byte> dataWithTrailingCrc)
    {
        return dataWithTrailingCrc.Length >= 2 && ComputeCrc16Ccitt(dataWithTrailingCrc) == 0;
    }

    internal static bool HasTrailingSyncPrefix(ReadOnlySpan<byte> data, byte b0, byte b1, byte b2)
    {
        if (data.IsEmpty)
        {
            return false;
        }

        if (data[^1] == b0)
        {
            return true;
        }

        if (data.Length >= 2 && data[^2] == b0 && data[^1] == b1)
        {
            return true;
        }

        return data.Length >= 3 && data[^3] == b0 && data[^2] == b1 && data[^1] == b2;
    }

    private static PendingCoreState CreateAndAttachState(TSAudioStream stream)
    {
        var state = new PendingCoreState { PesPacketsScanned = 1 };
        stream.ExtendedData = state;
        return state;
    }

    private static void SaveCarryOver(PendingCoreState state, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            state.CarryOverBytes = null;
            return;
        }

        var keep = Math.Min(data.Length, MaxCarryOverBytes);
        state.CarryOverBytes = [.. data[^keep..]];
    }

    private static void ApplyCoreFrame(
        TSAudioStream stream,
        in ParsedCoreFrame frame,
        long fallbackBitrate,
        bool allowFinalize,
        bool attachExtendedMetadata = true)
    {
        stream.SampleRate = frame.SampleRate;
        stream.ChannelCount = frame.ChannelCount;
        stream.LFE = frame.LfeCount;
        stream.BitDepth = frame.BitDepth;
        stream.DialNorm = frame.DialNorm;
        if (frame.AudioMode != TSAudioMode.Unknown)
        {
            stream.AudioMode = frame.AudioMode;
        }

        long resolvedBitRate;
        bool canInitialize;

        if (frame.IsVbr)
        {
            resolvedBitRate = 0;
            stream.BitRate = 0;
            stream.IsVBR = true;
            canInitialize = true;
        }
        else if (frame.IsOpenBitRate)
        {
            resolvedBitRate = fallbackBitrate > 0
                ? fallbackBitrate
                : frame.FrameSamples > 0
                    ? (long)Math.Round(frame.FrameSizeBytes * 8.0 * frame.BaseSampleRate / frame.FrameSamples)
                    : 0L;
            stream.BitRate = resolvedBitRate;
            stream.IsVBR = false;
            canInitialize = resolvedBitRate > 0;
        }
        else
        {
            resolvedBitRate = frame.NominalBitRate;
            stream.BitRate = resolvedBitRate;
            stream.IsVBR = false;
            canInitialize = resolvedBitRate > 0;
        }

        if (!allowFinalize || !canInitialize)
        {
            return;
        }

        if (attachExtendedMetadata)
        {
            stream.ExtendedData = new DtsCoreMetadata(
                SampleRate: frame.SampleRate,
                BaseSampleRate: frame.BaseSampleRate,
                ChannelCount: frame.ChannelCount,
                LfeCount: frame.LfeCount,
                BitDepth: frame.BitDepth,
                DialNorm: frame.DialNorm,
                BitRate: resolvedBitRate,
                IsVbr: frame.IsVbr,
                HasEsMatrix: frame.HasEsMatrix,
                HasXCh: frame.HasXCh,
                HasXXCh: frame.HasXXCh,
                HasX96: frame.HasX96,
                IsBdCompliant: EvaluateBdCompliance(in frame));
        }

        stream.IsInitialized = true;
    }

    private static void InspectCoreExtensions(
        ReadOnlySpan<byte> coreBody,
        int coreBodyStartOffset,
        int declaredCoreFrameBytes,
        ref bool hasXCh,
        ref bool hasXXCh,
        ref bool hasX96,
        out int xxchAddedChannels)
    {
        xxchAddedChannels = 0;

        // Scan backwards from the end of the core frame (matching ETSI TS 102 114 Clause 6.3.1 & FFmpeg dca_core.c)
        // so pseudo-sync patterns inside compressed audio are rejected via end-distance checks.
        for (var i = coreBody.Length - 4; i >= 0; i--)
        {
            var word = BinaryPrimitives.ReadUInt32BigEndian(coreBody.Slice(i, 4));
            var coreOffset = coreBodyStartOffset + i;
            var distToFrameEnd = declaredCoreFrameBytes - coreOffset;

            switch (word)
            {
                case SyncWordXCh:
                    if (!hasXCh && coreBody.Length - i >= 6 && distToFrameEnd >= MinCoreFrameSizeBytes - 1)
                    {
                        var xchReader = new DtsBitReader(coreBody[i..]);
                        _ = xchReader.TrySkipBits(32);
                        if (xchReader.TryReadBits(10, out var xchFsize) &&
                            xchReader.TryReadBits(4, out var xchAmode) &&
                            xchAmode == 1)
                        {
                            // ETSI TS 102 114 Section 6.3.1 places XCh last and mandates distance validation
                            // against the declared core frame end (retaining FSIZE and FSIZE+1 legacy conventions).
                            var xchBytes = (int)xchFsize + 1;
                            if (xchBytes >= MinCoreFrameSizeBytes &&
                                (xchBytes == distToFrameEnd || xchBytes - 1 == distToFrameEnd))
                            {
                                hasXCh = true;
                            }
                        }
                    }
                    break;

                case SyncWordX96:
                    if (!hasX96 && coreBody.Length - i >= 6 && distToFrameEnd >= MinCoreFrameSizeBytes - 1)
                    {
                        var x96Reader = new DtsBitReader(coreBody[i..]);
                        _ = x96Reader.TrySkipBits(32);
                        if (x96Reader.TryReadBits(12, out var x96Fsize))
                        {
                            var x96Bytes = (int)x96Fsize + 1;
                            if (x96Bytes >= MinCoreFrameSizeBytes &&
                                (x96Bytes == distToFrameEnd || x96Bytes - 1 == distToFrameEnd))
                            {
                                hasX96 = true;
                            }
                        }
                    }
                    break;

                case SyncWordXXCh:
                    if (!hasXXCh && TryParseXXChAddedChannels(coreBody[i..], out var parsedXxchChs))
                    {
                        hasXXCh = true;
                        xxchAddedChannels = parsedXxchChs;
                    }
                    break;
            }
        }
    }

    private static bool TryParseXXChAddedChannels(ReadOnlySpan<byte> xxchSlice, out int addedChannels)
    {
        addedChannels = 0;
        if (xxchSlice.Length < 8)
        {
            return false;
        }

        // ETSI TS 102 114 Clause 6.4 XXCH Frame Header:
        // SYNCXXCh (32), nuHeaderSizeXXCh (6)+1, bCRCPresent4ChSetHeaderXXCh (1),
        // nuBits4SpkrMaskXXCh (5)+1, nuNumChSetsInXXCH (2)+1, nuChSetFsizeXXCh[n] (14)+1.
        var reader = new DtsBitReader(xxchSlice);
        _ = reader.TrySkipBits(32);
        if (!reader.TryReadBits(6, out var hdrSizeMinus1) ||
            !reader.TrySkipBits(1) || // bCRCPresent4ChSetHeaderXXCh
            !reader.TryReadBits(5, out var spkrMaskBitsMinus1) ||
            !reader.TryReadBits(2, out var numChSetsMinus1))
        {
            return false;
        }

        var hdrSizeBytes = (int)hdrSizeMinus1 + 1;
        var numChSets = (int)numChSetsMinus1 + 1;
        _ = spkrMaskBitsMinus1;
        if (hdrSizeBytes < 7 ||
            hdrSizeBytes > xxchSlice.Length ||
            !VerifyCrc16Ccitt(xxchSlice.Slice(4, hdrSizeBytes - 4)))
        {
            return false;
        }

        Span<int> chSetSizes = stackalloc int[4];
        for (var i = 0; i < numChSets; i++)
        {
            if (!reader.TryReadBits(14, out var fsizeMinus1))
            {
                return false;
            }

            chSetSizes[i] = (int)fsizeMinus1 + 1;
        }

        var chSetOffset = hdrSizeBytes;
        var totalAdded = 0;
        for (var i = 0; i < numChSets; i++)
        {
            if (chSetOffset + 2 > xxchSlice.Length)
            {
                break;
            }

            var csReader = new DtsBitReader(xxchSlice[chSetOffset..]);
            // XXCH Channel Set Header starts with nuChSetHeaderSizeXXCh (7 bits) + 1, nuChInChSetXXCh (3 bits) + 1.
            if (!csReader.TrySkipBits(7) || !csReader.TryReadBits(3, out var chInSetMinus1))
            {
                break;
            }

            totalAdded += (int)chInSetMinus1 + 1;
            chSetOffset += chSetSizes[i];
        }

        if (totalAdded <= 0)
        {
            return false;
        }

        addedChannels = totalAdded;
        return true;
    }
}

internal ref struct DtsBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bitPos;

    public DtsBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bitPos = 0;
    }

    public int BitPosition => _bitPos;

    public int BitsRemaining => _data.Length * 8 - _bitPos;

    public bool TrySkipBits(int count)
    {
        if (count < 0 || BitsRemaining < count)
        {
            return false;
        }

        _bitPos += count;
        return true;
    }

    public void AlignToByte()
    {
        var rem = _bitPos & 7;
        if (rem != 0)
        {
            _bitPos += 8 - rem;
        }
    }

    public bool TrySeekBit(int bitPosition)
    {
        if ((uint)bitPosition > (uint)(_data.Length * 8))
        {
            return false;
        }

        _bitPos = bitPosition;
        return true;
    }

    public bool TryReadBool(out bool value)
    {
        if (!TryReadBits(1, out var bit))
        {
            value = false;
            return false;
        }

        value = bit != 0;
        return true;
    }

    public bool TryReadBits(int count, out uint value)
    {
        if (count == 0)
        {
            value = 0;
            return true;
        }

        if ((uint)count > 32 || BitsRemaining < count)
        {
            value = 0;
            return false;
        }

        ulong acc = 0;
        var remaining = count;
        var bitOffset = _bitPos;

        while (remaining > 0)
        {
            var byteIdx = bitOffset >> 3;
            var bitInByte = bitOffset & 7;
            var take = Math.Min(8 - bitInByte, remaining);
            var shift = 8 - bitInByte - take;
            var mask = (1U << take) - 1U;
            var chunk = ((uint)_data[byteIdx] >> shift) & mask;

            acc = (acc << take) | chunk;
            bitOffset += take;
            remaining -= take;
        }

        _bitPos = bitOffset;
        value = (uint)acc;
        return true;
    }
}
