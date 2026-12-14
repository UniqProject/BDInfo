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

public static class TSCodecTrueHD
{
    private const uint TrueHdFormatSync = 0xF872_6FBAU;
    private const ushort Ac3SyncWord = 0x0B77;
    private const ushort MajorSyncSignature = 0xB752;
    private const ushort MajorSyncCrc16Polynomial = 0x002D;
    private const ushort Substream0RestartWord = 0xF1EA;
    private const ushort Substream1Or2RestartWord = 0xF1EB;
    private const ushort Substream3RestartWord = 0xF1EC;
    private const int RestartHeaderCrc8Poly = 0x11D;

    private const byte AccessUnitExpectedParityNibble = 0x0F;
    private const byte SubstreamInfo16ChFlag = 0x80;

    private const byte Modifier2ChLtRtSurround = 1;
    private const byte Modifier2ChMono = 3;
    private const byte Modifier6ChSurroundEx = 2;

    private const int AccessUnitHeaderBytes = 4;
    private const int BaseMajorSyncBytes = 28;
    private const int MinAc3SyncHeaderBytes = 6;
    private const int MinDeltaAccessUnitBytes = 8;
    private const int MaxCarryOverBytes = 8192;
    private const int MaxTrueHdAtmosElements = 16;
    private const byte MinSubstreamCount = 1;
    private const byte MaxSubstreamCount = 4;
    private const int MaxRateShiftCode = 2;

    private const int MaxInitPesPackets = 64;
    private const int MaxMajorSyncsWithoutCore = 6;
    internal const int MaxQuickScanBitDepthPesPackets = 4096;

    private const long BdMaxPeakBitrate = 18_000_000L;
    private const long BdMaxAc3CoreBitrate = 640_000L;
    private const double BitDepth24PeakThreshold = 14.0;

    // Dolby TrueHD §3.3.5 / ETSI TS 103 420 Table 12 10-bit standard bed_channel_assignment[] masks (LSB = index 0, MSB = index 9).
    private const uint StdBedSingleChannelMask = 1U << 1; // C
    private const uint StdBedPairedChannelMask =
        (1U << 0) | // L / R
        (1U << 3) | // Ls / Rs
        (1U << 4) | // Lvh / Rvh (Ltf / Rtf)
        (1U << 5) | // Lrs / Rrs (Lb / Rb)
        (1U << 6) | // Lts / Rts
        (1U << 7) | // Ltb / Rtb
        (1U << 8);  // Lw / Rw
    private const uint StdBedLfeChannelMask =
        (1U << 2) | // LFE
        (1U << 9);  // LFE2

    // Dolby TrueHD 13-bit presentation channel assignment (bit 0 = LSB LR, bit 12 = MSB LFE2).
    [Flags]
    internal enum TrueHdChannelMap : ushort
    {
        NONE = 0,
        LR = 1 << 0,
        C = 1 << 1,
        LFE = 1 << 2,
        LRS = 1 << 3,
        LRVH = 1 << 4,
        LRC = 1 << 5,
        LRRS = 1 << 6,
        CS = 1 << 7,
        TS = 1 << 8,
        LRSD = 1 << 9,
        LRW = 1 << 10,
        CVH = 1 << 11,
        LFE2 = 1 << 12,

        SINGLE_CHANNEL_MASK = C | CS | TS | CVH,
        PAIRED_CHANNEL_MASK = LR | LRS | LRVH | LRC | LRRS | LRSD | LRW,
        LFE_CHANNEL_MASK = LFE | LFE2
    }

    public sealed record TrueHdMetadata(
        int SampleRate,
        int ChannelCount,
        int LfeCount,
        long PeakBitrate,
        bool IsVbr,
        byte SubstreamCount,
        byte ExtendedSubstreamInfo,
        byte SubstreamInfo,
        bool HasAtmos,
        int AtmosDialogueLevel,
        int AtmosMixLevelCode,
        int AtmosChannelCount,
        int AtmosDynamicObjectCount,
        bool IsDynamicObjectOnlyProgram,
        bool AtmosLfePresent,
        bool AtmosHasBed,
        int AtmosBedChannelCount,
        int AtmosBedLfeCount,
        bool AtmosHasIsf,
        int AtmosIsfChannelCount,
        bool Substream3RestartVerified,
        bool HasAc3Core,
        bool IsBdCompliant)
    {
        internal bool IsBitDepthResolved { get; init; } = true;
    }

    private readonly record struct AtmosMeaningInfo(
        int DialogueLevel,
        int MixLevelCode,
        int ChannelCount,
        int DynamicObjectCount,
        bool IsDynamicObjectOnlyProgram,
        bool LfePresent,
        bool HasBed,
        int BedChannelCount,
        int BedLfeCount,
        bool HasIsf,
        int IsfChannelCount);

    private readonly record struct ParsedMajorSync(
        int SampleRate,
        int ChannelCount,
        int LfeCount,
        int BitDepth,
        bool BitDepthFromSubstream,
        bool HasSilentRestartBlock,
        long PeakBitrate,
        bool IsVbr,
        TSAudioMode AudioMode,
        byte SubstreamCount,
        byte ExtendedSubstreamInfo,
        byte SubstreamInfo,
        bool HasAtmos,
        AtmosMeaningInfo AtmosInfo,
        bool Substream3RestartVerified,
        bool IsAccessUnitValid,
        bool IsChannelMeaningValid,
        bool IsSubstreamConfigValid,
        bool IsChannelAssignmentValid);

    private sealed class PendingStreamState
    {
        public int PesPacketsScanned;
        public int MajorSyncCount;
        public ParsedMajorSync? MajorSync;
        public ParsedMajorSync? IncompleteMajorSync;
        public byte[]? CarryOverBytes;
    }

