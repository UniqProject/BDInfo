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

public static class TSCodecDTSHD
{
    internal const uint ExssSyncWord = 0x6458_2025U;
    internal const uint SyncWordXll = 0x41A2_9547U;
    internal const uint SyncWordXbr = 0x655E_315EU;
    internal const uint SyncWordLbr = 0x0A80_1921U;
    internal const uint SyncWordXXCh = 0x4700_4A03U;
    internal const uint SyncWordX96 = 0x1D95_F262U;

    // DTS:X and IMAX Enhanced extension signatures (FFmpeg classification: D0 and D1 = IMAX; 0x02000850 and D2..D4 = DTS:X).
    internal const uint SyncWordDtsX = 0x0200_0850U;
    internal const uint SyncWordDtsXImax0 = 0xF140_00D0U;
    internal const uint SyncWordDtsXImax1 = 0xF140_00D1U;
    internal const uint SyncWordDtsX2 = 0xF140_00D2U;
    internal const uint SyncWordDtsX3 = 0xF140_00D3U;
    internal const uint SyncWordDtsX4 = 0xF140_00D4U;

    internal const int MaxQuickScanPlainPesPackets = 16;
    internal const int MaxQuickScanDtsXObjectPesPackets = 128;

    private const int MinExssHeaderBytes = 10;
    private const int MinHraComponentHeaderBytes = 7;
    private const int MaxInitPesPackets = 64;
    private const int MaxExssFramesWithoutCore = 6;
    private const int MaxPbrExssFrames = 8;
    private const int MaxCarryOverBytes = 65_536;
    private const int MaxPbrBufferBytes = 262_144;

    private const long BdMaxMasterAudioBitrate = 24_500_000L;
    private const long BdMaxHighResBitrate = 6_000_000L;
    private const long BdMaxSecondaryLbrBitrate = 256_000L;

    private const byte RepresentationTypeLtRt = 2;
    private const byte RepresentationTypeLhRhHeadphoneX = 3;
    private const byte LbrHeaderDecoderInit = 2;
    private const byte PresentationHeaderTag = 0xF1;
    private const byte SupplementalXllChunkType = 69;

    // ETSI TS 102 114 Table 7-10 ExSS / LBR pair-based loudspeaker bitmask classifications.
    // Single-channel bits: C (0x1), Cs (0x10), Ch (0x80), Oh (0x100), Chr (0x4000), Clf (0x10000).
    private const uint SpkrSingleChannelMask =
        0x00001U | 0x00010U | 0x00080U | 0x00100U | 0x04000U | 0x10000U;

    // Paired-channel bits: LR (0x2), LsRs (0x4), LhRh (0x20), LsrRsr (0x40), LcRc (0x200),
    // LwRw (0x400), LssRss (0x800), LhsRhs (0x2000), LhrRhr (0x8000), LlfRlf (0x20000), bits 18..19 (0x40000 | 0x80000).
    private const uint SpkrPairedChannelMask =
        0x00002U | 0x00004U | 0x00020U | 0x00040U | 0x00200U |
        0x00400U | 0x00800U | 0x02000U | 0x08000U | 0x20000U |
        0x40000U | 0x80000U;

    // ExSS LFE bits: LFE1 (0x8), LFE2 (0x1000).
    private const uint SpkrLfeChannelMask = 0x00008U | 0x01000U;
    private const uint SpkrRearCenterCsBit = 0x00010U;

    // ETSI TS 102 114 Table 8-7 / FFmpeg DCASpeakerMask individual per-channel XLL bitmask constants.
    private const uint XllSpkrLfeChannelMask = 0x0000_0020U | 0x0001_0000U;

    private static ReadOnlySpan<byte> XllSyncBytes => [0x41, 0xA2, 0x95, 0x47];
    private static ReadOnlySpan<byte> AlternateOuterTail => [0x34, 0x38, 0x8C, 0x4F, 0x00];
    private static ReadOnlySpan<byte> PostAssetExtensionMagic => [0x3A, 0x42, 0x9B, 0x0A, 0x00, 0x11];

    // ETSI TS 102 114 Table 7-8 / Table 8-5 ExSS & XLL Sampling Frequencies.
    private static ReadOnlySpan<int> ExssSampleRates =>
    [
        8_000, 16_000, 32_000, 64_000, 128_000,
        22_050, 44_100, 88_200, 176_400, 352_800,
        12_000, 24_000, 48_000, 96_000, 192_000, 384_000
    ];

    // ETSI TS 102 114 Table 7-3 Reference Clock Frequencies.
    private static ReadOnlySpan<int> ExssReferenceClocks =>
    [
        32_000, 44_100, 48_000, 0
    ];

    // ETSI TS 102 114 Table 8-8 Primary channel-set downmix output channel counts (nLLDownmixType 0..7):
    // 0: 1/0 (1), 1: 2/0 (2), 2: Lt/Rt (2), 3: 3/0 (3), 4: 2/1 (3), 5: 2/2 (4), 6: 3/1 (4), 7: invalid (0).
    private static ReadOnlySpan<byte> XllDownmixChannelCounts =>
    [
        1, 2, 2, 3, 3, 4, 4, 0
    ];

    [Flags]
    public enum DtsExtensionMask : ushort
    {
        None = 0,
        CssCore = 0x001,
        CssXxch = 0x002,
        CssX96 = 0x004,
        CssXch = 0x008,
        ExssCore = 0x010,
        ExssXbr = 0x020,
        ExssXxch = 0x040,
        ExssX96 = 0x080,
        ExssLbr = 0x100,
        ExssXll = 0x200,
        ExssRsv1 = 0x400,
        ExssRsv2 = 0x800
    }

    public sealed record DtsHdMetadata(
        int SampleRate,
        int ChannelCount,
        int LfeCount,
        int BitDepth,
        long ExssBitrate,
        bool IsVbr,
        DtsExtensionMask ExtensionMask,
        uint SpeakerActivityMask,
        int NumAudioPresentations,
        int NumAssets,
        int XllChannelSetCount,
        bool HasDtsX,
        bool IsImaxEnhanced,
        bool IsHeadphoneX,
        bool HasCoreStream,
        bool IsBdCompliant,
        int SupplementalChannels = 0,
        int DynamicObjectCount = 0);

    private struct ByteBuffer16
    {
        private ulong _lo;
        private ulong _hi;

        public byte this[int index]
        {
            readonly get
            {
                var shift = (index & 7) << 3;
                return (byte)(((index < 8 ? _lo : _hi) >> shift) & 0xFFUL);
            }
            set
            {
                var shift = (index & 7) << 3;
                var mask = ~(0xFFUL << shift);
                if (index < 8)
                {
                    _lo = (_lo & mask) | ((ulong)value << shift);
                }
                else
                {
                    _hi = (_hi & mask) | ((ulong)value << shift);
                }
            }
        }
    }

    private struct UShortBuffer16
    {
        private ulong _w0;
        private ulong _w1;
        private ulong _w2;
        private ulong _w3;

        public ushort this[int index]
        {
            readonly get
            {
                var shift = (index & 3) << 4;
                var word = (index >> 2) switch
                {
                    0 => _w0,
                    1 => _w1,
                    2 => _w2,
                    _ => _w3
                };
                return (ushort)((word >> shift) & 0xFFFFUL);
            }
            set
            {
                var shift = (index & 3) << 4;
                var mask = ~(0xFFFFUL << shift);
                var bits = (ulong)value << shift;
                switch (index >> 2)
                {
                    case 0: _w0 = (_w0 & mask) | bits; break;
                    case 1: _w1 = (_w1 & mask) | bits; break;
                    case 2: _w2 = (_w2 & mask) | bits; break;
                    default: _w3 = (_w3 & mask) | bits; break;
                }
            }
        }
    }

    private struct PrivateXllNavInfo
    {
        public bool MetadataPresent;
        public bool ObjectMetadataPresent;
        public int MetadataOffset;
        public int MetadataElementCount;
        public ByteBuffer16 MetadataElementSizes;
        public int AssociatedChunkCount;
        public ByteBuffer16 AssociatedChunkTypes;
        public UShortBuffer16 AssociatedChunkExtents;

        public readonly bool HasAnyMetadata => MetadataPresent || ObjectMetadataPresent;

        public readonly PrivateXllNavInfo WithOffsetShift(int delta) =>
            WithExactOffset(MetadataOffset - delta);

        public readonly PrivateXllNavInfo WithExactOffset(int newOffset)
        {
            var copy = this;
            copy.MetadataOffset = newOffset;
            if (copy.MetadataOffset < 0)
            {
                copy.MetadataPresent = false;
                copy.ObjectMetadataPresent = false;
                copy.MetadataElementCount = 0;
                copy.AssociatedChunkCount = 0;
            }

            return copy;
        }
    }

    private readonly record struct SavedPbrPrivateNav(
        PrivateXllNavInfo PrimaryNav,
        PrivateXllNavInfo FallbackNav,
        int NumAssets,
        uint SpeakerMask);

    private struct IntBuffer4
    {
        private int _e0;
        private int _e1;
        private int _e2;
        private int _e3;

        public int this[int index]
        {
            readonly get => index switch
            {
                0 => _e0,
                1 => _e1,
                2 => _e2,
                _ => _e3
            };
            set
            {
                switch (index)
                {
                    case 0: _e0 = value; break;
                    case 1: _e1 = value; break;
                    case 2: _e2 = value; break;
                    default: _e3 = value; break;
                }
            }
        }
    }

    private struct CachedStaticSubstream
    {
        public bool IsPopulated;
        public int RefClock;
        public int FrameDurationSamples;
        public int NumAudioPresentations;
        public int NumAssets;
        public bool MixMetadataEnabled;
        public int NumMixOutConfigs;
        public IntBuffer4 MixOutChCounts;
    }

    private struct CachedStaticAsset
    {
        public bool IsPopulated;
        public int SampleRate;
        public int BitDepth;
        public int TotalNumChs;
        public int ChannelCount;
        public int LfeCount;
        public uint SpeakerActivityMask;
        public bool SpkrMaskEnabled;
        public bool IsOneToOneMap;
        public bool EmbeddedStereo;
        public bool EmbeddedSixCh;
        public byte RepresentationType;
    }

    private readonly record struct ParsedAssetInfo(
        int AssetSize,
        int SampleRate,
        int BitDepth,
        int ChannelCount,
        int LfeCount,
        uint SpeakerActivityMask,
        bool IsOneToOneMap,
        byte RepresentationType,
        int DialNorm,
        DtsExtensionMask ExtensionMask,
        int DeclaredComponentsSize,
        int XbrOffset,
        int XbrSize,
        int XxchOffset,
        int XxchSize,
        int X96Offset,
        int X96Size,
        int LbrOffset,
        int LbrSize,
        int XllOffset,
        int XllSize,
        bool XllSyncPresent,
        int XllDelayFrames,
        int XllSyncOffset,
        PrivateXllNavInfo PrivateNav,
        PrivateXllNavInfo FallbackPrivateNav = default);

    private readonly record struct ParsedExssFrame(
        int FrameOffset,
        int HeaderSizeBytes,
        int FrameSizeBytes,
        int SampleRate,
        int ChannelCount,
        int LfeCount,
        int BitDepth,
        int DialNorm,
        long ExssBitrate,
        uint SpeakerActivityMask,
        TSAudioMode AudioMode,
        DtsExtensionMask ExtensionMask,
        int NumAudioPresentations,
        int NumAssets,
        int XllChannelSetCount,
        bool IsXllVerified,
        bool IsLbrVerified,
        bool IsHraVerified,
        bool HasDtsX,
        bool IsImaxEnhanced,
        bool IsHeadphoneX,
        int SupplementalChannels,
        int DynamicObjectCount,
        bool HasVerificationFailure = false);

    private sealed class PbrAccumulator
    {
        public byte[]? Buffer;
        public int Length;
        public int ExpectedSize; // 0 when XLL Common Header is still incomplete across ExSS packets.
        public int DelayFrames;
        public bool CompletedAtLeastOneFrame;
        public readonly SavedPbrPrivateNav[] SavedNavs = new SavedPbrPrivateNav[4];
        public int SavedNavCount;
        public uint SavedSpeakerMask;
        public bool HasStaticMetadata;
        public readonly CachedStaticSubstream[] StaticSubstreams = new CachedStaticSubstream[4];
        public readonly CachedStaticAsset[] StaticAssets = new CachedStaticAsset[32];

        public bool IsPreInitPending => Length > 0 && !CompletedAtLeastOneFrame;

        public void StartBuffering(
            ReadOnlySpan<byte> initialSlice,
            int expectedSize,
            int delayFrames,
            in PrivateXllNavInfo primaryNav,
            in PrivateXllNavInfo fallbackNav,
            int sliceOffsetInXllRegion,
            int numAssets,
            uint spkrMask)
        {
            if (initialSlice.IsEmpty ||
                initialSlice.Length > MaxPbrBufferBytes ||
                expectedSize > MaxPbrBufferBytes)
            {
                ClearPending();
                return;
            }

            var targetCap = Math.Min(MaxPbrBufferBytes, Math.Max(expectedSize, Math.Max(initialSlice.Length, 4096)));
            if (Buffer is null || Buffer.Length < targetCap)
            {
                Buffer = new byte[targetCap];
            }

            initialSlice.CopyTo(Buffer);
            Length = initialSlice.Length;
            ExpectedSize = expectedSize;
            DelayFrames = delayFrames;
            SavedNavCount = 0;
            SavedSpeakerMask = spkrMask;

            var shiftedPrimary = primaryNav.WithOffsetShift(sliceOffsetInXllRegion);
            var shiftedFallback = fallbackNav.WithOffsetShift(sliceOffsetInXllRegion);
            AddCandidateNav(in shiftedPrimary, in shiftedFallback, offsetDeltaToAdd: 0, maxSliceBound: -1, numAssets, spkrMask);
        }

        public void AddCandidateNav(
            in PrivateXllNavInfo primaryNav,
            in PrivateXllNavInfo fallbackNav,
            int offsetDeltaToAdd,
            int maxSliceBound,
            int numAssets,
            uint spkrMask)
        {
            var p = default(PrivateXllNavInfo);
            if (primaryNav.HasAnyMetadata &&
                primaryNav.MetadataOffset >= 0 &&
                (maxSliceBound < 0 || primaryNav.MetadataOffset < maxSliceBound))
            {
                p = primaryNav.WithExactOffset(primaryNav.MetadataOffset + offsetDeltaToAdd);
            }

            var f = default(PrivateXllNavInfo);
            if (fallbackNav.HasAnyMetadata &&
                fallbackNav.MetadataOffset >= 0 &&
                (maxSliceBound < 0 || fallbackNav.MetadataOffset < maxSliceBound))
            {
                f = fallbackNav.WithExactOffset(fallbackNav.MetadataOffset + offsetDeltaToAdd);
            }

            if (!p.HasAnyMetadata && !f.HasAnyMetadata)
            {
                return;
            }

            if (SavedSpeakerMask == 0 && spkrMask != 0)
            {
                SavedSpeakerMask = spkrMask;
            }

            if (SavedNavCount < 4)
            {
                SavedNavs[SavedNavCount++] = new SavedPbrPrivateNav(p, f, numAssets, spkrMask);
            }
        }

        public bool EnsureCapacityForAppend(int additionalBytes)
        {
            if (additionalBytes < 0 || Length + additionalBytes > MaxPbrBufferBytes)
            {
                ClearPending();
                return false;
            }

            var needed = Length + additionalBytes;
            if (Buffer is null)
            {
                Buffer = new byte[Math.Min(MaxPbrBufferBytes, Math.Max(needed, 4096))];
                return true;
            }

            if (Buffer.Length < needed)
            {
                var nextCap = Math.Min(MaxPbrBufferBytes, Math.Max(needed, Buffer.Length * 2));
                var resized = new byte[nextCap];
                Buffer.AsSpan(0, Length).CopyTo(resized);
                Buffer = resized;
            }

            return true;
        }

        public void ClearPending()
        {
            Length = 0;
            ExpectedSize = 0;
            DelayFrames = 0;
            SavedNavCount = 0;
            SavedSpeakerMask = 0;
        }

        public void CopyFrom(PbrAccumulator other)
        {
            Buffer = other.Buffer;
            Length = other.Length;
            ExpectedSize = other.ExpectedSize;
            DelayFrames = other.DelayFrames;
            CompletedAtLeastOneFrame = other.CompletedAtLeastOneFrame;
            other.SavedNavs.AsSpan().CopyTo(SavedNavs);
            SavedNavCount = other.SavedNavCount;
            SavedSpeakerMask = other.SavedSpeakerMask;
            HasStaticMetadata = other.HasStaticMetadata;
            other.StaticSubstreams.AsSpan().CopyTo(StaticSubstreams);
            other.StaticAssets.AsSpan().CopyTo(StaticAssets);
        }
    }

    private sealed class PendingStreamState
    {
        public int PesPacketsScanned;
        public int ExssFramesSeen;
        public bool HasHeaderVerificationFailure;
        public ParsedExssFrame? ExssFrame;
        public byte[]? CarryOverBytes;
        public readonly PbrAccumulator Pbr = new();
    }

