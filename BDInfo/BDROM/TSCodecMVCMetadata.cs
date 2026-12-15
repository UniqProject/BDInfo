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

using System.Globalization;
using System.Numerics;

namespace BDInfoLib.BDROM;

public static partial class TSCodecMVC
{
    // ITU-T H.264 G.7.3.1.1 / H.7.3.1.1: 3-byte nal_unit_header_mvc_extension() following 1-byte NAL header
    internal readonly record struct MvcNalHeaderExtension(
        bool NonIdrFlag,
        byte PriorityId,
        ushort ViewId,
        byte TemporalId,
        bool AnchorPicFlag,
        bool InterViewFlag)
    {
        internal static bool TryParse(ReadOnlySpan<byte> nalSpan, out MvcNalHeaderExtension header)
        {
            header = default;
            if (nalSpan.Length < 4)
                return false;

            // svc_extension_flag (bit 7 of byte 1) must be 0 for MVC (Annex H); 1 indicates SVC (Annex G).
            if ((nalSpan[1] & 0x80) != 0)
                return false;

            var nonIdrFlag = (nalSpan[1] & 0x40) != 0;
            var priorityId = (byte)(nalSpan[1] & 0x3F);
            var viewId = (ushort)((nalSpan[2] << 2) | (nalSpan[3] >> 6));
            var temporalId = (byte)((nalSpan[3] >> 3) & 0x07);
            var anchorPicFlag = (nalSpan[3] & 0x04) != 0;
            var interViewFlag = (nalSpan[3] & 0x02) != 0;

            header = new MvcNalHeaderExtension(
                NonIdrFlag: nonIdrFlag,
                PriorityId: priorityId,
                ViewId: viewId,
                TemporalId: temporalId,
                AnchorPicFlag: anchorPicFlag,
                InterViewFlag: interViewFlag);
            return true;
        }
    }

    internal sealed record MvcVuiOperationPoint(
        byte TemporalId,
        IReadOnlyList<ushort> TargetViewIds,
        bool TimingInfoPresentFlag,
        uint NumUnitsInTick,
        uint TimeScale,
        bool FixedFrameRateFlag,
        TSCodecAVC.HrdParameters? NalHrd,
        TSCodecAVC.HrdParameters? VclHrd,
        bool LowDelayHrdFlag,
        bool PicStructPresentFlag)
    {
        internal bool CpbDpbDelaysPresentFlag => NalHrd is not null || VclHrd is not null;

        public bool Equals(MvcVuiOperationPoint? other)
        {
            if (ReferenceEquals(this, other))
                return true;
            if (other is null)
                return false;

            return TemporalId == other.TemporalId &&
                   TimingInfoPresentFlag == other.TimingInfoPresentFlag &&
                   NumUnitsInTick == other.NumUnitsInTick &&
                   TimeScale == other.TimeScale &&
                   FixedFrameRateFlag == other.FixedFrameRateFlag &&
                   LowDelayHrdFlag == other.LowDelayHrdFlag &&
                   PicStructPresentFlag == other.PicStructPresentFlag &&
                   HrdEquals(NalHrd, other.NalHrd) &&
                   HrdEquals(VclHrd, other.VclHrd) &&
                   ListEquals(TargetViewIds, other.TargetViewIds);
        }

        public override int GetHashCode() =>
            HashCode.Combine(
                TemporalId,
                TimingInfoPresentFlag,
                NumUnitsInTick,
                TimeScale,
                FixedFrameRateFlag,
                LowDelayHrdFlag,
                PicStructPresentFlag,
                TargetViewIds.Count);
    }

    internal sealed record SubsetSeqParameterSet(
        TSCodecAVC.SeqParameterSet BaseSps,
        IReadOnlyList<ushort> ViewIds,
        IReadOnlyList<byte> SignalledLevels,
        IReadOnlyList<MvcVuiOperationPoint> MvcVuiOperationPoints)
    {
        public bool Equals(SubsetSeqParameterSet? other)
        {
            if (ReferenceEquals(this, other))
                return true;
            if (other is null)
                return false;

            return BaseSps == other.BaseSps &&
                   ListEquals(ViewIds, other.ViewIds) &&
                   ListEquals(SignalledLevels, other.SignalledLevels) &&
                   ListEquals(MvcVuiOperationPoints, other.MvcVuiOperationPoints);
        }

        public override int GetHashCode() =>
            HashCode.Combine(BaseSps, ViewIds.Count, SignalledLevels.Count, MvcVuiOperationPoints.Count);
    }