    public static void Scan(TSAudioStream? stream, TSStreamBuffer? buffer, ref string? tag)
    {
        if (stream is null || buffer is null)
        {
            return;
        }

        if (stream.IsInitialized)
        {
            TryResolveBitDepthPostInit(stream, buffer);
            return;
        }

        buffer.BSResetBits();
        var initialPosition = (int)buffer.Position;
        var data = buffer.UnreadSpan;
        if (data.IsEmpty)
        {
            return;
        }

        var state = stream.ExtendedData as PendingStreamState;
        if (state is not null)
        {
            state.PesPacketsScanned++;
        }

        // If the previous packet ended with a truncated TrueHD AU and this packet begins with a standalone legacy AC-3 frame,
        // keep the previous AU marked incomplete/invalid rather than splicing the AC-3 frame into the truncated TrueHD AU.
        if (state is { IncompleteMajorSync: not null } &&
            stream.CoreStream is not { IsInitialized: true } &&
            IsLikelyAc3Packet(data) &&
            TryScanCoreInSpan(stream, data, out var standaloneCoreEnd))
        {
            tag = "CORE";
            var resolvedTruncated = ResolveFinalMajorSync(state);
            state.MajorSync = resolvedTruncated;
            state.IncompleteMajorSync = null;
            state.CarryOverBytes = null;
            buffer.Seek(initialPosition + Math.Min(data.Length, standaloneCoreEnd), SeekOrigin.Begin);
            buffer.BSResetBits();
            ApplyMajorSync(stream, in resolvedTruncated);
            FinalizeInitialized(stream, in resolvedTruncated);
            return;
        }

        var carryLength = 0;
        var searchSpan = data;
        if (state is { CarryOverBytes: { Length: > 0 } carry })
        {
            carryLength = carry.Length;
            var combined = new byte[carryLength + data.Length];
            carry.CopyTo(combined, 0);
            data.CopyTo(combined.AsSpan(carryLength));
            searchSpan = combined;
        }

        var shouldSearchMajor = state?.MajorSync is null ||
                                state.IncompleteMajorSync is not null ||
                                HasTrueHdSyncCandidate(searchSpan);

        if (shouldSearchMajor &&
            TryFindFirstMajorSync(
                searchSpan,
                out var auStartOffset,
                out var consumedEndOffset,
                out var majorSync,
                out var isTruncatedAu))
        {
            tag = "HD";
            state ??= CreateAndAttachState(stream);

            if (stream.CoreStream is not { IsInitialized: true } && auStartOffset >= MinAc3SyncHeaderBytes)
            {
                _ = TryScanCoreInSpan(stream, searchSpan[..auStartOffset], out _);
            }

            if (isTruncatedAu)
            {
                state.IncompleteMajorSync = majorSync;
                if (state.MajorSync is null)
                {
                    ApplyMajorSync(stream, in majorSync);
                }

                SaveCarryOver(state, searchSpan[auStartOffset..]);

                buffer.Seek(initialPosition + data.Length, SeekOrigin.Begin);
                buffer.BSResetBits();

                if (state.PesPacketsScanned < MaxInitPesPackets)
                {
                    return;
                }

                var forcedSync = ResolveFinalMajorSync(state);
                ApplyMajorSync(stream, in forcedSync);
                FinalizeInitialized(stream, in forcedSync);
                return;
            }

            state.IncompleteMajorSync = null;
            if (state.MajorSync is { } prevSync)
            {
                majorSync = MergeMajorSync(in prevSync, in majorSync);
            }

            var additionalSyncs = ScanAdditionalMajorSyncsAndCore(
                stream,
                searchSpan,
                ref consumedEndOffset,
                ref majorSync,
                out var trailingTruncatedAuOffset,
                out var trailingIncompleteSync);

            state.MajorSyncCount += 1 + additionalSyncs;
            state.MajorSync = majorSync;
            state.IncompleteMajorSync = trailingIncompleteSync;

            ApplyMajorSync(stream, in majorSync);

            if (trailingTruncatedAuOffset >= 0)
            {
                SaveCarryOver(state, searchSpan[trailingTruncatedAuOffset..]);
            }
            else if (stream.CoreStream is not { IsInitialized: true } && consumedEndOffset < searchSpan.Length)
            {
                _ = ConsumeCompleteDeltaAccessUnits(
                    searchSpan[consumedEndOffset..],
                    majorSync.SubstreamCount,
                    out var deltaTailBytes);
                consumedEndOffset += deltaTailBytes;
                SaveCarryOver(state, searchSpan[consumedEndOffset..]);
            }
            else
            {
                state.CarryOverBytes = null;
            }

            var dataConsumed = Math.Clamp(consumedEndOffset - carryLength, 0, data.Length);
            buffer.Seek(initialPosition + (state.CarryOverBytes is { Length: > 0 } ? data.Length : dataConsumed), SeekOrigin.Begin);
            buffer.BSResetBits();

            var awaitingNonSilentBitDepth = majorSync is { BitDepthFromSubstream: false, HasSilentRestartBlock: true } &&
                                            state is { MajorSyncCount: < 32, PesPacketsScanned: < MaxInitPesPackets };
            var canFinalizeNow = (!awaitingNonSilentBitDepth &&
                                  state.IncompleteMajorSync is null &&
                                  (stream.CoreStream is { IsInitialized: true } ||
                                   state is { MajorSyncCount: >= MaxMajorSyncsWithoutCore, CarryOverBytes: not { Length: > 0 } })) ||
                                 state.PesPacketsScanned >= MaxInitPesPackets;
            if (!canFinalizeNow)
            {
                return;
            }

            var finalSync = ResolveFinalMajorSync(state);
            ApplyMajorSync(stream, in finalSync);
            FinalizeInitialized(stream, in finalSync);
            return;
        }

        // No TrueHD major sync in this packet: check for an interleaved legacy AC-3 core frame (including reassembled split AC-3).
        if (stream.CoreStream is not { IsInitialized: true } &&
            searchSpan.Length >= MinAc3SyncHeaderBytes &&
            TryScanCoreInSpan(stream, searchSpan, out var coreConsumedBytes))
        {
            tag = "CORE";
            var dataCoreConsumed = Math.Clamp(coreConsumedBytes - carryLength, 0, data.Length);
            buffer.Seek(initialPosition + dataCoreConsumed, SeekOrigin.Begin);
            buffer.BSResetBits();

            if (state is { MajorSync: { } existingMajor, IncompleteMajorSync: null })
            {
                var awaitingBitDepthAfterCore = existingMajor is { BitDepthFromSubstream: false, HasSilentRestartBlock: true } &&
                                                state is { MajorSyncCount: < 32, PesPacketsScanned: < MaxInitPesPackets };
                if (!awaitingBitDepthAfterCore)
                {
                    state.CarryOverBytes = null;
                    FinalizeInitialized(stream, in existingMajor);
                    return;
                }
            }

            // Retain any unconsumed trailing bytes after the AC-3 core frame in case a split TrueHD major sync follows.
            var remainingAfterCore = searchSpan[Math.Min(searchSpan.Length, coreConsumedBytes)..];
            if (remainingAfterCore.IsEmpty)
            {
                state?.CarryOverBytes = null;
                return;
            }

            state ??= CreateAndAttachState(stream);
            SaveCarryOver(state, remainingAfterCore);
            buffer.Seek(initialPosition + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        buffer.Seek(initialPosition, SeekOrigin.Begin);
        buffer.BSResetBits();

        if (stream.CoreStream is { IsInitialized: true } && IsLikelyAc3Packet(data))
        {
            tag = "CORE";
            buffer.BSSkipBytes(data.Length);
            return;
        }

        var knownSubstreams = state?.MajorSync?.SubstreamCount ?? state?.IncompleteMajorSync?.SubstreamCount;
        var needsMoreFraming = state?.MajorSync is null ||
                               state.IncompleteMajorSync is not null ||
                               stream.CoreStream is not { IsInitialized: true } ||
                               state.MajorSync is { BitDepthFromSubstream: false, HasSilentRestartBlock: true };
        if (ConsumeCompleteDeltaAccessUnits(searchSpan, knownSubstreams, out var deltaConsumedTotal))
        {
            tag = "HD";
            var trailingAfterDelta = searchSpan[deltaConsumedTotal..];
            if (!trailingAfterDelta.IsEmpty && needsMoreFraming)
            {
                state ??= CreateAndAttachState(stream);
                SaveCarryOver(state, trailingAfterDelta);
                buffer.BSSkipBytes(data.Length);
            }
            else
            {
                state?.CarryOverBytes = null;
                var dataDeltaConsumed = Math.Clamp(deltaConsumedTotal - carryLength, 0, data.Length);
                buffer.BSSkipBytes(dataDeltaConsumed);
            }
        }
        else if (needsMoreFraming)
        {
            // Buffer may hold a fragment of a split TrueHD Major Sync AU or a split AC-3 core frame.
            state ??= CreateAndAttachState(stream);
            SaveCarryOver(state, searchSpan);
            buffer.BSSkipBytes(data.Length);
        }

        if (state is not { PesPacketsScanned: >= MaxInitPesPackets } ||
            (state.MajorSync is null && state.IncompleteMajorSync is null))
        {
            return;
        }

        var pendingMajor = ResolveFinalMajorSync(state);
        ApplyMajorSync(stream, in pendingMajor);
        FinalizeInitialized(stream, in pendingMajor);
    }

    private static void TryResolveBitDepthPostInit(TSAudioStream stream, TSStreamBuffer buffer)
    {
        if (stream.ExtendedData is not TrueHdMetadata { IsBitDepthResolved: false } unresolvedMeta)
        {
            return;
        }

        buffer.BSResetBits();
        var postInitSpan = buffer.UnreadSpan;
        if (!HasTrueHdSyncCandidate(postInitSpan) ||
            !TryFindFirstMajorSync(postInitSpan, out _, out _, out var lateSync, out _) ||
            !lateSync.BitDepthFromSubstream)
        {
            return;
        }

        var resolvedLateDepth = (stream.HasExtensions || lateSync.HasAtmos) && lateSync.BitDepth == 20
            ? 24
            : lateSync.BitDepth;
        stream.BitDepth = resolvedLateDepth;
        stream.ExtendedData = unresolvedMeta with { IsBitDepthResolved = true };
    }

    internal static void CompleteStreamAtEof(TSAudioStream? stream)
    {
        if (stream is not { StreamType: TSStreamType.AC3_TRUE_HD_AUDIO, IsInitialized: false })
        {
            return;
        }

        if (stream.ExtendedData is not PendingStreamState state)
        {
            return;
        }

        if (state.MajorSync is null && state.IncompleteMajorSync is null)
        {
            stream.ExtendedData = null;
            return;
        }

        var majorSync = ResolveFinalMajorSync(state);
        ApplyMajorSync(stream, in majorSync);
        FinalizeInitialized(stream, in majorSync);
    }

    internal static bool NeedsBitDepthResolution(TSAudioStream? stream) =>
        stream?.ExtendedData is TrueHdMetadata { IsBitDepthResolved: false };

    internal static void SyncToPlaylistStream(TSAudioStream clipStream, TSAudioStream playlistStream)
    {
        if (clipStream.ExtendedData is not TrueHdMetadata { IsBitDepthResolved: true } resolvedMeta)
        {
            return;
        }

        if (playlistStream.BitDepth == 0 ||
            playlistStream.ExtendedData is TrueHdMetadata { IsBitDepthResolved: false } ||
            clipStream.BitDepth > playlistStream.BitDepth)
        {
            playlistStream.BitDepth = clipStream.BitDepth;
        }

        if (playlistStream.ExtendedData is null or TrueHdMetadata { IsBitDepthResolved: false })
        {
            playlistStream.ExtendedData = resolvedMeta;
        }
    }

    internal static (int FullRangeChannels, int LfeChannels) CountChannels(TrueHdChannelMap mask)
    {
        var singleCount = BitOperations.PopCount((uint)(mask & TrueHdChannelMap.SINGLE_CHANNEL_MASK));
        var pairCount = BitOperations.PopCount((uint)(mask & TrueHdChannelMap.PAIRED_CHANNEL_MASK));
        var lfeCount = BitOperations.PopCount((uint)(mask & TrueHdChannelMap.LFE_CHANNEL_MASK));
        return (singleCount + pairCount * 2, lfeCount);
    }

    internal static ushort ComputeMajorSyncCrc16(ReadOnlySpan<byte> dataWithoutCrc)
    {
        if (dataWithoutCrc.Length < 2)
        {
            return 0;
        }

        ushort crc = 0;
        var prefixLength = dataWithoutCrc.Length - 2;
        for (var i = 0; i < prefixLength; i++)
        {
            crc ^= (ushort)(dataWithoutCrc[i] << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ MajorSyncCrc16Polynomial)
                    : (ushort)(crc << 1);
            }
        }

        return (ushort)(crc ^ BinaryPrimitives.ReadUInt16BigEndian(dataWithoutCrc.Slice(prefixLength, 2)));
    }

    internal static bool EvaluateBdCompliance(
        int sampleRate,
        int channelCount,
        int lfeCount,
        long peakBitrate,
        bool hasAtmos,
        TSAudioStream? coreStream,
        bool isAccessUnitValid = true,
        bool isChannelMeaningValid = true,
        bool substream3RestartVerified = true,
        bool isSubstreamConfigValid = true,
        bool isChannelAssignmentValid = true)
    {
        if (!isAccessUnitValid || !isChannelMeaningValid || !isSubstreamConfigValid || !isChannelAssignmentValid)
        {
            return false;
        }

        if (hasAtmos && !substream3RestartVerified)
        {
            return false;
        }

        if (sampleRate is not (48_000 or 96_000 or 192_000))
        {
            return false;
        }

        var totalPrimaryChannels = channelCount + lfeCount;
        var maxAllowedChannels = sampleRate == 192_000 ? 6 : 8;
        if (totalPrimaryChannels < 1 || totalPrimaryChannels > maxAllowedChannels)
        {
            return false;
        }

        if (hasAtmos && sampleRate == 192_000)
        {
            return false;
        }

        if (peakBitrate is < 0 or > BdMaxPeakBitrate)
        {
            return false;
        }

        return coreStream is
        {
            IsInitialized: true,
            StreamType: TSStreamType.AC3_AUDIO,
            SampleRate: 48_000,
            BitRate: > 0 and <= BdMaxAc3CoreBitrate
        };
    }

    private static PendingStreamState CreateAndAttachState(TSAudioStream stream)
    {
        var state = new PendingStreamState { PesPacketsScanned = 1 };
        stream.ExtendedData = state;
        return state;
    }

    private static void ApplyMajorSync(TSAudioStream stream, in ParsedMajorSync majorSync)
    {
        stream.SampleRate = majorSync.SampleRate;
        stream.ChannelCount = majorSync.ChannelCount;
        stream.LFE = majorSync.LfeCount;
        stream.BitDepth = majorSync.BitDepth;
        stream.AudioMode = majorSync.AudioMode;
        stream.HasExtensions = majorSync.HasAtmos;
        stream.AtmosObjectCount = majorSync.HasAtmos ? majorSync.AtmosInfo.DynamicObjectCount : 0;
        stream.IsVBR = true;
    }

    private static void FinalizeInitialized(TSAudioStream stream, in ParsedMajorSync majorSync)
    {
        stream.ExtendedData = BuildMetadata(in majorSync, stream.CoreStream);
        stream.IsInitialized = true;
    }

    private static ParsedMajorSync ResolveFinalMajorSync(PendingStreamState state)
    {
        if (state is { IncompleteMajorSync: { } incomplete })
        {
            return state.MajorSync is { } completed
                ? MergeMajorSync(in completed, in incomplete)
                : incomplete;
        }

        return state.MajorSync!.Value;
    }

    private static TrueHdMetadata BuildMetadata(in ParsedMajorSync majorSync, TSAudioStream? coreStream)
    {
        var hasCore = coreStream is { IsInitialized: true };
        var isBdCompliant = EvaluateBdCompliance(
            majorSync.SampleRate,
            majorSync.ChannelCount,
            majorSync.LfeCount,
            majorSync.PeakBitrate,
            majorSync.HasAtmos,
            coreStream,
            majorSync.IsAccessUnitValid,
            majorSync.IsChannelMeaningValid,
            majorSync.Substream3RestartVerified,
            majorSync.IsSubstreamConfigValid,
            majorSync.IsChannelAssignmentValid);

        return new TrueHdMetadata(
            SampleRate: majorSync.SampleRate,
            ChannelCount: majorSync.ChannelCount,
            LfeCount: majorSync.LfeCount,
            PeakBitrate: majorSync.PeakBitrate,
            IsVbr: majorSync.IsVbr,
            SubstreamCount: majorSync.SubstreamCount,
            ExtendedSubstreamInfo: majorSync.ExtendedSubstreamInfo,
            SubstreamInfo: majorSync.SubstreamInfo,
            HasAtmos: majorSync.HasAtmos,
            AtmosDialogueLevel: majorSync.AtmosInfo.DialogueLevel,
            AtmosMixLevelCode: majorSync.AtmosInfo.MixLevelCode,
            AtmosChannelCount: majorSync.AtmosInfo.ChannelCount,
            AtmosDynamicObjectCount: majorSync.AtmosInfo.DynamicObjectCount,
            IsDynamicObjectOnlyProgram: majorSync.AtmosInfo.IsDynamicObjectOnlyProgram,
            AtmosLfePresent: majorSync.AtmosInfo.LfePresent,
            AtmosHasBed: majorSync.AtmosInfo.HasBed,
            AtmosBedChannelCount: majorSync.AtmosInfo.BedChannelCount,
            AtmosBedLfeCount: majorSync.AtmosInfo.BedLfeCount,
            AtmosHasIsf: majorSync.AtmosInfo.HasIsf,
            AtmosIsfChannelCount: majorSync.AtmosInfo.IsfChannelCount,
            Substream3RestartVerified: majorSync.Substream3RestartVerified,
            HasAc3Core: hasCore,
            IsBdCompliant: isBdCompliant)
        {
            IsBitDepthResolved = !majorSync.HasSilentRestartBlock || majorSync.BitDepthFromSubstream
        };
    }

    private static TSAudioStream CreateCoreStreamTemplate(TSAudioStream parent)
    {
        var core = new TSAudioStream
        {
            PID = parent.PID,
            StreamType = TSStreamType.AC3_AUDIO,
            LanguageCode = parent.LanguageCode,
            ChannelLayout = parent.ChannelLayout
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

    private static void SaveCarryOver(PendingStreamState state, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            state.CarryOverBytes = null;
            return;
        }

        var keep = Math.Min(data.Length, MaxCarryOverBytes);
        state.CarryOverBytes = [.. data[^keep..]];
    }

    private static bool TryScanCoreInSpan(TSAudioStream parent, ReadOnlySpan<byte> slice, out int consumedEndOffset)
    {
        consumedEndOffset = 0;
        if (slice.Length < MinAc3SyncHeaderBytes || !HasAc3SyncCandidate(slice))
        {
            return false;
        }

        var candidateCore = CreateCoreStreamTemplate(parent);
        if (!TSCodecAC3.TryScanLegacyAc3Core(candidateCore, slice, out consumedEndOffset))
        {
            return false;
        }

        parent.CoreStream = candidateCore;
        return true;
    }

    private static ParsedMajorSync MergeMajorSync(in ParsedMajorSync previous, in ParsedMajorSync current)
    {
        var merged = current;

        if (!previous.IsAccessUnitValid)
        {
            // Sticky invalid framing flag: once an AU in the stream fails parity/framing, do not report BD compliance.
            merged = merged with { IsAccessUnitValid = false };
        }

        if (!previous.IsChannelMeaningValid)
        {
            merged = merged with { IsChannelMeaningValid = false };
        }

        if (!previous.IsSubstreamConfigValid)
        {
            merged = merged with { IsSubstreamConfigValid = false };
        }

        if (!previous.IsChannelAssignmentValid)
        {
            merged = merged with { IsChannelAssignmentValid = false };
        }

        if (previous.HasSilentRestartBlock && !merged.HasSilentRestartBlock)
        {
            merged = merged with { HasSilentRestartBlock = true };
        }

        if (previous.Substream3RestartVerified && !merged.Substream3RestartVerified)
        {
            merged = merged with { Substream3RestartVerified = true };
        }

        if (previous.HasAtmos &&
            (!merged.HasAtmos || previous.AtmosInfo.DynamicObjectCount > merged.AtmosInfo.DynamicObjectCount))
        {
            merged = merged with { HasAtmos = true, AtmosInfo = previous.AtmosInfo };
        }

        if (!previous.BitDepthFromSubstream)
        {
            return merged is { HasAtmos: true, BitDepth: 20 }
                ? merged with { BitDepth = 24 }
                : merged;
        }

        var resolvedBits = merged.BitDepthFromSubstream
            ? Math.Max(previous.BitDepth, merged.BitDepth)
            : previous.BitDepth;
        if (merged.HasAtmos && resolvedBits == 20)
        {
            resolvedBits = 24;
        }

        return merged with { BitDepth = resolvedBits, BitDepthFromSubstream = true };
    }

    private static int ScanAdditionalMajorSyncsAndCore(
        TSAudioStream parent,
        ReadOnlySpan<byte> fullBuffer,
        ref int consumedEndOffset,
        ref ParsedMajorSync latestMajorSync,
        out int trailingTruncatedAuOffset,
        out ParsedMajorSync? trailingIncompleteSync)
    {
        trailingTruncatedAuOffset = -1;
        trailingIncompleteSync = null;
        var extraCount = 0;
        var cursor = consumedEndOffset;

        while (cursor + BaseMajorSyncBytes <= fullBuffer.Length &&
               TryFindFirstMajorSync(
                   fullBuffer[cursor..],
                   out var localAuStart,
                   out var localEnd,
                   out var nextSync,
                   out var nextTruncated))
        {
            if (parent.CoreStream is not { IsInitialized: true } && localAuStart >= MinAc3SyncHeaderBytes)
            {
                _ = TryScanCoreInSpan(parent, fullBuffer.Slice(cursor, localAuStart), out _);
            }

            if (nextTruncated)
            {
                trailingTruncatedAuOffset = cursor + localAuStart;
                trailingIncompleteSync = nextSync;
                consumedEndOffset = trailingTruncatedAuOffset;
                break;
            }

            extraCount++;
            latestMajorSync = MergeMajorSync(in latestMajorSync, in nextSync);

            if (localEnd <= 0)
            {
                break;
            }

            cursor += localEnd;
            consumedEndOffset = cursor;
        }

        if (trailingTruncatedAuOffset < 0 &&
            parent.CoreStream is not { IsInitialized: true } &&
            consumedEndOffset + MinAc3SyncHeaderBytes <= fullBuffer.Length &&
            TryScanCoreInSpan(parent, fullBuffer[consumedEndOffset..], out var tailCoreEnd))
        {
            consumedEndOffset += tailCoreEnd;
        }

        return extraCount;
    }

    private static bool TryFindFirstMajorSync(
        ReadOnlySpan<byte> data,
        out int auStartOffset,
        out int consumedEndOffset,
        out ParsedMajorSync majorSync,
        out bool isTruncatedAu)
    {
        var searchLimit = data.Length - BaseMajorSyncBytes;
        for (var idx = 0; idx <= searchLimit; idx++)
        {
            if (data[idx] != 0xF8)
            {
                var nextF8 = data[idx..].IndexOf((byte)0xF8);
                if (nextF8 < 0 || idx + nextF8 > searchLimit)
                {
                    break;
                }

                idx += nextF8;
            }

            if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(idx, 4)) != TrueHdFormatSync ||
                !TryParseMajorSyncAt(data, idx, out auStartOffset, out consumedEndOffset, out majorSync, out isTruncatedAu))
            {
                continue;
            }

            return true;
        }

        auStartOffset = 0;
        consumedEndOffset = 0;
        majorSync = default;
        isTruncatedAu = false;
        return false;
    }

