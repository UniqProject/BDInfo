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
using System.Numerics;

namespace BDInfoLib.BDROM;

public static class TSCodecAC3
{
    private const ushort Ac3SyncWord = 0x0B77;
    private const ushort EmdfSyncWord = 0x5838;
    private const ushort Crc16Polynomial = 0x8005;

    private const int MinSyncFrameHeaderBytes = 6;
    private const int MaxSubstreams = 8;
    private const int MaxInitPesPackets = 16;

    private const byte Ac3MinBsid = 1;
    private const byte Ac3AlternateSyntaxBsid = 6;
    private const byte Ac3MaxStandardBsid = 8;
    private const byte Eac3MinBsid = 11;
    private const byte Eac3MaxBsid = 16;

    private const byte AcModDualMono = 0;
    private const byte AcModStereo = 2;
    private const byte DolbySurroundEncoded = 2;
    private const byte DolbySurroundExEncoded = 2;

    private const uint EmdfPayloadEnd = 0;
    private const uint EmdfPayloadOamd = 11;
    private const uint EmdfPayloadJoc = 14;
    private const uint EmdfExtendedPayloadId = 0x1F;
    private const uint MinJocPayloadBytes = 4;
    private const uint MaxJocDmxConfigIndex = 4;
    private const uint MaxJocNumObjectsBits = 15;
    private const uint MaxAtmosComplexityIndex = 16;
    private const ulong MaxVariableBitsValue = 0x00FF_FFFFUL;

    // ETSI TS 103 420 Table 12 10-bit standard bed_channel_assignment[] masks (LSB = index 0, MSB = index 9).
    private const uint StdBedSingleChannelMask = 1U << 1; // RC_C
    private const uint StdBedPairedChannelMask =
        (1U << 0) | // RC_L / RC_R
        (1U << 3) | // RC_LS / RC_RS
        (1U << 4) | // RC_TFL / RC_TFR
        (1U << 5) | // RC_TBL / RC_TBR (RC_LB / RC_RB)
        (1U << 6) | // RC_TSL / RC_TSR
        (1U << 7) | // RC_HFL / RC_HFR
        (1U << 8);  // RC_LW / RC_RW
    private const uint StdBedLfeChannelMask =
        (1U << 2) | // RC_LFE
        (1U << 9);  // RC_LFE2

    // ETSI TS 103 420 Table 13 Intermediate Spatial Format channel counts (indices 0..4 fit <= 16 E-AC-3 JOC elements).
    private static ReadOnlySpan<byte> IsfChannelCounts => [4, 8, 10, 14, 15];

    // ETSI TS 103 420 Table 50 number of JOC parameter bands (joc_num_bands_idx 0..7).
    private static ReadOnlySpan<byte> JocParameterBands => [1, 3, 5, 7, 9, 12, 15, 23];

    // ATSC A/52 Table 5.18 nominal bitrates in kbps (frmsizecod >> 1, indices 0..18).
    private static ReadOnlySpan<ushort> Ac3BitratesKbps =>
    [
        32, 40, 48, 56, 64, 80, 96, 112, 128, 160,
        192, 224, 256, 320, 384, 448, 512, 576, 640
    ];

    // ATSC A/52 Table 5.18 16-bit frame sizes for 44.1 kHz (fscod == 1, frmsizecod 0..37).
    private static ReadOnlySpan<ushort> Ac3FrameWords441 =>
    [
        69, 70, 87, 88, 104, 105, 121, 122, 139, 140,
        174, 175, 208, 209, 243, 244, 278, 279, 348, 349,
        417, 418, 487, 488, 557, 558, 696, 697, 835, 836,
        975, 976, 1114, 1115, 1253, 1254, 1393, 1394
    ];

    // ETSI TS 102 366 Table E.2 blocks per syncframe (numblkscod 0..3).
    private static ReadOnlySpan<byte> Eac3BlocksPerFrame => [1, 2, 3, 6];

    // ETSI TS 102 366 Table E.5 16-bit custom channel map (bit 0 = MSB 0x8000, bit 15 = LSB 0x0001).
    [Flags]
    internal enum Eac3ChannelMap : ushort
    {
        NONE = 0,
        L = 1 << 15,
        C = 1 << 14,
        R = 1 << 13,
        LS = 1 << 12,
        RS = 1 << 11,
        LC_RC = 1 << 10,
        LRS_RRS = 1 << 9,
        CS = 1 << 8,
        TS = 1 << 7,
        LSD_RSD = 1 << 6,
        LW_RW = 1 << 5,
        VHL_VHR = 1 << 4,
        VHC = 1 << 3,
        LTS_RTS = 1 << 2,
        LFE2 = 1 << 1,
        LFE = 1 << 0,

        SINGLE_CHANNEL_MASK = L | C | R | LS | RS | CS | TS | VHC,
        PAIRED_CHANNEL_MASK = LC_RC | LRS_RRS | LSD_RSD | LW_RW | VHL_VHR | LTS_RTS,
        LFE_CHANNEL_MASK = LFE2 | LFE
    }

    private enum Eac3StreamType : byte
    {
        INDEPENDENT = 0,
        DEPENDENT = 1,
        AC3_CONVERTED = 2,
        RESERVED = 3
    }

    private readonly record struct ParsedSyncFrame(
        bool IsEac3,
        Eac3StreamType Eac3Type,
        byte SubstreamId,
        byte AcMod,
        bool LfeOn,
        int SampleRate,
        int FrameSizeBytes,
        long BitRate,
        int DialNorm,
        TSAudioMode AudioMode,
        bool HasCustomChannelMap,
        Eac3ChannelMap CustomChannelMap,
        bool HasAtmos,
        int AtmosObjectCount)
    {
        public bool IsDependent => IsEac3 && Eac3Type == Eac3StreamType.DEPENDENT;

        public Eac3ChannelMap EffectiveChannelMap =>
            HasCustomChannelMap ? CustomChannelMap : GetStandardChannelMask(AcMod, LfeOn);
    }

    private sealed class PendingStreamState
    {
        public int PesPacketsScanned;
        public ParsedSyncFrame? CoreFrame;
        public byte ActiveIndependentProgramId;
        public readonly ParsedSyncFrame?[] DependentSubstreams = new ParsedSyncFrame?[MaxSubstreams];
        public byte SeenDependentMask;

        public bool TryAddDependent(in ParsedSyncFrame frame)
        {
            if (frame.SubstreamId >= MaxSubstreams)
            {
                return false;
            }

            var bit = (byte)(1 << frame.SubstreamId);
            if ((SeenDependentMask & bit) != 0)
            {
                if (frame.HasAtmos &&
                    DependentSubstreams[frame.SubstreamId] is { } existing &&
                    (!existing.HasAtmos || frame.AtmosObjectCount > existing.AtmosObjectCount))
                {
                    DependentSubstreams[frame.SubstreamId] = existing with
                    {
                        HasAtmos = true,
                        AtmosObjectCount = Math.Max(existing.AtmosObjectCount, frame.AtmosObjectCount)
                    };
                }

                return false;
            }

            DependentSubstreams[frame.SubstreamId] = frame;
            SeenDependentMask |= bit;
            return true;
        }
    }