    internal sealed record OfmdBlock(
        ulong Pts90KHz,
        ulong? EnclosingPesPts90KHz,
        TSFrameRate FrameRate,
        byte SequenceCount,
        byte FramesInGop,
        byte[] RawMatrix);

    private static bool HrdEquals(TSCodecAVC.HrdParameters? a, TSCodecAVC.HrdParameters? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;

        return a.InitialCpbRemovalDelayLengthMinus1 == b.InitialCpbRemovalDelayLengthMinus1 &&
               a.CpbRemovalDelayLengthMinus1 == b.CpbRemovalDelayLengthMinus1 &&
               a.DpbOutputDelayLengthMinus1 == b.DpbOutputDelayLengthMinus1 &&
               a.TimeOffsetLength == b.TimeOffsetLength &&
               ListEquals(a.SchedSel, b.SchedSel);
    }

    private static bool ListEquals<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;

        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < a.Count; i++)
        {
            if (!comparer.Equals(a[i], b[i]))
                return false;
        }

        return true;
    }

    internal sealed class ExtendedDataSet
    {
        private TSCodecAVC.AppliedFormatSignature? _lastConfirmedFormat;
        private readonly sbyte[] _planeMinOffsets = new sbyte[MaxOfmdSequences];
        private readonly sbyte[] _planeMaxOffsets = new sbyte[MaxOfmdSequences];
        private readonly HashSet<string> _syncedSourceFiles = new(StringComparer.OrdinalIgnoreCase);

        private int _cachedFormattedTotalPlanes = -1;
        private int _cachedFormattedDefinedPlanes = -1;
        private bool _cachedFormattedFullScanMode;

        public ExtendedDataSet()
        {
            Array.Fill(_planeMinOffsets, sbyte.MaxValue);
            Array.Fill(_planeMaxOffsets, sbyte.MinValue);
        }

        internal SubsetSeqParameterSet?[] SubsetSeqParameterSets { get; } = new SubsetSeqParameterSet?[TSCodecAVC.MaxSpsCount];
        internal TSCodecAVC.SeqParameterSet?[] BaseSeqParameterSets { get; } = new TSCodecAVC.SeqParameterSet?[TSCodecAVC.MaxSpsCount];
        internal TSCodecAVC.SeqParameterSet?[] SubsetBaseSpsTable { get; } = new TSCodecAVC.SeqParameterSet?[TSCodecAVC.MaxSpsCount];
        internal TSCodecAVC.PicParameterSet?[] PicParameterSets { get; } = new TSCodecAVC.PicParameterSet?[TSCodecAVC.MaxPpsCount];

        internal int ActiveSpsId { get; set; } = -1;
        internal bool ActiveSpsIsSubset { get; set; }
        internal int ActivePpsId { get; set; } = -1;
        internal int LastParsedPpsId { get; set; } = -1;
        internal int LastBufferingPeriodSpsId { get; set; } = -1;

        internal byte PicStruct { get; set; } = TSCodecAVC.UnknownPicStruct;
        internal bool FieldPicturesSeen { get; set; }
        internal bool HasOpenGopRecoveryPoints { get; set; }
        internal bool HasPrefixNalUnits { get; set; }

        internal int ViewCount { get; set; }
        internal IReadOnlyList<ushort> ViewIds { get; set; } = [];
        internal int ActiveViewId { get; set; } = -1;
        internal bool AnchorFramesSeen { get; set; }
        internal bool InterViewFramesSeen { get; set; }
        internal bool IdrViewComponentsSeen { get; set; }
        internal bool HasMvcScalableNestingSei { get; set; }
        internal int ViewScalabilityOperationPointCount { get; set; }

        internal bool HasOffsetMetadata { get; set; }
        internal int OffsetMetadataBlockCount { get; set; }
        internal int OffsetSequenceCount { get; set; }
        internal int ContainerOffsetSequenceCount { get; set; }
        internal TSFrameRate OfmdFrameRate { get; set; } = TSFrameRate.Unknown;
        internal ulong? OffsetMetadataFirstPts { get; set; }
        internal ulong DefinedOffsetPlanesMask { get; set; }
        internal ulong NonZeroOffsetPlanesMask { get; set; }
        internal bool HasFullScanOffsetStats { get; set; }
        internal ulong? CurrentPesPts90KHz { get; set; }
        internal List<OfmdBlock> OfmdBlocks { get; } = [];
        internal List<ulong> ObservedPesPts90KHz { get; } = [];

        internal bool IsX264 { get; set; }
        internal string EncoderInfo { get; set; } = string.Empty;

        internal int PesPacketsScanned { get; set; }
        internal int FormatChangeCount { get; private set; }
        internal bool MetadataDirty { get; set; }

        public List<string> ExtendedFormatInfo { get; } = [];

        internal int EffectiveOffsetSequenceCount =>
            OffsetSequenceCount > 0 ? OffsetSequenceCount : ContainerOffsetSequenceCount;

        internal int DefinedOffsetPlaneCount => BitOperations.PopCount(DefinedOffsetPlanesMask);

        internal int NonZeroOffsetPlaneCount => BitOperations.PopCount(NonZeroOffsetPlanesMask);

        internal bool HasConfirmedActiveSps =>
            (uint)ActiveSpsId < TSCodecAVC.MaxSpsCount &&
            (SubsetSeqParameterSets[ActiveSpsId] is not null || BaseSeqParameterSets[ActiveSpsId] is not null);

        internal ExtendedDataSet Clone()
        {
            var copy = new ExtendedDataSet
            {
                _lastConfirmedFormat = _lastConfirmedFormat,
                ActiveSpsId = ActiveSpsId,
                ActiveSpsIsSubset = ActiveSpsIsSubset,
                ActivePpsId = ActivePpsId,
                LastParsedPpsId = LastParsedPpsId,
                LastBufferingPeriodSpsId = LastBufferingPeriodSpsId,
                PicStruct = PicStruct,
                FieldPicturesSeen = FieldPicturesSeen,
                HasOpenGopRecoveryPoints = HasOpenGopRecoveryPoints,
                HasPrefixNalUnits = HasPrefixNalUnits,
                ViewCount = ViewCount,
                ViewIds = ViewIds,
                ActiveViewId = ActiveViewId,
                AnchorFramesSeen = AnchorFramesSeen,
                InterViewFramesSeen = InterViewFramesSeen,
                IdrViewComponentsSeen = IdrViewComponentsSeen,
                HasMvcScalableNestingSei = HasMvcScalableNestingSei,
                ViewScalabilityOperationPointCount = ViewScalabilityOperationPointCount,
                HasOffsetMetadata = HasOffsetMetadata,
                OffsetMetadataBlockCount = OffsetMetadataBlockCount,
                OffsetSequenceCount = OffsetSequenceCount,
                ContainerOffsetSequenceCount = ContainerOffsetSequenceCount,
                OfmdFrameRate = OfmdFrameRate,
                OffsetMetadataFirstPts = OffsetMetadataFirstPts,
                DefinedOffsetPlanesMask = DefinedOffsetPlanesMask,
                NonZeroOffsetPlanesMask = NonZeroOffsetPlanesMask,
                HasFullScanOffsetStats = HasFullScanOffsetStats,
                IsX264 = IsX264,
                EncoderInfo = EncoderInfo,
                PesPacketsScanned = PesPacketsScanned,
                FormatChangeCount = FormatChangeCount,
                MetadataDirty = MetadataDirty
            };

            Array.Copy(SubsetSeqParameterSets, copy.SubsetSeqParameterSets, SubsetSeqParameterSets.Length);
            Array.Copy(BaseSeqParameterSets, copy.BaseSeqParameterSets, BaseSeqParameterSets.Length);
            Array.Copy(SubsetBaseSpsTable, copy.SubsetBaseSpsTable, SubsetBaseSpsTable.Length);
            Array.Copy(PicParameterSets, copy.PicParameterSets, PicParameterSets.Length);
            Array.Copy(_planeMinOffsets, copy._planeMinOffsets, MaxOfmdSequences);
            Array.Copy(_planeMaxOffsets, copy._planeMaxOffsets, MaxOfmdSequences);
            copy.OfmdBlocks.AddRange(OfmdBlocks);
            copy.ObservedPesPts90KHz.AddRange(ObservedPesPts90KHz);
            copy.RefreshExtendedFormatInfo();
            return copy;
        }

        internal void RecordObservedPesPts(ulong pts90KHz) =>
            ObservedPesPts90KHz.Add(pts90KHz);

        internal void ResetOffsetMetadataStats()
        {
            HasOffsetMetadata = false;
            OffsetMetadataBlockCount = 0;
            OffsetSequenceCount = 0;
            OfmdFrameRate = TSFrameRate.Unknown;
            OffsetMetadataFirstPts = null;
            DefinedOffsetPlanesMask = 0;
            NonZeroOffsetPlanesMask = 0;
            HasFullScanOffsetStats = false;
            _syncedSourceFiles.Clear();
            Array.Fill(_planeMinOffsets, sbyte.MaxValue);
            Array.Fill(_planeMaxOffsets, sbyte.MinValue);
            RefreshExtendedFormatInfo();
        }

        internal void PrepareForSourceFileSync(string? sourceFileName)
        {
            if (string.IsNullOrEmpty(sourceFileName))
                return;

            if (!_syncedSourceFiles.Add(sourceFileName) && _syncedSourceFiles.Count == 1)
            {
                ResetOffsetMetadataStats();
                _syncedSourceFiles.Add(sourceFileName);
            }
        }

        internal void RecordPlaneOffsetSample(int planeId, sbyte signedOffset)
        {
            if ((uint)planeId >= MaxOfmdSequences)
                return;

            DefinedOffsetPlanesMask |= 1UL << planeId;
            if (signedOffset != 0)
                NonZeroOffsetPlanesMask |= 1UL << planeId;

            if (signedOffset < _planeMinOffsets[planeId])
                _planeMinOffsets[planeId] = signedOffset;
            if (signedOffset > _planeMaxOffsets[planeId])
                _planeMaxOffsets[planeId] = signedOffset;
        }

        public bool TryGetPlaneDepthRange(int planeId, out sbyte minOffset, out sbyte maxOffset)
        {
            if ((uint)planeId < MaxOfmdSequences &&
                (DefinedOffsetPlanesMask & (1UL << planeId)) != 0 &&
                _planeMinOffsets[planeId] <= _planeMaxOffsets[planeId])
            {
                minOffset = _planeMinOffsets[planeId];
                maxOffset = _planeMaxOffsets[planeId];
                return true;
            }

            minOffset = 0;
            maxOffset = 0;
            return false;
        }

        internal void AbsorbOffsetMetadataFrom(ExtendedDataSet other)
        {
            var dirty = false;
            if (other.ContainerOffsetSequenceCount > ContainerOffsetSequenceCount)
            {
                ContainerOffsetSequenceCount = other.ContainerOffsetSequenceCount;
                dirty = true;
            }

            if (!other.HasOffsetMetadata)
            {
                if (dirty)
                    MetadataDirty = true;
                return;
            }

            if (!HasOffsetMetadata)
            {
                HasOffsetMetadata = true;
                dirty = true;
            }

            if (other.OffsetSequenceCount > OffsetSequenceCount)
            {
                OffsetSequenceCount = other.OffsetSequenceCount;
                dirty = true;
            }

            if (other.OffsetMetadataBlockCount > OffsetMetadataBlockCount)
                OffsetMetadataBlockCount = other.OffsetMetadataBlockCount;

            if (OfmdFrameRate == TSFrameRate.Unknown && other.OfmdFrameRate != TSFrameRate.Unknown)
            {
                OfmdFrameRate = other.OfmdFrameRate;
                dirty = true;
            }

            OffsetMetadataFirstPts ??= other.OffsetMetadataFirstPts;

            var mergedDefinedMask = DefinedOffsetPlanesMask | other.DefinedOffsetPlanesMask;
            if (mergedDefinedMask != DefinedOffsetPlanesMask)
            {
                DefinedOffsetPlanesMask = mergedDefinedMask;
                if (HasFullScanOffsetStats || other.HasFullScanOffsetStats)
                    dirty = true;
            }

            NonZeroOffsetPlanesMask |= other.NonZeroOffsetPlanesMask;
            if (!HasFullScanOffsetStats && other.HasFullScanOffsetStats)
            {
                HasFullScanOffsetStats = true;
                dirty = true;
            }

            var remainingMask = other.DefinedOffsetPlanesMask;
            while (remainingMask != 0)
            {
                var i = BitOperations.TrailingZeroCount(remainingMask);
                remainingMask &= remainingMask - 1;

                if (other._planeMinOffsets[i] < _planeMinOffsets[i])
                    _planeMinOffsets[i] = other._planeMinOffsets[i];
                if (other._planeMaxOffsets[i] > _planeMaxOffsets[i])
                    _planeMaxOffsets[i] = other._planeMaxOffsets[i];
            }

            if (dirty)
                MetadataDirty = true;
        }

        internal void AbsorbFilteredOffsetMetadataFrom(
            ExtendedDataSet other,
            TSVideoStream sourceStream,
            IReadOnlyList<TSStreamClip>? selectedClips)
        {
            if (selectedClips is null)
            {
                AbsorbOffsetMetadataFrom(other);
                return;
            }

            if (selectedClips.Count == 0)
            {
                return;
            }

            var hasBoundedClips = false;
            foreach (var clip in selectedClips)
            {
                if (clip is { HasTimeRange: true })
                {
                    hasBoundedClips = true;
                    break;
                }
            }

            if (!hasBoundedClips || (other.HasOffsetMetadata && other.OfmdBlocks.Count == 0))
            {
                AbsorbOffsetMetadataFrom(other);
                return;
            }

            var dirty = false;
            if (other.ContainerOffsetSequenceCount > ContainerOffsetSequenceCount)
            {
                ContainerOffsetSequenceCount = other.ContainerOffsetSequenceCount;
                dirty = true;
            }

            if (!HasFullScanOffsetStats && other.HasFullScanOffsetStats)
            {
                HasFullScanOffsetStats = true;
                dirty = true;
            }

            if (other.OfmdBlocks.Count == 0)
            {
                if (dirty)
                    MetadataDirty = true;
                return;
            }

            var sortedObservedPts = BuildSortedUniquePts(other.ObservedPesPts90KHz);
            Span<bool> frameSelected = stackalloc bool[256];

            for (var blockIdx = 0; blockIdx < other.OfmdBlocks.Count; blockIdx++)
            {
                var block = other.OfmdBlocks[blockIdx];
                if (block.FramesInGop == 0 || block.SequenceCount == 0)
                    continue;

                var (tickNum, tickDen) = ResolveOfmdFrameDurationTicks90KHz(block.FrameRate, sourceStream);
                var isClockSynchronized = block.EnclosingPesPts90KHz is not { } enclosingPts ||
                                          Math.Abs((long)block.Pts90KHz - (long)enclosingPts) <= 5 * 90_000L;
                var baseTicks = isClockSynchronized
                    ? (long)block.Pts90KHz
                    : (long)block.EnclosingPesPts90KHz!.Value;

                var observedStartIdx = -1;
                var observedAvailable = 0;
                if (isClockSynchronized && sortedObservedPts.Length > 0)
                {
                    var searchIdx = Array.BinarySearch(sortedObservedPts, block.Pts90KHz);
                    observedStartIdx = searchIdx >= 0 ? searchIdx : ~searchIdx;
                    var nextBlockStartPts = blockIdx + 1 < other.OfmdBlocks.Count
                        ? other.OfmdBlocks[blockIdx + 1].Pts90KHz
                        : ulong.MaxValue;

                    var maxCheck = Math.Min(sortedObservedPts.Length, observedStartIdx + block.FramesInGop);
                    for (var idx = observedStartIdx; idx < maxCheck; idx++)
                    {
                        if (sortedObservedPts[idx] >= nextBlockStartPts && nextBlockStartPts > block.Pts90KHz)
                            break;
                        observedAvailable++;
                    }
                }

                var useObservedPts = observedAvailable >= block.FramesInGop ||
                                     (observedAvailable > 1 && block.FramesInGop > 1);

                var anyFrameSelected = false;
                for (var f = 0; f < block.FramesInGop; f++)
                {
                    var frameTicks = useObservedPts && f < observedAvailable
                        ? (long)sortedObservedPts[observedStartIdx + f]
                        : baseTicks + (long)((ulong)f * tickNum / tickDen);

                    var included = false;
                    foreach (var clip in selectedClips)
                    {
                        if (clip is { HasTimeRange: true } && clip.ContainsPtsTicks90KHz(frameTicks))
                        {
                            included = true;
                            break;
                        }
                    }

                    frameSelected[f] = included;
                    if (included)
                        anyFrameSelected = true;
                }

                if (!anyFrameSelected)
                    continue;

                if (!HasOffsetMetadata)
                {
                    HasOffsetMetadata = true;
                    dirty = true;
                }

                OffsetMetadataBlockCount++;
                if (block.SequenceCount > OffsetSequenceCount)
                {
                    OffsetSequenceCount = block.SequenceCount;
                    dirty = true;
                }

                if (OfmdFrameRate == TSFrameRate.Unknown && block.FrameRate != TSFrameRate.Unknown)
                {
                    OfmdFrameRate = block.FrameRate;
                    dirty = true;
                }

                OffsetMetadataFirstPts ??= block.Pts90KHz;
                var prevDefinedMask = DefinedOffsetPlanesMask;

                for (var planeId = 0; planeId < block.SequenceCount; planeId++)
                {
                    var rowOffset = planeId * block.FramesInGop;
                    for (var f = 0; f < block.FramesInGop; f++)
                    {
                        if (!frameSelected[f])
                            continue;

                        var raw = block.RawMatrix[rowOffset + f];
                        if (raw == OfmdUndefinedDepthByte)
                            continue;

                        var magnitude = raw & 0x7F;
                        var signedOffset = (raw & 0x80) != 0
                            ? (sbyte)(-magnitude)
                            : (sbyte)magnitude;
                        RecordPlaneOffsetSample(planeId, signedOffset);
                    }
                }

                if (DefinedOffsetPlanesMask != prevDefinedMask && HasFullScanOffsetStats)
                    dirty = true;
            }

            if (other.OffsetSequenceCount > OffsetSequenceCount)
            {
                OffsetSequenceCount = other.OffsetSequenceCount;
                dirty = true;
            }

            if (dirty)
                MetadataDirty = true;
        }

        private static ulong[] BuildSortedUniquePts(List<ulong> observedPts)
        {
            if (observedPts.Count == 0)
                return [];

            var sorted = observedPts.ToArray();
            Array.Sort(sorted);
            var uniqueCount = 1;
            for (var i = 1; i < sorted.Length; i++)
            {
                if (sorted[i] != sorted[uniqueCount - 1])
                    sorted[uniqueCount++] = sorted[i];
            }

            return uniqueCount == sorted.Length ? sorted : sorted[..uniqueCount];
        }

        private static (ulong TickNumerator, ulong TickDenominator) ResolveOfmdFrameDurationTicks90KHz(
            TSFrameRate ofmdFrameRate,
            TSVideoStream sourceStream)
        {
            var (tickNum, tickDen) = ResolveFrameDurationTicks90KHz(ofmdFrameRate);
            if (tickNum > 0 && tickDen > 0)
                return (tickNum, tickDen);

            if (sourceStream is { FrameRateEnumerator: > 0, FrameRateDenominator: > 0 })
            {
                return (90000UL * (ulong)sourceStream.FrameRateDenominator, (ulong)sourceStream.FrameRateEnumerator);
            }

            return (0UL, 1UL);
        }

        internal void RefreshExtendedFormatInfo()
        {
            var totalPlanes = EffectiveOffsetSequenceCount;
            var fullScanActiveMode = HasFullScanOffsetStats && HasOffsetMetadata;
            var definedPlanes = fullScanActiveMode ? DefinedOffsetPlaneCount : 0;

            if (_cachedFormattedTotalPlanes == totalPlanes &&
                _cachedFormattedDefinedPlanes == definedPlanes &&
                _cachedFormattedFullScanMode == fullScanActiveMode)
            {
                return;
            }

            _cachedFormattedTotalPlanes = totalPlanes;
            _cachedFormattedDefinedPlanes = definedPlanes;
            _cachedFormattedFullScanMode = fullScanActiveMode;

            ExtendedFormatInfo.Clear();
            if (totalPlanes <= 0)
                return;

            ExtendedFormatInfo.Add(fullScanActiveMode
                ? string.Create(CultureInfo.InvariantCulture, $"3D-Planes: {totalPlanes} ({definedPlanes} active)")
                : string.Create(CultureInfo.InvariantCulture, $"3D-Planes: {totalPlanes}"));
        }

        internal void RecordConfirmedFormat(TSCodecAVC.AppliedFormatSignature format)
        {
            if (_lastConfirmedFormat is { } previous)
            {
                if (previous != format)
                {
                    FormatChangeCount++;
                    _lastConfirmedFormat = format;
                }
            }
            else
            {
                _lastConfirmedFormat = format;
            }
        }

        internal void AbsorbFormatHistory(ExtendedDataSet other)
        {
            if (other.FormatChangeCount > FormatChangeCount)
                FormatChangeCount = other.FormatChangeCount;
        }

        internal (TSCodecAVC.SeqParameterSet? Sps, SubsetSeqParameterSet? SubsetSps) GetActiveSpsPair()
        {
            if ((uint)ActiveSpsId < TSCodecAVC.MaxSpsCount)
            {
                if (ActiveSpsIsSubset && SubsetSeqParameterSets[ActiveSpsId] is { } activeSubset)
                    return (activeSubset.BaseSps, activeSubset);
                if (!ActiveSpsIsSubset && BaseSeqParameterSets[ActiveSpsId] is { } activeBase)
                    return (activeBase, SubsetSeqParameterSets[ActiveSpsId]);
                if (SubsetSeqParameterSets[ActiveSpsId] is { } fallbackSubset)
                    return (fallbackSubset.BaseSps, fallbackSubset);
                if (BaseSeqParameterSets[ActiveSpsId] is { } fallbackBase)
                    return (fallbackBase, null);
            }

            if ((uint)LastBufferingPeriodSpsId < TSCodecAVC.MaxSpsCount)
            {
                if (SubsetSeqParameterSets[LastBufferingPeriodSpsId] is { } bpSubset)
                    return (bpSubset.BaseSps, bpSubset);
                if (BaseSeqParameterSets[LastBufferingPeriodSpsId] is { } bpBase)
                    return (bpBase, null);
            }

            if ((uint)LastParsedPpsId < TSCodecAVC.MaxPpsCount &&
                PicParameterSets[LastParsedPpsId] is { } pps)
            {
                if (SubsetSeqParameterSets[pps.SpsId] is { } ppsSubset)
                    return (ppsSubset.BaseSps, ppsSubset);
                if (BaseSeqParameterSets[pps.SpsId] is { } ppsBase)
                    return (ppsBase, null);
            }

            foreach (var subset in SubsetSeqParameterSets)
            {
                if (subset is not null)
                    return (subset.BaseSps, subset);
            }

            foreach (var sps in BaseSeqParameterSets)
            {
                if (sps is not null)
                    return (sps, null);
            }

            return (null, null);
        }
    }

    internal static void SyncToPlaylistStream(
        TSVideoStream? source,
        TSVideoStream? target,
        IReadOnlyList<TSStreamClip>? selectedClips = null,
        string? sourceFileName = null)
    {
        if (source is not { StreamType: TSStreamType.MVC_VIDEO } ||
            target is not { StreamType: TSStreamType.MVC_VIDEO } ||
            ReferenceEquals(source, target) ||
            selectedClips is { Count: 0 })
        {
            return;
        }

        if (source.ExtendedData is not ExtendedDataSet srcCtx)
            return;

        // Always maintain an independent ExtendedDataSet per playlist/angle stream so mutable parser state
        // from shared clips never leaks across playlists.
        if (target.ExtendedData is not ExtendedDataSet dstCtx || ReferenceEquals(srcCtx, dstCtx))
        {
            dstCtx = new ExtendedDataSet();
            target.ExtendedData = dstCtx;
        }

        dstCtx.PrepareForSourceFileSync(sourceFileName);

        var (srcActiveSps, srcActiveSubset) = srcCtx.GetActiveSpsPair();
        if (srcActiveSps is null)
        {
            dstCtx.AbsorbFilteredOffsetMetadataFrom(srcCtx, source, selectedClips);
            dstCtx.RefreshExtendedFormatInfo();
            return;
        }

        TSH26XCommon.SyncBitstreamVideoFields(source, target);

        var changed = false;
        var (existingDstSps, existingDstSubset) = dstCtx.GetActiveSpsPair();
        if (existingDstSps is null ||
            (srcCtx.HasConfirmedActiveSps &&
             (!dstCtx.HasConfirmedActiveSps || existingDstSps != srcActiveSps || existingDstSubset != srcActiveSubset)))
        {
            if (srcActiveSubset is not null)
            {
                dstCtx.SubsetSeqParameterSets[srcActiveSps.SpsId] = srcActiveSubset;
                dstCtx.SubsetBaseSpsTable[srcActiveSps.SpsId] = srcActiveSps;
                dstCtx.ActiveSpsIsSubset = true;
            }
            else
            {
                dstCtx.BaseSeqParameterSets[srcActiveSps.SpsId] = srcActiveSps;
                dstCtx.ActiveSpsIsSubset = false;
            }

            if (srcCtx.HasConfirmedActiveSps)
                dstCtx.ActiveSpsId = srcActiveSps.SpsId;
            changed = true;
        }

        dstCtx.AbsorbFilteredOffsetMetadataFrom(srcCtx, source, selectedClips);

        if (srcCtx.ViewCount > dstCtx.ViewCount)
        {
            dstCtx.ViewCount = srcCtx.ViewCount;
            dstCtx.ViewIds = srcCtx.ViewIds;
            changed = true;
        }

        if (dstCtx.ActiveViewId < 0 && srcCtx.ActiveViewId >= 0)
        {
            dstCtx.ActiveViewId = srcCtx.ActiveViewId;
            changed = true;
        }

        if (!dstCtx.AnchorFramesSeen && srcCtx.AnchorFramesSeen)
        {
            dstCtx.AnchorFramesSeen = true;
            changed = true;
        }

        if (!dstCtx.InterViewFramesSeen && srcCtx.InterViewFramesSeen)
        {
            dstCtx.InterViewFramesSeen = true;
            changed = true;
        }

        if (!dstCtx.IdrViewComponentsSeen && srcCtx.IdrViewComponentsSeen)
        {
            dstCtx.IdrViewComponentsSeen = true;
            changed = true;
        }

        if (!dstCtx.HasMvcScalableNestingSei && srcCtx.HasMvcScalableNestingSei)
        {
            dstCtx.HasMvcScalableNestingSei = true;
            changed = true;
        }

        if (srcCtx.ViewScalabilityOperationPointCount > dstCtx.ViewScalabilityOperationPointCount)
        {
            dstCtx.ViewScalabilityOperationPointCount = srcCtx.ViewScalabilityOperationPointCount;
            changed = true;
        }

        if (dstCtx.PicStruct == TSCodecAVC.UnknownPicStruct && srcCtx.PicStruct != TSCodecAVC.UnknownPicStruct)
        {
            dstCtx.PicStruct = srcCtx.PicStruct;
            changed = true;
        }

        if (!dstCtx.FieldPicturesSeen && srcCtx.FieldPicturesSeen)
        {
            dstCtx.FieldPicturesSeen = true;
            changed = true;
        }

        if (!dstCtx.HasOpenGopRecoveryPoints && srcCtx.HasOpenGopRecoveryPoints)
        {
            dstCtx.HasOpenGopRecoveryPoints = true;
            changed = true;
        }

        if (!dstCtx.HasPrefixNalUnits && srcCtx.HasPrefixNalUnits)
        {
            dstCtx.HasPrefixNalUnits = true;
            changed = true;
        }

        if (!dstCtx.IsX264 && srcCtx.IsX264)
        {
            dstCtx.IsX264 = true;
            if (string.IsNullOrEmpty(dstCtx.EncoderInfo) && !string.IsNullOrEmpty(srcCtx.EncoderInfo))
                dstCtx.EncoderInfo = srcCtx.EncoderInfo;
            changed = true;
        }

        var (dstSps, dstSubset) = dstCtx.GetActiveSpsPair();
        if ((changed || dstCtx.MetadataDirty) && dstSps is not null)
        {
            ApplyStreamMetadata(target, dstCtx, dstSps, dstSubset);
            dstCtx.MetadataDirty = false;
        }
        else
        {
            dstCtx.RefreshExtendedFormatInfo();
        }

        dstCtx.AbsorbFormatHistory(srcCtx);
    }
}