    private static bool TryParseMajorSyncAt(
        ReadOnlySpan<byte> data,
        int syncOffset,
        out int auStartOffset,
        out int consumedEndOffset,
        out ParsedMajorSync majorSync,
        out bool isTruncatedAu)
    {
        auStartOffset = syncOffset;
        consumedEndOffset = syncOffset;
        majorSync = default;
        isTruncatedAu = false;

        var candidate = data[syncOffset..];
        if (candidate.Length < BaseMajorSyncBytes)
        {
            return false;
        }

        var reader = new SpanBitReader(candidate);

        // Skip format_sync (32 bits, 0xF8726FBA) and parse 32-bit format_info.
        if (!reader.TrySkipBits(32) ||
            !reader.TryReadBits(4, out var rateBits) ||
            !reader.TrySkipBits(4) || // 6ch_multichannel_type (1) + 8ch_multichannel_type (1) + reserved (2)
            !reader.TryReadBits(2, out var modifier2ChRaw) ||
            !reader.TryReadBits(2, out var modifier6ChRaw) ||
            !reader.TryReadBits(5, out var chanAssign6ChRaw) ||
            !reader.TryReadBits(2, out var modifier8ChRaw) ||
            !reader.TryReadBits(13, out var chanAssign8ChRaw))
        {
            return false;
        }

        var rateShift = (int)(rateBits & 0x7U);
        if (rateShift > MaxRateShiftCode)
        {
            return false;
        }

        var baseSampleRate = (rateBits & 0x8U) != 0 ? 44_100 : 48_000;
        var sampleRate = baseSampleRate << rateShift;

        if (!reader.TryReadBits(16, out var signature) ||
            signature != MajorSyncSignature ||
            !reader.TryReadBits(16, out var flagsRaw) ||
            !reader.TrySkipBits(16) || // reserved (16)
            !reader.TryReadBit(out var isVbr) ||
            !reader.TryReadBits(15, out var peakDataRateRaw) ||
            !reader.TryReadBits(4, out var substreamsRaw) ||
            !reader.TrySkipBits(2) || // reserved (2)
            !reader.TryReadBits(2, out var extendedSubstreamInfoRaw) ||
            !reader.TryReadBits(8, out var substreamInfoRaw) ||
            !reader.TrySkipBits(63) || // channel_meaning (63 bits)
            !reader.TryReadBit(out var hasExtraChannelMeaning))
        {
            return false;
        }

        if (substreamsRaw is < MinSubstreamCount or > MaxSubstreamCount)
        {
            return false;
        }

        var majorSyncBytes = BaseMajorSyncBytes;
        var extraPayloadReader = default(SpanBitReader);
        if (hasExtraChannelMeaning)
        {
            if (!reader.TryReadBits(4, out var extraLengthCode))
            {
                return false;
            }

            var extraBytes = ((int)extraLengthCode + 1) * 2;
            majorSyncBytes += extraBytes;
            if (candidate.Length < majorSyncBytes)
            {
                return false;
            }

            var remainingExtraBits = extraBytes * 8L - 4L;
            extraPayloadReader = reader.CreateBoundedSlice(remainingExtraBits);
        }

        // Validate 16-bit major_sync_info_CRC (polynomial 0x002D) across all preceding major_sync_info bytes.
        var expectedCrc = BinaryPrimitives.ReadUInt16BigEndian(candidate.Slice(majorSyncBytes - 2, 2));
        var computedCrc = ComputeMajorSyncCrc16(candidate[..(majorSyncBytes - 2)]);
        if (computedCrc != expectedCrc)
        {
            return false;
        }

        var substreams = (byte)substreamsRaw;
        var extendedSubstreamInfo = (byte)extendedSubstreamInfoRaw;
        var substreamInfo = (byte)substreamInfoRaw;

        var chanAssign8Ch = (TrueHdChannelMap)chanAssign8ChRaw;
        var chanAssign6Ch = (TrueHdChannelMap)chanAssign6ChRaw;
        var modifier2Ch = (byte)modifier2ChRaw;
        var modifier6Ch = (byte)modifier6ChRaw;
        var modifier8Ch = (byte)modifier8ChRaw;

        var (fullRange, lfe, audioMode) = ResolveChannelsAndAudioMode(
            chanAssign8Ch,
            chanAssign6Ch,
            modifier2Ch,
            modifier6Ch,
            modifier8Ch);

        var peakBitrate = (peakDataRateRaw * sampleRate) >> 4;
        var totalChannels = fullRange + lfe;
        int bitDepth;
        if (peakDataRateRaw == 0 || totalChannels <= 0)
        {
            bitDepth = 24;
        }
        else
        {
            var peakBitDepth = (double)peakBitrate / totalChannels / sampleRate;
            bitDepth = peakBitDepth > BitDepth24PeakThreshold ? 24 : 16;
        }

        // Dolby Atmos in TrueHD uses a 16-channel presentation substream (substream_info MSB 0x80),
        // which normatively requires extra_channel_meaning (16ch_channel_meaning) and Dolby Tables 13-16 consistency.
        var hasAtmos = substreams >= 2 && (substreamInfo & SubstreamInfo16ChFlag) != 0;
        var isSubstreamConfigValid = IsValidSubstreamConfiguration(substreams, extendedSubstreamInfo, substreamInfo);
        // Dolby Tables 11 & 12: when flags bit 11 (0x0800) selects the alternate 8-channel map,
        // bits 5-12 (0x1FE0) are reserved and the 8-channel presentation must contain more than six channels.
        var isChannelAssignmentValid = true;
        if ((flagsRaw & 0x0800U) != 0)
        {
            var (eightChFull, eightChLfe) = CountChannels(chanAssign8Ch);
            isChannelAssignmentValid = (chanAssign8ChRaw & 0x1FE0U) == 0 && eightChFull + eightChLfe > 6;
        }
        var atmosInfo = default(AtmosMeaningInfo);
        var isChannelMeaningValid = !hasAtmos ||
                                    (hasExtraChannelMeaning && TryParse16ChChannelMeaning(extraPayloadReader, out atmosInfo));

        consumedEndOffset = syncOffset + majorSyncBytes;
        var substream3RestartVerified = false;
        var isAccessUnitValid = false;
        var bitDepthFromSubstream = false;
        var hasSilentRestartBlock = false;
        if (syncOffset >= AccessUnitHeaderBytes &&
            TryInspectAccessUnitFraming(
                data,
                syncOffset - AccessUnitHeaderBytes,
                majorSyncBytes,
                substreams,
                hasAtmos,
                out var fullAuEndOffset,
                out substream3RestartVerified,
                out isAccessUnitValid,
                out isTruncatedAu,
                out var substreamBitDepth,
                out hasSilentRestartBlock))
        {
            auStartOffset = syncOffset - AccessUnitHeaderBytes;
            consumedEndOffset = fullAuEndOffset;
            if (substreamBitDepth > 0)
            {
                bitDepth = substreamBitDepth;
                bitDepthFromSubstream = true;
            }
        }

        majorSync = new ParsedMajorSync(
            SampleRate: sampleRate,
            ChannelCount: fullRange,
            LfeCount: lfe,
            BitDepth: bitDepth,
            BitDepthFromSubstream: bitDepthFromSubstream,
            HasSilentRestartBlock: hasSilentRestartBlock,
            PeakBitrate: peakBitrate,
            IsVbr: isVbr,
            AudioMode: audioMode,
            SubstreamCount: substreams,
            ExtendedSubstreamInfo: extendedSubstreamInfo,
            SubstreamInfo: substreamInfo,
            HasAtmos: hasAtmos,
            AtmosInfo: atmosInfo,
            Substream3RestartVerified: substream3RestartVerified,
            IsAccessUnitValid: isAccessUnitValid,
            IsChannelMeaningValid: isChannelMeaningValid,
            IsSubstreamConfigValid: isSubstreamConfigValid,
            IsChannelAssignmentValid: isChannelAssignmentValid);
        return true;
    }