    public static void Scan(TSAudioStream? stream, TSStreamBuffer? buffer, long bitrate, ref string? tag)
    {
        if (stream is null || buffer is null)
        {
            return;
        }

        if (stream.IsInitialized)
        {
            ScanPostInitialize(stream, buffer, ref tag);
            return;
        }

        buffer.BSResetBits();
        var initialPos = (int)buffer.Position;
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

        var pbr = state?.Pbr ?? new PbrAccumulator();
        var isSecondaryAudio = stream.StreamType == TSStreamType.DTS_HD_SECONDARY_AUDIO;
        var foundExss = TryParseExssFrame(
            searchSpan,
            pbr,
            out var exssFrame,
            out var isExssTruncated,
            out var truncatedExssOffset,
            out var hasExssHeaderFailure);
        if (hasExssHeaderFailure)
        {
            state ??= CreateAndAttachState(stream, pbr);
            state.HasHeaderVerificationFailure = true;
        }

        var foundCore = false;
        var coreEndOffset = 0;

        if (!isSecondaryAudio && stream.CoreStream is not { IsInitialized: true })
        {
            if (foundExss)
            {
                if (exssFrame.FrameOffset >= TSCodecDTS.MinCoreFrameSizeBytes)
                {
                    foundCore = TryScanCoreInSlice(stream, searchSpan[..exssFrame.FrameOffset], bitrate, out coreEndOffset);
                }

                var exssEnd = exssFrame.FrameOffset + exssFrame.FrameSizeBytes;
                if (!foundCore && exssEnd + TSCodecDTS.MinCoreFrameSizeBytes <= searchSpan.Length)
                {
                    if (TryScanCoreInSlice(stream, searchSpan[exssEnd..], bitrate, out var postCoreEnd))
                    {
                        foundCore = true;
                        coreEndOffset = exssEnd + postCoreEnd;
                    }
                }
            }
            else if (isExssTruncated && truncatedExssOffset >= TSCodecDTS.MinCoreFrameSizeBytes)
            {
                foundCore = TryScanCoreInSlice(stream, searchSpan[..truncatedExssOffset], bitrate, out coreEndOffset);
            }
            else if (!isExssTruncated)
            {
                foundCore = TryScanCoreInSlice(stream, searchSpan, bitrate, out coreEndOffset);
            }
        }

        if (foundExss)
        {
            tag = "HD";
            state ??= CreateAndAttachState(stream, pbr);
            state.ExssFramesSeen++;

            var mergedExss = state.ExssFrame is { } prev
                ? MergeExssFrames(in prev, in exssFrame)
                : exssFrame;

            var cursor = exssFrame.FrameOffset + exssFrame.FrameSizeBytes;
            var trailingTruncatedOffset = -1;
            while (cursor + 4 <= searchSpan.Length)
            {
                if (!isSecondaryAudio && stream.CoreStream is not { IsInitialized: true })
                {
                    _ = TryScanCoreInSlice(stream, searchSpan[cursor..], bitrate, out _);
                }

                if (!TryParseExssFrame(
                        searchSpan[cursor..],
                        state.Pbr,
                        out var nextExss,
                        out var nextTrunc,
                        out var nextTruncRel,
                        out var nextHeaderFailure))
                {
                    if (nextHeaderFailure)
                    {
                        state.HasHeaderVerificationFailure = true;
                    }

                    if (nextTrunc && nextTruncRel >= 0)
                    {
                        trailingTruncatedOffset = cursor + nextTruncRel;
                    }
                    break;
                }

                if (nextHeaderFailure)
                {
                    state.HasHeaderVerificationFailure = true;
                }

                if (!isSecondaryAudio &&
                    stream.CoreStream is not { IsInitialized: true } &&
                    nextExss.FrameOffset >= TSCodecDTS.MinCoreFrameSizeBytes)
                {
                    _ = TryScanCoreInSlice(stream, searchSpan.Slice(cursor, nextExss.FrameOffset), bitrate, out _);
                }

                mergedExss = MergeExssFrames(in mergedExss, in nextExss);
                state.ExssFramesSeen++;
                cursor += nextExss.FrameOffset + nextExss.FrameSizeBytes;
            }

            if (state.HasHeaderVerificationFailure && !mergedExss.HasVerificationFailure)
            {
                mergedExss = mergedExss with { HasVerificationFailure = true };
            }

            state.ExssFrame = mergedExss;
            ApplyExssToStream(stream, in mergedExss, bitrate, coreInSamePes: foundCore);

            var pbrResolved = !state.Pbr.IsPreInitPending || state.ExssFramesSeen >= MaxPbrExssFrames;
            var hasRequiredCore = isSecondaryAudio || stream.CoreStream is { IsInitialized: true };
            var hasRequiredBitrate = stream.StreamType == TSStreamType.DTS_HD_MASTER_AUDIO || stream.BitRate > 0;
            var canFinalize = (pbrResolved && hasRequiredCore && hasRequiredBitrate) ||
                              (pbrResolved && hasRequiredBitrate && state.ExssFramesSeen >= MaxExssFramesWithoutCore) ||
                              state.PesPacketsScanned >= MaxInitPesPackets;

            if (canFinalize)
            {
                PreservePostInitContinuity(stream, state, searchSpan, cursor, trailingTruncatedOffset);
                state.CarryOverBytes = null;
                FinalizeInitialized(stream, in mergedExss);
                var consumedData = Math.Clamp(Math.Max(cursor, coreEndOffset) - carryLen, 0, data.Length);
                buffer.Seek(initialPos + consumedData, SeekOrigin.Begin);
                buffer.BSResetBits();
                return;
            }

            if (trailingTruncatedOffset >= 0)
            {
                SaveCarryOver(state, searchSpan[trailingTruncatedOffset..]);
            }
            else if (cursor < searchSpan.Length)
            {
                SaveCarryOver(state, searchSpan[cursor..]);
            }
            else
            {
                state.CarryOverBytes = null;
            }

            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        if (isExssTruncated && truncatedExssOffset >= 0)
        {
            tag = "HD";
            state ??= CreateAndAttachState(stream, pbr);
            SaveCarryOver(state, searchSpan[truncatedExssOffset..]);
            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();

            if (state.PesPacketsScanned >= MaxInitPesPackets && state.ExssFrame is { } existing)
            {
                state.Pbr.ClearPending();
                ApplyExssToStream(stream, in existing, bitrate);
                FinalizeInitialized(stream, in existing);
            }

            return;
        }

        if (foundCore)
        {
            tag = "CORE";
            if (state is { ExssFrame: { } existingExss } && !state.Pbr.IsPreInitPending)
            {
                ApplyExssToStream(stream, in existingExss, bitrate);
                if (stream.StreamType == TSStreamType.DTS_HD_MASTER_AUDIO || stream.BitRate > 0)
                {
                    PreservePostInitContinuity(stream, state, searchSpan, coreEndOffset, -1);
                    state.CarryOverBytes = null;
                    FinalizeInitialized(stream, in existingExss);
                    var consumedData = Math.Clamp(coreEndOffset - carryLen, 0, data.Length);
                    buffer.Seek(initialPos + consumedData, SeekOrigin.Begin);
                    buffer.BSResetBits();
                    return;
                }
            }

            var remainingAfterCore = searchSpan[Math.Min(searchSpan.Length, coreEndOffset)..];
            if (!remainingAfterCore.IsEmpty)
            {
                state ??= CreateAndAttachState(stream, pbr);
                SaveCarryOver(state, remainingAfterCore);
            }
            else if (state is not null)
            {
                state.CarryOverBytes = null;
            }

            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        if (!isSecondaryAudio &&
            stream.CoreStream is { IsInitialized: true } &&
            TSCodecDTS.TryParseCoreFrame(data, out var repeatCore, out _) &&
            repeatCore.FrameOffset == 0)
        {
            tag = "CORE";
        }

        state ??= CreateAndAttachState(stream, pbr);
        if (state.PesPacketsScanned < MaxInitPesPackets)
        {
            if (hasExssHeaderFailure)
            {
                state.CarryOverBytes = null;
            }
            else
            {
                var keepTail = Math.Min(searchSpan.Length, 32);
                SaveCarryOver(state, searchSpan[^keepTail..]);
            }

            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        if (state.ExssFrame is { } finalExss)
        {
            state.Pbr.ClearPending();
            ApplyExssToStream(stream, in finalExss, bitrate);
            FinalizeInitialized(stream, in finalExss);
        }
        else
        {
            stream.ExtendedData = null;
        }
    }

    internal static bool NeedsQuickScanPresentationMetadata(TSAudioStream? stream, ulong transferCount)
    {
        if (stream is not
            {
                StreamType: TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO,
                IsInitialized: true,
                ExtendedData: DtsHdMetadata meta
            })
        {
            return false;
        }

        if (meta.DynamicObjectCount > 0)
        {
            return false;
        }

        var limit = meta.HasDtsX ? (ulong)MaxQuickScanDtsXObjectPesPackets : (ulong)MaxQuickScanPlainPesPackets;
        return transferCount < limit;
    }

    internal static bool NeedsPresentationMetadata(TSAudioStream? stream, bool isFullScan, ulong transferCount)
    {
        if (stream is not
            {
                StreamType: TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO
            })
        {
            return false;
        }

        if (!stream.IsInitialized)
        {
            return true;
        }

        return isFullScan || NeedsQuickScanPresentationMetadata(stream, transferCount);
    }

    internal static void CompleteStreamAtEof(TSAudioStream? stream)
    {
        if (stream is not
            {
                StreamType: TSStreamType.DTS_HD_AUDIO
                    or TSStreamType.DTS_HD_MASTER_AUDIO
                    or TSStreamType.DTS_HD_SECONDARY_AUDIO,
                IsInitialized: false
            })
        {
            return;
        }

        if (stream.ExtendedData is not PendingStreamState state)
        {
            return;
        }

        state.Pbr.ClearPending();
        if (state.ExssFrame is { } exss)
        {
            ApplyExssToStream(stream, in exss, fallbackBitrate: 0);
            FinalizeInitialized(stream, in exss);
            return;
        }

        stream.ExtendedData = null;
    }

    internal static DtsHdMetadata MergeMetadata(DtsHdMetadata existing, DtsHdMetadata incoming)
    {
        var hasDtsX = existing.HasDtsX || incoming.HasDtsX;
        var isImax = existing.IsImaxEnhanced || incoming.IsImaxEnhanced;
        var isHeadphoneX = existing.IsHeadphoneX || incoming.IsHeadphoneX;
        var supplemental = Math.Max(existing.SupplementalChannels, incoming.SupplementalChannels);
        var objects = Math.Max(existing.DynamicObjectCount, incoming.DynamicObjectCount);
        return incoming with
        {
            HasDtsX = hasDtsX || isImax,
            IsImaxEnhanced = isImax,
            IsHeadphoneX = isHeadphoneX,
            IsBdCompliant = existing.IsBdCompliant && incoming.IsBdCompliant,
            ExtensionMask = existing.ExtensionMask | incoming.ExtensionMask,
            XllChannelSetCount = Math.Max(existing.XllChannelSetCount, incoming.XllChannelSetCount),
            SupplementalChannels = supplemental,
            DynamicObjectCount = objects
        };
    }

    internal static void SyncToPlaylistStream(TSAudioStream clipStream, TSAudioStream playlistStream)
    {
        if (!clipStream.IsInitialized || clipStream.ExtendedData is PendingStreamState)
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

        if (clipStream.HasExtensions)
        {
            playlistStream.HasExtensions = true;
        }

        playlistStream.IsVBR = clipStream.IsVBR;
        if (!clipStream.IsVBR && clipStream.BitRate > playlistStream.BitRate)
        {
            playlistStream.BitRate = clipStream.BitRate;
        }

        if (clipStream.CoreStream is { IsInitialized: true } core)
        {
            playlistStream.CoreStream = (TSAudioStream)core.Clone();
        }

        if (clipStream.ExtendedData is DtsHdMetadata meta)
        {
            if (playlistStream.ExtendedData is DtsHdMetadata existingMeta)
            {
                meta = MergeMetadata(existingMeta, meta);
            }

            var effectiveRate = playlistStream.SampleRate > 0 ? playlistStream.SampleRate : meta.SampleRate;
            if (meta.IsBdCompliant &&
                !IsBdCompliantProfileSampleRate(playlistStream.StreamType, effectiveRate, meta.HasDtsX))
            {
                meta = meta with { IsBdCompliant = false };
            }

            playlistStream.ExtendedData = meta;
        }
    }

    internal static bool IsImaxEnhanced(TSAudioStream? stream) =>
        stream?.ExtendedData switch
        {
            DtsHdMetadata { IsImaxEnhanced: true } => true,
            PendingStreamState { ExssFrame: { IsImaxEnhanced: true } } => true,
            _ => false
        };

    internal static void GetDtsXLayout(
        TSAudioStream? stream,
        out bool isImaxEnhanced,
        out int supplementalChannels,
        out int dynamicObjectCount)
    {
        switch (stream?.ExtendedData)
        {
            case DtsHdMetadata meta:
                isImaxEnhanced = meta.IsImaxEnhanced;
                supplementalChannels = meta.SupplementalChannels;
                dynamicObjectCount = meta.DynamicObjectCount;
                return;

            case PendingStreamState { ExssFrame: { } exss }:
                isImaxEnhanced = exss.IsImaxEnhanced;
                supplementalChannels = exss.SupplementalChannels;
                dynamicObjectCount = exss.DynamicObjectCount;
                return;

            default:
                isImaxEnhanced = false;
                supplementalChannels = 0;
                dynamicObjectCount = 0;
                return;
        }
    }

    internal static (int FullRangeChannels, int LfeChannels, int TotalChannels) CountSpeakerMaskChannels(uint mask)
    {
        var single = BitOperations.PopCount(mask & SpkrSingleChannelMask);
        var paired = BitOperations.PopCount(mask & SpkrPairedChannelMask);
        var lfe = BitOperations.PopCount(mask & SpkrLfeChannelMask);
        var fullRange = single + paired * 2;
        return (fullRange, lfe, fullRange + lfe);
    }

    internal static uint ConvertXllChannelMaskToExssSpeakerMask(uint xllMask)
    {
        uint exss = 0;
        if ((xllMask & 0x0000_0001U) != 0) exss |= 0x00001U; // C
        if ((xllMask & 0x0000_0006U) != 0) exss |= 0x00002U; // L, R
        if ((xllMask & 0x0000_0018U) != 0) exss |= 0x00004U; // Ls, Rs
        if ((xllMask & 0x0000_0020U) != 0) exss |= 0x00008U; // LFE1
        if ((xllMask & 0x0000_0040U) != 0) exss |= 0x00010U; // Cs
        if ((xllMask & 0x0000_A000U) != 0) exss |= 0x00020U; // Lh, Rh
        if ((xllMask & 0x0000_0180U) != 0) exss |= 0x00040U; // Lsr, Rsr
        if ((xllMask & 0x0000_4000U) != 0) exss |= 0x00080U; // Ch
        if ((xllMask & 0x0008_0000U) != 0) exss |= 0x00100U; // Oh
        if ((xllMask & 0x0000_1800U) != 0) exss |= 0x00200U; // Lc, Rc
        if ((xllMask & 0x0006_0000U) != 0) exss |= 0x00400U; // Lw, Rw
        if ((xllMask & 0x0000_0600U) != 0) exss |= 0x00800U; // Lss, Rss
        if ((xllMask & 0x0001_0000U) != 0) exss |= 0x01000U; // LFE2
        if ((xllMask & 0x0030_0000U) != 0) exss |= 0x02000U; // Lhs, Rhs
        if ((xllMask & 0x0040_0000U) != 0) exss |= 0x04000U; // Chr
        if ((xllMask & 0x0180_0000U) != 0) exss |= 0x08000U; // Lhr, Rhr
        if ((xllMask & 0x0200_0000U) != 0) exss |= 0x10000U; // Clf
        if ((xllMask & 0x0C00_0000U) != 0) exss |= 0x20000U; // Llf, Rlf
        return exss;
    }

    internal static bool IsImaxSyncWord(uint word) =>
        word is SyncWordDtsXImax0 or SyncWordDtsXImax1;

    internal static bool IsDtsXExtensionSyncWord(uint word) =>
        word is SyncWordDtsX
            or SyncWordDtsXImax0
            or SyncWordDtsXImax1
            or SyncWordDtsX2
            or SyncWordDtsX3
            or SyncWordDtsX4;

    internal static bool EvaluateBdCompliance(
        TSStreamType streamType,
        int sampleRate,
        int channelCount,
        int lfeCount,
        int bitDepth,
        long totalBitrate,
        DtsExtensionMask extensionMask,
        bool isXllVerified,
        bool isLbrVerified,
        bool hasDtsX,
        TSAudioStream? coreStream,
        bool isHraVerified = true)
    {
        var totalPrimaryChannels = channelCount + lfeCount;
        if (totalPrimaryChannels < 1)
        {
            return false;
        }

        switch (streamType)
        {
            case TSStreamType.DTS_HD_SECONDARY_AUDIO:
            {
                if (coreStream is { IsInitialized: true })
                {
                    return false;
                }

                if (!isLbrVerified || (extensionMask != DtsExtensionMask.None && (extensionMask & DtsExtensionMask.ExssLbr) == 0))
                {
                    return false;
                }

                if (!IsBdCompliantProfileSampleRate(streamType, sampleRate, hasDtsX) || totalPrimaryChannels > 6)
                {
                    return false;
                }

                return totalBitrate is > 0 and <= BdMaxSecondaryLbrBitrate;
            }

            case TSStreamType.DTS_HD_AUDIO:
            {
                if (!IsValidBdCompanionCore(coreStream))
                {
                    return false;
                }

                const DtsExtensionMask hraMask = DtsExtensionMask.ExssXbr | DtsExtensionMask.ExssXxch | DtsExtensionMask.ExssX96;
                if (!isHraVerified || (extensionMask & hraMask) == 0 || (extensionMask & DtsExtensionMask.ExssLbr) != 0)
                {
                    return false;
                }

                if (!IsBdCompliantProfileSampleRate(streamType, sampleRate, hasDtsX) || totalPrimaryChannels > 8)
                {
                    return false;
                }

                return totalBitrate is > 0 and <= BdMaxHighResBitrate;
            }

            case TSStreamType.DTS_HD_MASTER_AUDIO:
            {
                if (!IsValidBdCompanionCore(coreStream))
                {
                    return false;
                }

                if (!isXllVerified || (extensionMask != DtsExtensionMask.None && (extensionMask & DtsExtensionMask.ExssXll) == 0))
                {
                    return false;
                }

                if (!IsBdCompliantProfileSampleRate(streamType, sampleRate, hasDtsX))
                {
                    return false;
                }

                var maxChannels = sampleRate == 192_000 ? 6 : 8;
                if (totalPrimaryChannels > maxChannels)
                {
                    return false;
                }

                if (bitDepth is not (16 or 20 or 24))
                {
                    return false;
                }

                return totalBitrate is >= 0 and <= BdMaxMasterAudioBitrate;
            }

            default:
                return false;
        }
    }

    private static bool IsBdCompliantProfileSampleRate(TSStreamType streamType, int sampleRate, bool hasDtsX) =>
        streamType switch
        {
            TSStreamType.DTS_HD_SECONDARY_AUDIO => !hasDtsX && sampleRate == 48_000,
            TSStreamType.DTS_HD_AUDIO => hasDtsX ? sampleRate == 48_000 : sampleRate is 48_000 or 96_000,
            TSStreamType.DTS_HD_MASTER_AUDIO => hasDtsX ? sampleRate is 48_000 or 96_000 : sampleRate is 48_000 or 96_000 or 192_000,
            _ => false
        };

    private static void PreservePostInitContinuity(
        TSAudioStream stream,
        PendingStreamState preInitState,
        ReadOnlySpan<byte> searchSpan,
        int consumedCursor,
        int trailingTruncatedOffset)
    {
        if (stream.StreamType is not (TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO))
        {
            return;
        }

        ReadOnlySpan<byte> leftover = default;
        if (trailingTruncatedOffset >= 0 && trailingTruncatedOffset < searchSpan.Length)
        {
            leftover = searchSpan[trailingTruncatedOffset..];
        }
        else if (consumedCursor >= 0 && consumedCursor < searchSpan.Length)
        {
            leftover = searchSpan[consumedCursor..];
        }

        if (preInitState.Pbr.Length == 0 && !preInitState.Pbr.HasStaticMetadata && leftover.IsEmpty)
        {
            return;
        }

        var postState = stream.PostInitState as PendingStreamState ?? new PendingStreamState();
        stream.PostInitState = postState;
        postState.Pbr.CopyFrom(preInitState.Pbr);
        SaveCarryOver(postState, leftover);
    }

    private static void ScanPostInitialize(TSAudioStream stream, TSStreamBuffer buffer, ref string? tag)
    {
        if (stream.StreamType is not (TSStreamType.DTS_HD_MASTER_AUDIO or TSStreamType.DTS_HD_AUDIO) ||
            stream.ExtendedData is not DtsHdMetadata existingMeta)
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

        var postState = stream.PostInitState as PendingStreamState;
        var hasCarry = postState is { CarryOverBytes: { Length: > 0 } };

        // Fast zero-allocation path for standalone Core PES packets (0x71) with no ExSS sync candidate.
        if (!hasCarry &&
            data.Length >= TSCodecDTS.MinCoreFrameSizeBytes &&
            BinaryPrimitives.ReadUInt32BigEndian(data[..4]) == TSCodecDTS.CoreSyncWord &&
            data.IndexOf((byte)0x64) < 0)
        {
            tag = "CORE";
            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        var carryLen = 0;
        var searchSpan = data;
        if (hasCarry && postState!.CarryOverBytes is { } carry)
        {
            carryLen = carry.Length;
            var combined = new byte[carryLen + data.Length];
            carry.CopyTo(combined, 0);
            data.CopyTo(combined.AsSpan(carryLen));
            searchSpan = combined;
        }

        var pbr = postState?.Pbr ?? new PbrAccumulator();
        if (!TryParseExssFrame(
                searchSpan,
                pbr,
                out var exssFrame,
                out var isTruncated,
                out var truncatedOffset,
                out var hasHeaderFailure))
        {
            if (hasHeaderFailure)
            {
                tag = "HD";
                if (postState is not null)
                {
                    if (!ReferenceEquals(postState.Pbr, pbr))
                    {
                        postState.Pbr.CopyFrom(pbr);
                    }
                    postState.CarryOverBytes = null;
                }

                if (existingMeta.IsBdCompliant)
                {
                    stream.ExtendedData = existingMeta with { IsBdCompliant = false };
                }
            }
            else if (isTruncated && truncatedOffset >= 0)
            {
                tag = "HD";
                if (postState is null)
                {
                    postState = new PendingStreamState();
                    stream.PostInitState = postState;
                }
                if (!ReferenceEquals(postState.Pbr, pbr))
                {
                    postState.Pbr.CopyFrom(pbr);
                }
                SaveCarryOver(postState, searchSpan[truncatedOffset..]);
            }
            else
            {
                if (postState is not null)
                {
                    postState.CarryOverBytes = null;
                }

                if (data.Length >= TSCodecDTS.MinCoreHeaderBytesNoCrc &&
                    BinaryPrimitives.ReadUInt32BigEndian(data[..4]) == TSCodecDTS.CoreSyncWord)
                {
                    tag = "CORE";
                }
            }

            buffer.Seek(initialPos + data.Length, SeekOrigin.Begin);
            buffer.BSResetBits();
            return;
        }

        tag = "HD";
        var mergedExss = exssFrame;
        var cursor = exssFrame.FrameOffset + exssFrame.FrameSizeBytes;
        var trailingTruncatedOffset = -1;

        while (cursor + 4 <= searchSpan.Length)
        {
            if (!TryParseExssFrame(
                    searchSpan[cursor..],
                    pbr,
                    out var nextExss,
                    out var nextTrunc,
                    out var nextTruncRel,
                    out var nextHeaderFailure))
            {
                if (nextHeaderFailure)
                {
                    hasHeaderFailure = true;
                }

                if (nextTrunc && nextTruncRel >= 0)
                {
                    trailingTruncatedOffset = cursor + nextTruncRel;
                }
                break;
            }

            if (nextHeaderFailure)
            {
                hasHeaderFailure = true;
            }

            mergedExss = MergeExssFrames(in mergedExss, in nextExss);
            cursor += nextExss.FrameOffset + nextExss.FrameSizeBytes;
        }

        if (pbr.Length > 0 || pbr.HasStaticMetadata || trailingTruncatedOffset >= 0)
        {
            if (postState is null)
            {
                postState = new PendingStreamState();
                stream.PostInitState = postState;
            }
            if (!ReferenceEquals(postState.Pbr, pbr))
            {
                postState.Pbr.CopyFrom(pbr);
            }

            if (trailingTruncatedOffset >= 0)
            {
                SaveCarryOver(postState, searchSpan[trailingTruncatedOffset..]);
            }
            else
            {
                postState.CarryOverBytes = null;
            }
        }
        else if (postState is not null)
        {
            postState.CarryOverBytes = null;
        }

        var effectiveSampleRate = stream.SampleRate > 0 ? stream.SampleRate : existingMeta.SampleRate;
        var updatedHasDtsX = existingMeta.HasDtsX || mergedExss.HasDtsX || mergedExss.IsImaxEnhanced;
        var nextCompliant = existingMeta.IsBdCompliant &&
                            !hasHeaderFailure &&
                            !mergedExss.HasVerificationFailure &&
                            IsBdCompliantProfileSampleRate(stream.StreamType, effectiveSampleRate, updatedHasDtsX);
        var degradedCompliance = existingMeta.IsBdCompliant && !nextCompliant;
        var hasNewDtsX = mergedExss.HasDtsX && !existingMeta.HasDtsX;
        var hasNewImax = mergedExss.IsImaxEnhanced && !existingMeta.IsImaxEnhanced;
        var hasNewHeadphone = mergedExss.IsHeadphoneX && !existingMeta.IsHeadphoneX;
        var hasNewHeights = mergedExss.SupplementalChannels > existingMeta.SupplementalChannels;
        var hasNewObjects = mergedExss.DynamicObjectCount > existingMeta.DynamicObjectCount;

        if (hasNewDtsX || hasNewImax || hasNewHeadphone || hasNewHeights || hasNewObjects || degradedCompliance)
        {
            if (updatedHasDtsX)
            {
                stream.HasExtensions = true;
                if (stream.AudioMode == TSAudioMode.Extended)
                {
                    stream.AudioMode = TSAudioMode.Unknown;
                }
            }

            stream.ExtendedData = existingMeta with
            {
                HasDtsX = updatedHasDtsX,
                IsImaxEnhanced = existingMeta.IsImaxEnhanced || mergedExss.IsImaxEnhanced,
                IsHeadphoneX = existingMeta.IsHeadphoneX || mergedExss.IsHeadphoneX,
                IsBdCompliant = nextCompliant,
                ExtensionMask = existingMeta.ExtensionMask | mergedExss.ExtensionMask,
                SupplementalChannels = Math.Max(existingMeta.SupplementalChannels, mergedExss.SupplementalChannels),
                DynamicObjectCount = Math.Max(existingMeta.DynamicObjectCount, mergedExss.DynamicObjectCount)
            };
        }

        var consumed = trailingTruncatedOffset >= 0
            ? data.Length
            : Math.Clamp(cursor - carryLen, 0, data.Length);
        buffer.Seek(initialPos + consumed, SeekOrigin.Begin);
        buffer.BSResetBits();
    }

    private static bool IsValidBdCompanionCore(TSAudioStream? coreStream)
    {
        if (coreStream is not
            {
                IsInitialized: true,
                StreamType: TSStreamType.DTS_AUDIO,
                IsVBR: false,
                BitRate: > 0 and <= TSCodecDTS.BdMaxCoreBitrate
            })
        {
            return false;
        }

        if (coreStream.ExtendedData is TSCodecDTS.DtsCoreMetadata coreMeta)
        {
            return coreMeta.IsBdCompliant;
        }

        return coreStream.SampleRate is 48_000 or 96_000 &&
               coreStream.ChannelCount + coreStream.LFE <= 7;
    }

    private static PendingStreamState CreateAndAttachState(TSAudioStream stream, PbrAccumulator? existingPbr = null)
    {
        var state = new PendingStreamState { PesPacketsScanned = 1 };
        if (existingPbr is not null)
        {
            state.Pbr.CopyFrom(existingPbr);
        }

        stream.ExtendedData = state;
        return state;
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

    private static TSAudioStream CreateCoreStreamTemplate(TSAudioStream parent)
    {
        var core = new TSAudioStream
        {
            PID = parent.PID,
            StreamType = TSStreamType.DTS_AUDIO,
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

    private static bool TryScanCoreInSlice(
        TSAudioStream parent,
        ReadOnlySpan<byte> slice,
        long fallbackBitrate,
        out int consumedEndOffset)
    {
        consumedEndOffset = 0;
        if (slice.Length < TSCodecDTS.MinCoreHeaderBytesNoCrc || slice.IndexOf((byte)0x7F) < 0)
        {
            return false;
        }

        var candidateCore = CreateCoreStreamTemplate(parent);
        if (!TSCodecDTS.TryScanCore(candidateCore, slice, fallbackBitrate, out _, out consumedEndOffset))
        {
            return false;
        }

        parent.CoreStream = candidateCore;
        return true;
    }

    private static ParsedExssFrame MergeExssFrames(in ParsedExssFrame previous, in ParsedExssFrame current)
    {
        var merged = current;

        if (merged.SampleRate <= 0 && previous.SampleRate > 0)
        {
            merged = merged with
            {
                SampleRate = previous.SampleRate,
                ChannelCount = previous.ChannelCount,
                LfeCount = previous.LfeCount,
                BitDepth = previous.BitDepth,
                SpeakerActivityMask = previous.SpeakerActivityMask,
                AudioMode = previous.AudioMode
            };
        }
        else if (merged.SpeakerActivityMask == 0 &&
                 previous.SpeakerActivityMask != 0 &&
                 merged.ChannelCount + merged.LfeCount == previous.ChannelCount + previous.LfeCount)
        {
            merged = merged with
            {
                ChannelCount = previous.ChannelCount,
                LfeCount = previous.LfeCount,
                SpeakerActivityMask = previous.SpeakerActivityMask,
                AudioMode = merged.AudioMode != TSAudioMode.Unknown ? merged.AudioMode : previous.AudioMode
            };
        }

        if (merged.BitDepth <= 0 && previous.BitDepth > 0)
        {
            merged = merged with { BitDepth = previous.BitDepth };
        }

        if (merged.ExssBitrate <= 0 && previous.ExssBitrate > 0)
        {
            merged = merged with { ExssBitrate = previous.ExssBitrate };
        }

        if (previous.DialNorm != 0 && merged.DialNorm == 0)
        {
            merged = merged with { DialNorm = previous.DialNorm };
        }

        if (previous.HasDtsX && !merged.HasDtsX)
        {
            merged = merged with { HasDtsX = true };
        }

        if (previous.IsImaxEnhanced && !merged.IsImaxEnhanced)
        {
            merged = merged with { HasDtsX = true, IsImaxEnhanced = true };
        }

        if (previous.IsHeadphoneX && !merged.IsHeadphoneX)
        {
            merged = merged with { IsHeadphoneX = true };
        }

        if (previous.SupplementalChannels > merged.SupplementalChannels)
        {
            merged = merged with { SupplementalChannels = previous.SupplementalChannels };
        }

        if (previous.DynamicObjectCount > merged.DynamicObjectCount)
        {
            merged = merged with { DynamicObjectCount = previous.DynamicObjectCount };
        }

        if (previous.IsXllVerified && !merged.IsXllVerified)
        {
            merged = merged with { IsXllVerified = true };
        }

        if (previous.XllChannelSetCount > merged.XllChannelSetCount)
        {
            merged = merged with { XllChannelSetCount = previous.XllChannelSetCount };
        }

        if (previous.IsLbrVerified && !merged.IsLbrVerified)
        {
            merged = merged with { IsLbrVerified = true };
        }

        if (previous.IsHraVerified && !merged.IsHraVerified)
        {
            merged = merged with { IsHraVerified = true };
        }

        if (previous.HasVerificationFailure && !merged.HasVerificationFailure)
        {
            merged = merged with { HasVerificationFailure = true };
        }

        if (previous.ExtensionMask != DtsExtensionMask.None)
        {
            merged = merged with { ExtensionMask = previous.ExtensionMask | merged.ExtensionMask };
        }

        return merged;
    }

    private static void ApplyExssToStream(
        TSAudioStream stream,
        in ParsedExssFrame exss,
        long fallbackBitrate,
        bool coreInSamePes = false)
    {
        if (exss.SampleRate > 0)
        {
            stream.SampleRate = exss.SampleRate;
        }

        if (exss.BitDepth > 0)
        {
            stream.BitDepth = exss.BitDepth;
        }

        if (exss.ChannelCount > 0)
        {
            stream.ChannelCount = exss.ChannelCount;
            stream.LFE = exss.LfeCount;
        }

        if (exss.DialNorm != 0)
        {
            stream.DialNorm = exss.DialNorm;
        }

        stream.HasExtensions = exss.HasDtsX;

        if (exss.HasDtsX)
        {
            if (stream.AudioMode == TSAudioMode.Extended)
            {
                stream.AudioMode = TSAudioMode.Unknown;
            }
        }
        else if (exss.AudioMode != TSAudioMode.Unknown)
        {
            stream.AudioMode = exss.AudioMode;
        }
        else if (stream.CoreStream is { IsInitialized: true, AudioMode: TSAudioMode.Extended } &&
                 stream.ChannelCount == 5)
        {
            stream.AudioMode = TSAudioMode.Extended;
        }

        if (stream.StreamType == TSStreamType.DTS_HD_MASTER_AUDIO)
        {
            stream.IsVBR = true;
            return;
        }

        stream.IsVBR = false;
        var exssRate = exss.ExssBitrate > 0 ? exss.ExssBitrate : fallbackBitrate;
        if (exssRate <= 0)
        {
            return;
        }

        var coreRate = stream.StreamType != TSStreamType.DTS_HD_SECONDARY_AUDIO &&
                       stream.CoreStream is { IsInitialized: true } core &&
                       (exss.ExssBitrate > 0 || !coreInSamePes)
            ? core.BitRate
            : 0L;

        stream.BitRate = exssRate + coreRate;
    }

    private static void FinalizeInitialized(TSAudioStream stream, in ParsedExssFrame exss)
    {
        var hasCore = stream.CoreStream is { IsInitialized: true };
        var totalBitrate = stream.BitRate > 0
            ? stream.BitRate
            : exss.ExssBitrate + (hasCore ? stream.CoreStream!.BitRate : 0L);

        var hasDtsX = exss.HasDtsX || exss.IsImaxEnhanced;
        var isBdCompliant = !exss.HasVerificationFailure && EvaluateBdCompliance(
            stream.StreamType,
            stream.SampleRate,
            stream.ChannelCount,
            stream.LFE,
            stream.BitDepth,
            totalBitrate,
            exss.ExtensionMask,
            exss.IsXllVerified,
            exss.IsLbrVerified,
            hasDtsX,
            stream.CoreStream,
            exss.IsHraVerified);

        stream.ExtendedData = new DtsHdMetadata(
            SampleRate: stream.SampleRate,
            ChannelCount: stream.ChannelCount,
            LfeCount: stream.LFE,
            BitDepth: stream.BitDepth,
            ExssBitrate: exss.ExssBitrate,
            IsVbr: stream.IsVBR,
            ExtensionMask: exss.ExtensionMask,
            SpeakerActivityMask: exss.SpeakerActivityMask,
            NumAudioPresentations: exss.NumAudioPresentations,
            NumAssets: exss.NumAssets,
            XllChannelSetCount: exss.XllChannelSetCount,
            HasDtsX: hasDtsX,
            IsImaxEnhanced: exss.IsImaxEnhanced,
            IsHeadphoneX: exss.IsHeadphoneX,
            HasCoreStream: hasCore,
            IsBdCompliant: isBdCompliant,
            SupplementalChannels: exss.SupplementalChannels,
            DynamicObjectCount: exss.DynamicObjectCount);

        stream.IsInitialized = true;
    }

    private static bool TryParseExssFrame(
        ReadOnlySpan<byte> data,
        PbrAccumulator pbr,
        out ParsedExssFrame frame,
        out bool isTruncated,
        out int truncatedOffset,
        out bool hasHeaderVerificationFailure)
    {
        frame = default;
        isTruncated = false;
        truncatedOffset = -1;
        hasHeaderVerificationFailure = false;

        if (data.Length < 4)
        {
            if (TSCodecDTS.HasTrailingSyncPrefix(data, 0x64, 0x58, 0x20))
            {
                isTruncated = true;
                truncatedOffset = 0;
            }

            return false;
        }

        var cursor = 0;
        while (cursor <= data.Length - 4)
        {
            var rel = data[cursor..].IndexOf((byte)0x64);
            if (rel < 0)
            {
                break;
            }

            var pos = cursor + rel;
            cursor = pos + 1;

            if (pos + 4 > data.Length)
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4)) != ExssSyncWord)
            {
                continue;
            }

            var remaining = data.Length - pos;
            if (remaining < MinExssHeaderBytes)
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            var reader = new DtsBitReader(data[pos..]);
            _ = reader.TrySkipBits(32 + 8); // SYNCEXTSSH (32) + UserDefinedBits (8)

            if (!reader.TryReadBits(2, out var extSsIndex) ||
                !reader.TryReadBool(out var blownUpHeader))
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            var headerSizeBits = blownUpHeader ? 12 : 8;
            var frameSizeBits = blownUpHeader ? 20 : 16;
            if (!reader.TryReadBits(headerSizeBits, out var headerSizeMinus1) ||
                !reader.TryReadBits(frameSizeBits, out var frameSizeMinus1))
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            var headerSizeBytes = (int)headerSizeMinus1 + 1;
            var frameSizeBytes = (int)frameSizeMinus1 + 1;

            if (headerSizeBytes < MinExssHeaderBytes || headerSizeBytes > frameSizeBytes)
            {
                continue;
            }

            if (remaining < headerSizeBytes)
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            if (!TSCodecDTS.VerifyCrc16Ccitt(data.Slice(pos + 5, headerSizeBytes - 5)))
            {
                if (IsExpectedExssBoundary(data, pos, frameSizeBytes))
                {
                    hasHeaderVerificationFailure = true;
                    pbr.ClearPending();
                    cursor = pos + frameSizeBytes;
                }

                continue;
            }

            if (remaining < frameSizeBytes)
            {
                isTruncated = true;
                truncatedOffset = pos;
                return false;
            }

            var exssSlice = data.Slice(pos, frameSizeBytes);
            if (!TryParseValidatedExssBody(
                    exssSlice,
                    (int)extSsIndex,
                    frameSizeBits,
                    headerSizeBytes,
                    frameSizeBytes,
                    pos,
                    pbr,
                    out frame))
            {
                continue;
            }

            return true;
        }

        if (TSCodecDTS.HasTrailingSyncPrefix(data, 0x64, 0x58, 0x20))
        {
            isTruncated = true;
            truncatedOffset = Math.Max(0, data.Length - 3);
        }

        return false;
    }

    private static bool IsExpectedExssBoundary(ReadOnlySpan<byte> data, int pos, int frameSizeBytes)
    {
        var startsAtBoundary = pos == 0 ||
                               (pos >= TSCodecDTS.MinCoreFrameSizeBytes &&
                                TSCodecDTS.TryParseCoreFrame(data[..pos], out var preCore, out _) &&
                                preCore.FrameOffset + preCore.FrameSizeBytes == pos);
        if (!startsAtBoundary)
        {
            return false;
        }

        var remaining = data.Length - pos;
        if (remaining == frameSizeBytes)
        {
            return true;
        }

        if (remaining >= frameSizeBytes + 4)
        {
            var nextWord = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + frameSizeBytes, 4));
            return nextWord is ExssSyncWord or TSCodecDTS.CoreSyncWord;
        }

        return false;
    }

    private static bool TryParseValidatedExssBody(
        ReadOnlySpan<byte> exssSlice,
        int extSsIndex,
        int frameSizeBits,
        int headerSizeBytes,
        int frameSizeBytes,
        int frameOffset,
        PbrAccumulator pbr,
        out ParsedExssFrame frame)
    {
        frame = default;
        var headerDataBitsLimit = (headerSizeBytes - 2) * 8;
        var reader = new DtsBitReader(exssSlice[..headerSizeBytes]);
        _ = reader.TrySkipBits(32 + 8 + 2 + 1 + (frameSizeBits == 20 ? 12 + 20 : 8 + 16));

        if (!reader.TryReadBool(out var staticFieldsPresent))
        {
            return false;
        }

        var refClock = 0;
        var frameDurationSamples = 0;
        var numAudioPresentations = 1;
        var numAssets = 1;
        var mixMetadataEnabled = false;
        var numMixOutConfigs = 0;
        Span<int> mixOutChCounts = stackalloc int[4];

        if (staticFieldsPresent)
        {
            if (!reader.TryReadBits(2, out var refClockCode) ||
                !reader.TryReadBits(3, out var durationCode) ||
                !reader.TryReadBool(out var timeStampFlag))
            {
                return false;
            }

            refClock = ExssReferenceClocks[(int)refClockCode];
            frameDurationSamples = 512 * ((int)durationCode + 1);

            if (timeStampFlag && !reader.TrySkipBits(36))
            {
                return false;
            }

            if (!reader.TryReadBits(3, out var numPresMinus1) ||
                !reader.TryReadBits(3, out var numAssetsMinus1))
            {
                return false;
            }

            numAudioPresentations = (int)numPresMinus1 + 1;
            numAssets = (int)numAssetsMinus1 + 1;

            Span<uint> activeExSsMask = stackalloc uint[8];
            for (var i = 0; i < numAudioPresentations; i++)
            {
                if (!reader.TryReadBits(extSsIndex + 1, out activeExSsMask[i]))
                {
                    return false;
                }
            }

            for (var i = 0; i < numAudioPresentations; i++)
            {
                for (var j = 0; j <= extSsIndex; j++)
                {
                    if (((activeExSsMask[i] >> j) & 1U) != 0 && !reader.TrySkipBits(8))
                    {
                        return false;
                    }
                }
            }

            if (!reader.TryReadBool(out mixMetadataEnabled))
            {
                return false;
            }

            if (mixMetadataEnabled)
            {
                if (!reader.TrySkipBits(2) ||
                    !reader.TryReadBits(2, out var bits4MixMaskCode) ||
                    !reader.TryReadBits(2, out var numMixConfigsMinus1))
                {
                    return false;
                }

                var bits4MixOutMask = ((int)bits4MixMaskCode + 1) * 4;
                numMixOutConfigs = (int)numMixConfigsMinus1 + 1;
                for (var i = 0; i < numMixOutConfigs; i++)
                {
                    if (!reader.TryReadBits(bits4MixOutMask, out var mixMask))
                    {
                        return false;
                    }

                    mixOutChCounts[i] = CountSpeakerMaskChannels(mixMask).TotalChannels;
                }
            }
        }
        else
        {
            var cachedSubSlot = extSsIndex & 3;
            if (pbr.StaticSubstreams[cachedSubSlot].IsPopulated)
            {
                ref readonly var cachedSub = ref pbr.StaticSubstreams[cachedSubSlot];
                refClock = cachedSub.RefClock;
                frameDurationSamples = cachedSub.FrameDurationSamples;
                numAudioPresentations = Math.Clamp(cachedSub.NumAudioPresentations, 1, 8);
                numAssets = Math.Clamp(cachedSub.NumAssets, 1, 8);
                mixMetadataEnabled = cachedSub.MixMetadataEnabled;
                numMixOutConfigs = Math.Clamp(cachedSub.NumMixOutConfigs, 0, 4);
                for (var i = 0; i < numMixOutConfigs; i++)
                {
                    mixOutChCounts[i] = cachedSub.MixOutChCounts[i];
                }
            }
        }

        Span<int> assetSizes = stackalloc int[8];
        var totalAssetsBytes = 0;
        for (var i = 0; i < numAssets; i++)
        {
            if (!reader.TryReadBits(frameSizeBits, out var assetSizeMinus1))
            {
                return false;
            }

            assetSizes[i] = (int)assetSizeMinus1 + 1;
            totalAssetsBytes += assetSizes[i];
        }

        Span<int> assetIndices = stackalloc int[8];
        Span<CachedStaticAsset> updatedStaticAssets = stackalloc CachedStaticAsset[8];
        Span<ParsedAssetInfo> parsedAssets = stackalloc ParsedAssetInfo[8];
        for (var i = 0; i < numAssets; i++)
        {
            var descStartBit = reader.BitPosition;
            if (!reader.TryReadBits(9, out var descSizeMinus1) ||
                !reader.TryReadBits(3, out var rawAssetIndex))
            {
                return false;
            }

            var descBytes = (int)descSizeMinus1 + 1;
            var descEndBit = descStartBit + descBytes * 8;
            if (descBytes < 2 || descEndBit > headerDataBitsLimit)
            {
                return false;
            }

            assetIndices[i] = (int)rawAssetIndex & 7;
            var assetCacheSlot = ((extSsIndex & 3) * 8) + assetIndices[i];
            var privateEndBit = i == numAssets - 1 ? headerDataBitsLimit : descEndBit;
            parsedAssets[i] = ParseSingleAssetDescriptor(
                ref reader,
                descEndBit,
                privateEndBit,
                assetSizes[i],
                frameSizeBits,
                frameDurationSamples,
                staticFieldsPresent,
                mixMetadataEnabled,
                numMixOutConfigs,
                mixOutChCounts,
                in pbr.StaticAssets[assetCacheSlot],
                out updatedStaticAssets[i]);

            if (!reader.TrySeekBit(descEndBit))
            {
                return false;
            }
        }

        if (numAssets <= 0)
        {
            return false;
        }

        if (staticFieldsPresent)
        {
            var subSlot = extSsIndex & 3;
            var newSub = new CachedStaticSubstream
            {
                IsPopulated = true,
                RefClock = refClock,
                FrameDurationSamples = frameDurationSamples,
                NumAudioPresentations = numAudioPresentations,
                NumAssets = numAssets,
                MixMetadataEnabled = mixMetadataEnabled,
                NumMixOutConfigs = numMixOutConfigs
            };
            for (var i = 0; i < numMixOutConfigs && i < 4; i++)
            {
                newSub.MixOutChCounts[i] = mixOutChCounts[i];
            }

            pbr.StaticSubstreams[subSlot] = newSub;
            for (var i = 0; i < numAssets; i++)
            {
                if (updatedStaticAssets[i].IsPopulated)
                {
                    var slot = (subSlot * 8) + assetIndices[i];
                    var candidate = updatedStaticAssets[i];
                    if (!candidate.SpkrMaskEnabled &&
                        candidate.SpeakerActivityMask == 0 &&
                        pbr.StaticAssets[slot] is { IsPopulated: true, SpkrMaskEnabled: false, SpeakerActivityMask: not 0 } prevCached &&
                        prevCached.TotalNumChs == candidate.TotalNumChs &&
                        prevCached.SampleRate == candidate.SampleRate)
                    {
                        candidate.ChannelCount = prevCached.ChannelCount;
                        candidate.LfeCount = prevCached.LfeCount;
                        candidate.SpeakerActivityMask = prevCached.SpeakerActivityMask;
                    }

                    pbr.StaticAssets[slot] = candidate;
                }
            }

            pbr.HasStaticMetadata = true;
        }

        ref readonly var primaryAsset = ref parsedAssets[0];
        var sampleRate = primaryAsset.SampleRate;
        var bitDepth = primaryAsset.BitDepth;
        var channelCount = primaryAsset.ChannelCount;
        var lfeCount = primaryAsset.LfeCount;
        var spkrMask = primaryAsset.SpeakerActivityMask;
        var dialNorm = primaryAsset.DialNorm;
        var extensionMask = primaryAsset.ExtensionMask;
        var isHeadphoneX = !primaryAsset.IsOneToOneMap &&
                           primaryAsset.RepresentationType == RepresentationTypeLhRhHeadphoneX;

        var audioMode = TSAudioMode.Unknown;
        if (!primaryAsset.IsOneToOneMap &&
            primaryAsset.RepresentationType == RepresentationTypeLtRt &&
            channelCount == 2)
        {
            audioMode = TSAudioMode.Surround;
        }
        else if ((spkrMask & SpkrRearCenterCsBit) != 0 && channelCount == 6)
        {
            audioMode = TSAudioMode.Extended;
        }

        long exssBitrate = refClock > 0 && frameDurationSamples > 0
            ? (long)Math.Round(frameSizeBytes * 8.0 * refClock / frameDurationSamples)
            : 0L;

        var isXllVerified = false;
        var isLbrVerified = false;
        var isHraVerified = false;
        var xllDefiniteFailure = false;
        var xllChSetCount = 0;
        var hasDtsX = false;
        var isImaxEnhanced = false;
        var supplementalChannels = 0;
        var dynamicObjectCount = 0;

        // 1. Inspect primary asset coding components (XLL with PBR reassembly + saved PrivateNav, LBR, or CRC-verified HRA).
        var assetPayloadStart = headerSizeBytes;
        var primaryAssetLen = Math.Clamp(primaryAsset.AssetSize, 0, frameSizeBytes - assetPayloadStart);
        var primaryAssetSlice = exssSlice.Slice(assetPayloadStart, primaryAssetLen);
        if (!primaryAssetSlice.IsEmpty)
        {
            InspectAssetComponents(
                primaryAssetSlice,
                in primaryAsset,
                numAssets,
                pbr,
                ref extensionMask,
                ref sampleRate,
                ref bitDepth,
                ref channelCount,
                ref lfeCount,
                ref spkrMask,
                ref exssBitrate,
                ref isXllVerified,
                ref isLbrVerified,
                ref isHraVerified,
                ref xllDefiniteFailure,
                ref xllChSetCount,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }

        if (isXllVerified && primaryAsset.SpeakerActivityMask == 0 && spkrMask != 0)
        {
            var primarySlot = ((extSsIndex & 3) * 8) + assetIndices[0];
            if (pbr.StaticAssets[primarySlot] is { IsPopulated: true, SpeakerActivityMask: 0 } updatedPrimary)
            {
                updatedPrimary.ChannelCount = channelCount;
                updatedPrimary.LfeCount = lfeCount;
                updatedPrimary.SpeakerActivityMask = spkrMask;
                pbr.StaticAssets[primarySlot] = updatedPrimary;
            }
        }

        // 2. Inspect private ExSS XLL metadata navigation on secondary assets (1 .. numAssets - 1) when XLL is verified.
        if (isXllVerified && numAssets > 1)
        {
            var runningAssetOffset = headerSizeBytes + assetSizes[0];
            for (var i = 1; i < numAssets; i++)
            {
                InspectExssPrivateDtsXNavigation(
                    exssSlice,
                    runningAssetOffset,
                    numAssets,
                    in parsedAssets[i],
                    spkrMask,
                    ref hasDtsX,
                    ref isImaxEnhanced,
                    ref supplementalChannels,
                    ref dynamicObjectCount);
                runningAssetOffset += assetSizes[i];
            }
        }

        // 3. Inspect remaining ExSS space after ALL declared assets (e.g. DTS:X High-Res post-asset 3A429B0A0011 + fold matrix).
        var postAssetsOffset = headerSizeBytes + totalAssetsBytes;
        if (postAssetsOffset >= headerSizeBytes && postAssetsOffset + 4 <= frameSizeBytes)
        {
            InspectValidatedExtensionRegion(
                exssSlice[postAssetsOffset..],
                spkrMask,
                atExactPostBandBoundary: false,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }

        if (!hasDtsX && (spkrMask & SpkrRearCenterCsBit) != 0 && channelCount == 6)
        {
            audioMode = TSAudioMode.Extended;
        }

        const DtsExtensionMask hraMask = DtsExtensionMask.ExssXbr | DtsExtensionMask.ExssXxch | DtsExtensionMask.ExssX96;
        var hasVerificationFailure =
            ((extensionMask & DtsExtensionMask.ExssXll) != 0 && xllDefiniteFailure) ||
            ((extensionMask & DtsExtensionMask.ExssLbr) != 0 && !isLbrVerified) ||
            ((extensionMask & hraMask) != 0 &&
             (extensionMask & (DtsExtensionMask.ExssXll | DtsExtensionMask.ExssLbr)) == 0 &&
             !isHraVerified);

        frame = new ParsedExssFrame(
            FrameOffset: frameOffset,
            HeaderSizeBytes: headerSizeBytes,
            FrameSizeBytes: frameSizeBytes,
            SampleRate: sampleRate,
            ChannelCount: channelCount,
            LfeCount: lfeCount,
            BitDepth: bitDepth,
            DialNorm: dialNorm,
            ExssBitrate: exssBitrate,
            SpeakerActivityMask: spkrMask,
            AudioMode: audioMode,
            ExtensionMask: extensionMask,
            NumAudioPresentations: numAudioPresentations,
            NumAssets: numAssets,
            XllChannelSetCount: xllChSetCount,
            IsXllVerified: isXllVerified,
            IsLbrVerified: isLbrVerified,
            IsHraVerified: isHraVerified,
            HasDtsX: hasDtsX,
            IsImaxEnhanced: isImaxEnhanced,
            IsHeadphoneX: isHeadphoneX,
            SupplementalChannels: supplementalChannels,
            DynamicObjectCount: dynamicObjectCount,
            HasVerificationFailure: hasVerificationFailure);
        return true;
    }

    private static ParsedAssetInfo ParseSingleAssetDescriptor(
        ref DtsBitReader reader,
        int descEndBit,
        int privateEndBit,
        int assetSize,
        int frameSizeBits,
        int frameDurationSamples,
        bool staticFieldsPresent,
        bool mixMetadataEnabled,
        int numMixOutConfigs,
        scoped ReadOnlySpan<int> mixOutChCounts,
        in CachedStaticAsset cachedStaticAsset,
        out CachedStaticAsset updatedStaticAsset)
    {
        updatedStaticAsset = default;
        var sampleRate = 0;
        var bitDepth = 0;
        var totalNumChs = 0;
        var channelCount = 0;
        var lfeCount = 0;
        uint spkrActivityMask = 0;
        var isOne2One = true;
        var spkrMaskEnabled = false;
        var embeddedStereo = false;
        var embeddedSixCh = false;
        byte representationType = 0;
        var dialNorm = 0;
        var extensionMask = DtsExtensionMask.None;
        var compOffset = 0;
        var xbrOffset = 0;
        var xbrSize = 0;
        var xxchOffset = 0;
        var xxchSize = 0;
        var x96Offset = 0;
        var x96Size = 0;
        var lbrOffset = 0;
        var lbrSize = 0;
        var xllOffset = 0;
        var xllSize = 0;
        var xllSyncPresent = false;
        var xllDelayFrames = 0;
        var xllSyncOffset = 0;
        PrivateXllNavInfo privateNav = default;
        PrivateXllNavInfo fallbackPrivateNav = default;

        if (!staticFieldsPresent && cachedStaticAsset.IsPopulated)
        {
            sampleRate = cachedStaticAsset.SampleRate;
            bitDepth = cachedStaticAsset.BitDepth;
            totalNumChs = cachedStaticAsset.TotalNumChs;
            channelCount = cachedStaticAsset.ChannelCount;
            lfeCount = cachedStaticAsset.LfeCount;
            spkrActivityMask = cachedStaticAsset.SpeakerActivityMask;
            spkrMaskEnabled = cachedStaticAsset.SpkrMaskEnabled;
            isOne2One = cachedStaticAsset.IsOneToOneMap;
            embeddedStereo = cachedStaticAsset.EmbeddedStereo;
            embeddedSixCh = cachedStaticAsset.EmbeddedSixCh;
            representationType = cachedStaticAsset.RepresentationType;
        }

        if (staticFieldsPresent)
        {
            if (!reader.TryReadBool(out var assetTypePresent) ||
                (assetTypePresent && !reader.TrySkipBits(4)) ||
                !reader.TryReadBool(out var langPresent) ||
                (langPresent && !reader.TrySkipBits(24)) ||
                !reader.TryReadBool(out var infoTextPresent))
            {
                return BuildFallback();
            }

            if (infoTextPresent)
            {
                if (!reader.TryReadBits(10, out var infoByteSizeMinus1) ||
                    !reader.TrySkipBits(((int)infoByteSizeMinus1 + 1) * 8))
                {
                    return BuildFallback();
                }
            }

            if (!reader.TryReadBits(5, out var bitResMinus1) ||
                !reader.TryReadBits(4, out var maxSrCode) ||
                !reader.TryReadBits(8, out var totalChsMinus1) ||
                !reader.TryReadBool(out isOne2One))
            {
                return BuildFallback();
            }

            bitDepth = (int)bitResMinus1 + 1;
            sampleRate = ExssSampleRates[(int)maxSrCode];
            totalNumChs = (int)totalChsMinus1 + 1;

            if (isOne2One)
            {
                if (totalNumChs > 2 && !reader.TryReadBool(out embeddedStereo))
                {
                    return BuildFallback();
                }

                if (totalNumChs > 6 && !reader.TryReadBool(out embeddedSixCh))
                {
                    return BuildFallback();
                }

                if (!reader.TryReadBool(out spkrMaskEnabled))
                {
                    return BuildFallback();
                }

                var spkrMaskBits = 0;
                if (spkrMaskEnabled)
                {
                    if (!reader.TryReadBits(2, out var saMaskBitsCode))
                    {
                        return BuildFallback();
                    }

                    spkrMaskBits = ((int)saMaskBitsCode + 1) * 4;
                    if (!reader.TryReadBits(spkrMaskBits, out spkrActivityMask))
                    {
                        return BuildFallback();
                    }
                }

                if (!reader.TryReadBits(3, out var spkrRemapSets))
                {
                    return BuildFallback();
                }

                if (spkrRemapSets > 0)
                {
                    if (spkrMaskBits == 0)
                    {
                        return BuildFallback();
                    }

                    Span<int> remapOutSpeakers = stackalloc int[8];
                    for (var ns = 0; ns < spkrRemapSets; ns++)
                    {
                        if (!reader.TryReadBits(spkrMaskBits, out var stdLayoutMask))
                        {
                            return BuildFallback();
                        }

                        remapOutSpeakers[ns] = CountSpeakerMaskChannels(stdLayoutMask).TotalChannels;
                    }

                    for (var ns = 0; ns < spkrRemapSets; ns++)
                    {
                        if (!reader.TryReadBits(5, out var numDecChMinus1))
                        {
                            return BuildFallback();
                        }

                        var numDecCh = (int)numDecChMinus1 + 1;
                        for (var ch = 0; ch < remapOutSpeakers[ns]; ch++)
                        {
                            if (!reader.TryReadBits(numDecCh, out var remapMask))
                            {
                                return BuildFallback();
                            }

                            var coefBits = BitOperations.PopCount(remapMask) * 5;
                            if (!reader.TrySkipBits(coefBits))
                            {
                                return BuildFallback();
                            }
                        }
                    }
                }
            }
            else
            {
                if (!reader.TryReadBits(3, out var repType))
                {
                    return BuildFallback();
                }

                representationType = (byte)repType;
            }

            lfeCount = BitOperations.PopCount(spkrActivityMask & SpkrLfeChannelMask);
            channelCount = Math.Max(0, totalNumChs - lfeCount);
            updatedStaticAsset = new CachedStaticAsset
            {
                IsPopulated = true,
                SampleRate = sampleRate,
                BitDepth = bitDepth,
                TotalNumChs = totalNumChs,
                ChannelCount = channelCount,
                LfeCount = lfeCount,
                SpeakerActivityMask = spkrActivityMask,
                SpkrMaskEnabled = spkrMaskEnabled,
                IsOneToOneMap = isOne2One,
                EmbeddedStereo = embeddedStereo,
                EmbeddedSixCh = embeddedSixCh,
                RepresentationType = representationType
            };
        }

        // Table 7-6: Dynamic Metadata (DRC, DialNorm, Mixing Metadata).
        if (!reader.TryReadBool(out var drcPresent) ||
            (drcPresent && !reader.TrySkipBits(8)) ||
            !reader.TryReadBool(out var dialNormPresent))
        {
            return BuildFallback();
        }

        if (dialNormPresent)
        {
            if (!reader.TryReadBits(5, out var dialNormCode))
            {
                return BuildFallback();
            }

            dialNorm = dialNormCode > 0 ? -(int)dialNormCode : 0;
        }

        if (drcPresent && embeddedStereo && !reader.TrySkipBits(8))
        {
            return BuildFallback();
        }

        var mixMetadataPresent = false;
        if (mixMetadataEnabled && !reader.TryReadBool(out mixMetadataPresent))
        {
            return BuildFallback();
        }

        if (mixMetadataPresent)
        {
            if (!reader.TrySkipBits(1 + 6) ||
                !reader.TryReadBits(2, out var ctrlMixerDrc))
            {
                return BuildFallback();
            }

            if (ctrlMixerDrc < 3)
            {
                if (!reader.TrySkipBits(3))
                {
                    return BuildFallback();
                }
            }
            else if (!reader.TrySkipBits(8))
            {
                return BuildFallback();
            }

            if (!reader.TryReadBool(out var perChScale))
            {
                return BuildFallback();
            }

            for (var ns = 0; ns < numMixOutConfigs; ns++)
            {
                var scaleCount = perChScale ? mixOutChCounts[ns] : 1;
                if (!reader.TrySkipBits(scaleCount * 6))
                {
                    return BuildFallback();
                }
            }

            var dmixChannels = totalNumChs + (embeddedSixCh ? 6 : 0) + (embeddedStereo ? 2 : 0);
            for (var ns = 0; ns < numMixOutConfigs; ns++)
            {
                var outChs = mixOutChCounts[ns];
                for (var ch = 0; ch < dmixChannels; ch++)
                {
                    if (!reader.TryReadBits(outChs, out var mixMapMask) ||
                        !reader.TrySkipBits(BitOperations.PopCount(mixMapMask) * 6))
                    {
                        return BuildFallback();
                    }
                }
            }
        }

        // Table 7-7: Decoder Navigation Data (nuCodingMode 0..3).
        if (reader.BitPosition + 2 > descEndBit || !reader.TryReadBits(2, out var codingMode))
        {
            return BuildFallback();
        }

        switch (codingMode)
        {
            case 0:
            {
                if (!reader.TryReadBits(12, out var rawMask))
                {
                    return BuildFallback();
                }

                extensionMask = (DtsExtensionMask)rawMask;

                if ((extensionMask & DtsExtensionMask.ExssCore) != 0)
                {
                    if (!reader.TryReadBits(14, out var coreSizeMinus1) ||
                        !reader.TryReadBool(out var coreSync) ||
                        (coreSync && !reader.TrySkipBits(2)))
                    {
                        return BuildFallback();
                    }

                    compOffset += (int)coreSizeMinus1 + 1;
                }

                if ((extensionMask & DtsExtensionMask.ExssXbr) != 0)
                {
                    if (!reader.TryReadBits(14, out var xbrSizeMinus1))
                    {
                        return BuildFallback();
                    }

                    xbrOffset = compOffset;
                    xbrSize = (int)xbrSizeMinus1 + 1;
                    compOffset += xbrSize;
                }

                if ((extensionMask & DtsExtensionMask.ExssXxch) != 0)
                {
                    if (!reader.TryReadBits(14, out var xxchSizeMinus1))
                    {
                        return BuildFallback();
                    }

                    xxchOffset = compOffset;
                    xxchSize = (int)xxchSizeMinus1 + 1;
                    compOffset += xxchSize;
                }

                if ((extensionMask & DtsExtensionMask.ExssX96) != 0)
                {
                    if (!reader.TryReadBits(12, out var x96SizeMinus1))
                    {
                        return BuildFallback();
                    }

                    x96Offset = compOffset;
                    x96Size = (int)x96SizeMinus1 + 1;
                    compOffset += x96Size;
                }

                if ((extensionMask & DtsExtensionMask.ExssLbr) != 0)
                {
                    if (!TryReadLbrNavigation(ref reader, compOffset, out lbrOffset, out lbrSize))
                    {
                        return BuildFallback();
                    }

                    compOffset += lbrSize;
                }

                if ((extensionMask & DtsExtensionMask.ExssXll) != 0)
                {
                    if (!TryReadXllNavigation(
                            ref reader,
                            frameSizeBits,
                            compOffset,
                            out xllOffset,
                            out xllSize,
                            out xllSyncPresent,
                            out xllDelayFrames,
                            out xllSyncOffset))
                    {
                        return BuildFallback();
                    }

                    compOffset += xllSize;
                }

                if ((extensionMask & DtsExtensionMask.ExssRsv1) != 0 && !reader.TrySkipBits(16))
                {
                    return BuildFallback();
                }

                if ((extensionMask & DtsExtensionMask.ExssRsv2) != 0 && !reader.TrySkipBits(16))
                {
                    return BuildFallback();
                }

                break;
            }

            case 1:
                extensionMask = DtsExtensionMask.ExssXll;
                if (TryReadXllNavigation(
                        ref reader,
                        frameSizeBits,
                        0,
                        out xllOffset,
                        out xllSize,
                        out xllSyncPresent,
                        out xllDelayFrames,
                        out xllSyncOffset))
                {
                    compOffset = xllSize;
                }
                break;

            case 2:
                extensionMask = DtsExtensionMask.ExssLbr;
                if (TryReadLbrNavigation(ref reader, 0, out lbrOffset, out lbrSize))
                {
                    compOffset = lbrSize;
                }
                break;

            case 3:
                if (reader.TryReadBits(14, out var auxSizeMinus1))
                {
                    compOffset = (int)auxSizeMinus1 + 1;
                    _ = reader.TrySkipBits(8);
                }
                break;
        }

        // Parse private XLL DTS:X navigation tail if present (may extend into ExSS header padding before header CRC).
        var hasXll = codingMode == 1 || (codingMode == 0 && (extensionMask & DtsExtensionMask.ExssXll) != 0);
        if (hasXll && reader.BitPosition + 3 <= privateEndBit)
        {
            _ = reader.TrySkipBits(3);
            if (isOne2One && staticFieldsPresent && mixMetadataEnabled && !mixMetadataPresent && reader.BitPosition < privateEndBit)
            {
                if (reader.TryReadBool(out var hasPostMixAdj) && hasPostMixAdj && reader.BitPosition < privateEndBit)
                {
                    if (reader.TryReadBool(out var perSpkrAdj))
                    {
                        var adjBits = 6 * (perSpkrAdj ? totalNumChs : 1);
                        if (reader.BitPosition + adjBits <= privateEndBit)
                        {
                            _ = reader.TrySkipBits(adjBits);
                        }
                    }
                }
            }

            if (reader.BitPosition < privateEndBit)
            {
                _ = reader.TrySkipBits(1);
            }

            if (reader.BitPosition < privateEndBit &&
                reader.TryReadBool(out var extraNavFlag) &&
                extraNavFlag &&
                reader.BitPosition + 4 <= privateEndBit)
            {
                _ = reader.TrySkipBits(4);
                var extraDurationBits = 8 * (frameDurationSamples >> 8);
                if (extraDurationBits > 0 && reader.BitPosition + extraDurationBits <= privateEndBit)
                {
                    _ = reader.TrySkipBits(extraDurationBits);
                }
            }

            if (reader.BitPosition < privateEndBit)
            {
                _ = reader.TrySkipBits(1);
            }

            TryReadPrivateXllNavigationTail(reader, privateEndBit, frameSizeBits, skipSpkrMaskBits: spkrMaskEnabled, out privateNav);
            if (!staticFieldsPresent && spkrMaskEnabled)
            {
                TryReadPrivateXllNavigationTail(reader, privateEndBit, frameSizeBits, skipSpkrMaskBits: false, out fallbackPrivateNav);
            }
        }

        return BuildFallback();

        ParsedAssetInfo BuildFallback() => new(
            AssetSize: assetSize,
            SampleRate: sampleRate,
            BitDepth: bitDepth,
            ChannelCount: channelCount,
            LfeCount: lfeCount,
            SpeakerActivityMask: spkrActivityMask,
            IsOneToOneMap: isOne2One,
            RepresentationType: representationType,
            DialNorm: dialNorm,
            ExtensionMask: extensionMask,
            DeclaredComponentsSize: compOffset,
            XbrOffset: xbrOffset,
            XbrSize: xbrSize,
            XxchOffset: xxchOffset,
            XxchSize: xxchSize,
            X96Offset: x96Offset,
            X96Size: x96Size,
            LbrOffset: lbrOffset,
            LbrSize: lbrSize,
            XllOffset: xllOffset,
            XllSize: xllSize,
            XllSyncPresent: xllSyncPresent,
            XllDelayFrames: xllDelayFrames,
            XllSyncOffset: xllSyncOffset,
            PrivateNav: privateNav,
            FallbackPrivateNav: fallbackPrivateNav);
    }

    private static void TryReadPrivateXllNavigationTail(
        DtsBitReader reader,
        int privateEndBit,
        int frameSizeBits,
        bool skipSpkrMaskBits,
        out PrivateXllNavInfo privateNav)
    {
        privateNav = default;
        if (skipSpkrMaskBits && reader.BitPosition + 2 <= privateEndBit)
        {
            _ = reader.TrySkipBits(2);
        }

        if (reader.BitPosition + 2 > privateEndBit ||
            !reader.TryReadBool(out var xllMetaPresent) ||
            !reader.TryReadBool(out var xllObjMetaPresent) ||
            (!xllMetaPresent && !xllObjMetaPresent) ||
            reader.BitPosition + frameSizeBits > privateEndBit ||
            !reader.TryReadBits(frameSizeBits, out var rawMetaOffset))
        {
            return;
        }

        privateNav.MetadataPresent = xllMetaPresent;
        privateNav.ObjectMetadataPresent = xllObjMetaPresent;
        privateNav.MetadataOffset = (int)rawMetaOffset;

        if (xllMetaPresent &&
            reader.BitPosition + 4 <= privateEndBit &&
            reader.TryReadBits(4, out var elemCountMinus1))
        {
            var elemCount = (int)elemCountMinus1 + 1;
            if (reader.BitPosition + elemCount * 8 <= privateEndBit)
            {
                privateNav.MetadataElementCount = elemCount;
                for (var k = 0; k < elemCount; k++)
                {
                    _ = reader.TryReadBits(8, out var elemSize);
                    privateNav.MetadataElementSizes[k] = (byte)elemSize;
                }
            }
        }

        if (xllObjMetaPresent &&
            reader.BitPosition + 4 <= privateEndBit &&
            reader.TryReadBits(4, out var chunkCountMinus1))
        {
            var chunkCount = (int)chunkCountMinus1 + 1;
            if (reader.BitPosition + chunkCount * 23 <= privateEndBit)
            {
                privateNav.AssociatedChunkCount = chunkCount;
                for (var k = 0; k < chunkCount; k++)
                {
                    _ = reader.TryReadBits(8, out var cType);
                    privateNav.AssociatedChunkTypes[k] = (byte)cType;
                }

                for (var k = 0; k < chunkCount; k++)
                {
                    _ = reader.TryReadBits(15, out var cExtentMinus1);
                    privateNav.AssociatedChunkExtents[k] = (ushort)(cExtentMinus1 + 1);
                }
            }
        }
    }

    private static bool TryReadLbrNavigation(
        ref DtsBitReader reader,
        int baseOffset,
        out int lbrOffset,
        out int lbrSize)
    {
        lbrOffset = baseOffset;
        lbrSize = 0;
        if (!reader.TryReadBits(14, out var lbrSizeMinus1) ||
            !reader.TryReadBool(out var syncPresent) ||
            (syncPresent && !reader.TrySkipBits(2)))
        {
            return false;
        }

        lbrSize = (int)lbrSizeMinus1 + 1;
        return true;
    }

    private static bool TryReadXllNavigation(
        ref DtsBitReader reader,
        int frameSizeBits,
        int baseOffset,
        out int xllOffset,
        out int xllSize,
        out bool xllSyncPresent,
        out int xllDelayFrames,
        out int xllSyncOffset)
    {
        xllOffset = baseOffset;
        xllSize = 0;
        xllSyncPresent = false;
        xllDelayFrames = 0;
        xllSyncOffset = 0;

        if (!reader.TryReadBits(frameSizeBits, out var xllSizeMinus1) ||
            !reader.TryReadBool(out xllSyncPresent))
        {
            return false;
        }

        xllSize = (int)xllSizeMinus1 + 1;
        if (!xllSyncPresent)
        {
            return true;
        }

        if (!reader.TrySkipBits(4) ||
            !reader.TryReadBits(5, out var bitsInitDlyMinus1))
        {
            return false;
        }

        var bitsInitDly = (int)bitsInitDlyMinus1 + 1;
        if (!reader.TryReadBits(bitsInitDly, out var delayFrames) ||
            !reader.TryReadBits(frameSizeBits, out var rawSyncOffset))
        {
            return false;
        }

        xllDelayFrames = (int)delayFrames;
        xllSyncOffset = (int)rawSyncOffset;
        return true;
    }

    private static void InspectAssetComponents(
        ReadOnlySpan<byte> assetSlice,
        in ParsedAssetInfo asset,
        int numAssets,
        PbrAccumulator pbr,
        ref DtsExtensionMask extensionMask,
        ref int sampleRate,
        ref int bitDepth,
        ref int channelCount,
        ref int lfeCount,
        ref uint spkrMask,
        ref long exssBitrate,
        ref bool isXllVerified,
        ref bool isLbrVerified,
        ref bool isHraVerified,
        ref bool xllDefiniteFailure,
        ref int xllChSetCount,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        // 1. XLL Lossless component (DTS-HD Master Audio / DTS:X / IMAX Enhanced), including PBR frame & header reassembly.
        if ((extensionMask & DtsExtensionMask.ExssXll) != 0 || extensionMask == DtsExtensionMask.None)
        {
            var xllRegion = (extensionMask & DtsExtensionMask.ExssXll) != 0 &&
                            asset.XllOffset >= 0 &&
                            asset.XllOffset < assetSlice.Length
                ? assetSlice.Slice(
                    asset.XllOffset,
                    Math.Min(asset.XllSize > 0 ? asset.XllSize : assetSlice.Length - asset.XllOffset, assetSlice.Length - asset.XllOffset))
                : assetSlice;

            var inspectedXll = TryInspectXllRegionWithPbr(
                xllRegion,
                in asset,
                numAssets,
                spkrMask,
                pbr,
                out var xllSr,
                out var xllBits,
                out var xllChs,
                out var xllLfe,
                out var xllExssMask,
                out var parsedChSets,
                out var xllCompleteAndVerified,
                out var regionDefiniteFailure,
                out var xllHasX,
                out var xllIsImax,
                out var xllSupplemental,
                out var xllObjects);
            if ((extensionMask & DtsExtensionMask.ExssXll) != 0 && regionDefiniteFailure)
            {
                xllDefiniteFailure = true;
            }

            if (inspectedXll)
            {
                extensionMask |= DtsExtensionMask.ExssXll;
                if (xllCompleteAndVerified)
                {
                    isXllVerified = true;
                    if (parsedChSets > xllChSetCount) xllChSetCount = parsedChSets;
                    if (sampleRate <= 0 && xllSr > 0) sampleRate = xllSr;
                    if (bitDepth <= 0 && xllBits > 0) bitDepth = xllBits;
                    if (channelCount <= 0 && xllChs > 0)
                    {
                        channelCount = xllChs;
                        lfeCount = xllLfe;
                        if (spkrMask == 0 && xllExssMask != 0)
                        {
                            spkrMask = xllExssMask;
                        }
                    }
                    else if (spkrMask == 0 && xllExssMask != 0 && xllChs + xllLfe == channelCount + lfeCount)
                    {
                        channelCount = xllChs;
                        lfeCount = xllLfe;
                        spkrMask = xllExssMask;
                    }
                    else if (spkrMask == 0 && xllExssMask != 0)
                    {
                        spkrMask = xllExssMask;
                    }
                }

                if (xllHasX) hasDtsX = true;
                if (xllIsImax)
                {
                    hasDtsX = true;
                    isImaxEnhanced = true;
                }
                if (xllSupplemental > supplementalChannels) supplementalChannels = xllSupplemental;
                if (xllObjects > dynamicObjectCount) dynamicObjectCount = xllObjects;
            }
        }

        // 2. LBR Low-Bitrate component (DTS Express 0xA2).
        if ((extensionMask & DtsExtensionMask.ExssLbr) != 0 || (!isXllVerified && pbr.Length == 0 && extensionMask == DtsExtensionMask.None))
        {
            var lbrRegion = (extensionMask & DtsExtensionMask.ExssLbr) != 0 &&
                            asset.LbrOffset >= 0 &&
                            asset.LbrOffset < assetSlice.Length
                ? assetSlice.Slice(
                    asset.LbrOffset,
                    Math.Min(asset.LbrSize > 0 ? asset.LbrSize : assetSlice.Length - asset.LbrOffset, assetSlice.Length - asset.LbrOffset))
                : assetSlice;

            if (TryInspectLbrRegion(lbrRegion, out var lbrSr, out var lbrBits, out var lbrChs, out var lbrLfe, out var lbrMask, out var lbrRate))
            {
                extensionMask |= DtsExtensionMask.ExssLbr;
                isLbrVerified = true;
                if (sampleRate <= 0 && lbrSr > 0) sampleRate = lbrSr;
                if (bitDepth <= 0 && lbrBits > 0) bitDepth = lbrBits;
                if ((channelCount <= 0 && lbrChs > 0) ||
                    (spkrMask == 0 && lbrMask != 0 && lbrChs + lbrLfe == channelCount + lfeCount))
                {
                    channelCount = lbrChs;
                    lfeCount = lbrLfe;
                }
                if (spkrMask == 0 && lbrMask != 0) spkrMask = lbrMask;
                if (exssBitrate <= 0 && lbrRate > 0) exssBitrate = lbrRate;
            }
        }

        // 3. XBR / XXCH / X96 High-Resolution components (DTS-HD High-Res 0x85, including DTS:X High-Res).
        if (!isXllVerified && pbr.Length == 0 && !isLbrVerified &&
            (extensionMask & DtsExtensionMask.ExssXll) == 0 &&
            (extensionMask & DtsExtensionMask.ExssLbr) == 0)
        {
            DetectHraComponentsAndPostComponentDtsX(
                assetSlice,
                in asset,
                spkrMask,
                ref extensionMask,
                ref isHraVerified,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }
    }

    private static bool TryPeekXllCommonHeader(
        ReadOnlySpan<byte> slice,
        out int headerSizeBytes,
        out int declaredFrameSize,
        out bool isCorrupt)
    {
        headerSizeBytes = 0;
        declaredFrameSize = 0;
        isCorrupt = false;

        if (slice.IsEmpty)
        {
            return false;
        }

        var prefixLen = Math.Min(slice.Length, 4);
        if (!slice[..prefixLen].SequenceEqual(XllSyncBytes[..prefixLen]))
        {
            isCorrupt = true;
            return false;
        }

        if (slice.Length < 6)
        {
            // Partial syncword or partial version/header-size prefix: need more bytes from next PBR packet.
            return false;
        }

        var versionMinus1 = slice[4] >> 4;
        if (versionMinus1 != 0)
        {
            isCorrupt = true;
            return false;
        }

        headerSizeBytes = (((slice[4] & 0x0F) << 4) | (slice[5] >> 4)) + 1;
        if (headerSizeBytes < 8)
        {
            isCorrupt = true;
            return false;
        }

        if (slice.Length < headerSizeBytes)
        {
            // Common Header is split mid-header across ExSS PBR packets.
            return false;
        }

        if (!TSCodecDTS.VerifyCrc16Ccitt(slice.Slice(4, headerSizeBytes - 4)))
        {
            isCorrupt = true;
            return false;
        }

        var reader = new DtsBitReader(slice[..headerSizeBytes]);
        _ = reader.TrySkipBits(32 + 4 + 8);
        if (!reader.TryReadBits(5, out var bits4FrameFsizeMinus1))
        {
            isCorrupt = true;
            return false;
        }

        var bits4FrameFsize = (int)bits4FrameFsizeMinus1 + 1;
        if (!reader.TryReadBits(bits4FrameFsize, out var llFrameSizeMinus1))
        {
            isCorrupt = true;
            return false;
        }

        declaredFrameSize = (int)llFrameSizeMinus1 + 1;
        if (declaredFrameSize < headerSizeBytes || declaredFrameSize > MaxPbrBufferBytes)
        {
            isCorrupt = true;
            return false;
        }

        return true;
    }

    private static bool TryInspectXllRegionWithPbr(
        ReadOnlySpan<byte> xllRegion,
        in ParsedAssetInfo asset,
        int numAssets,
        uint fallbackSpkrMask,
        PbrAccumulator pbr,
        out int sampleRate,
        out int bitDepth,
        out int channelCount,
        out int lfeCount,
        out uint exssSpkrMask,
        out int numChSets,
        out bool isCompleteAndVerified,
        out bool hasDefiniteXllFailure,
        out bool hasDtsX,
        out bool isImaxEnhanced,
        out int supplementalChannels,
        out int dynamicObjectCount)
    {
        sampleRate = 0;
        bitDepth = 0;
        channelCount = 0;
        lfeCount = 0;
        exssSpkrMask = 0;
        numChSets = 0;
        isCompleteAndVerified = false;
        hasDefiniteXllFailure = false;
        hasDtsX = false;
        isImaxEnhanced = false;
        supplementalChannels = 0;
        dynamicObjectCount = 0;

        if (xllRegion.IsEmpty)
        {
            hasDefiniteXllFailure = true;
            return false;
        }

        var regionCursor = 0;
        var parsedAnyXll = false;
        var effectiveAssetMask = asset.SpeakerActivityMask != 0 ? asset.SpeakerActivityMask : fallbackSpkrMask;

        // Step 1: Complete any active PBR frame carried over from a previous ExSS packet (including split Common Headers!).
        if (pbr.Length > 0 && pbr.Buffer is not null)
        {
            if (pbr.ExpectedSize == 0)
            {
                // Previous packet split inside the XLL Common Header before ExpectedSize could be decoded.
                var maxPreSync = asset.XllSyncPresent && asset.XllSyncOffset > 0
                    ? Math.Min(asset.XllSyncOffset, xllRegion.Length)
                    : xllRegion.Length;

                var prevLen = pbr.Length;
                if (!pbr.EnsureCapacityForAppend(maxPreSync))
                {
                    pbr.ClearPending();
                }
                else
                {
                    xllRegion[..maxPreSync].CopyTo(pbr.Buffer!.AsSpan(prevLen));
                    pbr.Length = prevLen + maxPreSync;

                    var headerComplete = TryPeekXllCommonHeader(
                        pbr.Buffer.AsSpan(0, pbr.Length),
                        out _,
                        out var declaredSize,
                        out var isCorrupt);

                    if (isCorrupt ||
                        (headerComplete && asset.XllSyncPresent && asset.XllSyncOffset > 0 && declaredSize != prevLen + asset.XllSyncOffset))
                    {
                        if (isCorrupt)
                        {
                            hasDefiniteXllFailure = true;
                        }
                        pbr.ClearPending();
                    }
                    else if (!headerComplete)
                    {
                        pbr.AddCandidateNav(
                            asset.PrivateNav,
                            asset.FallbackPrivateNav,
                            offsetDeltaToAdd: prevLen,
                            maxSliceBound: -1,
                            numAssets,
                            effectiveAssetMask);
                        return true;
                    }
                    else
                    {
                        pbr.ExpectedSize = declaredSize;
                        if (pbr.Length < declaredSize)
                        {
                            pbr.AddCandidateNav(
                                asset.PrivateNav,
                                asset.FallbackPrivateNav,
                                offsetDeltaToAdd: prevLen,
                                maxSliceBound: -1,
                                numAssets,
                                effectiveAssetMask);
                            return true;
                        }

                        var consumedFromRegion = declaredSize - prevLen;
                        pbr.AddCandidateNav(
                            asset.PrivateNav,
                            asset.FallbackPrivateNav,
                            offsetDeltaToAdd: prevLen,
                            maxSliceBound: consumedFromRegion,
                            numAssets,
                            effectiveAssetMask);
                        pbr.Length = declaredSize;
                        CompleteReassembledPbrFrame(
                            pbr,
                            asset.IsOneToOneMap,
                            ref parsedAnyXll,
                            ref sampleRate,
                            ref bitDepth,
                            ref channelCount,
                            ref lfeCount,
                            ref exssSpkrMask,
                            ref numChSets,
                            ref isCompleteAndVerified,
                            ref hasDefiniteXllFailure,
                            ref hasDtsX,
                            ref isImaxEnhanced,
                            ref supplementalChannels,
                            ref dynamicObjectCount);
                        regionCursor = Math.Clamp(consumedFromRegion, 0, xllRegion.Length);
                    }
                }
            }
            else if (pbr.ExpectedSize > pbr.Length)
            {
                var needed = pbr.ExpectedSize - pbr.Length;
                if (asset.XllSyncPresent && asset.XllSyncOffset > 0 && asset.XllSyncOffset != needed)
                {
                    pbr.ClearPending();
                }
                else if (!pbr.EnsureCapacityForAppend(Math.Min(needed, xllRegion.Length)))
                {
                    pbr.ClearPending();
                }
                else
                {
                    var prevLen = pbr.Length;
                    var take = Math.Min(needed, xllRegion.Length);
                    xllRegion[..take].CopyTo(pbr.Buffer!.AsSpan(prevLen));
                    pbr.Length = prevLen + take;

                    if (pbr.Length < pbr.ExpectedSize)
                    {
                        pbr.AddCandidateNav(
                            asset.PrivateNav,
                            asset.FallbackPrivateNav,
                            offsetDeltaToAdd: prevLen,
                            maxSliceBound: -1,
                            numAssets,
                            effectiveAssetMask);
                        return true;
                    }

                    pbr.AddCandidateNav(
                        asset.PrivateNav,
                        asset.FallbackPrivateNav,
                        offsetDeltaToAdd: prevLen,
                        maxSliceBound: take,
                        numAssets,
                        effectiveAssetMask);
                    CompleteReassembledPbrFrame(
                        pbr,
                        asset.IsOneToOneMap,
                        ref parsedAnyXll,
                        ref sampleRate,
                        ref bitDepth,
                        ref channelCount,
                        ref lfeCount,
                        ref exssSpkrMask,
                        ref numChSets,
                        ref isCompleteAndVerified,
                        ref hasDefiniteXllFailure,
                        ref hasDtsX,
                        ref isImaxEnhanced,
                        ref supplementalChannels,
                        ref dynamicObjectCount);
                    regionCursor = take;
                }
            }
            else
            {
                pbr.ClearPending();
            }
        }

        if (regionCursor >= xllRegion.Length)
        {
            return parsedAnyXll;
        }

        // Step 2: Process new XLL frame(s) starting inside xllRegion[regionCursor..].
        var remainingRegion = xllRegion[regionCursor..];
        var syncPosInRemaining = -1;

        if (regionCursor == 0 && asset.XllSyncPresent)
        {
            if (asset.XllSyncOffset >= 0 && asset.XllSyncOffset < remainingRegion.Length)
            {
                var candidate = remainingRegion[asset.XllSyncOffset..];
                var checkLen = Math.Min(candidate.Length, 4);
                if (candidate[..checkLen].SequenceEqual(XllSyncBytes[..checkLen]))
                {
                    syncPosInRemaining = asset.XllSyncOffset;
                }
            }
        }

        if (syncPosInRemaining < 0)
        {
            // Check for a partial XLL Common Header starting right at byte 0 of remainingRegion.
            var checkLen = Math.Min(remainingRegion.Length, 4);
            if (remainingRegion[..checkLen].SequenceEqual(XllSyncBytes[..checkLen]) &&
                !TryPeekXllCommonHeader(remainingRegion, out _, out _, out var startCorrupt) &&
                !startCorrupt)
            {
                syncPosInRemaining = 0;
            }
            else
            {
                syncPosInRemaining = FindValidatedXllSync(remainingRegion);
            }
        }

        if (syncPosInRemaining < 0)
        {
            if (!parsedAnyXll && pbr.Length == 0 && !(asset.XllSyncPresent && asset.XllSyncOffset >= xllRegion.Length))
            {
                hasDefiniteXllFailure = true;
            }
            return parsedAnyXll;
        }

        var absoluteSyncPos = regionCursor + syncPosInRemaining;

        // If we entered mid-stream (no prior PBR buffer) into a PBR tail preceding syncPos, inspect it with strict CRC validation.
        if (regionCursor == 0 && syncPosInRemaining >= 6)
        {
            InspectValidatedExtensionRegion(
                remainingRegion[..syncPosInRemaining],
                fallbackSpkrMask,
                atExactPostBandBoundary: false,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }

        var frameCursor = absoluteSyncPos;
        while (frameCursor < xllRegion.Length)
        {
            var xllSlice = xllRegion[frameCursor..];
            var hasFullHeader = TryPeekXllCommonHeader(xllSlice, out _, out var peekedFrameSize, out var headerCorrupt);
            if (headerCorrupt)
            {
                if (frameCursor == absoluteSyncPos)
                {
                    hasDefiniteXllFailure = true;
                }
                break;
            }

            if (!hasFullHeader)
            {
                // Split inside the XLL Common Header (e.g. 8 or 12 bytes): buffer prefix and associated private navigation!
                pbr.StartBuffering(
                    xllSlice,
                    expectedSize: 0,
                    asset.XllDelayFrames,
                    asset.PrivateNav,
                    asset.FallbackPrivateNav,
                    frameCursor,
                    numAssets,
                    effectiveAssetMask);
                parsedAnyXll = true;
                break;
            }

            if (!TryInspectSingleXllFrame(
                    xllSlice,
                    asset.IsOneToOneMap,
                    fallbackSpkrMask,
                    out var declaredFrameSize,
                    out var fSr,
                    out var fBits,
                    out var fChs,
                    out var fLfe,
                    out var fMask,
                    out var fChSets,
                    out var fVerified,
                    out var fHasX,
                    out var fIsImax,
                    out var fSupp,
                    out var fObjs))
            {
                hasDefiniteXllFailure = true;
                break;
            }

            parsedAnyXll = true;
            if (xllSlice.Length < declaredFrameSize)
            {
                // XLL frame continues into subsequent ExSS packet(s): retain audio bytes + this packet's PrivateNav
                // without adopting incomplete/provisional channel-set masks before the frame is reassembled and verified.
                pbr.StartBuffering(
                    xllSlice,
                    declaredFrameSize,
                    asset.XllDelayFrames,
                    asset.PrivateNav,
                    asset.FallbackPrivateNav,
                    frameCursor,
                    numAssets,
                    effectiveAssetMask);
                break;
            }

            if (fVerified)
            {
                isCompleteAndVerified = true;
                pbr.CompletedAtLeastOneFrame = true;

                if (sampleRate <= 0 && fSr > 0) sampleRate = fSr;
                if (bitDepth <= 0 && fBits > 0) bitDepth = fBits;
                if (channelCount <= 0 && fChs > 0)
                {
                    channelCount = fChs;
                    lfeCount = fLfe;
                }
                if (exssSpkrMask == 0 && fMask != 0) exssSpkrMask = fMask;
                if (fChSets > numChSets) numChSets = fChSets;
                if (fHasX) hasDtsX = true;
                if (fIsImax)
                {
                    hasDtsX = true;
                    isImaxEnhanced = true;
                }
                if (fSupp > supplementalChannels) supplementalChannels = fSupp;
                if (fObjs > dynamicObjectCount) dynamicObjectCount = fObjs;

                // Evaluate this packet's ExSS private XLL navigation against the verified XLL frame.
                var navForFrame = asset.PrivateNav.WithOffsetShift(frameCursor);
                var fallbackForFrame = asset.FallbackPrivateNav.WithOffsetShift(frameCursor);
                var effectiveMask = fMask != 0 ? fMask : effectiveAssetMask;
                EvaluateAssetPrivateDtsXMetadata(
                    xllSlice[..declaredFrameSize],
                    in navForFrame,
                    in fallbackForFrame,
                    numAssets,
                    effectiveMask,
                    ref hasDtsX,
                    ref isImaxEnhanced,
                    ref supplementalChannels,
                    ref dynamicObjectCount);
            }
            else
            {
                hasDefiniteXllFailure = true;
            }

            _ = peekedFrameSize;
            frameCursor += declaredFrameSize;
        }

        return parsedAnyXll;
    }

    private static void CompleteReassembledPbrFrame(
        PbrAccumulator pbr,
        bool isOneToOneMap,
        ref bool parsedAnyXll,
        ref int sampleRate,
        ref int bitDepth,
        ref int channelCount,
        ref int lfeCount,
        ref uint exssSpkrMask,
        ref int numChSets,
        ref bool isCompleteAndVerified,
        ref bool hasDefiniteXllFailure,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        var savedNavs = pbr.SavedNavs;
        var savedNavCount = pbr.SavedNavCount;
        var savedMask = pbr.SavedSpeakerMask;
        var reassembled = pbr.Buffer!.AsSpan(0, pbr.ExpectedSize);

        if (TryInspectSingleXllFrame(
                reassembled,
                isOneToOneMap,
                savedMask,
                out _,
                out var fSr,
                out var fBits,
                out var fChs,
                out var fLfe,
                out var fMask,
                out var fChSets,
                out var fVerified,
                out var fHasX,
                out var fIsImax,
                out var fSupp,
                out var fObjs))
        {
            parsedAnyXll = true;
            if (fVerified)
            {
                isCompleteAndVerified = true;
                pbr.CompletedAtLeastOneFrame = true;

                if (sampleRate <= 0 && fSr > 0) sampleRate = fSr;
                if (bitDepth <= 0 && fBits > 0) bitDepth = fBits;
                if (channelCount <= 0 && fChs > 0)
                {
                    channelCount = fChs;
                    lfeCount = fLfe;
                }
                if (exssSpkrMask == 0 && fMask != 0) exssSpkrMask = fMask;
                if (fChSets > numChSets) numChSets = fChSets;
                if (fHasX) hasDtsX = true;
                if (fIsImax)
                {
                    hasDtsX = true;
                    isImaxEnhanced = true;
                }
                if (fSupp > supplementalChannels) supplementalChannels = fSupp;
                if (fObjs > dynamicObjectCount) dynamicObjectCount = fObjs;

                // Apply all saved private object/layout navigation pointers from the originating and continuation packets!
                var effectiveMask = fMask != 0 ? fMask : savedMask;
                for (var i = 0; i < savedNavCount; i++)
                {
                    var entry = savedNavs[i];
                    var entryAssets = entry.NumAssets > 0 ? entry.NumAssets : 1;
                    var entryMask = effectiveMask != 0 ? effectiveMask : entry.SpeakerMask;
                    EvaluateAssetPrivateDtsXMetadata(
                        reassembled,
                        entry.PrimaryNav,
                        entry.FallbackNav,
                        entryAssets,
                        entryMask,
                        ref hasDtsX,
                        ref isImaxEnhanced,
                        ref supplementalChannels,
                        ref dynamicObjectCount);
                }
            }
            else
            {
                hasDefiniteXllFailure = true;
            }
        }
        else
        {
            hasDefiniteXllFailure = true;
        }

        pbr.ClearPending();
    }

    private static int FindValidatedXllSync(ReadOnlySpan<byte> data)
    {
        var search = 0;
        while (search <= data.Length - 10)
        {
            var rel = data[search..].IndexOf((byte)0x41);
            if (rel < 0)
            {
                break;
            }

            var candidate = search + rel;
            search = candidate + 1;
            if (candidate + 10 > data.Length ||
                BinaryPrimitives.ReadUInt32BigEndian(data.Slice(candidate, 4)) != SyncWordXll)
            {
                continue;
            }

            var hdrTest = new DtsBitReader(data[candidate..]);
            _ = hdrTest.TrySkipBits(32);
            if (hdrTest.TryReadBits(4, out var ver) &&
                ver == 0 &&
                hdrTest.TryReadBits(8, out var hdrMinus1))
            {
                var hdrLen = (int)hdrMinus1 + 1;
                if (hdrLen >= 8 &&
                    candidate + hdrLen <= data.Length &&
                    TSCodecDTS.VerifyCrc16Ccitt(data.Slice(candidate + 4, hdrLen - 4)))
                {
                    return candidate;
                }
            }
        }

        return -1;
    }

    private static bool TryInspectSingleXllFrame(
        ReadOnlySpan<byte> xllFrame,
        bool isOneToOneMap,
        uint fallbackSpkrMask,
        out int declaredFrameSize,
        out int sampleRate,
        out int bitDepth,
        out int channelCount,
        out int lfeCount,
        out uint exssSpkrMask,
        out int numChSets,
        out bool isCompleteAndVerified,
        out bool hasDtsX,
        out bool isImaxEnhanced,
        out int supplementalChannels,
        out int dynamicObjectCount)
    {
        declaredFrameSize = 0;
        sampleRate = 0;
        bitDepth = 0;
        channelCount = 0;
        lfeCount = 0;
        exssSpkrMask = 0;
        numChSets = 0;
        isCompleteAndVerified = false;
        hasDtsX = false;
        isImaxEnhanced = false;
        supplementalChannels = 0;
        dynamicObjectCount = 0;

        if (xllFrame.Length < 10 ||
            BinaryPrimitives.ReadUInt32BigEndian(xllFrame[..4]) != SyncWordXll)
        {
            return false;
        }

        var reader = new DtsBitReader(xllFrame);
        _ = reader.TrySkipBits(32);

        if (!reader.TryReadBits(4, out var versionMinus1) ||
            versionMinus1 != 0 ||
            !reader.TryReadBits(8, out var headerSizeMinus1))
        {
            return false;
        }

        var headerSizeBytes = (int)headerSizeMinus1 + 1;
        if (headerSizeBytes < 8 ||
            headerSizeBytes > xllFrame.Length ||
            !TSCodecDTS.VerifyCrc16Ccitt(xllFrame.Slice(4, headerSizeBytes - 4)))
        {
            return false;
        }

        var hdrReader = new DtsBitReader(xllFrame[..(headerSizeBytes - 2)]);
        _ = hdrReader.TrySkipBits(32 + 4 + 8);

        if (!hdrReader.TryReadBits(5, out var bits4FrameFsizeMinus1))
        {
            return false;
        }

        var bits4FrameFsize = (int)bits4FrameFsizeMinus1 + 1;
        if (!hdrReader.TryReadBits(bits4FrameFsize, out var llFrameSizeMinus1) ||
            !hdrReader.TryReadBits(4, out var numChSetsMinus1) ||
            !hdrReader.TryReadBits(4, out var segsLog2) ||
            !hdrReader.TryReadBits(4, out _) ||
            !hdrReader.TryReadBits(5, out var bits4SSizeMinus1) ||
            !hdrReader.TrySkipBits(2 + 1) ||
            !hdrReader.TryReadBits(5, out var bits4ChMaskMinus1))
        {
            return false;
        }

        declaredFrameSize = (int)llFrameSizeMinus1 + 1;
        if (declaredFrameSize < headerSizeBytes || declaredFrameSize > MaxPbrBufferBytes)
        {
            return false;
        }

        var boundedFrame = xllFrame.Length >= declaredFrameSize
            ? xllFrame[..declaredFrameSize]
            : xllFrame;
        var hasCompleteFrame = xllFrame.Length >= declaredFrameSize;

        numChSets = (int)numChSetsMinus1 + 1;
        var nSegments = 1 << (int)segsLog2;
        var bits4SSize = (int)bits4SSizeMinus1 + 1;
        var bits4ChMask = (int)bits4ChMaskMinus1 + 1;

        var chSetCursor = headerSizeBytes;
        var maxCsSampleRate = 0;
        var maxCsBitDepth = 0;
        var totalActiveChs = 0;
        var hierChOffset = 0;
        uint combinedXllMask = 0;
        var maxFreqBands = 1;
        Span<int> chSetFreqBands = stackalloc int[16];
        var allChSetsValid = true;

        for (var cs = 0; cs < numChSets; cs++)
        {
            if (chSetCursor + 4 > boundedFrame.Length)
            {
                allChSetsValid = false;
                break;
            }

            var sizePeek = new DtsBitReader(boundedFrame.Slice(chSetCursor, 2));
            if (!sizePeek.TryReadBits(10, out var csHeaderSizeMinus1))
            {
                allChSetsValid = false;
                break;
            }

            var csHeaderBytes = (int)csHeaderSizeMinus1 + 1;
            if (csHeaderBytes < 4 ||
                chSetCursor + csHeaderBytes > boundedFrame.Length ||
                !TSCodecDTS.VerifyCrc16Ccitt(boundedFrame.Slice(chSetCursor, csHeaderBytes)))
            {
                allChSetsValid = false;
                break;
            }

            // Strictly bound csReader to this channel-set sub-header body (excluding its trailing 2-byte CRC).
            var csReader = new DtsBitReader(boundedFrame.Slice(chSetCursor, csHeaderBytes - 2));
            _ = csReader.TrySkipBits(10);

            if (!csReader.TryReadBits(4, out var chInSetMinus1))
            {
                allChSetsValid = false;
                break;
            }

            var chInSet = (int)chInSetMinus1 + 1;
            if (!csReader.TrySkipBits(chInSet) ||
                !csReader.TryReadBits(5, out var csBitResMinus1) ||
                !csReader.TryReadBits(5, out var csStorageResMinus1) ||
                !csReader.TryReadBits(4, out var csFreqIdx) ||
                !csReader.TryReadBits(2, out var freqInterp) ||
                !csReader.TryReadBits(2, out var replacementSet) ||
                (replacementSet > 0 && !csReader.TrySkipBits(1)))
            {
                allChSetsValid = false;
                break;
            }

            var csSampleRate = ExssSampleRates[(int)csFreqIdx];
            var csBitRes = (int)csBitResMinus1 + 1;
            var csStorageRes = (int)csStorageResMinus1 + 1;
            if (csBitRes > csStorageRes || csStorageRes is not (16 or 20 or 24) || freqInterp != 0)
            {
                allChSetsValid = false;
                break;
            }

            uint csMask = 0;
            var hierChSet = false;
            var nFreqBands = 1;

            if (isOneToOneMap)
            {
                if (!csReader.TryReadBool(out var primaryChSet) ||
                    !csReader.TryReadBool(out var dmixCoeffEmbedded))
                {
                    allChSetsValid = false;
                    break;
                }

                var dmixRows = 0;
                if (dmixCoeffEmbedded)
                {
                    if (!csReader.TrySkipBits(1))
                    {
                        allChSetsValid = false;
                        break;
                    }

                    if (primaryChSet)
                    {
                        if (!csReader.TryReadBits(3, out var dmixType) || dmixType >= 7)
                        {
                            allChSetsValid = false;
                            break;
                        }

                        dmixRows = XllDownmixChannelCounts[(int)dmixType];
                    }
                    else
                    {
                        dmixRows = hierChOffset;
                    }
                }

                if (!csReader.TryReadBool(out hierChSet))
                {
                    allChSetsValid = false;
                    break;
                }

                if (dmixCoeffEmbedded)
                {
                    var dmixBits = primaryChSet
                        ? dmixRows * chInSet * 9
                        : dmixRows * (chInSet + 1) * 9;
                    if (!csReader.TrySkipBits(dmixBits))
                    {
                        allChSetsValid = false;
                        break;
                    }
                }

                if (!csReader.TryReadBool(out var chMaskEnabled))
                {
                    allChSetsValid = false;
                    break;
                }

                if (chMaskEnabled)
                {
                    if (!csReader.TryReadBits(bits4ChMask, out csMask) ||
                        BitOperations.PopCount(csMask) != chInSet)
                    {
                        allChSetsValid = false;
                        break;
                    }
                }
            }
            else
            {
                if (!csReader.TryReadBool(out var mappingCoeffsPresent) || mappingCoeffsPresent)
                {
                    if (csSampleRate > 96_000)
                    {
                        nFreqBands = 2;
                    }
                }
            }

            if (csSampleRate > 96_000)
            {
                nFreqBands = csReader.TryReadBool(out var extraBand) && extraBand ? 4 : 2;
            }

            chSetFreqBands[cs] = nFreqBands;
            if (nFreqBands > maxFreqBands)
            {
                maxFreqBands = nFreqBands;
            }

            if (replacementSet == 0)
            {
                if (csSampleRate > maxCsSampleRate) maxCsSampleRate = csSampleRate;
                if (csBitRes > maxCsBitDepth) maxCsBitDepth = csBitRes;
                totalActiveChs += chInSet;
                combinedXllMask |= csMask;
                if (hierChSet)
                {
                    hierChOffset += chInSet;
                }
            }

            chSetCursor += csHeaderBytes;
        }

        if (!allChSetsValid || !hasCompleteFrame || chSetCursor + 2 > boundedFrame.Length)
        {
            return true;
        }

        var naviReader = new DtsBitReader(boundedFrame[chSetCursor..]);
        long totalBandDataBytes = 0;
        for (var band = 0; band < maxFreqBands; band++)
        {
            for (var seg = 0; seg < nSegments; seg++)
            {
                for (var cs = 0; cs < numChSets; cs++)
                {
                    if (chSetFreqBands[cs] <= band)
                    {
                        continue;
                    }

                    if (!naviReader.TryReadBits(bits4SSize, out var segSizeMinus1))
                    {
                        return true;
                    }

                    totalBandDataBytes += (long)segSizeMinus1 + 1L;
                }
            }
        }

        naviReader.AlignToByte();
        var naviTotalBytes = (naviReader.BitPosition >> 3) + 2;
        if (chSetCursor + naviTotalBytes > boundedFrame.Length ||
            !TSCodecDTS.VerifyCrc16Ccitt(boundedFrame.Slice(chSetCursor, naviTotalBytes)))
        {
            return true;
        }

        var bandDataEnd = (long)chSetCursor + naviTotalBytes + totalBandDataBytes;
        if (bandDataEnd < chSetCursor + naviTotalBytes || bandDataEnd > boundedFrame.Length)
        {
            return true;
        }

        isCompleteAndVerified = true;
        sampleRate = maxCsSampleRate;
        bitDepth = maxCsBitDepth;
        if (totalActiveChs > 0)
        {
            if (combinedXllMask != 0)
            {
                lfeCount = BitOperations.PopCount(combinedXllMask & XllSpkrLfeChannelMask);
                channelCount = Math.Max(1, totalActiveChs - lfeCount);
                exssSpkrMask = ConvertXllChannelMaskToExssSpeakerMask(combinedXllMask);
            }
            else
            {
                channelCount = totalActiveChs;
            }
        }

        var alignedExtStart = ((int)bandDataEnd + 3) & ~3;
        if (alignedExtStart + 4 <= boundedFrame.Length)
        {
            var effectiveSpkrMask = exssSpkrMask != 0 ? exssSpkrMask : fallbackSpkrMask;
            InspectValidatedExtensionRegion(
                boundedFrame[alignedExtStart..],
                effectiveSpkrMask,
                atExactPostBandBoundary: true,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }

        return true;
    }

    private static bool TryInspectLbrRegion(
        ReadOnlySpan<byte> lbrRegion,
        out int sampleRate,
        out int bitDepth,
        out int channelCount,
        out int lfeCount,
        out uint spkrMask,
        out long lbrBitrate)
    {
        sampleRate = 0;
        bitDepth = 0;
        channelCount = 0;
        lfeCount = 0;
        spkrMask = 0;
        lbrBitrate = 0;

        if (lbrRegion.Length < 14)
        {
            return false;
        }

        var search = 0;
        while (search <= lbrRegion.Length - 14)
        {
            var rel = lbrRegion[search..].IndexOf((byte)0x0A);
            if (rel < 0)
            {
                break;
            }

            var pos = search + rel;
            search = pos + 1;
            if (pos + 14 > lbrRegion.Length ||
                BinaryPrimitives.ReadUInt32BigEndian(lbrRegion.Slice(pos, 4)) != SyncWordLbr)
            {
                continue;
            }

            var fmtCode = lbrRegion[pos + 4];
            if (fmtCode != LbrHeaderDecoderInit)
            {
                return fmtCode == 1;
            }

            var srCode = lbrRegion[pos + 5];
            if (srCode >= ExssSampleRates.Length)
            {
                continue;
            }

            sampleRate = ExssSampleRates[srCode];
            spkrMask = BinaryPrimitives.ReadUInt16LittleEndian(lbrRegion.Slice(pos + 6, 2));
            var flags = lbrRegion[pos + 10];
            bitDepth = (flags & 0x01) != 0 ? 24 : 16;

            if (spkrMask != 0)
            {
                var (fullChs, lfeChs, _) = CountSpeakerMaskChannels(spkrMask);
                channelCount = fullChs;
                lfeCount = lfeChs;
            }

            if ((flags & 0x02) != 0 && lfeCount == 0)
            {
                lfeCount = 1;
            }

            var msNibbles = lbrRegion[pos + 11];
            var origLsb = BinaryPrimitives.ReadUInt16LittleEndian(lbrRegion.Slice(pos + 12, 2));
            var origBitrate = ((msNibbles & 0x0F) << 16) | origLsb;
            var scaledBitrate = 0;
            if (pos + 16 <= lbrRegion.Length)
            {
                var scaledLsb = BinaryPrimitives.ReadUInt16LittleEndian(lbrRegion.Slice(pos + 14, 2));
                scaledBitrate = ((msNibbles >> 4) << 16) | scaledLsb;
            }

            lbrBitrate = scaledBitrate > 0 ? scaledBitrate : origBitrate;
            return true;
        }

        return false;
    }

    private static void DetectHraComponentsAndPostComponentDtsX(
        ReadOnlySpan<byte> assetSlice,
        in ParsedAssetInfo asset,
        uint fallbackSpkrMask,
        ref DtsExtensionMask extensionMask,
        ref bool isHraVerified,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        // 1. Validate both header length and CRC-16 for every declared HRA component (ETSI Clauses 6.4 / 6.5 / 6.6 & FFmpeg dca_core.c).
        if (asset.DeclaredComponentsSize > 0)
        {
            var hasAnyDeclaredHra = false;
            var allDeclaredHraValid = true;

            if ((extensionMask & DtsExtensionMask.ExssXbr) != 0)
            {
                hasAnyDeclaredHra = true;
                allDeclaredHraValid &= IsValidHraComponentHeader(assetSlice, asset.XbrOffset, asset.XbrSize, SyncWordXbr);
            }

            if ((extensionMask & DtsExtensionMask.ExssXxch) != 0)
            {
                hasAnyDeclaredHra = true;
                allDeclaredHraValid &= IsValidHraComponentHeader(assetSlice, asset.XxchOffset, asset.XxchSize, SyncWordXXCh);
            }

            if ((extensionMask & DtsExtensionMask.ExssX96) != 0)
            {
                hasAnyDeclaredHra = true;
                allDeclaredHraValid &= IsValidHraComponentHeader(assetSlice, asset.X96Offset, asset.X96Size, SyncWordX96);
            }

            isHraVerified = hasAnyDeclaredHra && allDeclaredHraValid;
        }
        else
        {
            for (var i = 0; i <= assetSlice.Length - MinHraComponentHeaderBytes; i += 4)
            {
                var word = BinaryPrimitives.ReadUInt32BigEndian(assetSlice.Slice(i, 4));
                if (word is not (SyncWordXbr or SyncWordXXCh or SyncWordX96))
                {
                    continue;
                }

                if (!IsValidHraComponentHeader(assetSlice, i, assetSlice.Length - i, word))
                {
                    continue;
                }

                extensionMask |= word switch
                {
                    SyncWordXbr => DtsExtensionMask.ExssXbr,
                    SyncWordXXCh => DtsExtensionMask.ExssXxch,
                    _ => DtsExtensionMask.ExssX96
                };
                isHraVerified = true;
            }
        }

        // 2. If unconsumed space remains inside the asset AFTER all declared coding components, validate any extension there.
        if (asset.DeclaredComponentsSize > 0 && asset.DeclaredComponentsSize + 4 <= assetSlice.Length)
        {
            InspectValidatedExtensionRegion(
                assetSlice[asset.DeclaredComponentsSize..],
                fallbackSpkrMask,
                atExactPostBandBoundary: false,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }
    }

    private static bool IsValidHraComponentHeader(
        ReadOnlySpan<byte> assetSlice,
        int offset,
        int availableComponentBytes,
        uint expectedSyncWord)
    {
        if (offset < 0 ||
            availableComponentBytes < MinHraComponentHeaderBytes ||
            offset + MinHraComponentHeaderBytes > assetSlice.Length)
        {
            return false;
        }

        var maxLen = Math.Min(availableComponentBytes, assetSlice.Length - offset);
        var comp = assetSlice.Slice(offset, maxLen);
        if (BinaryPrimitives.ReadUInt32BigEndian(comp[..4]) != expectedSyncWord)
        {
            return false;
        }

        // ETSI TS 102 114 Clauses 6.4 (XXCH), 6.5 (XBR), and 6.6 (ExSS X96):
        // 32-bit syncword, followed by 6-bit (nuHeaderSize - 1), header fields, and 16-bit CRC covering byte 4..hdrBytes-1.
        var hdrBytes = (comp[4] >> 2) + 1;
        return hdrBytes >= MinHraComponentHeaderBytes &&
               hdrBytes <= comp.Length &&
               TSCodecDTS.VerifyCrc16Ccitt(comp.Slice(4, hdrBytes - 4));
    }

    private static void InspectExssPrivateDtsXNavigation(
        ReadOnlySpan<byte> exssSlice,
        int assetPayloadOffset,
        int numAssets,
        in ParsedAssetInfo asset,
        uint fallbackSpkrMask,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        if ((asset.ExtensionMask & DtsExtensionMask.ExssXll) == 0)
        {
            return;
        }

        var xllStart = assetPayloadOffset + asset.XllOffset;
        if (xllStart < assetPayloadOffset || xllStart + 4 > exssSlice.Length)
        {
            return;
        }

        var maxLen = Math.Min(asset.AssetSize - asset.XllOffset, exssSlice.Length - xllStart);
        if (maxLen < 4)
        {
            return;
        }

        var spkrRef = asset.SpeakerActivityMask != 0 ? asset.SpeakerActivityMask : fallbackSpkrMask;
        EvaluateAssetPrivateDtsXMetadata(
            exssSlice.Slice(xllStart, maxLen),
            asset.PrivateNav,
            asset.FallbackPrivateNav,
            numAssets,
            spkrRef,
            ref hasDtsX,
            ref isImaxEnhanced,
            ref supplementalChannels,
            ref dynamicObjectCount);
    }

    private static void EvaluateAssetPrivateDtsXMetadata(
        ReadOnlySpan<byte> xllSlice,
        in PrivateXllNavInfo primaryNav,
        in PrivateXllNavInfo fallbackNav,
        int numAssets,
        uint spkrRef,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        if (InspectPrivateDtsXMetadataInXllSlice(
                xllSlice,
                in primaryNav,
                numAssets,
                spkrRef,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount))
        {
            return;
        }

        if (fallbackNav.HasAnyMetadata)
        {
            _ = InspectPrivateDtsXMetadataInXllSlice(
                xllSlice,
                in fallbackNav,
                numAssets,
                spkrRef,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
        }
    }

    private static bool InspectPrivateDtsXMetadataInXllSlice(
        ReadOnlySpan<byte> xllSlice,
        in PrivateXllNavInfo privateNav,
        int numAssets,
        uint spkrRef,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        if (!privateNav.MetadataPresent ||
            privateNav.MetadataElementCount <= 0 ||
            privateNav.MetadataOffset < 0 ||
            privateNav.MetadataOffset + 4 > xllSlice.Length)
        {
            return false;
        }

        var metaRegion = xllSlice[privateNav.MetadataOffset..];
        var handledAlternatePrefix = false;

        if (BinaryPrimitives.ReadUInt32BigEndian(metaRegion[..4]) is var leadingWord &&
            leadingWord is SyncWordDtsXImax0 or SyncWordDtsXImax1 or SyncWordDtsX2 or SyncWordDtsX3 or SyncWordDtsX4 &&
            TryFindAlternateCrcPrefixEnd(metaRegion, out _))
        {
            InspectValidatedExtensionRegion(
                metaRegion,
                spkrRef,
                atExactPostBandBoundary: false,
                ref hasDtsX,
                ref isImaxEnhanced,
                ref supplementalChannels,
                ref dynamicObjectCount);
            handledAlternatePrefix = true;
        }

        Span<byte> elemSizes = stackalloc byte[16];
        var elemCount = privateNav.MetadataElementCount;
        var metadataSize = 2;
        for (var i = 0; i < elemCount; i++)
        {
            elemSizes[i] = privateNav.MetadataElementSizes[i];
            metadataSize += 2 + elemSizes[i];
        }

        if (metadataSize > metaRegion.Length || !TSCodecDTS.VerifyCrc16Ccitt(metaRegion[..metadataSize]))
        {
            var sizeWithoutLast = metadataSize - elemSizes[elemCount - 1];
            var recovered = false;
            for (var lastSize = 0; lastSize <= 0xFF; lastSize++)
            {
                var candidateSize = sizeWithoutLast + lastSize;
                if (candidateSize <= metaRegion.Length && TSCodecDTS.VerifyCrc16Ccitt(metaRegion[..candidateSize]))
                {
                    elemSizes[elemCount - 1] = (byte)lastSize;
                    metadataSize = candidateSize;
                    recovered = true;
                    break;
                }
            }

            if (!recovered)
            {
                return handledAlternatePrefix;
            }
        }

        hasDtsX = true;

        var elemOffset = 0;
        for (var i = 0; i < elemCount; i++)
        {
            var elemTotal = 2 + elemSizes[i];
            if (elemOffset + elemTotal > metadataSize)
            {
                break;
            }

            var elemSlice = metaRegion.Slice(elemOffset, elemTotal);
            int objCount;
            bool parsedElemCount;
            if (elemSlice.Length >= 4 &&
                BinaryPrimitives.ReadUInt32BigEndian(elemSlice[..4]) is var elemWord &&
                elemWord is SyncWordDtsXImax0 or SyncWordDtsXImax1 or SyncWordDtsX2 or SyncWordDtsX3 or SyncWordDtsX4)
            {
                if (IsImaxSyncWord(elemWord))
                {
                    isImaxEnhanced = true;
                }

                parsedElemCount = TryParseValidatedAlternateType241Count(elemSlice, numAssets, out objCount);
            }
            else
            {
                parsedElemCount = TryParsePresentationObjectCount(elemSlice, numAssets, out objCount);
            }

            if (parsedElemCount && objCount > dynamicObjectCount)
            {
                dynamicObjectCount = objCount;
            }

            elemOffset += elemTotal;
        }

        var addedSpeakers = CountAddedSpeakersFromLayoutChunk(metaRegion[..metadataSize], spkrRef);
        var assocOffset = metadataSize;
        for (var i = 0; i < privateNav.AssociatedChunkCount; i++)
        {
            if (assocOffset >= metaRegion.Length)
            {
                break;
            }

            var extent = Math.Min((int)privateNav.AssociatedChunkExtents[i], metaRegion.Length - assocOffset);
            var chunkEnd = assocOffset + extent;
            if (privateNav.AssociatedChunkTypes[i] == SupplementalXllChunkType && addedSpeakers == 4)
            {
                var chunkSlice = metaRegion.Slice(assocOffset, extent);
                for (var cand = 0; cand + 8 <= chunkSlice.Length; cand++)
                {
                    if (IsFourChannelXllSetHeader(chunkSlice, cand))
                    {
                        if (supplementalChannels < 4)
                        {
                            supplementalChannels = 4;
                        }
                        break;
                    }
                }
            }

            assocOffset = chunkEnd;
        }

        return true;
    }

    private static void InspectValidatedExtensionRegion(
        ReadOnlySpan<byte> region,
        uint fallbackSpkrMask,
        bool atExactPostBandBoundary,
        ref bool hasDtsX,
        ref bool isImaxEnhanced,
        ref int supplementalChannels,
        ref int dynamicObjectCount)
    {
        if (region.Length < 4)
        {
            return;
        }

        var inner = region;
        var hasPostAssetWrapper = false;

        for (var pre = 0; pre + 10 <= Math.Min(region.Length, 38); pre += 2)
        {
            if (region.Slice(pre, 6).SequenceEqual(PostAssetExtensionMagic))
            {
                inner = region[(pre + 6)..];
                hasPostAssetWrapper = true;
                break;
            }
        }

        for (var offset = 0; offset + 4 <= inner.Length; offset += 4)
        {
            var payload = inner[offset..];
            var word = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);

            if (word == SyncWordDtsX)
            {
                var confirmed4ChSet = IsFourChannelXllSetHeader(payload, 22);
                var valid22Crc = payload.Length >= 22 && TSCodecDTS.VerifyCrc16Ccitt(payload[..22]);
                var valid23Crc = !valid22Crc && payload.Length >= 23 && TSCodecDTS.VerifyCrc16Ccitt(payload[..23]);

                if (confirmed4ChSet || valid22Crc || valid23Crc || (offset == 0 && (atExactPostBandBoundary || hasPostAssetWrapper)))
                {
                    hasDtsX = true;
                    if (confirmed4ChSet)
                    {
                        if (supplementalChannels < 4) supplementalChannels = 4;
                    }
                    else if (valid22Crc || valid23Crc)
                    {
                        var crcLen = valid22Crc ? 22 : 23;
                        if (CountAddedSpeakersFromLayoutChunk(payload[..crcLen], fallbackSpkrMask) == 4 && supplementalChannels < 4)
                        {
                            supplementalChannels = 4;
                        }
                    }
                }

                continue;
            }

            if (payload[0] != PresentationHeaderTag)
            {
                continue;
            }

            var hasAltPrefix = TryFindAlternateCrcPrefixEnd(payload, out var prefixEnd);
            var isKnownAltSync = word is SyncWordDtsXImax0 or SyncWordDtsXImax1 or SyncWordDtsX2 or SyncWordDtsX3 or SyncWordDtsX4;

            if (!hasAltPrefix && !(isKnownAltSync && offset == 0 && (atExactPostBandBoundary || hasPostAssetWrapper)))
            {
                continue;
            }

            hasDtsX = true;
            if (IsImaxSyncWord(word))
            {
                isImaxEnhanced = true;
            }

            if (hasAltPrefix)
            {
                if (HasAlternateFourChannelSet(payload, word, prefixEnd) && supplementalChannels < 4)
                {
                    supplementalChannels = 4;
                }

                if (prefixEnd > 6 &&
                    TryParseValidatedAlternateType241Count(payload[..(prefixEnd - 2)], associationMode: 1, out var objCount) &&
                    objCount > dynamicObjectCount)
                {
                    dynamicObjectCount = objCount;
                }
            }
        }
    }

    internal static bool TryParsePresentationObjectCount(
        ReadOnlySpan<byte> data,
        int associationMode,
        out int objectCount)
    {
        objectCount = 0;
        if (data.Length < 4 || data[0] != PresentationHeaderTag)
        {
            return false;
        }

        var flags = data[1];
        var selectorBits = 3;
        var alternateAssociation = false;
        var shortForm = false;

        switch (associationMode)
        {
            case 1:
                selectorBits = 1;
                shortForm = (flags & 0x80) != 0;
                break;
            case 2:
                selectorBits = 2;
                alternateAssociation = (flags & 0x80) != 0;
                shortForm = (flags & 0x40) != 0;
                break;
            case 3:
            case 4:
                alternateAssociation = (flags & 0x40) != 0;
                shortForm = (flags & 0x20) != 0;
                break;
            default:
                alternateAssociation = (flags & 0x20) != 0;
                break;
        }

        var primary = alternateAssociation || (flags & (1 << (7 - selectorBits))) != 0;
        if (!primary || shortForm)
        {
            return false;
        }

        var reader = new DtsBitReader(data[2..]);
        if (!reader.TrySkipBits(4 + 1 + 4 + 1) ||
            !reader.TryReadBool(out var hasExtraFlag) ||
            (hasExtraFlag && !reader.TrySkipBits(1)) ||
            !reader.TryReadBool(out var hasObjects) ||
            !hasObjects ||
            !reader.TryReadBits(4, out var countMinus1))
        {
            return false;
        }

        objectCount = (int)countMinus1 + 1;
        return true;
    }

    private static bool TryParseValidatedAlternateType241Count(
        ReadOnlySpan<byte> data,
        int associationMode,
        out int objectCount)
    {
        objectCount = 0;
        // Guard against inferring objects from a bare 4-byte signature (e.g. 0xF14000Dx + 2-byte CRC with no declaration records).
        if (data.Length <= 4 || !TryParsePresentationObjectCount(data, associationMode, out var count))
        {
            return false;
        }

        var reader = new DtsBitReader(data);
        if (!reader.TrySkipBits(8 + 8 + 4 + 1 + 4 + 1) ||
            !reader.TryReadBool(out var hasExtraFlag) ||
            (hasExtraFlag && !reader.TrySkipBits(1)) ||
            !reader.TryReadBool(out var hasObjects) ||
            !hasObjects ||
            !reader.TrySkipBits(4))
        {
            return false;
        }

        // Type-241 reference layout header (9 bits = 0b0011_0000_0), 3-bit nibble count - 1, reference speaker mask, 8-bit optional-fields byte.
        if (!reader.TryReadBits(9, out var refHeader) ||
            refHeader != 0b0011_0000_0U ||
            !reader.TryReadBits(3, out var refNibblesMinus1))
        {
            return false;
        }

        var refMaskBits = 4 * ((int)refNibblesMinus1 + 1);
        if (!reader.TryReadBits(refMaskBits, out var referenceMask) ||
            CountSpeakerMaskChannels(referenceMask).TotalChannels <= 0 ||
            !reader.TryReadBits(8, out var optionalFields))
        {
            return false;
        }

        if (optionalFields == 0)
        {
            if (count > 8)
            {
                return false;
            }

            var seenIndicesMask = 0U;
            for (var rec = 0; rec < count; rec++)
            {
                if (!reader.TryReadBool(out var isActive) ||
                    !isActive ||
                    !reader.TryReadBits(2, out var declField) ||
                    declField is not (1U or 3U) ||
                    !reader.TryReadBits(3, out var objIndex) ||
                    objIndex >= (uint)count ||
                    (seenIndicesMask & (1U << (int)objIndex)) != 0 ||
                    !reader.TryReadBits(2, out var declMode) ||
                    declMode > 1U ||
                    !reader.TryReadBits(10, out var compForm) ||
                    compForm != 0U)
                {
                    return false;
                }

                seenIndicesMask |= 1U << (int)objIndex;
            }

            objectCount = count;
            return true;
        }

        // Component form (TYPE241_COMPONENT_FORM = 4, e.g. IMAX D0 three-component single-object declaration).
        if (optionalFields == 4)
        {
            if (count != 1 ||
                !reader.TryReadBool(out var isActive) ||
                !isActive ||
                !reader.TryReadBits(2, out var declField) ||
                declField != 1U ||
                !reader.TryReadBits(20, out var compDecl) ||
                compDecl != 0x81000U ||
                !reader.TryReadBits(20, out var compParams) ||
                compParams != 0x00940U)
            {
                return false;
            }

            objectCount = 1;
            return true;
        }

        return false;
    }

    private static int CountAddedSpeakersFromLayoutChunk(ReadOnlySpan<byte> chunk, uint fallbackReferenceMask)
    {
        if (chunk.Length < 12)
        {
            return 0;
        }

        var reader = new DtsBitReader(chunk);
        if (!reader.TryReadBits(8, out var chunkId) ||
            chunkId is < 2 or > 4 ||
            !reader.TrySkipBits(8 + 1 + 4 + 4) ||
            !reader.TryReadBool(out var optBit) ||
            (optBit && !reader.TrySkipBits(1)) ||
            !reader.TryReadBool(out var hasRefMask))
        {
            return 0;
        }

        uint referenceMask;
        if (hasRefMask)
        {
            if (!reader.TrySkipBits(2 + 3) ||
                !reader.TryReadBits(3, out var refWordsMinus1) ||
                !reader.TryReadBits(4 * ((int)refWordsMinus1 + 1), out referenceMask))
            {
                return 0;
            }
        }
        else
        {
            if (!reader.TrySkipBits(4))
            {
                return 0;
            }

            referenceMask = fallbackReferenceMask;
        }

        if (!reader.TryReadBool(out var hasGain0))
        {
            return 0;
        }

        if (hasGain0)
        {
            if (!reader.TrySkipBits(6) ||
                !reader.TryReadBool(out var hasGain0Sub) ||
                (hasGain0Sub && !reader.TrySkipBits(6)))
            {
                return 0;
            }
        }

        if (!reader.TryReadBits(3, out var outWordsMinus1) ||
            !reader.TryReadBits(4 * ((int)outWordsMinus1 + 1), out var outputMask))
        {
            return 0;
        }

        var referenceCount = CountSpeakerMaskChannels(referenceMask).TotalChannels;
        var addedCount = CountSpeakerMaskChannels(outputMask & ~referenceMask).TotalChannels;
        if (referenceCount <= 0 || addedCount <= 0 || referenceCount > 32 || addedCount > 32)
        {
            return 0;
        }

        var firstGainPresent = false;
        if (chunkId <= 3)
        {
            if (!reader.TrySkipBits(5 + 6) ||
                !reader.TryReadBool(out firstGainPresent) ||
                !reader.TryReadBool(out var optGain1))
            {
                return 0;
            }

            if (optGain1)
            {
                if (!reader.TrySkipBits(6))
                {
                    return 0;
                }

                if (firstGainPresent)
                {
                    if (!reader.TryReadBool(out var optGain2) || (optGain2 && !reader.TrySkipBits(6)))
                    {
                        return 0;
                    }
                }
            }
        }
        else if (!reader.TrySkipBits(4))
        {
            return 0;
        }

        if (!reader.TryReadBool(out var downmixPresent))
        {
            return 0;
        }

        var coeffsPresent = downmixPresent;
        if (!downmixPresent)
        {
            if (!reader.TryReadBool(out coeffsPresent))
            {
                return 0;
            }
        }

        if (!coeffsPresent)
        {
            return 0;
        }

        var preRowBitPos = reader.BitPosition;
        if (ValidateFoldRows(ref reader, firstGainPresent, referenceCount, addedCount, extraLossyReservedBits: 0))
        {
            return addedCount;
        }

        if (!downmixPresent &&
            reader.TrySeekBit(preRowBitPos) &&
            ValidateFoldRows(ref reader, firstGainPresent, referenceCount, addedCount, extraLossyReservedBits: 1))
        {
            return addedCount;
        }

        return 0;
    }

    private static bool ValidateFoldRows(
        ref DtsBitReader reader,
        bool firstGainPresent,
        int referenceCount,
        int addedCount,
        int extraLossyReservedBits)
    {
        if (extraLossyReservedBits > 0 &&
            (!reader.TryReadBits(extraLossyReservedBits, out var rsv) || rsv != 0))
        {
            return false;
        }

        if (!reader.TrySkipBits(6) ||
            !reader.TryReadBits(firstGainPresent ? 1 : 3, out var commonGainSelector))
        {
            return false;
        }

        if (commonGainSelector > 0 && !reader.TrySkipBits(6 * (1 << ((int)commonGainSelector - 1))))
        {
            return false;
        }

        for (var added = 0; added < addedCount; added++)
        {
            if (!reader.TryReadBits(referenceCount, out var updateMask) || updateMask == 0)
            {
                return false;
            }

            for (var refIdx = 0; refIdx < referenceCount; refIdx++)
            {
                if ((updateMask & (1U << refIdx)) != 0)
                {
                    if (!reader.TryReadBits(6, out var gainCode) || gainCode > 61)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool IsFourChannelXllSetHeader(ReadOnlySpan<byte> buffer, int byteOffset)
    {
        if (byteOffset < 0 || byteOffset + 8 > buffer.Length)
        {
            return false;
        }

        var slice = buffer[byteOffset..];
        var reader = new DtsBitReader(slice);
        if (!reader.TryReadBits(10, out var headerSizeMinus1) ||
            !reader.TryReadBits(4, out var chMinus1) ||
            chMinus1 + 1 != 4 ||
            !reader.TrySkipBits(4) ||
            !reader.TryReadBits(5, out var pcmMinus1) ||
            !reader.TryReadBits(5, out var storageMinus1) ||
            !reader.TryReadBits(4, out var freqIdx) ||
            !reader.TryReadBits(2, out var freqMod) ||
            !reader.TryReadBits(2, out var replSet))
        {
            return false;
        }

        var headerSize = (int)headerSizeMinus1 + 1;
        var pcm = (int)pcmMinus1 + 1;
        var storage = (int)storageMinus1 + 1;

        return headerSize >= 6 &&
               headerSize <= slice.Length &&
               pcm <= storage &&
               storage is 16 or 20 or 24 &&
               freqIdx == 12 &&
               freqMod == 0 &&
               replSet == 0 &&
               TSCodecDTS.VerifyCrc16Ccitt(slice[..headerSize]);
    }

    private static bool TryFindAlternateCrcPrefixEnd(ReadOnlySpan<byte> payload, out int prefixEnd)
    {
        prefixEnd = -1;
        var tail = AlternateOuterTail;
        const int suffixLength = 6;
        if (payload.Length < 4 + suffixLength)
        {
            return false;
        }

        for (var candidate = 4; candidate + suffixLength <= payload.Length; candidate++)
        {
            if (payload[candidate] is not (0x01 or 0x03) ||
                !payload.Slice(candidate + 1, 5).SequenceEqual(tail) ||
                !TSCodecDTS.VerifyCrc16Ccitt(payload[..candidate]))
            {
                continue;
            }

            if (prefixEnd != -1)
            {
                return false;
            }

            prefixEnd = candidate;
        }

        return prefixEnd != -1;
    }

    private static bool HasAlternateFourChannelSet(ReadOnlySpan<byte> payload, uint syncWord, int prefixEnd)
    {
        if (prefixEnd < 0 || prefixEnd >= payload.Length || payload[prefixEnd] != 0x03)
        {
            return false;
        }

        var controlStart = prefixEnd + 6;
        if (controlStart >= payload.Length)
        {
            return false;
        }

        var tag = payload[controlStart];
        var controlSize = tag == 0xB2 ? 7 : tag is >= 0xC2 and <= 0xC6 ? 8 : 0;
        if (controlSize == 0 || controlStart + controlSize > payload.Length)
        {
            return false;
        }

        var control = payload.Slice(controlStart, controlSize);
        var lastGeometryBit = syncWord == SyncWordDtsX3 ? 31 : syncWord == SyncWordDtsX4 ? 26 : 25;
        var commonBit = -1;

        for (var bit = 18; bit <= lastGeometryBit; bit++)
        {
            if (!IsAlternateGeometryAt(control, bit))
            {
                continue;
            }

            if (commonBit != -1)
            {
                return false;
            }

            commonBit = bit;
        }

        if (commonBit < 14 || !TryReadBitsAt(control, 9, commonBit - 14, out var encodedSpan))
        {
            return false;
        }

        var nominal = (int)encodedSpan * 2 + controlStart + 12;
        var found = false;
        for (var adj = 0; adj < 2; adj++)
        {
            if (adj > 0 && nominal == 0)
            {
                continue;
            }

            var candidate = nominal - adj;
            if (!IsFourChannelXllSetHeader(payload, candidate))
            {
                continue;
            }

            if (found)
            {
                return false;
            }

            found = true;
        }

        return found;
    }

    private static bool IsAlternateGeometryAt(ReadOnlySpan<byte> control, int bitOffset)
    {
        if (!TryReadBitsAt(control, bitOffset, 4, out var segLog2) ||
            !TryReadBitsAt(control, bitOffset + 4, 4, out var segSampleLog2) ||
            !TryReadBitsAt(control, bitOffset + 8, 5, out var navSizeMinus1) ||
            segLog2 > 3 ||
            segSampleLog2 > 9)
        {
            return false;
        }

        var segments = 1U << (int)segLog2;
        var segmentSamples = 1U << (int)segSampleLog2;
        var navSize = navSizeMinus1 + 1;
        return segments <= 8 && segments * segmentSamples == 512 && navSize is >= 4 and <= 20;
    }

    private static bool TryReadBitsAt(ReadOnlySpan<byte> data, int bitOffset, int bitCount, out uint value)
    {
        value = 0;
        if (bitOffset < 0 || bitCount < 0)
        {
            return false;
        }

        var reader = new DtsBitReader(data);
        return reader.TrySeekBit(bitOffset) && reader.TryReadBits(bitCount, out value);
    }
}