    public static void Scan(TSAudioStream? stream, TSStreamBuffer? buffer, ref string? tag)
    {
        if (stream is null || buffer is null || stream.IsInitialized)
        {
            return;
        }

        buffer.BSResetBits();
        var data = buffer.UnreadSpan;
        if (data.Length < MinSyncFrameHeaderBytes)
        {
            return;
        }

        if (!TryFindFirstSyncFrame(data, out var offset, out var firstFrame))
        {
            return;
        }

        var state = stream.ExtendedData as PendingStreamState;
        if (state is not null)
        {
            state.PesPacketsScanned++;
        }

        var consumedBytes = offset;
        var currentFrame = firstFrame;
        var hasCurrent = true;

        while (hasCurrent)
        {
            consumedBytes = Math.Min(data.Length, offset + currentFrame.FrameSizeBytes);

            if (stream.StreamType != TSStreamType.AC3_PLUS_AUDIO)
            {
                var acceptsEac3 = stream.StreamType == TSStreamType.AC3_PLUS_SECONDARY_AUDIO;
                if (currentFrame is { IsDependent: false, SubstreamId: 0 } &&
                    (!currentFrame.IsEac3 || acceptsEac3))
                {
                    ApplyIndependentFrame(stream, in currentFrame);
                    FinalizeInitialized(stream);
                    break;
                }
            }
            else if (ProcessAc3PlusFrame(stream, ref state, in currentFrame))
            {
                FinalizeInitialized(stream);
                break;
            }

            var nextOffset = offset + currentFrame.FrameSizeBytes;
            if (nextOffset + MinSyncFrameHeaderBytes <= data.Length &&
                TryParseSyncFrameAt(data, nextOffset, isUnalignedSearch: false, out var nextFrame))
            {
                offset = nextOffset;
                currentFrame = nextFrame;
            }
            else
            {
                hasCurrent = false;
            }
        }

        if (stream is { IsInitialized: false, StreamType: TSStreamType.AC3_PLUS_AUDIO } &&
            state is { CoreFrame: { } core })
        {
            if (state.SeenDependentMask != 0)
            {
                ApplyCombinedCoreAndDependents(stream, in core, state);
                FinalizeInitialized(stream);
            }
            else if (state.PesPacketsScanned >= MaxInitPesPackets)
            {
                // Max packet threshold reached without dependent substreams.
                ApplyIndependentFrame(stream, in core);
                FinalizeInitialized(stream);
            }
        }

        if (consumedBytes > 0)
        {
            buffer.BSSkipBytes(consumedBytes);
        }
    }

    internal static void CompleteStreamAtEof(TSAudioStream? stream)
    {
        if (stream is not { StreamType: TSStreamType.AC3_PLUS_AUDIO, IsInitialized: false, ExtendedData: PendingStreamState state })
        {
            return;
        }

        if (state.CoreFrame is not { } core)
        {
            stream.ExtendedData = null;
            return;
        }

        if (state.SeenDependentMask != 0)
        {
            ApplyCombinedCoreAndDependents(stream, in core, state);
        }
        else
        {
            ApplyIndependentFrame(stream, in core);
        }

        FinalizeInitialized(stream);
    }

    internal static Eac3ChannelMap GetStandardChannelMask(byte acmod, bool lfeOn)
    {
        var mask = acmod switch
        {
            0 => Eac3ChannelMap.L | Eac3ChannelMap.R,
            1 => Eac3ChannelMap.C,
            2 => Eac3ChannelMap.L | Eac3ChannelMap.R,
            3 => Eac3ChannelMap.L | Eac3ChannelMap.C | Eac3ChannelMap.R,
            4 => Eac3ChannelMap.L | Eac3ChannelMap.R | Eac3ChannelMap.CS,
            5 => Eac3ChannelMap.L | Eac3ChannelMap.C | Eac3ChannelMap.R | Eac3ChannelMap.CS,
            6 => Eac3ChannelMap.L | Eac3ChannelMap.R | Eac3ChannelMap.LS | Eac3ChannelMap.RS,
            7 => Eac3ChannelMap.L | Eac3ChannelMap.C | Eac3ChannelMap.R | Eac3ChannelMap.LS | Eac3ChannelMap.RS,
            _ => Eac3ChannelMap.NONE
        };

        if (lfeOn)
        {
            mask |= Eac3ChannelMap.LFE;
        }

        return mask;
    }

    internal static Eac3ChannelMap CombineChannelMasks(Eac3ChannelMap coreMask, Eac3ChannelMap dependentMask)
    {
        // ETSI TS 102 366 / Dolby BD 7.1 convention: Lsd/Rsd in a dependent substream replaces core Ls/Rs.
        if ((dependentMask & Eac3ChannelMap.LSD_RSD) != 0)
        {
            coreMask &= ~(Eac3ChannelMap.LS | Eac3ChannelMap.RS);
        }

        return coreMask | dependentMask;
    }

    internal static (int FullRangeChannels, int LfeChannels) CountChannels(Eac3ChannelMap mask)
    {
        var singleCount = BitOperations.PopCount((uint)(mask & Eac3ChannelMap.SINGLE_CHANNEL_MASK));
        var pairCount = BitOperations.PopCount((uint)(mask & Eac3ChannelMap.PAIRED_CHANNEL_MASK));
        var lfeCount = BitOperations.PopCount((uint)(mask & Eac3ChannelMap.LFE_CHANNEL_MASK));
        return (singleCount + pairCount * 2, lfeCount);
    }