    private static (int FullRange, int Lfe, TSAudioMode AudioMode) ResolveChannelsAndAudioMode(
        TrueHdChannelMap chanAssign8Ch,
        TrueHdChannelMap chanAssign6Ch,
        byte modifier2Ch,
        byte modifier6Ch,
        byte modifier8Ch)
    {
        TrueHdChannelMap effectiveMap;
        byte activeModifier;

        if (chanAssign8Ch != TrueHdChannelMap.NONE)
        {
            effectiveMap = chanAssign8Ch;
            activeModifier = modifier8Ch != 0 ? modifier8Ch : modifier6Ch;
        }
        else if (chanAssign6Ch != TrueHdChannelMap.NONE)
        {
            effectiveMap = chanAssign6Ch;
            activeModifier = modifier6Ch;
        }
        else
        {
            effectiveMap = modifier2Ch == Modifier2ChMono ? TrueHdChannelMap.C : TrueHdChannelMap.LR;
            activeModifier = modifier2Ch;
        }

        var (fullRange, lfe) = CountChannels(effectiveMap);
        var nonLfeMap = effectiveMap & ~TrueHdChannelMap.LFE_CHANNEL_MASK;

        var stereoModifier = activeModifier != 0 ? activeModifier : modifier2Ch;
        var audioMode = fullRange switch
        {
            2 when nonLfeMap == TrueHdChannelMap.LR => stereoModifier switch
            {
                Modifier2ChLtRtSurround => TSAudioMode.Surround,
                Modifier2ChMono => TSAudioMode.DualMono,
                _ => TSAudioMode.Stereo
            },
            4 or 5 when (nonLfeMap & TrueHdChannelMap.LRS) != 0 &&
                        (modifier6Ch == Modifier6ChSurroundEx || modifier8Ch == Modifier6ChSurroundEx)
                => TSAudioMode.Extended,
            _ => TSAudioMode.Unknown
        };

        return (fullRange, lfe, audioMode);
    }

    private static bool IsValidSubstreamConfiguration(
        byte substreams,
        byte extendedSubstreamInfo,
        byte substreamInfo)
    {
        // Dolby TrueHD Tables 13-16: low 2 bits of substream_info are reserved (00), and bits 6-4 cannot be 000.
        if ((substreamInfo & 0x03) != 0 || (substreamInfo & 0x70) == 0)
        {
            return false;
        }

        var has16Ch = (substreamInfo & SubstreamInfo16ChFlag) != 0;
        if (!has16Ch)
        {
            return substreams switch
            {
                // Table 13 (1 substream): 0x14 with extended_substream_info == 0.
                1 => extendedSubstreamInfo == 0 && substreamInfo == 0x14,
                // Table 14 (2 substreams, non-16ch): substream 1 carries 6ch/8ch presentation.
                2 => (extendedSubstreamInfo == 0 && (substreamInfo & 0xE3) == 0x20 && (substreamInfo & 0x0C) != 0) ||
                     (substreamInfo == 0x3C && extendedSubstreamInfo == 1) ||
                     (substreamInfo == 0x34 && extendedSubstreamInfo == 2),
                // Table 15 (3 substreams, non-16ch): substream 2 carries 8ch presentation.
                3 => (extendedSubstreamInfo == 0 && (substreamInfo & 0xC3) == 0x40 && (substreamInfo & 0x0C) != 0) ||
                     (substreamInfo == 0x7C && extendedSubstreamInfo == 3),
                _ => false
            };
        }

        // Table 16 (4 substreams, 16-channel Atmos presentation: all 16 permitted combinations) & Tables 14-15 16ch entries.
        return substreams switch
        {
            2 => extendedSubstreamInfo == 0 && substreamInfo == 0x94,
            3 => (extendedSubstreamInfo == 0 && (substreamInfo & 0xC3) == 0x80 && (substreamInfo & 0x70) != 0 && (substreamInfo & 0x0C) != 0) ||
                 (extendedSubstreamInfo == 1 && substreamInfo is 0xA8 or 0xAC or 0xBC) ||
                 (extendedSubstreamInfo == 2 && substreamInfo is 0xA4 or 0xB4),
            4 => extendedSubstreamInfo switch
            {
                0 => (substreamInfo & 0xC3) == 0xC0 && (substreamInfo & 0x0C) != 0,
                1 => substreamInfo is 0xC8 or 0xCC,
                2 => substreamInfo == 0xE8,
                3 => substreamInfo == 0xFC,
                _ => false
            },
            _ => false
        };
    }