    internal static ushort ComputeCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var currentByte in data)
        {
            crc ^= (ushort)(currentByte << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ Crc16Polynomial)
                    : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    internal static bool TryScanLegacyAc3Core(
        TSAudioStream coreStream,
        ReadOnlySpan<byte> data,
        out int consumedEndOffset)
    {
        consumedEndOffset = 0;
        var searchLimit = data.Length - MinSyncFrameHeaderBytes;
        for (var idx = 0; idx <= searchLimit; idx++)
        {
            if (data[idx] != 0x0B)
            {
                var next0B = data[idx..].IndexOf((byte)0x0B);
                if (next0B < 0 || idx + next0B > searchLimit)
                {
                    break;
                }

                idx += next0B;
            }

            if (data[idx + 1] != 0x77 ||
                !TryParseSyncFrameAt(data, idx, isUnalignedSearch: idx > 0, out var frame) ||
                frame.IsEac3)
            {
                continue;
            }

            ApplyIndependentFrame(coreStream, in frame);
            FinalizeInitialized(coreStream);
            consumedEndOffset = Math.Min(data.Length, idx + frame.FrameSizeBytes);
            return true;
        }

        return false;
    }

    private static bool ProcessAc3PlusFrame(
        TSAudioStream stream,
        ref PendingStreamState? state,
        in ParsedSyncFrame frame)
    {
        if (!frame.IsDependent)
        {
            state ??= CreateAndAttachState(stream);

            // ETSI TS 102 366 §E.1.2.3: independent substreams with substreamid 1..7 are separate audio programs.
            if (frame.SubstreamId != 0)
            {
                state.ActiveIndependentProgramId = frame.SubstreamId;
                return false;
            }

            state.ActiveIndependentProgramId = 0;

            if (state.CoreFrame is { } existingCore)
            {
                // A second Program 0 independent frame arrived: the previous access unit is complete.
                var sameProgramFormat =
                    frame.IsEac3 == existingCore.IsEac3 &&
                    frame.SampleRate == existingCore.SampleRate &&
                    frame.EffectiveChannelMap == existingCore.EffectiveChannelMap;

                var mergedCore = sameProgramFormat &&
                                 frame.HasAtmos &&
                                 (!existingCore.HasAtmos || frame.AtmosObjectCount > existingCore.AtmosObjectCount)
                    ? existingCore with
                    {
                        HasAtmos = true,
                        AtmosObjectCount = Math.Max(existingCore.AtmosObjectCount, frame.AtmosObjectCount)
                    }
                    : existingCore;

                if (state.SeenDependentMask != 0)
                {
                    ApplyCombinedCoreAndDependents(stream, in mergedCore, state);
                }
                else
                {
                    ApplyIndependentFrame(stream, in mergedCore);
                }

                return true;
            }

            state.CoreFrame = frame;

            // Populate core properties immediately so 1-packet clips already carry valid metadata.
            ApplyIndependentFrame(stream, in frame);

            if (state.SeenDependentMask == 0)
            {
                return false;
            }

            ApplyCombinedCoreAndDependents(stream, in frame, state);
            return true;
        }

        state ??= CreateAndAttachState(stream);
        if (state.ActiveIndependentProgramId != 0)
        {
            return false;
        }

        _ = state.TryAddDependent(in frame);

        if (state.CoreFrame is { } activeCore)
        {
            ApplyCombinedCoreAndDependents(stream, in activeCore, state);
        }

        return false;
    }

    private static PendingStreamState CreateAndAttachState(TSAudioStream stream)
    {
        var state = new PendingStreamState { PesPacketsScanned = 1 };
        stream.ExtendedData = state;
        return state;
    }

    private static void FinalizeInitialized(TSAudioStream stream)
    {
        if (stream.ExtendedData is PendingStreamState)
        {
            stream.ExtendedData = null;
        }

        stream.IsInitialized = true;
    }

    private static void ApplyIndependentFrame(TSAudioStream stream, in ParsedSyncFrame frame)
    {
        var (fullRange, lfe) = CountChannels(frame.EffectiveChannelMap);
        stream.SampleRate = frame.SampleRate;
        stream.ChannelCount = fullRange;
        stream.LFE = lfe;
        stream.BitRate = frame.BitRate;
        stream.AudioMode = frame.AudioMode;
        stream.HasExtensions = frame.HasAtmos;
        stream.AtmosObjectCount = frame.HasAtmos ? frame.AtmosObjectCount : 0;
        stream.CoreStream = null;
        stream.IsVBR = false;

        if (stream.StreamType != TSStreamType.AC3_PLUS_SECONDARY_AUDIO)
        {
            stream.DialNorm = frame.DialNorm;
        }
    }

    private static void ApplyCombinedCoreAndDependents(
        TSAudioStream stream,
        in ParsedSyncFrame coreFrame,
        PendingStreamState state)
    {
        var coreStream = CreateCoreAudioStream(stream, in coreFrame);

        var combinedMask = coreFrame.EffectiveChannelMap;
        var totalBitRate = coreFrame.BitRate;
        var hasAtmos = coreFrame.HasAtmos;
        var atmosObjectCount = coreFrame.HasAtmos ? coreFrame.AtmosObjectCount : 0;
        var dependentDialNorm = 0;
        var primaryDepAudioMode = TSAudioMode.Unknown;
        var hasPrimaryDep = false;

        for (var i = 0; i < MaxSubstreams; i++)
        {
            if (state.DependentSubstreams[i] is not { } dep)
            {
                continue;
            }

            combinedMask = CombineChannelMasks(combinedMask, dep.EffectiveChannelMap);
            totalBitRate += dep.BitRate;
            hasAtmos |= dep.HasAtmos;
            if (dep.HasAtmos && dep.AtmosObjectCount > atmosObjectCount)
            {
                atmosObjectCount = dep.AtmosObjectCount;
            }

            if (hasPrimaryDep)
            {
                continue;
            }

            hasPrimaryDep = true;
            dependentDialNorm = dep.DialNorm;
            primaryDepAudioMode = dep.AudioMode;
        }

        var (fullRange, lfe) = CountChannels(combinedMask);

        stream.CoreStream = coreStream;
        stream.SampleRate = coreFrame.SampleRate;
        stream.ChannelCount = fullRange;
        stream.LFE = lfe;
        stream.BitRate = totalBitRate;
        stream.HasExtensions = hasAtmos;
        stream.AtmosObjectCount = hasAtmos ? atmosObjectCount : 0;
        stream.IsVBR = false;

        stream.AudioMode = fullRange switch
        {
            2 => primaryDepAudioMode != TSAudioMode.Unknown ? primaryDepAudioMode : TSAudioMode.Stereo,
            4 or 5 when primaryDepAudioMode == TSAudioMode.Extended => TSAudioMode.Extended,
            _ => TSAudioMode.Unknown
        };

        if (stream.StreamType != TSStreamType.AC3_PLUS_SECONDARY_AUDIO)
        {
            stream.DialNorm = dependentDialNorm != 0 ? dependentDialNorm : coreFrame.DialNorm;
        }
    }

    private static TSAudioStream CreateCoreAudioStream(TSAudioStream parent, in ParsedSyncFrame coreFrame)
    {
        var (fullRange, lfe) = CountChannels(coreFrame.EffectiveChannelMap);
        var core = new TSAudioStream
        {
            PID = parent.PID,
            StreamType = coreFrame.IsEac3 ? TSStreamType.AC3_PLUS_AUDIO : TSStreamType.AC3_AUDIO,
            LanguageCode = parent.LanguageCode,
            ChannelLayout = parent.ChannelLayout,
            SampleRate = coreFrame.SampleRate,
            ChannelCount = fullRange,
            LFE = lfe,
            BitRate = coreFrame.BitRate,
            DialNorm = coreFrame.DialNorm,
            AudioMode = coreFrame.AudioMode,
            HasExtensions = coreFrame.HasAtmos,
            AtmosObjectCount = coreFrame.HasAtmos ? coreFrame.AtmosObjectCount : 0,
            IsVBR = false,
            IsInitialized = true
        };

        if (parent.Descriptors is not { Count: > 0 })
        {
            return core;
        }

        core.Descriptors = new List<TSDescriptor>(parent.Descriptors.Count);
        foreach (var descriptor in parent.Descriptors)
        {
            core.Descriptors.Add(descriptor.Clone());
        }

        return core;
    }

    private static bool TryFindFirstSyncFrame(
        ReadOnlySpan<byte> data,
        out int foundOffset,
        out ParsedSyncFrame frame)
    {
        var searchLimit = data.Length - MinSyncFrameHeaderBytes;
        for (var idx = 0; idx <= searchLimit; idx++)
        {
            if (data[idx] != 0x0B)
            {
                var next0B = data[idx..].IndexOf((byte)0x0B);
                if (next0B < 0 || idx + next0B > searchLimit)
                {
                    break;
                }

                idx += next0B;
            }

            if (data[idx + 1] != 0x77 ||
                !TryParseSyncFrameAt(data, idx, isUnalignedSearch: idx > 0, out frame))
            {
                continue;
            }

            foundOffset = idx;
            return true;
        }

        foundOffset = 0;
        frame = default;
        return false;
    }

    private static bool TryParseSyncFrameAt(
        ReadOnlySpan<byte> data,
        int offset,
        bool isUnalignedSearch,
        out ParsedSyncFrame frame)
    {
        frame = default;
        var candidate = data[offset..];
        if (candidate.Length < MinSyncFrameHeaderBytes ||
            BinaryPrimitives.ReadUInt16BigEndian(candidate) != Ac3SyncWord)
        {
            return false;
        }

        var bsid = (byte)((candidate[5] >> 3) & 0x1F);
        var parsed = bsid switch
        {
            >= Ac3MinBsid and <= Ac3MaxStandardBsid => TryParseAc3SyncFrame(candidate, out frame),
            >= Eac3MinBsid and <= Eac3MaxBsid => TryParseEac3SyncFrame(candidate, out frame),
            _ => false
        };

        if (parsed && ValidateFrameBoundary(candidate, frame.FrameSizeBytes, isUnalignedSearch))
        {
            return true;
        }

        frame = default;
        return false;
    }

    private static bool ValidateFrameBoundary(
        ReadOnlySpan<byte> candidate,
        int frameSizeBytes,
        bool isUnalignedSearch)
    {
        if (candidate.Length < frameSizeBytes)
        {
            return false;
        }

        var hasNextSyncBytes = candidate.Length >= frameSizeBytes + 2;
        var nextIsSyncWord = hasNextSyncBytes &&
                             BinaryPrimitives.ReadUInt16BigEndian(candidate.Slice(frameSizeBytes, 2)) == Ac3SyncWord;

        if (isUnalignedSearch)
        {
            // Mid-buffer sync recovery requires full frame verified by next syncword or valid CRC-16.
            return nextIsSyncWord || ComputeCrc16(candidate[2..frameSizeBytes]) == 0;
        }

        if (!hasNextSyncBytes || nextIsSyncWord)
        {
            return true;
        }

        // Trailing bytes exist after the frame in the same PES packet and do not start another syncframe:
        // accept if CRC-16 passes or trailing bytes are PES zero/0xFF padding; reject non-AC3 collisions (e.g. MLP).
        return ComputeCrc16(candidate[2..frameSizeBytes]) == 0 ||
               IsPaddingBytes(candidate[frameSizeBytes..]);
    }

    private static bool IsPaddingBytes(ReadOnlySpan<byte> trailing)
    {
        var first = trailing[0];
        if (first is not (0x00 or 0xFF))
        {
            return false;
        }

        foreach (var b in trailing)
        {
            if (b != first)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseAc3SyncFrame(ReadOnlySpan<byte> candidate, out ParsedSyncFrame frame)
    {
        frame = default;

        // First examine header size fields to slice to at most frameSizeBytes.
        var srCode = (byte)((candidate[4] >> 6) & 0x03);
        var frameSizeCode = (byte)(candidate[4] & 0x3F);
        if (srCode >= 3 || frameSizeCode >= Ac3FrameWords441.Length)
        {
            return false;
        }

        var sampleRate = srCode switch
        {
            0 => 48000,
            1 => 44100,
            _ => 32000
        };

        var bitrateKbps = Ac3BitratesKbps[frameSizeCode >> 1];
        var frameSizeWords = srCode switch
        {
            0 => bitrateKbps * 2,
            1 => Ac3FrameWords441[frameSizeCode],
            _ => bitrateKbps * 3
        };
        var frameSizeBytes = frameSizeWords * 2;
        if (frameSizeBytes < MinSyncFrameHeaderBytes)
        {
            return false;
        }

        var frameSpan = candidate[..Math.Min(candidate.Length, frameSizeBytes)];
        var reader = new SpanBitReader(frameSpan);

        // Skip syncword (16) + crc1 (16) + fscod (2) + frmsizecod (6) = 40 bits.
        if (!reader.TrySkipBits(40) ||
            !reader.TryReadBits(5, out var bsidRaw) ||
            !reader.TrySkipBits(3) || // bsmod
            !reader.TryReadBits(3, out var acModRaw))
        {
            return false;
        }

        var bsid = (byte)bsidRaw;
        var acMod = (byte)acModRaw;
        var dsurmod = 0U;
        var dsurexmod = 0U;

        if ((acMod & 0x01) != 0 && acMod != 0x01 && !reader.TrySkipBits(2)) // cmixlev
        {
            return false;
        }

        if ((acMod & 0x04) != 0 && !reader.TrySkipBits(2)) // surmixlev
        {
            return false;
        }

        if (acMod == AcModStereo && !reader.TryReadBits(2, out dsurmod))
        {
            return false;
        }

        if (!reader.TryReadBit(out var lfeOn) ||
            !reader.TryReadBits(5, out var dialNormRaw))
        {
            return false;
        }

        if (!TrySkipOptionalField(ref reader, 8) || // compre / compr
            !TrySkipOptionalField(ref reader, 8) || // langcode / langcod
            !TrySkipOptionalField(ref reader, 7))   // audprodie / mixlevel + roomtyp
        {
            return false;
        }

        if (acMod == AcModDualMono)
        {
            if (!reader.TrySkipBits(5) ||               // dialnorm2
                !TrySkipOptionalField(ref reader, 8) || // compr2e / compr2
                !TrySkipOptionalField(ref reader, 8) || // langcod2e / langcod2
                !TrySkipOptionalField(ref reader, 7))   // audprodi2e / mixlevel2 + roomtyp2
            {
                return false;
            }
        }

        // copyrightb (1) + origbs (1) complete the mandatory core AC-3 BSI.
        if (!reader.TrySkipBits(2))
        {
            return false;
        }

        // ATSC A/52 Annex D Alternate Bit Stream Syntax (bsid == 6): optional xbsi1 / xbsi2.
        if (bsid == Ac3AlternateSyntaxBsid &&
            TrySkipOptionalField(ref reader, 14) && // xbsi1e / xbsi1
            reader.TryReadBit(out var xbsi2Exists) &&
            xbsi2Exists &&
            reader.TryReadBits(2, out var parsedDsurex) &&
            reader.TrySkipBits(12)) // dheadphonmod (2) + adconvtyp (1) + xbsi2 (8) + encinfo (1)
        {
            dsurexmod = parsedDsurex;
        }

        var audioMode = ResolveAudioMode(acMod, dsurmod, dsurexmod);
        var dialNorm = dialNormRaw > 0 ? -(int)dialNormRaw : 0;

        frame = new ParsedSyncFrame(
            IsEac3: false,
            Eac3Type: Eac3StreamType.INDEPENDENT,
            SubstreamId: 0,
            AcMod: acMod,
            LfeOn: lfeOn,
            SampleRate: sampleRate,
            FrameSizeBytes: frameSizeBytes,
            BitRate: bitrateKbps * 1000L,
            DialNorm: dialNorm,
            AudioMode: audioMode,
            HasCustomChannelMap: false,
            CustomChannelMap: Eac3ChannelMap.NONE,
            HasAtmos: false,
            AtmosObjectCount: 0);
        return true;
    }

    private static bool TryParseEac3SyncFrame(ReadOnlySpan<byte> candidate, out ParsedSyncFrame frame)
    {
        frame = default;

        var headerReader = new SpanBitReader(candidate);
        if (!headerReader.TrySkipBits(16) || // syncword
            !headerReader.TryReadBits(2, out var strmTypRaw) ||
            !headerReader.TryReadBits(3, out var substreamIdRaw) ||
            !headerReader.TryReadBits(11, out var frmSizRaw))
        {
            return false;
        }

        var streamType = (Eac3StreamType)strmTypRaw;
        if (streamType == Eac3StreamType.RESERVED)
        {
            return false;
        }

        var frameSizeBytes = ((int)frmSizRaw + 1) * 2;
        if (frameSizeBytes < MinSyncFrameHeaderBytes)
        {
            return false;
        }

        var frameSpan = candidate[..Math.Min(candidate.Length, frameSizeBytes)];
        var reader = new SpanBitReader(frameSpan);
        if (!reader.TrySkipBits(32) ||
            !reader.TryReadBits(2, out var fscod))
        {
            return false;
        }

        int sampleRate;
        byte numBlksCod;
        if (fscod == 3)
        {
            if (!reader.TryReadBits(2, out var fscod2) || fscod2 >= 3)
            {
                return false;
            }

            sampleRate = fscod2 switch
            {
                0 => 24000,
                1 => 22050,
                _ => 16000
            };
            numBlksCod = 3;
        }
        else
        {
            if (!reader.TryReadBits(2, out var parsedBlocksCod))
            {
                return false;
            }

            sampleRate = fscod switch
            {
                0 => 48000,
                1 => 44100,
                _ => 32000
            };
            numBlksCod = (byte)parsedBlocksCod;
        }

        if (!reader.TryReadBits(3, out var acModRaw) ||
            !reader.TryReadBit(out var lfeOn) ||
            !reader.TryReadBits(5, out var bsidRaw) ||
            !reader.TryReadBits(5, out var dialNormRaw) ||
            !TrySkipOptionalField(ref reader, 8)) // compre / compr
        {
            return false;
        }

        var acMod = (byte)acModRaw;
        var bsid = (byte)bsidRaw;
        if (bsid is < Eac3MinBsid or > Eac3MaxBsid)
        {
            return false;
        }

        if (acMod == AcModDualMono &&
            (!reader.TrySkipBits(5) || !TrySkipOptionalField(ref reader, 8))) // dialnorm2 + compr2e / compr2
        {
            return false;
        }

        var hasCustomChanMap = false;
        var customChanMap = Eac3ChannelMap.NONE;
        if (streamType == Eac3StreamType.DEPENDENT)
        {
            if (!reader.TryReadBit(out hasCustomChanMap))
            {
                return false;
            }

            if (hasCustomChanMap)
            {
                if (!reader.TryReadBits(16, out var chanMapRaw))
                {
                    return false;
                }

                customChanMap = (Eac3ChannelMap)chanMapRaw;
                if (!IsValidCustomChannelMap(customChanMap, acMod, lfeOn))
                {
                    return false;
                }
            }
        }

        var postCoreBsiBitOffset = reader.BitOffset;

        // Parse extended E-AC-3 BSI (mixmdate, infomdate, addbsi JOC signaling per ETSI TS 103 420).
        TryParseEac3ExtendedBsi(
            reader,
            streamType,
            fscod,
            numBlksCod,
            acMod,
            lfeOn,
            out var dsurmod,
            out var dsurexmod,
            out var hasAddbsiAtmos,
            out var addbsiComplexityIndex);

        var hasEmdfAtmos = DetectEmdfAtmos(
            frameSpan,
            postCoreBsiBitOffset,
            frameSizeBytes,
            addbsiComplexityIndex,
            out var emdfAtmosObjectCount);
        var hasAtmos = hasAddbsiAtmos || hasEmdfAtmos;
        var atmosObjectCount = hasEmdfAtmos ? emdfAtmosObjectCount : 0;

        var actualBlocks = Eac3BlocksPerFrame[numBlksCod];
        var samplesPerFrame = actualBlocks * 256L;
        var bitRate = frameSizeBytes * 8L * sampleRate / samplesPerFrame;
        var audioMode = ResolveAudioMode(acMod, dsurmod, dsurexmod);
        var dialNorm = dialNormRaw > 0 ? -(int)dialNormRaw : 0;

        frame = new ParsedSyncFrame(
            IsEac3: true,
            Eac3Type: streamType,
            SubstreamId: (byte)substreamIdRaw,
            AcMod: acMod,
            LfeOn: lfeOn,
            SampleRate: sampleRate,
            FrameSizeBytes: frameSizeBytes,
            BitRate: bitRate,
            DialNorm: dialNorm,
            AudioMode: audioMode,
            HasCustomChannelMap: hasCustomChanMap,
            CustomChannelMap: customChanMap,
            HasAtmos: hasAtmos,
            AtmosObjectCount: atmosObjectCount);
        return true;
    }

    private static void TryParseEac3ExtendedBsi(
        SpanBitReader reader,
        Eac3StreamType streamType,
        uint fscod,
        byte numBlksCod,
        byte acMod,
        bool lfeOn,
        out uint dsurmod,
        out uint dsurexmod,
        out bool hasAtmos,
        out int complexityIndexOut)
    {
        dsurmod = 0;
        dsurexmod = 0;
        hasAtmos = false;
        complexityIndexOut = 0;

        if (!reader.TryReadBit(out var mixmdatExists))
        {
            return;
        }

        if (mixmdatExists && !TrySkipEac3MixMetadata(ref reader, streamType, numBlksCod, acMod, lfeOn))
        {
            return;
        }

        if (!reader.TryReadBit(out var infomdatExists))
        {
            return;
        }

        var localDsurmod = 0U;
        var localDsurexmod = 0U;
        if (infomdatExists)
        {
            if (!reader.TrySkipBits(5)) // bsmod (3) + copyrightb (1) + origbs (1)
            {
                return;
            }

            switch (acMod)
            {
                case AcModStereo:
                    if (!reader.TryReadBits(2, out localDsurmod) ||
                        !reader.TrySkipBits(2)) // dheadphonmod
                    {
                        return;
                    }
                    break;
                case >= 6:
                    if (!reader.TryReadBits(2, out localDsurexmod))
                    {
                        return;
                    }
                    break;
            }

            if (!TrySkipOptionalField(ref reader, 8)) // audprodie / mixlevel (5) + roomtyp (2) + adconvtyp (1)
            {
                return;
            }

            if (acMod == AcModDualMono && !TrySkipOptionalField(ref reader, 8)) // audprodi2e
            {
                return;
            }

            if (fscod < 3 && !reader.TrySkipBits(1)) // sourcefscod
            {
                return;
            }
        }

        switch (streamType)
        {
            case Eac3StreamType.INDEPENDENT:
                if (numBlksCod != 3 && !reader.TrySkipBits(1)) // convsync
                {
                    return;
                }
                break;
            case Eac3StreamType.AC3_CONVERTED:
            {
                var blkId = true;
                if (numBlksCod != 3 && !reader.TryReadBit(out blkId))
                {
                    return;
                }

                if (blkId && !reader.TrySkipBits(6)) // frmsizecod
                {
                    return;
                }
                break;
            }
            case Eac3StreamType.DEPENDENT:
            case Eac3StreamType.RESERVED:
            default:
                break;
        }

        if (!reader.TryReadBit(out var addbsiExists))
        {
            return;
        }

        // Commit dsurmod / dsurexmod once the entire BSI structure through addbsie has proved structurally valid.
        dsurmod = localDsurmod;
        dsurexmod = localDsurexmod;

        if (!addbsiExists || !reader.TryReadBits(6, out var addbsiLenMinus1))
        {
            return;
        }

        var addbsiBytes = (int)addbsiLenMinus1 + 1;
        if (reader.RemainingBits < addbsiBytes * 8L)
        {
            return;
        }

        // ETSI TS 103 420: addbsi byte 0 = 7 zero reserved bits + flag_ec3_extension_type_a (1),
        // byte 1 = complexity_index_type_a (1..16).
        if (addbsiBytes < 2 ||
            !reader.TryReadBits(8, out var extFlags) ||
            !reader.TryReadBits(8, out var complexityIndex) ||
            extFlags != 0x01 ||
            complexityIndex is < 1 or > MaxAtmosComplexityIndex)
        {
            return;
        }

        hasAtmos = true;
        complexityIndexOut = (int)complexityIndex;
    }

    private static bool TrySkipEac3MixMetadata(
        ref SpanBitReader reader,
        Eac3StreamType streamType,
        byte numBlksCod,
        byte acMod,
        bool lfeOn)
    {
        if (acMod > 2 && !reader.TrySkipBits(2)) // dmixmod
        {
            return false;
        }

        if ((acMod & 0x01) != 0 && acMod > 2 && !reader.TrySkipBits(6)) // ltrtcmixlev (3) + lorocmixlev (3)
        {
            return false;
        }

        if ((acMod & 0x04) != 0 && !reader.TrySkipBits(6)) // ltrtsurmixlev (3) + lorosurmixlev (3)
        {
            return false;
        }

        if (lfeOn && !TrySkipOptionalField(ref reader, 5)) // lfemixlevcode / lfemixlevcod
        {
            return false;
        }

        if (streamType != Eac3StreamType.INDEPENDENT)
        {
            return true;
        }

        if (!TrySkipOptionalField(ref reader, 6)) // pgmscle / pgmscl
        {
            return false;
        }

        if (acMod == AcModDualMono && !TrySkipOptionalField(ref reader, 6)) // pgmscl2e / pgmscl2
        {
            return false;
        }

        if (!TrySkipOptionalField(ref reader, 6) || // extpgmscle / extpgmscl
            !reader.TryReadBits(2, out var mixDef))
        {
            return false;
        }

        switch (mixDef)
        {
            case 0:
                break;
            case 1:
                if (!reader.TrySkipBits(5))
                {
                    return false;
                }
                break;
            case 2:
                if (!reader.TrySkipBits(12))
                {
                    return false;
                }
                break;
            case 3:
                if (!reader.TryReadBits(5, out var mixDefLen) ||
                    !reader.TrySkipBits((mixDefLen + 2L) * 8L))
                {
                    return false;
                }
                break;
        }

        if (acMod < 2)
        {
            if (!TrySkipOptionalField(ref reader, 14)) // paninfoe / panmean (8) + paninfo (6)
            {
                return false;
            }

            if (acMod == AcModDualMono && !TrySkipOptionalField(ref reader, 14)) // paninfo2e
            {
                return false;
            }
        }

        if (!reader.TryReadBit(out var frmMixCfgInfoExists))
        {
            return false;
        }

        if (!frmMixCfgInfoExists)
        {
            return true;
        }

        if (numBlksCod == 0)
        {
            return reader.TrySkipBits(5);
        }

        var blocks = Eac3BlocksPerFrame[numBlksCod];
        for (var blk = 0; blk < blocks; blk++)
        {
            if (!TrySkipOptionalField(ref reader, 5))
            {
                return false;
            }
        }

        return true;
    }

    private static bool DetectEmdfAtmos(
        ReadOnlySpan<byte> frameSpan,
        long startBitOffset,
        int nominalFrameBytes,
        int expectedComplexityIndex,
        out int atmosObjectCount)
    {
        atmosObjectCount = 0;
        var totalBits = frameSpan.Length * 8L;
        if (startBitOffset < 0 || startBitOffset + 32 > totalBits)
        {
            return false;
        }

        var byteIndex = (int)(startBitOffset >> 3);
        var firstSkipBits = (int)(startBitOffset & 7);
        if (byteIndex + 1 >= frameSpan.Length)
        {
            return false;
        }

        var window = (uint)frameSpan[byteIndex];
        for (var nextByteIdx = byteIndex + 1; nextByteIdx < frameSpan.Length; nextByteIdx++)
        {
            window = (window << 8) | frameSpan[nextByteIdx];

            var initialShift = (nextByteIdx - byteIndex) switch
            {
                1 => firstSkipBits == 0 ? 0 : -1,
                2 => firstSkipBits == 0 ? 7 : 8 - firstSkipBits,
                _ => 7
            };

            for (var shift = initialShift; shift >= 0; shift--)
            {
                if (((window >> shift) & 0xFFFFU) != EmdfSyncWord)
                {
                    continue;
                }

                var syncEndBitOffset = (nextByteIdx + 1L) * 8L - shift;
                if (TryParseEmdfContainerForAtmos(
                        frameSpan,
                        syncEndBitOffset,
                        nominalFrameBytes,
                        expectedComplexityIndex,
                        out atmosObjectCount))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseEmdfContainerForAtmos(
        ReadOnlySpan<byte> frameSpan,
        long afterSyncBitOffset,
        int nominalFrameBytes,
        int expectedComplexityIndex,
        out int atmosObjectCount)
    {
        atmosObjectCount = 0;
        var reader = new SpanBitReader(frameSpan, afterSyncBitOffset);
        if (!reader.TryReadBits(16, out var containerSizeBytes))
        {
            return false;
        }

        var elapsedNominalBytes = (int)(afterSyncBitOffset >> 3);
        var maxPlausibleContainerBytes = Math.Max(0, nominalFrameBytes - elapsedNominalBytes);
        if (containerSizeBytes == 0 || containerSizeBytes > maxPlausibleContainerBytes)
        {
            return false;
        }

        var containerReader = reader.CreateBoundedSlice(containerSizeBytes * 8L);

        if (!containerReader.TryReadBits(2, out var emdfVersion))
        {
            return false;
        }

        if (emdfVersion == 3)
        {
            if (!containerReader.TryReadVariableBits(2, out var extraVer))
            {
                return false;
            }

            emdfVersion += extraVer;
        }

        if (emdfVersion != 0)
        {
            return false;
        }

        if (!containerReader.TryReadBits(3, out var keyId))
        {
            return false;
        }

        if (keyId == 0x07 && !containerReader.TryReadVariableBits(3, out _))
        {
            return false;
        }

        var hasValidJoc = false;
        int? matchedOamdObjects = null;
        Span<(uint? GroupId, int DynamicObjects)> seenOamd = stackalloc (uint?, int)[8];
        Span<uint?> seenJocGroups = stackalloc uint?[8];
        var seenOamdCount = 0;
        var seenJocCount = 0;

        while (containerReader.RemainingBits >= 5)
        {
            if (!containerReader.TryReadBits(5, out var payloadId) ||
                payloadId == EmdfPayloadEnd)
            {
                break;
            }

            if (payloadId == EmdfExtendedPayloadId)
            {
                if (!containerReader.TryReadVariableBits(5, out var extPayloadId))
                {
                    break;
                }

                payloadId += extPayloadId;
            }

            if (!TryParseEmdfPayloadConfig(ref containerReader, out var payloadGroupId) ||
                !containerReader.TryReadVariableBits(8, out var payloadSizeBytes) ||
                payloadSizeBytes > containerSizeBytes ||
                containerReader.RemainingBits < payloadSizeBytes * 8L)
            {
                break;
            }

            if (payloadId == EmdfPayloadOamd)
            {
                var oamdReader = containerReader.CreateBoundedSlice(payloadSizeBytes * 8L);
                if (TryParseOamdDynamicObjects(ref oamdReader, expectedComplexityIndex, out var parsedOamdObjects))
                {
                    for (var i = 0; i < seenJocCount; i++)
                    {
                        if (seenJocGroups[i] != payloadGroupId)
                        {
                            continue;
                        }

                        matchedOamdObjects = parsedOamdObjects;
                        break;
                    }

                    if (matchedOamdObjects.HasValue)
                    {
                        break;
                    }

                    if (seenOamdCount < seenOamd.Length)
                    {
                        seenOamd[seenOamdCount++] = (payloadGroupId, parsedOamdObjects);
                    }
                }
            }
            else if (payloadId == EmdfPayloadJoc)
            {
                if (payloadSizeBytes < MinJocPayloadBytes)
                {
                    return false;
                }

                var jocReader = containerReader.CreateBoundedSlice(payloadSizeBytes * 8L);
                if (!TryValidateJocPayload(ref jocReader))
                {
                    return false;
                }

                hasValidJoc = true;
                for (var i = 0; i < seenOamdCount; i++)
                {
                    if (seenOamd[i].GroupId != payloadGroupId)
                    {
                        continue;
                    }

                    matchedOamdObjects = seenOamd[i].DynamicObjects;
                    break;
                }

                if (matchedOamdObjects.HasValue)
                {
                    break;
                }

                if (seenJocCount < seenJocGroups.Length)
                {
                    seenJocGroups[seenJocCount++] = payloadGroupId;
                }
            }

            if (!containerReader.TrySkipBits(payloadSizeBytes * 8L))
            {
                break;
            }
        }

        if (!hasValidJoc)
        {
            return false;
        }

        // ETSI TS 103 420 §8.2 Table 56: only pair OAMD (Payload 11) with a JOC (Payload 14) sharing the same EMDF group_id.
        atmosObjectCount = matchedOamdObjects ?? 0;
        return true;
    }

    private static bool TryParseOamdDynamicObjects(
        ref SpanBitReader oamdReader,
        int expectedComplexityIndex,
        out int dynamicObjectCount)
    {
        dynamicObjectCount = 0;

        // ETSI TS 103 420 §5.5.2 object_audio_metadata_payload() & §8.3.2.2 (E-AC-3 JOC max 16 total audio elements):
        if (!oamdReader.TryReadBits(2, out var oaMdVersion))
        {
            return false;
        }

        if (oaMdVersion == 3)
        {
            if (!oamdReader.TryReadBits(3, out var oaMdVersionExt))
            {
                return false;
            }

            oaMdVersion += oaMdVersionExt;
        }

        if (oaMdVersion != 0 ||
            !oamdReader.TryReadBits(5, out var objectCountBits))
        {
            return false;
        }

        if (objectCountBits == 0x1FU)
        {
            if (!oamdReader.TryReadBits(7, out var objectCountExt))
            {
                return false;
            }

            objectCountBits += objectCountExt;
        }

        var totalObjects = (int)objectCountBits + 1;
        if (totalObjects is < 1 or > (int)MaxAtmosComplexityIndex)
        {
            return false;
        }

        if (expectedComplexityIndex > 0 && totalObjects != expectedComplexityIndex)
        {
            return false;
        }

        // ETSI TS 103 420 §5.5.3 program_assignment():
        if (!oamdReader.TryReadBit(out var dynObjectOnly))
        {
            return false;
        }

        if (dynObjectOnly)
        {
            if (!oamdReader.TryReadBit(out var lfePresent))
            {
                return false;
            }

            var dynOnlyObjects = totalObjects - (lfePresent ? 1 : 0);
            if (dynOnlyObjects <= 0)
            {
                return false;
            }

            dynamicObjectCount = dynOnlyObjects;
            return true;
        }

        // content_description (4 bits, LSB-indexed: 0x1 = bed, 0x2 = ISF, 0x4 = dynamic objects, 0x8 = reserved).
        if (!oamdReader.TryReadBits(4, out var contentDesc))
        {
            return false;
        }

        var hasBed = (contentDesc & 0x1U) != 0;
        var hasIsf = (contentDesc & 0x2U) != 0;
        var hasDynamicObjects = (contentDesc & 0x4U) != 0;
        var hasReserved = (contentDesc & 0x8U) != 0;
        if (!hasBed && !hasIsf && !hasDynamicObjects)
        {
            return false;
        }

        var bedElements = 0;
        if (hasBed)
        {
            if (!oamdReader.TrySkipBits(1) || // b_bed_chan_distribute
                !oamdReader.TryReadBit(out var multiBeds))
            {
                return false;
            }

            var bedInstances = 1;
            if (multiBeds)
            {
                if (!oamdReader.TryReadBits(3, out var numBedsBits))
                {
                    return false;
                }

                bedInstances = (int)numBedsBits + 2;
            }

            for (var bed = 0; bed < bedInstances; bed++)
            {
                if (!oamdReader.TryReadBit(out var lfeOnly))
                {
                    return false;
                }

                if (lfeOnly)
                {
                    bedElements += 1;
                    continue;
                }

                if (!oamdReader.TryReadBit(out var isStandardAssign))
                {
                    return false;
                }

                if (isStandardAssign)
                {
                    if (!oamdReader.TryReadBits(10, out var stdMask) || stdMask == 0)
                    {
                        return false;
                    }

                    var single = BitOperations.PopCount(stdMask & StdBedSingleChannelMask);
                    var paired = BitOperations.PopCount(stdMask & StdBedPairedChannelMask);
                    var lfe = BitOperations.PopCount(stdMask & StdBedLfeChannelMask);
                    bedElements += single + paired * 2 + lfe;
                }
                else
                {
                    if (!oamdReader.TryReadBits(17, out var nonStdMask) || nonStdMask == 0)
                    {
                        return false;
                    }

                    bedElements += BitOperations.PopCount(nonStdMask);
                }
            }
        }

        var isfElements = 0;
        if (hasIsf)
        {
            if (!oamdReader.TryReadBits(3, out var isfIdx) || isfIdx >= IsfChannelCounts.Length)
            {
                return false;
            }

            isfElements = IsfChannelCounts[(int)isfIdx];
        }

        var dynamicObjects = 0;
        if (hasDynamicObjects)
        {
            if (!oamdReader.TryReadBits(5, out var numDynObjBits))
            {
                return false;
            }

            dynamicObjects = (int)numDynObjBits + 1;
        }

        // ETSI TS 103 420 §5.5.3 & §5.6.4.1: reserved_data_size_bits is 4 bits -> (reserved_data_size_bits + 1) bytes.
        if (hasReserved &&
            (!oamdReader.TryReadBits(4, out var reservedBytesMinus1) ||
             !oamdReader.TrySkipBits((reservedBytesMinus1 + 1L) * 8L)))
        {
            return false;
        }

        if (bedElements + isfElements + dynamicObjects != totalObjects)
        {
            return false;
        }

        dynamicObjectCount = dynamicObjects;
        return true;
    }

    private static bool TryValidateJocPayload(ref SpanBitReader jocReader)
    {
        // ETSI TS 103 420 §6.2.2 joc_header():
        // joc_dmx_config_idx (3 bits, 0..4) + joc_num_objects_bits (6 bits, 0..15) + joc_ext_config_idx (3 bits).
        if (!jocReader.TryReadBits(3, out var jocDmxConfigIdx) ||
            jocDmxConfigIdx > MaxJocDmxConfigIndex ||
            !jocReader.TryReadBits(6, out var jocNumObjectsBits) ||
            jocNumObjectsBits > MaxJocNumObjectsBits ||
            !jocReader.TrySkipBits(3))
        {
            return false;
        }

        // ETSI TS 103 420 §6.2.3 joc_info():
        // joc_clipgain_x_bits (3) + joc_clipgain_y_bits (5) + joc_seq_count_bits (10) = 18 bits.
        if (!jocReader.TrySkipBits(18))
        {
            return false;
        }

        var jocNumObjects = (int)jocNumObjectsBits + 1;
        var jocNumChannels = jocDmxConfigIdx is 0 or 3 ? 5 : 7;
        var minJocDataBits = 0L;

        for (var obj = 0; obj < jocNumObjects; obj++)
        {
            if (!jocReader.TryReadBit(out var objectPresent))
            {
                return false;
            }

            if (!objectPresent)
            {
                continue;
            }

            // joc_num_bands_idx (3) + b_joc_sparse (1) + joc_num_quant_idx (1)
            // + joc_data_point_info(): joc_slope_idx (1) + joc_num_dpoints_bits (1).
            if (!jocReader.TryReadBits(3, out var numBandsIdx) ||
                !jocReader.TryReadBit(out var isSparse) ||
                !jocReader.TrySkipBits(1) ||
                !jocReader.TryReadBit(out var steepSlope) ||
                !jocReader.TryReadBit(out var twoDataPoints))
            {
                return false;
            }

            var numDataPoints = twoDataPoints ? 2 : 1;
            if (steepSlope && !jocReader.TrySkipBits(numDataPoints * 5L)) // joc_offset_ts_bits (5 bits per dp)
            {
                return false;
            }

            int numBands = JocParameterBands[(int)numBandsIdx];
            long minBitsPerDataPoint = isSparse
                ? 3 + (numBands - 1) + numBands
                : jocNumChannels * numBands;
            minJocDataBits += numDataPoints * minBitsPerDataPoint;
        }

        return jocReader.RemainingBits >= minJocDataBits;
    }

    private static bool TryParseEmdfPayloadConfig(ref SpanBitReader reader, out uint? groupId)
    {
        groupId = null;

        if (!reader.TryReadBit(out var sampleOffsetExists))
        {
            return false;
        }

        if (sampleOffsetExists && !reader.TryReadVariableBits(11, out _))
        {
            return false;
        }

        if (!reader.TryReadBit(out var durationExists))
        {
            return false;
        }

        if (durationExists && !reader.TryReadVariableBits(11, out _))
        {
            return false;
        }

        if (!reader.TryReadBit(out var groupIdExists))
        {
            return false;
        }

        if (groupIdExists)
        {
            if (!reader.TryReadVariableBits(2, out var parsedGroupId))
            {
                return false;
            }

            groupId = parsedGroupId;
        }

        if (!TrySkipOptionalField(ref reader, 8) || // codecdatae / codecdata
            !reader.TryReadBit(out var discardUnknownPayload))
        {
            return false;
        }

        if (discardUnknownPayload)
        {
            return true;
        }

        if (sampleOffsetExists)
        {
            return reader.TrySkipBits(7); // priority (5) + proc_allowed (2)
        }

        if (!reader.TryReadBit(out var payloadFrameAligned))
        {
            return false;
        }

        return !payloadFrameAligned ||
               reader.TrySkipBits(9); // create_duplicate (1) + remove_duplicate (1) + priority (5) + proc_allowed (2)
    }

    private static bool TrySkipOptionalField(ref SpanBitReader reader, int fieldBitCount) =>
        reader.TryReadBit(out var exists) && (!exists || reader.TrySkipBits(fieldBitCount));

    private static bool IsValidCustomChannelMap(Eac3ChannelMap customChanMap, byte acMod, bool lfeOn)
    {
        // ETSI TS 102 366 §E.1.3.1.8 / §E.2.2.11: chanmap channel count must match coded acmod + lfeon channels.
        var (mappedFullRange, mappedLfe) = CountChannels(customChanMap);
        var (codedFullRange, codedLfe) = CountChannels(GetStandardChannelMask(acMod, lfeOn));
        return mappedFullRange == codedFullRange && mappedLfe == codedLfe;
    }

    private static TSAudioMode ResolveAudioMode(byte acMod, uint dsurmod, uint dsurexmod) =>
        acMod switch
        {
            AcModDualMono => TSAudioMode.DualMono,
            AcModStereo => dsurmod == DolbySurroundEncoded ? TSAudioMode.Surround : TSAudioMode.Stereo,
            6 or 7 when dsurexmod == DolbySurroundExEncoded => TSAudioMode.Extended,
            _ => TSAudioMode.Unknown
        };

    private ref struct SpanBitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly long _endBitOffset;

        public SpanBitReader(ReadOnlySpan<byte> data, long startBitOffset = 0)
        {
            _data = data;
            _endBitOffset = data.Length * 8L;
            BitOffset = startBitOffset;
        }

        private SpanBitReader(ReadOnlySpan<byte> data, long startBitOffset, long endBitOffset)
        {
            _data = data;
            BitOffset = startBitOffset;
            _endBitOffset = endBitOffset;
        }

        public long BitOffset { get; private set; }

        public readonly long RemainingBits => _endBitOffset - BitOffset;

        public readonly SpanBitReader CreateBoundedSlice(long maxBitLength)
        {
            var clampedEnd = maxBitLength <= 0
                ? BitOffset
                : Math.Min(_endBitOffset, BitOffset + maxBitLength);
            return new SpanBitReader(_data, BitOffset, clampedEnd);
        }

        public bool TryReadBit(out bool value)
        {
            if (BitOffset >= _endBitOffset)
            {
                value = false;
                return false;
            }

            var byteIndex = (int)(BitOffset >> 3);
            var bitShift = 7 - (int)(BitOffset & 7);
            BitOffset++;
            value = ((_data[byteIndex] >> bitShift) & 1) != 0;
            return true;
        }

        public bool TryReadBits(int count, out uint value)
        {
            if ((uint)count > 32 || BitOffset + count > _endBitOffset)
            {
                value = 0;
                return false;
            }

            var result = 0U;
            for (var i = 0; i < count; i++)
            {
                var byteIndex = (int)(BitOffset >> 3);
                var bitShift = 7 - (int)(BitOffset & 7);
                BitOffset++;
                result = (result << 1) | (uint)((_data[byteIndex] >> bitShift) & 1);
            }

            value = result;
            return true;
        }

        public bool TrySkipBits(long count)
        {
            if (count < 0 || BitOffset + count > _endBitOffset)
            {
                return false;
            }

            BitOffset += count;
            return true;
        }

        public bool TryReadVariableBits(int nBits, out uint value)
        {
            value = 0;
            if (nBits is <= 0 or > 16)
            {
                return false;
            }

            var accum = 0UL;
            while (true)
            {
                if (!TryReadBits(nBits, out var chunk) ||
                    !TryReadBit(out var readMore))
                {
                    return false;
                }

                accum += chunk;
                if (accum > MaxVariableBitsValue)
                {
                    return false;
                }

                if (!readMore)
                {
                    value = (uint)accum;
                    return true;
                }

                accum = (accum + 1UL) << nBits;
                if (accum > MaxVariableBitsValue)
                {
                    return false;
                }
            }
        }
    }
}