    private static bool TryParse16ChChannelMeaning(SpanBitReader reader, out AtmosMeaningInfo info)
    {
        info = default;

        // 16ch_dialogue_norm (5, code 0 = -31 LKFS) + 16ch_mix_level (6) + 16ch_channel_count (5) + b_dyn_object_only_program (1).
        if (!reader.TryReadBits(5, out var dialNormRaw) ||
            !reader.TryReadBits(6, out var mixLevelRaw) ||
            !reader.TryReadBits(5, out var channelCountMinus1) ||
            !reader.TryReadBit(out var dynObjectOnly))
        {
            return false;
        }

        var dialogueLevel = dialNormRaw == 0 ? -31 : -(int)dialNormRaw;
        var mixLevelCode = (int)mixLevelRaw;
        var codedElements = (int)channelCountMinus1 + 1;
        if (codedElements is < 1 or > MaxTrueHdAtmosElements)
        {
            return false;
        }

        if (dynObjectOnly)
        {
            if (!reader.TryReadBit(out var lfePresent))
            {
                return false;
            }

            var dynObjects = codedElements - (lfePresent ? 1 : 0);
            if (dynObjects <= 0)
            {
                return false;
            }

            info = new AtmosMeaningInfo(
                DialogueLevel: dialogueLevel,
                MixLevelCode: mixLevelCode,
                ChannelCount: codedElements,
                DynamicObjectCount: dynObjects,
                IsDynamicObjectOnlyProgram: true,
                LfePresent: lfePresent,
                HasBed: false,
                BedChannelCount: 0,
                BedLfeCount: 0,
                HasIsf: false,
                IsfChannelCount: 0);
            return true;
        }

        // Dolby TrueHD §3.3.5 16ch_content_description (4 bits, LSB-indexed: 0x1 = bed, 0x2 = ISF, 0x4 = dynamic objects).
        // Values 0x0, 0x4 (dynamic-only when b_dyn_object_only_program == 0), and 0x8..0xF are reserved in TrueHD.
        if (!reader.TryReadBits(4, out var contentDesc) ||
            contentDesc is not (1U or 2U or 3U or 5U or 6U or 7U))
        {
            return false;
        }

        var hasBed = (contentDesc & 0x1U) != 0;
        var hasIsf = (contentDesc & 0x2U) != 0;
        var hasDynamicObjects = (contentDesc & 0x4U) != 0;

        var totalBedElements = 0;
        var bedFullRange = 0;
        var bedLfe = 0;
        var lfeAny = false;

        if (hasBed)
        {
            // Dolby TrueHD §3.3.5: b_bed_chan_distribute (1) + reserved (1), followed by a single bed instance.
            if (!reader.TrySkipBits(2) ||
                !reader.TryReadBit(out var lfeOnly))
            {
                return false;
            }

            if (lfeOnly)
            {
                totalBedElements = 1;
                bedLfe = 1;
            }
            else
            {
                // Dolby TrueHD §3.3.5: reserved bit set to 1 followed by 10-bit bed_channel_assignment (no 17-bit non-standard mask).
                if (!reader.TryReadBit(out var reservedOne) ||
                    !reservedOne ||
                    !reader.TryReadBits(10, out var stdMask) ||
                    stdMask == 0)
                {
                    return false;
                }

                var singleBed = BitOperations.PopCount(stdMask & StdBedSingleChannelMask);
                var pairedBed = BitOperations.PopCount(stdMask & StdBedPairedChannelMask);
                bedFullRange = singleBed + pairedBed * 2;
                bedLfe = BitOperations.PopCount(stdMask & StdBedLfeChannelMask);
                totalBedElements = bedFullRange + bedLfe;
            }

            lfeAny = bedLfe > 0;
        }

        var isfChannels = 0;
        if (hasIsf)
        {
            // Dolby TrueHD §3.3.5: only ISF indices 2 (10 ch), 3 (14 ch), and 4 (15 ch) are defined; 0..1 and 5..7 are reserved.
            if (!reader.TryReadBits(3, out var isfIdx))
            {
                return false;
            }

            isfChannels = isfIdx switch
            {
                2 => 10,
                3 => 14,
                4 => 15,
                _ => 0
            };

            if (isfChannels == 0)
            {
                return false;
            }
        }

        var dynamicObjects = 0;
        if (hasDynamicObjects)
        {
            if (!reader.TryReadBits(5, out var numDynObjBits))
            {
                return false;
            }

            dynamicObjects = (int)numDynObjBits + 1;
        }

        if (totalBedElements + isfChannels + dynamicObjects != codedElements)
        {
            return false;
        }

        info = new AtmosMeaningInfo(
            DialogueLevel: dialogueLevel,
            MixLevelCode: mixLevelCode,
            ChannelCount: codedElements,
            DynamicObjectCount: dynamicObjects,
            IsDynamicObjectOnlyProgram: false,
            LfePresent: lfeAny,
            HasBed: hasBed,
            BedChannelCount: bedFullRange,
            BedLfeCount: bedLfe,
            HasIsf: hasIsf,
            IsfChannelCount: isfChannels);
        return true;
    }

    private static bool TryInspectAccessUnitFraming(
        ReadOnlySpan<byte> data,
        int auStartOffset,
        int majorSyncBytes,
        byte substreams,
        bool hasAtmos,
        out int consumedEndOffset,
        out bool substream3RestartVerified,
        out bool isAccessUnitValid,
        out bool isTruncatedAu,
        out int substreamBitDepth,
        out bool hasSilentRestartBlock)
    {
        consumedEndOffset = auStartOffset + AccessUnitHeaderBytes + majorSyncBytes;
        substream3RestartVerified = false;
        isAccessUnitValid = false;
        isTruncatedAu = false;
        substreamBitDepth = 0;
        hasSilentRestartBlock = false;

        var auSlice = data[auStartOffset..];
        var substreamDirOffset = AccessUnitHeaderBytes + majorSyncBytes;
        var substreamDirBytes = substreams * 2;

        var auWord0 = BinaryPrimitives.ReadUInt16BigEndian(auSlice);
        var inputTiming = BinaryPrimitives.ReadUInt16BigEndian(auSlice.Slice(2, 2));
        var accessUnitBytes = (auWord0 & 0x0FFF) * 2;
        if (accessUnitBytes < substreamDirOffset + substreamDirBytes)
        {
            return false;
        }

        if (auSlice.Length < substreamDirOffset + substreamDirBytes)
        {
            // Packet ended right after major_sync_info before the substream directory completed.
            isTruncatedAu = true;
            consumedEndOffset = auStartOffset + auSlice.Length;
            return true;
        }

        Span<ushort> subHeaders = stackalloc ushort[MaxSubstreamCount];
        Span<ushort> subEndWords = stackalloc ushort[MaxSubstreamCount];

        var parityAcc = (ushort)(auWord0 ^ inputTiming);
        ushort prevEndWords = 0;
        var dirCursor = substreamDirOffset;

        for (var s = 0; s < substreams; s++)
        {
            if (dirCursor + 2 > auSlice.Length)
            {
                isTruncatedAu = true;
                consumedEndOffset = auStartOffset + auSlice.Length;
                return true;
            }

            if (dirCursor + 2 > accessUnitBytes)
            {
                return false;
            }

            var subHdr = BinaryPrimitives.ReadUInt16BigEndian(auSlice.Slice(dirCursor, 2));
            parityAcc ^= subHdr;
            dirCursor += 2;

            if ((subHdr & 0x8000) != 0)
            {
                if (dirCursor + 2 > auSlice.Length)
                {
                    isTruncatedAu = true;
                    consumedEndOffset = auStartOffset + auSlice.Length;
                    return true;
                }

                if (dirCursor + 2 > accessUnitBytes)
                {
                    return false;
                }

                parityAcc ^= BinaryPrimitives.ReadUInt16BigEndian(auSlice.Slice(dirCursor, 2));
                dirCursor += 2;
            }

            var endWords = (ushort)(subHdr & 0x0FFF);
            if (endWords <= prevEndWords)
            {
                return false;
            }

            subHeaders[s] = subHdr;
            subEndWords[s] = endWords;
            prevEndWords = endWords;
        }

        if (FoldParityToNibble(parityAcc) != AccessUnitExpectedParityNibble)
        {
            return false;
        }

        var payloadsStart = dirCursor;
        var totalSubstreamEndBytes = payloadsStart + prevEndWords * 2;
        if (totalSubstreamEndBytes > accessUnitBytes)
        {
            return false;
        }

        if (auSlice.Length < accessUnitBytes)
        {
            isTruncatedAu = true;
            consumedEndOffset = auStartOffset + auSlice.Length;
        }
        else
        {
            consumedEndOffset = auStartOffset + accessUnitBytes;
        }

        var primarySubstreamCount = hasAtmos ? substreams - 1 : substreams;
        var allPrimaryRestartsValid = true;
        var sawSilentRestart = false;
        for (var s = 0; s < primarySubstreamCount; s++)
        {
            var subStart = payloadsStart + (s == 0 ? 0 : subEndWords[s - 1] * 2);
            var subEnd = payloadsStart + subEndWords[s] * 2;
            if ((subHeaders[s] & 0x4000) != 0 || subStart + 2 > auSlice.Length || subEnd > auSlice.Length)
            {
                allPrimaryRestartsValid = false;
                continue;
            }

            // Dolby Table 20: substream 0 requires 0x31EA (0xF1EA), substream 1 permits 0x31EA or 0x31EB, substream 2 requires 0x31EB (0xF1EB).
            var payloadLen = subEnd - subStart;
            if ((subHeaders[s] & 0x2000) != 0 && payloadLen >= 2)
            {
                payloadLen -= 2;
            }

            if (!TryInspectPrimarySubstreamRestart(
                    auSlice.Slice(subStart, payloadLen),
                    s,
                    hasAtmos,
                    out var parsedDepth,
                    out var subSilent))
            {
                allPrimaryRestartsValid = false;
                continue;
            }

            if (subSilent)
            {
                sawSilentRestart = true;
            }

            if (parsedDepth > substreamBitDepth)
            {
                substreamBitDepth = parsedDepth;
            }
        }

        hasSilentRestartBlock = sawSilentRestart && substreamBitDepth == 0;

        // Dolby Table 20: only a 4-substream AU has a fourth substream (index 3) carrying the 0x31EC (0xF1EC) Atmos restart header.
        var atmosRestartValid = !hasAtmos;
        if (hasAtmos)
        {
            var atmosSubIdx = substreams - 1;
            if ((subHeaders[atmosSubIdx] & 0x4000) == 0)
            {
                var atmosSubStart = payloadsStart + (atmosSubIdx == 0 ? 0 : subEndWords[atmosSubIdx - 1] * 2);
                var atmosSubEnd = payloadsStart + subEndWords[atmosSubIdx] * 2;
                if (atmosSubEnd <= accessUnitBytes && atmosSubEnd <= auSlice.Length)
                {
                    var atmosPayloadLen = atmosSubEnd - atmosSubStart;
                    if ((subHeaders[atmosSubIdx] & 0x2000) != 0 && atmosPayloadLen >= 2)
                    {
                        atmosPayloadLen -= 2;
                    }

                    if (atmosPayloadLen >= 16)
                    {
                        var atmosPayload = auSlice.Slice(atmosSubStart, atmosPayloadLen);
                        var atmosFirstWord = BinaryPrimitives.ReadUInt16BigEndian(atmosPayload);
                        atmosRestartValid = atmosFirstWord == Substream3RestartWord &&
                                            atmosPayload[2..].ContainsAnyExcept((byte)0);
                        if (atmosSubIdx == 3)
                        {
                            substream3RestartVerified = atmosRestartValid;
                        }
                    }
                }
            }
        }

        isAccessUnitValid = !isTruncatedAu &&
                            allPrimaryRestartsValid &&
                            atmosRestartValid;
        return true;
    }

    private static bool TryInspectPrimarySubstreamRestart(
        ReadOnlySpan<byte> subPayload,
        int substreamIndex,
        bool hasAtmos,
        out int bitDepth,
        out bool isSilentRestart)
    {
        bitDepth = 0;
        isSilentRestart = false;
        if (subPayload.Length < 16)
        {
            return false;
        }

        var firstWord = BinaryPrimitives.ReadUInt16BigEndian(subPayload);
        var isAllowedSync = substreamIndex switch
        {
            0 => firstWord == Substream0RestartWord,
            1 => firstWord is Substream0RestartWord or Substream1Or2RestartWord,
            _ => firstWord == Substream1Or2RestartWord
        };
        if (!isAllowedSync)
        {
            return false;
        }

        var noiseType = (firstWord & 1) != 0;
        var reader = new SpanBitReader(subPayload, startBitOffset: 16);

        if (!reader.TrySkipBits(16) || // output_timestamp
            !reader.TryReadBits(4, out var minChannel) ||
            !reader.TryReadBits(4, out var maxChannel) ||
            !reader.TryReadBits(4, out var maxMatrixChannel) ||
            minChannel > maxChannel ||
            maxChannel > maxMatrixChannel ||
            maxMatrixChannel > 15)
        {
            return false;
        }

        // noise_shift (4) + noisegen_seed (23) + max_shift/lsbs/bits (19) + data_check_present (1) + lossless_check (8) + reserved (16) = 71 bits
        var chAssignBits = ((int)maxMatrixChannel + 1) * 6L;
        if (!reader.TrySkipBits(71L + chAssignBits))
        {
            return false;
        }

        var restartBitSize = (int)(14 + 16 + 12 + 71 + chAssignBits);
        var expectedChecksum = ComputeRestartHeaderChecksum(subPayload, restartBitSize);
        if (!reader.TryReadBits(8, out var actualChecksum) || expectedChecksum != (byte)actualChecksum)
        {
            return false;
        }

        // Restart header CRC-8 is valid; extract precision from read_decoding_params() if present.
        _ = TryExtractDecodingParamsBitDepth(
            ref reader,
            noiseType,
            hasAtmos,
            (int)minChannel,
            (int)maxChannel,
            (int)maxMatrixChannel,
            out bitDepth,
            out isSilentRestart);
        return true;
    }

    private static bool TryExtractDecodingParamsBitDepth(
        ref SpanBitReader reader,
        bool noiseType,
        bool hasAtmos,
        int minChannel,
        int maxChannel,
        int maxMatrixChannel,
        out int bitDepth,
        out bool isSilentRestart)
    {
        bitDepth = 0;
        isSilentRestart = false;

        // Immediately after the 8-bit restart header checksum, read_decoding_params() begins with PARAM_PRESENCE.
        Span<int> outputShift = stackalloc int[16];
        Span<int> quantStep = stackalloc int[16];
        Span<bool> channelSilent = stackalloc bool[16];
        ushort matrixOutMask = 0;

        uint paramFlags = 0xFF;
        if (!reader.TryReadBit(out var hasNewPresence))
        {
            return false;
        }

        if (hasNewPresence && !reader.TryReadBits(8, out paramFlags))
        {
            return false;
        }

        if ((paramFlags & 0x80) != 0) // PARAM_BLOCKSIZE
        {
            if (!reader.TryReadBit(out var hasBlockSize))
            {
                return false;
            }

            if (hasBlockSize && (!reader.TryReadBits(9, out var blockSize) || blockSize < 8))
            {
                return false;
            }
        }

        if ((paramFlags & 0x40) != 0) // PARAM_MATRIX
        {
            if (!reader.TryReadBit(out var hasMatrix))
            {
                return false;
            }

            if (hasMatrix)
            {
                if (!reader.TryReadBits(4, out var numMatrices) || numMatrices > 8)
                {
                    return false;
                }

                var maxChan = maxMatrixChannel + (noiseType ? 0 : 2);
                for (var mat = 0; mat < numMatrices; mat++)
                {
                    if (!reader.TryReadBits(4, out var matOutCh) ||
                        !reader.TryReadBits(4, out var fracBits) ||
                        !reader.TrySkipBits(1) || // lsb_bypass
                        matOutCh > (uint)maxMatrixChannel ||
                        fracBits > 14)
                    {
                        return false;
                    }

                    matrixOutMask |= (ushort)(1 << (int)matOutCh);

                    for (var ch = 0; ch <= maxChan; ch++)
                    {
                        if (!reader.TryReadBit(out var hasCoeff))
                        {
                            return false;
                        }

                        if (hasCoeff && !reader.TrySkipBits(fracBits + 2))
                        {
                            return false;
                        }
                    }

                    if (noiseType && !reader.TrySkipBits(4)) // matrix_noise_shift
                    {
                        return false;
                    }
                }
            }
        }

        if ((paramFlags & 0x20) != 0) // PARAM_OUTSHIFT
        {
            if (!reader.TryReadBit(out var hasOutShift))
            {
                return false;
            }

            if (hasOutShift)
            {
                for (var ch = 0; ch <= maxMatrixChannel; ch++)
                {
                    if (!reader.TryReadBits(4, out var rawShift))
                    {
                        return false;
                    }

                    outputShift[ch] = rawShift >= 8 ? (int)rawShift - 16 : (int)rawShift;
                }
            }
        }

        if ((paramFlags & 0x10) != 0) // PARAM_QUANTSTEP
        {
            if (!reader.TryReadBit(out var hasQuantStep))
            {
                return false;
            }

            if (hasQuantStep)
            {
                for (var ch = 0; ch <= maxChannel; ch++)
                {
                    if (!reader.TryReadBits(4, out var qStep))
                    {
                        return false;
                    }

                    quantStep[ch] = (int)qStep;
                }
            }
        }

        // Parse optional read_channel_params() per channel to identify silent blocks/channels (codebook == 0, huff_lsbs <= 1, no FIR/IIR).
        for (var ch = minChannel; ch <= maxChannel; ch++)
        {
            if (!reader.TryReadBit(out var hasChannelParams))
            {
                break;
            }

            if (!hasChannelParams)
            {
                continue;
            }

            var firOrder = 0U;
            if ((paramFlags & 0x08) != 0) // PARAM_FIR
            {
                if (!reader.TryReadBit(out var hasFir) ||
                    (hasFir && !TrySkipFilterParams(ref reader, isIir: false, out firOrder)))
                {
                    break;
                }
            }

            var iirOrder = 0U;
            if ((paramFlags & 0x04) != 0) // PARAM_IIR
            {
                if (!reader.TryReadBit(out var hasIir) ||
                    (hasIir && !TrySkipFilterParams(ref reader, isIir: true, out iirOrder)))
                {
                    break;
                }
            }

            var hasHuffOffset = false;
            var huffOffset = 0U;
            if ((paramFlags & 0x02) != 0) // PARAM_HUFFOFFSET
            {
                if (!reader.TryReadBit(out hasHuffOffset) ||
                    (hasHuffOffset && !reader.TryReadBits(15, out huffOffset)))
                {
                    break;
                }
            }

            if (!reader.TryReadBits(2, out var codebook))
            {
                break;
            }

            var huffLsbs = 24U;
            if ((paramFlags & 0x01) != 0 && !reader.TryReadBits(5, out huffLsbs))
            {
                break;
            }

            if (firOrder == 0 &&
                iirOrder == 0 &&
                codebook == 0 &&
                (huffLsbs == 0 || (huffLsbs == 1 && (!hasHuffOffset || huffOffset is 0U or 1U))))
            {
                channelSilent[ch] = true;
            }
        }

        var hasActiveChannel = false;
        var maxDetectedBits = 16;
        for (var ch = minChannel; ch <= maxChannel; ch++)
        {
            if (channelSilent[ch])
            {
                continue;
            }

            hasActiveChannel = true;
            var zeroLsbs = quantStep[ch] + Math.Max(0, outputShift[ch]);
            if ((matrixOutMask & (1 << ch)) != 0 && outputShift[ch] == 7 && quantStep[ch] == 0)
            {
                // 4-bit signed output_shift saturates at +7 on 16-bit audio (8 trailing zero bits),
                // and both integer and fractional rematrixing can leave quant_step_size == 0 on matrix_out_ch.
                zeroLsbs = 8;
            }

            var effectiveBits = 24 - zeroLsbs;
            // Dolby TrueHD+Atmos operates on a 24-bit pipeline (with rare 16-bit sources) and applies
            // ~19-20 bit LSB truncation on legacy downmix substreams; never report 20-bit for Atmos.
            var quantizedDepth = effectiveBits <= 16
                ? 16
                : hasAtmos || effectiveBits > 20
                    ? 24
                    : 20;
            if (quantizedDepth > maxDetectedBits)
            {
                maxDetectedBits = quantizedDepth;
            }
        }

        if (!hasActiveChannel)
        {
            isSilentRestart = true;
            return false;
        }

        bitDepth = maxDetectedBits;
        return true;
    }

    private static bool TrySkipFilterParams(ref SpanBitReader reader, bool isIir, out uint order)
    {
        order = 0;
        var maxOrder = isIir ? 4U : 8U;
        if (!reader.TryReadBits(4, out order) || order > maxOrder)
        {
            return false;
        }

        if (order == 0)
        {
            return true;
        }

        if (!reader.TrySkipBits(4) || // shift
            !reader.TryReadBits(5, out var coeffBits) ||
            !reader.TryReadBits(3, out var coeffShift) ||
            coeffBits is < 1 or > 16 ||
            coeffBits + coeffShift > 16 ||
            !reader.TrySkipBits(order * (long)coeffBits) ||
            !reader.TryReadBit(out var hasState))
        {
            return false;
        }

        if (!hasState)
        {
            return true;
        }

        return isIir &&
               reader.TryReadBits(4, out var stateBits) &&
               reader.TrySkipBits(4) && // state_shift
               reader.TrySkipBits(order * (long)stateBits);
    }

    internal static byte ComputeRestartHeaderChecksum(ReadOnlySpan<byte> subPayload, int bitSize)
    {
        var crc = 0;
        var endBit = 2 + bitSize;
        for (var bitPos = 2; bitPos < endBit; bitPos++)
        {
            var bit = (subPayload[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
            crc = (crc << 1) ^ bit;
            if ((crc & 0x100) != 0)
            {
                crc ^= RestartHeaderCrc8Poly;
            }
        }

        return (byte)crc;
    }

    private static bool ConsumeCompleteDeltaAccessUnits(
        ReadOnlySpan<byte> data,
        byte? knownSubstreams,
        out int consumedBytes)
    {
        consumedBytes = 0;
        var cursor = 0;

        while (cursor + MinDeltaAccessUnitBytes <= data.Length &&
               TryMatchSingleDeltaAccessUnit(data[cursor..], knownSubstreams, out var singleAuBytes))
        {
            cursor += singleAuBytes;
        }

        consumedBytes = cursor;
        return cursor > 0;
    }

    private static bool TryMatchSingleDeltaAccessUnit(
        ReadOnlySpan<byte> data,
        byte? knownSubstreams,
        out int singleAuBytes)
    {
        singleAuBytes = 0;
        if (data.Length < MinDeltaAccessUnitBytes ||
            BinaryPrimitives.ReadUInt16BigEndian(data) == Ac3SyncWord)
        {
            return false;
        }

        if (data.Length >= AccessUnitHeaderBytes + 4 &&
            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(AccessUnitHeaderBytes, 4)) == TrueHdFormatSync)
        {
            return false;
        }

        var auWord0 = BinaryPrimitives.ReadUInt16BigEndian(data);
        var inputTiming = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var accessUnitBytes = (auWord0 & 0x0FFF) * 2;
        if (accessUnitBytes < MinDeltaAccessUnitBytes || accessUnitBytes > data.Length)
        {
            return false;
        }

        var minSub = knownSubstreams ?? MinSubstreamCount;
        var maxSub = knownSubstreams ?? MaxSubstreamCount;

        for (var subCount = minSub; subCount <= maxSub; subCount++)
        {
            if (AccessUnitHeaderBytes + subCount * 2 >= accessUnitBytes)
            {
                continue;
            }

            var parityAcc = (ushort)(auWord0 ^ inputTiming);
            ushort prevEndWords = 0;
            var dirCursor = AccessUnitHeaderBytes;
            var validDirectory = true;

            for (var s = 0; s < subCount; s++)
            {
                if (dirCursor + 2 > accessUnitBytes)
                {
                    validDirectory = false;
                    break;
                }

                var subHdr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(dirCursor, 2));
                parityAcc ^= subHdr;
                dirCursor += 2;

                if ((subHdr & 0x8000) != 0)
                {
                    if (dirCursor + 2 > accessUnitBytes)
                    {
                        validDirectory = false;
                        break;
                    }

                    parityAcc ^= BinaryPrimitives.ReadUInt16BigEndian(data.Slice(dirCursor, 2));
                    dirCursor += 2;
                }

                var endWords = (ushort)(subHdr & 0x0FFF);
                if (endWords <= prevEndWords)
                {
                    validDirectory = false;
                    break;
                }

                prevEndWords = endWords;
            }

            if (!validDirectory ||
                FoldParityToNibble(parityAcc) != AccessUnitExpectedParityNibble ||
                dirCursor + prevEndWords * 2 > accessUnitBytes)
            {
                continue;
            }

            singleAuBytes = accessUnitBytes;
            return true;
        }

        return false;
    }

    private static bool HasTrueHdSyncCandidate(ReadOnlySpan<byte> data)
    {
        var limit = data.Length - 4;
        for (var idx = 0; idx <= limit; idx++)
        {
            var rel = data[idx..].IndexOf((byte)0xF8);
            if (rel < 0 || idx + rel > limit)
            {
                return false;
            }

            idx += rel;
            if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(idx, 4)) == TrueHdFormatSync)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLikelyAc3Packet(ReadOnlySpan<byte> data)
    {
        if (data.Length < MinAc3SyncHeaderBytes ||
            BinaryPrimitives.ReadUInt16BigEndian(data) != Ac3SyncWord)
        {
            return false;
        }

        var bsid = (byte)((data[5] >> 3) & 0x1F);
        var fscod = (byte)((data[4] >> 6) & 0x03);
        var frmsizecod = (byte)(data[4] & 0x3F);
        return bsid is >= 1 and <= 8 && fscod < 3 && frmsizecod < 38;
    }

    private static bool HasAc3SyncCandidate(ReadOnlySpan<byte> data)
    {
        var limit = data.Length - MinAc3SyncHeaderBytes;
        for (var idx = 0; idx <= limit; idx++)
        {
            var rel = data[idx..].IndexOf((byte)0x0B);
            if (rel < 0 || idx + rel > limit)
            {
                return false;
            }

            idx += rel;
            if (data[idx + 1] == 0x77)
            {
                return true;
            }
        }

        return false;
    }

    private static byte FoldParityToNibble(ushort value)
    {
        value ^= (ushort)(value >> 8);
        value ^= (ushort)(value >> 4);
        return (byte)(value & 0x0F);
    }

    private ref struct SpanBitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly long _endBitOffset;
        private long _bitOffset;

        public SpanBitReader(ReadOnlySpan<byte> data, long startBitOffset = 0)
        {
            _data = data;
            _endBitOffset = data.Length * 8L;
            _bitOffset = startBitOffset;
        }

        private SpanBitReader(ReadOnlySpan<byte> data, long startBitOffset, long endBitOffset)
        {
            _data = data;
            _bitOffset = startBitOffset;
            _endBitOffset = endBitOffset;
        }

        public readonly SpanBitReader CreateBoundedSlice(long maxBitLength)
        {
            var clampedEnd = maxBitLength <= 0
                ? _bitOffset
                : Math.Min(_endBitOffset, _bitOffset + maxBitLength);
            return new SpanBitReader(_data, _bitOffset, clampedEnd);
        }

        public bool TryReadBit(out bool value)
        {
            if (_bitOffset >= _endBitOffset)
            {
                value = false;
                return false;
            }

            var byteIndex = (int)(_bitOffset >> 3);
            var bitShift = 7 - (int)(_bitOffset & 7);
            _bitOffset++;
            value = ((_data[byteIndex] >> bitShift) & 1) != 0;
            return true;
        }

        public bool TryReadBits(int count, out uint value)
        {
            if ((uint)count > 32 || _bitOffset + count > _endBitOffset)
            {
                value = 0;
                return false;
            }

            var result = 0U;
            for (var i = 0; i < count; i++)
            {
                var byteIndex = (int)(_bitOffset >> 3);
                var bitShift = 7 - (int)(_bitOffset & 7);
                _bitOffset++;
                result = (result << 1) | (uint)((_data[byteIndex] >> bitShift) & 1);
            }

            value = result;
            return true;
        }

        public bool TrySkipBits(long count)
        {
            if (count < 0 || _bitOffset + count > _endBitOffset)
            {
                return false;
            }

            _bitOffset += count;
            return true;
        }
    }
}
