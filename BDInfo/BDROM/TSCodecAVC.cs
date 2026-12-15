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
using System.Text;

namespace BDInfoLib.BDROM;

public static class TSCodecAVC
{
    internal const int MaxSpsCount = 32;
    internal const int MaxPpsCount = 256;
    private const int MaxCpbCountMinus1 = 31;
    private const int MaxRefFramesInPocCycle = 255;
    private const int MaxSliceGroupsMinus1 = 7;

    internal const int FastScanChunkBytes = 4096;
    internal const int SliceHeaderMaxBytes = 64;
    internal const int MaxInitPesPackets = 64;
    internal const int MaxLeaderMetadataFrames = 300;
    internal const int MaxEncoderInfoLength = 2048;

    private const byte UnspecifiedColourValue = 2;
    internal const byte UnknownPicStruct = 0xFF;

    // x264 user_data_unregistered UUID: dc45e9bd-e6d9-48b7-962c-d820d923eeef
    internal static ReadOnlySpan<byte> X264SeiUuid =>
    [
        0xDC, 0x45, 0xE9, 0xBD, 0xE6, 0xD9, 0x48, 0xB7,
        0x96, 0x2C, 0xD8, 0x20, 0xD9, 0x23, 0xEE, 0xEF
    ];

    private enum AvcNalUnitType : byte
    {
        CODED_SLICE_NON_IDR = 1,
        CODED_SLICE_DATA_PARTITION_A = 2,
        CODED_SLICE_IDR = 5,
        SEI = 6,
        SEQ_PARAMETER_SET = 7,
        PIC_PARAMETER_SET = 8,
        ACCESS_UNIT_DELIMITER = 9,
        PREFIX_NAL_UNIT = 14
    }

    private enum AvcSeiPayloadType : uint
    {
        BUFFERING_PERIOD = 0,
        PIC_TIMING = 1,
        USER_DATA_UNREGISTERED = 5,
        RECOVERY_POINT = 6,
        FRAME_PACKING_ARRANGEMENT = 45
    }

    internal readonly record struct ConstraintFlags(
        bool Set0,
        bool Set1,
        bool Set2,
        bool Set3,
        bool Set4,
        bool Set5)
    {
        internal static ConstraintFlags FromByte(byte value) => new(
            Set0: (value & 0x80) != 0,
            Set1: (value & 0x40) != 0,
            Set2: (value & 0x20) != 0,
            Set3: (value & 0x10) != 0,
            Set4: (value & 0x08) != 0,
            Set5: (value & 0x04) != 0);
    }

    internal readonly record struct HrdSchedSelEntry(
        ulong BitRateValue,
        ulong CpbSizeValue,
        bool CbrFlag);

    internal sealed record HrdParameters(
        IReadOnlyList<HrdSchedSelEntry> SchedSel,
        byte InitialCpbRemovalDelayLengthMinus1,
        byte CpbRemovalDelayLengthMinus1,
        byte DpbOutputDelayLengthMinus1,
        byte TimeOffsetLength);

    internal sealed record VuiParameters(
        HrdParameters? NalHrd,
        HrdParameters? VclHrd,
        uint NumUnitsInTick,
        uint TimeScale,
        ushort SarWidth,
        ushort SarHeight,
        byte AspectRatioIdc,
        byte VideoFormat,
        byte VideoFullRangeFlag,
        byte ColourPrimaries,
        byte TransferCharacteristics,
        byte MatrixCoefficients,
        uint MaxNumReorderFrames,
        uint MaxDecFrameBuffering,
        bool AspectRatioInfoPresentFlag,
        bool OverscanInfoPresentFlag,
        bool OverscanAppropriateFlag,
        bool VideoSignalTypePresentFlag,
        bool ColourDescriptionPresentFlag,
        bool TimingInfoPresentFlag,
        bool FixedFrameRateFlag,
        bool PicStructPresentFlag,
        bool LowDelayHrdFlag,
        bool BitstreamRestrictionFlag)
    {
        internal static VuiParameters Default { get; } = new(
            NalHrd: null,
            VclHrd: null,
            NumUnitsInTick: 0,
            TimeScale: 0,
            SarWidth: 0,
            SarHeight: 0,
            AspectRatioIdc: 0,
            VideoFormat: 5,
            VideoFullRangeFlag: 0,
            ColourPrimaries: UnspecifiedColourValue,
            TransferCharacteristics: UnspecifiedColourValue,
            MatrixCoefficients: UnspecifiedColourValue,
            MaxNumReorderFrames: 0,
            MaxDecFrameBuffering: 0,
            AspectRatioInfoPresentFlag: false,
            OverscanInfoPresentFlag: false,
            OverscanAppropriateFlag: false,
            VideoSignalTypePresentFlag: false,
            ColourDescriptionPresentFlag: false,
            TimingInfoPresentFlag: false,
            FixedFrameRateFlag: false,
            PicStructPresentFlag: false,
            LowDelayHrdFlag: false,
            BitstreamRestrictionFlag: false);

        internal bool CpbDpbDelaysPresentFlag => NalHrd is not null || VclHrd is not null;
    }

    internal sealed record SeqParameterSet(
        byte SpsId,
        byte ProfileIdc,
        ConstraintFlags Constraints,
        byte LevelIdc,
        byte ChromaFormatIdc,
        bool SeparateColourPlaneFlag,
        byte BitDepthLumaMinus8,
        byte BitDepthChromaMinus8,
        bool QpPrimeYZeroTransformBypassFlag,
        bool SeqScalingMatrixPresentFlag,
        byte Log2MaxFrameNumMinus4,
        byte PicOrderCntType,
        byte Log2MaxPicOrderCntLsbMinus4,
        uint MaxNumRefFrames,
        uint PicWidthInMbsMinus1,
        uint PicHeightInMapUnitsMinus1,
        bool FrameMbsOnlyFlag,
        bool MbAdaptiveFrameFieldFlag,
        bool Direct8X8InferenceFlag,
        uint FrameCropLeftOffset,
        uint FrameCropRightOffset,
        uint FrameCropTopOffset,
        uint FrameCropBottomOffset,
        VuiParameters Vui)
    {
        internal byte ChromaArrayType => SeparateColourPlaneFlag ? (byte)0 : ChromaFormatIdc;

        // ITU-T H.264 7.4.2.1.1 Equations 7-18..7-21 & Table 6-1
        internal uint CroppedWidth
        {
            get
            {
                var rawWidth = (PicWidthInMbsMinus1 + 1UL) * 16UL;
                var cropUnitX = ChromaArrayType is 1 or 2 ? 2UL : 1UL;
                var crop = ((ulong)FrameCropLeftOffset + FrameCropRightOffset) * cropUnitX;
                var width = crop < rawWidth ? rawWidth - crop : rawWidth;
                return width <= uint.MaxValue ? (uint)width : 0U;
            }
        }

        internal uint CroppedHeight
        {
            get
            {
                var frameHeightFactor = FrameMbsOnlyFlag ? 1UL : 2UL;
                var rawHeight = frameHeightFactor * (PicHeightInMapUnitsMinus1 + 1UL) * 16UL;
                var subHeightC = ChromaArrayType == 1 ? 2UL : 1UL;
                var cropUnitY = subHeightC * frameHeightFactor;
                var crop = ((ulong)FrameCropTopOffset + FrameCropBottomOffset) * cropUnitY;
                var height = crop < rawHeight ? rawHeight - crop : rawHeight;
                return height <= uint.MaxValue ? (uint)height : 0U;
            }
        }
    }

    internal sealed record PicParameterSet(
        byte PpsId,
        byte SpsId,
        bool EntropyCodingModeFlag,
        bool BottomFieldPicOrderInFramePresentFlag,
        uint NumSliceGroupsMinus1,
        byte NumRefIdxL0DefaultActiveMinus1,
        byte NumRefIdxL1DefaultActiveMinus1,
        bool WeightedPredFlag,
        byte WeightedBipredIdc,
        int PicInitQpMinus26,
        int ChromaQpIndexOffset,
        bool DeblockingFilterControlPresentFlag,
        bool ConstrainedIntraPredFlag,
        bool RedundantPicCntPresentFlag,
        bool Transform8X8ModeFlag);

    internal readonly record struct AppliedFormatSignature(
        int Width,
        int Height,
        bool IsInterlaced,
        int FrameRateEnumerator,
        int FrameRateDenominator,
        TSAspectRatio AspectRatio,
        string EncodingProfile);

    internal sealed class ExtendedDataSet
    {
        private AppliedFormatSignature? _lastConfirmedFormat;

        internal SeqParameterSet?[] SeqParameterSets { get; } = new SeqParameterSet?[MaxSpsCount];
        internal PicParameterSet?[] PicParameterSets { get; } = new PicParameterSet?[MaxPpsCount];

        internal int ActiveSpsId { get; set; } = -1;
        internal int ActivePpsId { get; set; } = -1;
        internal int LastParsedPpsId { get; set; } = -1;
        internal int LastBufferingPeriodSpsId { get; set; } = -1;

        internal byte PicStruct { get; set; } = UnknownPicStruct;
        internal bool FieldPicturesSeen { get; set; }
        internal bool HasOpenGopRecoveryPoints { get; set; }
        internal bool HasPrefixNalUnits { get; set; }
        internal byte? FramePackingArrangementType { get; set; }

        internal bool IsX264 { get; set; }
        internal string EncoderInfo { get; set; } = string.Empty;

        internal int PesPacketsScanned { get; set; }
        internal int FormatChangeCount { get; private set; }
        internal bool MetadataDirty { get; set; }

        internal bool HasConfirmedActiveSps =>
            (uint)ActiveSpsId < MaxSpsCount && SeqParameterSets[ActiveSpsId] is not null;

        internal ExtendedDataSet Clone()
        {
            var copy = new ExtendedDataSet
            {
                _lastConfirmedFormat = _lastConfirmedFormat,
                ActiveSpsId = ActiveSpsId,
                ActivePpsId = ActivePpsId,
                LastParsedPpsId = LastParsedPpsId,
                LastBufferingPeriodSpsId = LastBufferingPeriodSpsId,
                PicStruct = PicStruct,
                FieldPicturesSeen = FieldPicturesSeen,
                HasOpenGopRecoveryPoints = HasOpenGopRecoveryPoints,
                HasPrefixNalUnits = HasPrefixNalUnits,
                FramePackingArrangementType = FramePackingArrangementType,
                IsX264 = IsX264,
                EncoderInfo = EncoderInfo,
                PesPacketsScanned = PesPacketsScanned,
                FormatChangeCount = FormatChangeCount,
                MetadataDirty = MetadataDirty
            };

            Array.Copy(SeqParameterSets, copy.SeqParameterSets, SeqParameterSets.Length);
            Array.Copy(PicParameterSets, copy.PicParameterSets, PicParameterSets.Length);
            return copy;
        }

        internal void RecordConfirmedFormat(AppliedFormatSignature format)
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

        internal SeqParameterSet? GetActiveSps()
        {
            if ((uint)ActiveSpsId < MaxSpsCount && SeqParameterSets[ActiveSpsId] is { } active)
                return active;

            if ((uint)LastBufferingPeriodSpsId < MaxSpsCount &&
                SeqParameterSets[LastBufferingPeriodSpsId] is { } bpSps)
            {
                return bpSps;
            }

            if ((uint)LastParsedPpsId < MaxPpsCount &&
                PicParameterSets[LastParsedPpsId] is { } pps &&
                SeqParameterSets[pps.SpsId] is { } ppsSps)
            {
                return ppsSps;
            }

            foreach (var sps in SeqParameterSets)
            {
                if (sps is not null)
                    return sps;
            }

            return null;
        }
    }

    internal static void SyncToPlaylistStream(TSVideoStream? source, TSVideoStream? target)
    {
        if (source is not { StreamType: TSStreamType.AVC_VIDEO } ||
            target is not { StreamType: TSStreamType.AVC_VIDEO } ||
            ReferenceEquals(source, target))
        {
            return;
        }

        if (source.ExtendedData is not ExtendedDataSet srcCtx || srcCtx.GetActiveSps() is not { } srcActiveSps)
            return;

        TSH26XCommon.SyncBitstreamVideoFields(source, target);

        if (target.ExtendedData is not ExtendedDataSet dstCtx || ReferenceEquals(srcCtx, dstCtx))
        {
            dstCtx = new ExtendedDataSet();
            target.ExtendedData = dstCtx;
        }

        var changed = false;
        var existingDstSps = dstCtx.GetActiveSps();
        if (existingDstSps is null ||
            (srcCtx.HasConfirmedActiveSps &&
             (!dstCtx.HasConfirmedActiveSps || existingDstSps != srcActiveSps)))
        {
            dstCtx.SeqParameterSets[srcActiveSps.SpsId] = srcActiveSps;
            if (srcCtx.HasConfirmedActiveSps)
                dstCtx.ActiveSpsId = srcActiveSps.SpsId;
            changed = true;
        }

        if (dstCtx.PicStruct == UnknownPicStruct && srcCtx.PicStruct != UnknownPicStruct)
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

        if (dstCtx.FramePackingArrangementType is null && srcCtx.FramePackingArrangementType is not null)
        {
            dstCtx.FramePackingArrangementType = srcCtx.FramePackingArrangementType;
            changed = true;
        }

        if (!dstCtx.IsX264 && srcCtx.IsX264)
        {
            dstCtx.IsX264 = true;
            if (string.IsNullOrEmpty(dstCtx.EncoderInfo) && !string.IsNullOrEmpty(srcCtx.EncoderInfo))
                dstCtx.EncoderInfo = srcCtx.EncoderInfo;
            changed = true;
        }

        if (changed && dstCtx.GetActiveSps() is { } dstSps)
        {
            ApplyStreamMetadata(target, dstCtx, dstSps);
        }

        dstCtx.AbsorbFormatHistory(srcCtx);
    }

    public static void Scan(TSVideoStream? stream, TSStreamBuffer? buffer, ref string? tag) =>
        Scan(stream, buffer, ref tag, isFullScan: false, isEndOfStream: false);

    public static void Scan(
        TSVideoStream? stream,
        TSStreamBuffer? buffer,
        ref string? tag,
        bool isFullScan,
        bool isEndOfStream = false)
    {
        if (stream is null || buffer is null)
            return;

        if (stream.ExtendedData is not ExtendedDataSet context)
        {
            context = new ExtendedDataSet();
            stream.ExtendedData = context;
        }

        var payloadSpan = buffer.UnreadSpan;
        if (payloadSpan.Length < 4)
        {
            FinalizeScanState(stream, context, isEndOfStream);
            return;
        }

        context.PesPacketsScanned++;

        if (stream.IsInitialized && !isFullScan)
        {
            ScanSliceTagFast(stream, buffer, payloadSpan, context, ref tag);
            return;
        }

        ScanNalStream(context, payloadSpan, ref tag);
        buffer.Seek(payloadSpan.Length, SeekOrigin.Current);

        FinalizeScanState(stream, context, isEndOfStream);
    }

    private static bool NeedsLeaderMetadataCheck(ExtendedDataSet context) =>
        context.PicStruct == UnknownPicStruct ||
        string.IsNullOrEmpty(context.EncoderInfo);

    private struct FastScanState
    {
        public int ResumeOffset;
        public int AudCount;
        public string? AudFallbackTag;
        public string? NonFirstMbSliceFallbackTag;
    }

    private static void ScanSliceTagFast(
        TSVideoStream stream,
        TSStreamBuffer buffer,
        ReadOnlySpan<byte> payloadSpan,
        ExtendedDataSet context,
        ref string? tag)
    {
        var inspectLeaderMetadata = context.PesPacketsScanned <= MaxLeaderMetadataFrames &&
                                    NeedsLeaderMetadataCheck(context);

        var fastState = default(FastScanState);
        var prefixLength = Math.Min(payloadSpan.Length, FastScanChunkBytes);
        var needMoreData = ScanFastPrefixForSlice(
            context,
            payloadSpan[..prefixLength],
            isCompleteBuffer: prefixLength >= payloadSpan.Length,
            inspectLeaderMetadata,
            ref fastState,
            ref tag);

        if (needMoreData && prefixLength < payloadSpan.Length)
        {
            buffer.Seek(payloadSpan.Length, SeekOrigin.Current);
            ScanFastPrefixForSlice(
                context,
                payloadSpan,
                isCompleteBuffer: true,
                inspectLeaderMetadata,
                ref fastState,
                ref tag);
        }
        else
        {
            buffer.Seek(prefixLength, SeekOrigin.Current);
        }

        if (context.MetadataDirty)
        {
            FinalizeScanState(stream, context);
        }
    }

    private static bool ScanFastPrefixForSlice(
        ExtendedDataSet context,
        ReadOnlySpan<byte> data,
        bool isCompleteBuffer,
        bool inspectLeaderMetadata,
        ref FastScanState state,
        ref string? tag)
    {
        var searchOffset = state.ResumeOffset;
        while (TSH26XCommon.TryReadNextAnnexBNal(data, ref searchOffset, minNalBytes: 1, out var nalSpan, out var hasNextStartCode))
        {
            if (nalSpan.IsEmpty || (nalSpan[0] & 0x80) != 0)
            {
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            var nalType = (AvcNalUnitType)(nalSpan[0] & 0x1F);

            // Track mid-stream SPS/PPS updates (multi-PPS encoders or seamless-branched GOPs).
            if (nalType is AvcNalUnitType.SEQ_PARAMETER_SET or AvcNalUnitType.PIC_PARAMETER_SET)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                ProcessNonVclNalUnit(context, nalType, nalSpan[1..]);
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (inspectLeaderMetadata && nalType == AvcNalUnitType.SEI)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                ProcessNonVclNalUnit(context, nalType, nalSpan[1..]);
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (nalType == AvcNalUnitType.ACCESS_UNIT_DELIMITER)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                state.AudCount++;
                // Stop before a second picture/field in the same PES packet (e.g. PAFF I+P field pair).
                if (state.AudCount > 1 && (tag is not null || state.AudFallbackTag is not null))
                    break;

                if (state.AudFallbackTag is null && nalSpan.Length >= 2)
                    state.AudFallbackTag = ParseAudPrimaryPicType(nalSpan[1]);

                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (nalType == AvcNalUnitType.PREFIX_NAL_UNIT)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                context.HasPrefixNalUnits = true;
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (!IsPrimaryVclSliceNal(nalType))
            {
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            // Ensure the slice header is not truncated at the 4 KB fast-path boundary.
            if (!hasNextStartCode && !isCompleteBuffer && nalSpan.Length < SliceHeaderMaxBytes)
                return true;

            if (tag is null)
            {
                var sliceTag = ParseSliceHeader(context, nalSpan[1..], nalType, out var isFirstMbInSlice);
                if (sliceTag is null)
                {
                    if (hasNextStartCode)
                        state.ResumeOffset = searchOffset;
                    continue;
                }

                if (isFirstMbInSlice)
                {
                    tag = sliceTag;
                    if (hasNextStartCode)
                        state.ResumeOffset = searchOffset;
                    if (!inspectLeaderMetadata || !isCompleteBuffer)
                        return false;
                }
                else
                {
                    state.NonFirstMbSliceFallbackTag ??= sliceTag;
                }
            }

            if (hasNextStartCode)
                state.ResumeOffset = searchOffset;
        }

        if (tag is null && !isCompleteBuffer)
            return true;

        tag ??= state.NonFirstMbSliceFallbackTag ?? state.AudFallbackTag;
        return false;
    }

    private static void ScanNalStream(
        ExtendedDataSet context,
        ReadOnlySpan<byte> data,
        ref string? tag)
    {
        string? audFallbackTag = null;
        string? nonFirstMbSliceFallbackTag = null;
        var audCount = 0;
        var primaryPictureLocked = false;

        var searchOffset = 0;
        while (TSH26XCommon.TryReadNextAnnexBNal(data, ref searchOffset, minNalBytes: 1, out var nalSpan, out _))
        {
            if (nalSpan.IsEmpty || (nalSpan[0] & 0x80) != 0)
                continue;

            var nalType = (AvcNalUnitType)(nalSpan[0] & 0x1F);
            var rawPayload = nalSpan[1..];

            if (nalType == AvcNalUnitType.ACCESS_UNIT_DELIMITER)
            {
                audCount++;
                if (audCount > 1 && (tag is not null || nonFirstMbSliceFallbackTag is not null || audFallbackTag is not null))
                {
                    tag ??= nonFirstMbSliceFallbackTag ?? audFallbackTag;
                    primaryPictureLocked = true;
                }

                if (!primaryPictureLocked && audFallbackTag is null && !rawPayload.IsEmpty)
                    audFallbackTag = ParseAudPrimaryPicType(rawPayload[0]);

                continue;
            }

            if (IsPrimaryVclSliceNal(nalType))
            {
                var needFieldCheck = !context.FieldPicturesSeen &&
                                     context.GetActiveSps() is { FrameMbsOnlyFlag: false };

                if (!primaryPictureLocked && tag is null || !context.HasConfirmedActiveSps || needFieldCheck)
                {
                    var sliceTag = ParseSliceHeader(context, rawPayload, nalType, out var isFirstMbInSlice);
                    if (!primaryPictureLocked && sliceTag is not null)
                    {
                        if (isFirstMbInSlice && tag is null)
                        {
                            tag = sliceTag;
                        }
                        else
                        {
                            nonFirstMbSliceFallbackTag ??= sliceTag;
                        }
                    }
                }

                continue;
            }

            ProcessNonVclNalUnit(context, nalType, rawPayload);
        }

        tag ??= nonFirstMbSliceFallbackTag ?? audFallbackTag;
    }

    private static void ProcessNonVclNalUnit(
        ExtendedDataSet context,
        AvcNalUnitType nalType,
        ReadOnlySpan<byte> rawPayload)
    {
        switch (nalType)
        {
            case AvcNalUnitType.SEQ_PARAMETER_SET:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSeqParameterSet);
                break;

            case AvcNalUnitType.PIC_PARAMETER_SET:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParsePicParameterSet);
                break;

            case AvcNalUnitType.SEI:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSei);
                break;

            case AvcNalUnitType.PREFIX_NAL_UNIT:
                context.HasPrefixNalUnits = true;
                break;
        }
    }

    private static bool IsPrimaryVclSliceNal(AvcNalUnitType nalType) =>
        nalType is AvcNalUnitType.CODED_SLICE_NON_IDR
            or AvcNalUnitType.CODED_SLICE_DATA_PARTITION_A
            or AvcNalUnitType.CODED_SLICE_IDR;

    // ITU-T H.264 Table 7-5: primary_pic_type in access_unit_delimiter_rbsp()
    internal static string? ParseAudPrimaryPicType(byte audPayloadByte) =>
        (audPayloadByte >> 5) switch
        {
            0 or 3 or 5 => "I", // I; SI; I, SI
            1 or 4 or 6 => "P", // I, P; SI, SP; I, SI, P, SP
            2 or 7 => "B",      // I, P, B; I, SI, P, SP, B
            _ => null
        };

    // ITU-T H.264 7.3.3: slice_header()
    private static string? ParseSliceHeader(
        ExtendedDataSet context,
        ReadOnlySpan<byte> rawPayload,
        AvcNalUnitType nalType,
        out bool isFirstMbInSlice)
    {
        isFirstMbInSlice = false;
        if (rawPayload.IsEmpty)
            return null;

        Span<byte> headerRbsp = stackalloc byte[SliceHeaderMaxBytes];
        var sliceSourceLen = Math.Min(rawPayload.Length, SliceHeaderMaxBytes);
        var rbspLen = TSH26XCommon.UnescapeRbsp(rawPayload[..sliceSourceLen], headerRbsp);

        var reader = new RbspBitReader(headerRbsp[..rbspLen]);

        if (!reader.TryReadUe(out var firstMbInSlice) ||
            !reader.TryReadUe(out var sliceType) ||
            !reader.TryReadUe(out var ppsId) ||
            ppsId >= MaxPpsCount)
        {
            return null;
        }

        isFirstMbInSlice = firstMbInSlice == 0;

        // ITU-T H.264 Table 7-6:
        // 0, 5 = P; 1, 6 = B; 2, 7 = I; 3, 8 = SP; 4, 9 = SI
        var tag = sliceType switch
        {
            0 or 5 or 3 or 8 => "P",
            1 or 6 => "B",
            2 or 7 or 4 or 9 => "I",
            _ => null
        };

        if (tag is null)
            return null;

        // H.264 7.4.3: IDR pictures shall contain only I or SI slices.
        if (nalType == AvcNalUnitType.CODED_SLICE_IDR && tag != "I")
            return null;

        SeqParameterSet? activeSps = null;
        if (context.PicParameterSets[ppsId] is { } pps)
        {
            if (context.SeqParameterSets[pps.SpsId] is { } sps)
            {
                activeSps = sps;
                if ((isFirstMbInSlice || context.ActiveSpsId < 0) && context.ActiveSpsId != pps.SpsId)
                {
                    context.ActivePpsId = (int)ppsId;
                    context.ActiveSpsId = pps.SpsId;
                    context.MetadataDirty = true;
                }
                else if (isFirstMbInSlice)
                {
                    context.ActivePpsId = (int)ppsId;
                }
            }
        }

        activeSps ??= context.GetActiveSps();
        if (activeSps is { FrameMbsOnlyFlag: false } &&
            (!activeSps.SeparateColourPlaneFlag || reader.TrySkipBits(2)) &&
            reader.TrySkipBits(activeSps.Log2MaxFrameNumMinus4 + 4) &&
            reader.TryReadBit(out var fieldPicFlag) &&
            fieldPicFlag &&
            !context.FieldPicturesSeen)
        {
            context.FieldPicturesSeen = true;
            context.MetadataDirty = true;
        }

        return tag;
    }

    // NAL 7 - seq_parameter_set_rbsp() (ITU-T H.264 7.3.2.1)
    private static void ParseSeqParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        if (rbsp.Length < 4)
            return;

        var reader = new RbspBitReader(rbsp);
        if (!TryParseSeqParameterSetData(ref reader, out var sps) ||
            sps is null ||
            !reader.ValidateRbspTrailingBits())
        {
            return;
        }

        var previous = context.SeqParameterSets[sps.SpsId];
        context.SeqParameterSets[sps.SpsId] = sps;
        if (previous != sps)
            context.MetadataDirty = true;
    }

    // seq_parameter_set_data() (ITU-T H.264 7.3.2.1.1) - shared by AVC SPS (NAL 7) and MVC Subset SPS (NAL 15)
    internal static bool TryParseSeqParameterSetData(ref RbspBitReader reader, out SeqParameterSet? sps)
    {
        sps = null;

        if (!reader.TryReadBits(8, out var profileIdcRaw) ||
            !reader.TryReadBits(8, out var constraintByteRaw) ||
            !reader.TryReadBits(8, out var levelIdcRaw) ||
            !reader.TryReadUe(out var spsId) ||
            spsId >= MaxSpsCount)
        {
            return false;
        }

        var profileIdc = (byte)profileIdcRaw;
        var constraints = ConstraintFlags.FromByte((byte)constraintByteRaw);
        var levelIdc = (byte)levelIdcRaw;

        byte chromaFormatIdc = 1; // 4:2:0 default per H.264 7.4.2.1.1
        var separateColourPlaneFlag = false;
        byte bitDepthLumaMinus8 = 0;
        byte bitDepthChromaMinus8 = 0;
        var qpPrimeYZeroTransformBypassFlag = false;
        var seqScalingMatrixPresentFlag = false;

        if (HasHighProfileChromaHeader(profileIdc))
        {
            if (!reader.TryReadUe(out var chromaFormatRaw) || chromaFormatRaw > 3)
                return false;

            chromaFormatIdc = (byte)chromaFormatRaw;
            if (chromaFormatIdc == 3 && !reader.TryReadBit(out separateColourPlaneFlag))
                return false;

            if (!reader.TryReadUe(out var bitDepthLumaRaw) || bitDepthLumaRaw > 6 ||
                !reader.TryReadUe(out var bitDepthChromaRaw) || bitDepthChromaRaw > 6 ||
                !reader.TryReadBit(out qpPrimeYZeroTransformBypassFlag) ||
                !reader.TryReadBit(out seqScalingMatrixPresentFlag))
            {
                return false;
            }

            bitDepthLumaMinus8 = (byte)bitDepthLumaRaw;
            bitDepthChromaMinus8 = (byte)bitDepthChromaRaw;

            if (seqScalingMatrixPresentFlag)
            {
                var scalingListCount = chromaFormatIdc != 3 ? 8 : 12;
                for (var i = 0; i < scalingListCount; i++)
                {
                    if (!reader.TryReadBit(out var scalingListPresent))
                        return false;

                    if (scalingListPresent && !TrySkipScalingList(ref reader, i < 6 ? 16 : 64))
                        return false;
                }
            }
        }

        if (!reader.TryReadUe(out var log2MaxFrameNumMinus4) || log2MaxFrameNumMinus4 > 12 ||
            !reader.TryReadUe(out var picOrderCntType) || picOrderCntType > 2)
        {
            return false;
        }

        byte log2MaxPicOrderCntLsbMinus4 = 0;
        switch (picOrderCntType)
        {
            case 0:
            {
                if (!reader.TryReadUe(out var pocLsb) || pocLsb > 12)
                    return false;

                log2MaxPicOrderCntLsbMinus4 = (byte)pocLsb;
                break;
            }

            case 1:
            {
                if (!reader.TrySkipBits(1) || // delta_pic_order_always_zero_flag
                    !reader.TrySkipSe() ||    // offset_for_non_ref_pic
                    !reader.TrySkipSe() ||    // offset_for_top_to_bottom_field
                    !reader.TryReadUe(out var numRefFramesInPocCycle) ||
                    numRefFramesInPocCycle > MaxRefFramesInPocCycle)
                {
                    return false;
                }

                for (var i = 0U; i < numRefFramesInPocCycle; i++)
                {
                    if (!reader.TrySkipSe()) // offset_for_ref_frame[i]
                        return false;
                }

                break;
            }
        }

        if (!reader.TryReadUe(out var maxNumRefFrames) ||
            !reader.TrySkipBits(1) || // gaps_in_frame_num_value_allowed_flag
            !reader.TryReadUe(out var picWidthInMbsMinus1) ||
            !reader.TryReadUe(out var picHeightInMapUnitsMinus1) ||
            !reader.TryReadBit(out var frameMbsOnlyFlag))
        {
            return false;
        }

        var mbAdaptiveFrameFieldFlag = false;
        if (!frameMbsOnlyFlag && !reader.TryReadBit(out mbAdaptiveFrameFieldFlag))
            return false;

        if (!reader.TryReadBit(out var direct8X8InferenceFlag) ||
            !reader.TryReadBit(out var frameCroppingFlag))
        {
            return false;
        }

        var cropLeft = 0U;
        var cropRight = 0U;
        var cropTop = 0U;
        var cropBottom = 0U;
        if (frameCroppingFlag)
        {
            if (!reader.TryReadUe(out cropLeft) ||
                !reader.TryReadUe(out cropRight) ||
                !reader.TryReadUe(out cropTop) ||
                !reader.TryReadUe(out cropBottom))
            {
                return false;
            }
        }

        if (!reader.TryReadBit(out var vuiPresent))
            return false;

        var vui = VuiParameters.Default;
        if (vuiPresent && !TryParseVuiParameters(ref reader, out vui))
            return false;

        sps = new SeqParameterSet(
            SpsId: (byte)spsId,
            ProfileIdc: profileIdc,
            Constraints: constraints,
            LevelIdc: levelIdc,
            ChromaFormatIdc: chromaFormatIdc,
            SeparateColourPlaneFlag: separateColourPlaneFlag,
            BitDepthLumaMinus8: bitDepthLumaMinus8,
            BitDepthChromaMinus8: bitDepthChromaMinus8,
            QpPrimeYZeroTransformBypassFlag: qpPrimeYZeroTransformBypassFlag,
            SeqScalingMatrixPresentFlag: seqScalingMatrixPresentFlag,
            Log2MaxFrameNumMinus4: (byte)log2MaxFrameNumMinus4,
            PicOrderCntType: (byte)picOrderCntType,
            Log2MaxPicOrderCntLsbMinus4: log2MaxPicOrderCntLsbMinus4,
            MaxNumRefFrames: maxNumRefFrames,
            PicWidthInMbsMinus1: picWidthInMbsMinus1,
            PicHeightInMapUnitsMinus1: picHeightInMapUnitsMinus1,
            FrameMbsOnlyFlag: frameMbsOnlyFlag,
            MbAdaptiveFrameFieldFlag: mbAdaptiveFrameFieldFlag,
            Direct8X8InferenceFlag: direct8X8InferenceFlag,
            FrameCropLeftOffset: cropLeft,
            FrameCropRightOffset: cropRight,
            FrameCropTopOffset: cropTop,
            FrameCropBottomOffset: cropBottom,
            Vui: vui);

        return true;
    }

    private static bool HasHighProfileChromaHeader(byte profileIdc) =>
        profileIdc is 44 or 83 or 86 or 100 or 110 or 118 or 122 or 128 or 134 or 135 or 138 or 139 or 144 or 244;

    // ITU-T H.264 7.3.2.1.1.1: scaling_list()
    private static bool TrySkipScalingList(ref RbspBitReader reader, int sizeOfScalingList)
    {
        var lastScale = 8;
        var nextScale = 8;

        for (var j = 0; j < sizeOfScalingList; j++)
        {
            if (nextScale != 0)
            {
                if (!reader.TryReadSe(out var deltaScale))
                    return false;

                nextScale = ((lastScale + deltaScale) % 256 + 256) % 256;
            }

            lastScale = nextScale == 0 ? lastScale : nextScale;
        }

        return true;
    }

    // ITU-T H.264 Annex E.1.1: vui_parameters()
    private static bool TryParseVuiParameters(ref RbspBitReader reader, out VuiParameters vui)
    {
        vui = VuiParameters.Default;

        if (!reader.TryReadBit(out var aspectRatioInfoPresent))
            return false;

        byte aspectRatioIdc = 0;
        ushort sarWidth = 0;
        ushort sarHeight = 0;
        if (aspectRatioInfoPresent)
        {
            if (!reader.TryReadBits(8, out var arIdc))
                return false;

            aspectRatioIdc = (byte)arIdc;
            if (aspectRatioIdc == TSH26XCommon.ExtendedSarIdc)
            {
                if (!reader.TryReadBits(16, out var sw) ||
                    !reader.TryReadBits(16, out var sh))
                {
                    return false;
                }

                sarWidth = (ushort)sw;
                sarHeight = (ushort)sh;
            }
        }

        if (!reader.TryReadBit(out var overscanInfoPresent))
            return false;

        var overscanAppropriate = false;
        if (overscanInfoPresent && !reader.TryReadBit(out overscanAppropriate))
            return false;

        if (!reader.TryReadBit(out var videoSignalTypePresent))
            return false;

        byte videoFormat = 5;
        byte videoFullRangeFlag = 0;
        var colourDescriptionPresent = false;
        var colourPrimaries = UnspecifiedColourValue;
        var transferCharacteristics = UnspecifiedColourValue;
        var matrixCoefficients = UnspecifiedColourValue;

        if (videoSignalTypePresent)
        {
            if (!reader.TryReadBits(3, out var vf) ||
                !reader.TryReadBits(1, out var vfr) ||
                !reader.TryReadBit(out colourDescriptionPresent))
            {
                return false;
            }

            videoFormat = (byte)vf;
            videoFullRangeFlag = (byte)vfr;

            if (colourDescriptionPresent)
            {
                if (!reader.TryReadBits(8, out var cp) ||
                    !reader.TryReadBits(8, out var tc) ||
                    !reader.TryReadBits(8, out var mc))
                {
                    return false;
                }

                colourPrimaries = (byte)cp;
                transferCharacteristics = (byte)tc;
                matrixCoefficients = (byte)mc;
            }
        }

        if (!reader.TryReadBit(out var chromaLocInfoPresent))
            return false;

        if (chromaLocInfoPresent && (!reader.TrySkipUe() || !reader.TrySkipUe()))
            return false;

        if (!reader.TryReadBit(out var timingInfoPresent))
            return false;

        var numUnitsInTick = 0U;
        var timeScale = 0U;
        var fixedFrameRateFlag = false;
        if (timingInfoPresent)
        {
            if (!reader.TryReadBits(32, out numUnitsInTick) ||
                !reader.TryReadBits(32, out timeScale) ||
                !reader.TryReadBit(out fixedFrameRateFlag))
            {
                return false;
            }
        }

        if (!reader.TryReadBit(out var nalHrdPresent))
            return false;

        HrdParameters? nalHrd = null;
        if (nalHrdPresent && !TryParseHrdParameters(ref reader, out nalHrd))
            return false;

        if (!reader.TryReadBit(out var vclHrdPresent))
            return false;

        HrdParameters? vclHrd = null;
        if (vclHrdPresent && !TryParseHrdParameters(ref reader, out vclHrd))
            return false;

        var lowDelayHrdFlag = false;
        if ((nalHrdPresent || vclHrdPresent) && !reader.TryReadBit(out lowDelayHrdFlag))
            return false;

        if (!reader.TryReadBit(out var picStructPresent) ||
            !reader.TryReadBit(out var bitstreamRestrictionFlag))
        {
            return false;
        }

        var maxNumReorderFrames = 0U;
        var maxDecFrameBuffering = 0U;
        if (bitstreamRestrictionFlag)
        {
            if (!reader.TrySkipBits(1) || // motion_vectors_over_pic_boundaries_flag
                !reader.TrySkipUe() ||    // max_bytes_per_pic_denom
                !reader.TrySkipUe() ||    // max_bits_per_mb_denom
                !reader.TrySkipUe() ||    // log2_max_mv_length_horizontal
                !reader.TrySkipUe() ||    // log2_max_mv_length_vertical
                !reader.TryReadUe(out maxNumReorderFrames) ||
                !reader.TryReadUe(out maxDecFrameBuffering))
            {
                return false;
            }
        }

        vui = new VuiParameters(
            NalHrd: nalHrd,
            VclHrd: vclHrd,
            NumUnitsInTick: numUnitsInTick,
            TimeScale: timeScale,
            SarWidth: sarWidth,
            SarHeight: sarHeight,
            AspectRatioIdc: aspectRatioIdc,
            VideoFormat: videoFormat,
            VideoFullRangeFlag: videoFullRangeFlag,
            ColourPrimaries: colourPrimaries,
            TransferCharacteristics: transferCharacteristics,
            MatrixCoefficients: matrixCoefficients,
            MaxNumReorderFrames: maxNumReorderFrames,
            MaxDecFrameBuffering: maxDecFrameBuffering,
            AspectRatioInfoPresentFlag: aspectRatioInfoPresent,
            OverscanInfoPresentFlag: overscanInfoPresent,
            OverscanAppropriateFlag: overscanAppropriate,
            VideoSignalTypePresentFlag: videoSignalTypePresent,
            ColourDescriptionPresentFlag: colourDescriptionPresent,
            TimingInfoPresentFlag: timingInfoPresent,
            FixedFrameRateFlag: fixedFrameRateFlag,
            PicStructPresentFlag: picStructPresent,
            LowDelayHrdFlag: lowDelayHrdFlag,
            BitstreamRestrictionFlag: bitstreamRestrictionFlag);

        return true;
    }

    // ITU-T H.264 Annex E.1.2: hrd_parameters()
    internal static bool TryParseHrdParameters(ref RbspBitReader reader, out HrdParameters? hrd)
    {
        hrd = null;

        if (!reader.TryReadUe(out var cpbCntMinus1) || cpbCntMinus1 > MaxCpbCountMinus1 ||
            !reader.TryReadBits(4, out var bitRateScale) ||
            !reader.TryReadBits(4, out var cpbSizeScale))
        {
            return false;
        }

        var bitRateShift = 6 + (int)bitRateScale;
        var cpbSizeShift = 4 + (int)cpbSizeScale;
        var schedSel = new List<HrdSchedSelEntry>((int)cpbCntMinus1 + 1);

        for (var i = 0U; i <= cpbCntMinus1; i++)
        {
            if (!reader.TryReadUe(out var bitRateValueMinus1) ||
                !reader.TryReadUe(out var cpbSizeValueMinus1) ||
                !reader.TryReadBit(out var cbrFlag))
            {
                return false;
            }

            var bitRateValue = (bitRateValueMinus1 + 1UL) << bitRateShift;
            var cpbSizeValue = (cpbSizeValueMinus1 + 1UL) << cpbSizeShift;
            schedSel.Add(new HrdSchedSelEntry(bitRateValue, cpbSizeValue, cbrFlag));
        }

        if (!reader.TryReadBits(5, out var initDelay) ||
            !reader.TryReadBits(5, out var cpbDelay) ||
            !reader.TryReadBits(5, out var dpbDelay) ||
            !reader.TryReadBits(5, out var timeOffsetLength))
        {
            return false;
        }

        hrd = new HrdParameters(
            SchedSel: schedSel,
            InitialCpbRemovalDelayLengthMinus1: (byte)initDelay,
            CpbRemovalDelayLengthMinus1: (byte)cpbDelay,
            DpbOutputDelayLengthMinus1: (byte)dpbDelay,
            TimeOffsetLength: (byte)timeOffsetLength);

        return true;
    }

    // NAL 8 - pic_parameter_set_rbsp() (ITU-T H.264 7.3.2.2)
    private static void ParsePicParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        if (!TryParsePicParameterSet(rbsp, context.SeqParameterSets, fallbackSpsTable: null, out var pps) ||
            pps is null)
        {
            return;
        }

        context.PicParameterSets[pps.PpsId] = pps;
        context.LastParsedPpsId = pps.PpsId;
        if (context.ActiveSpsId < 0 && context.SeqParameterSets[pps.SpsId] is not null)
        {
            context.MetadataDirty = true;
        }
    }

    internal static bool TryParsePicParameterSet(
        ReadOnlySpan<byte> rbsp,
        SeqParameterSet?[] primarySpsTable,
        SeqParameterSet?[]? fallbackSpsTable,
        out PicParameterSet? pps)
    {
        pps = null;
        var reader = new RbspBitReader(rbsp);

        if (!reader.TryReadUe(out var ppsId) || ppsId >= MaxPpsCount ||
            !reader.TryReadUe(out var spsId) || spsId >= MaxSpsCount ||
            !reader.TryReadBit(out var entropyCodingModeFlag) ||
            !reader.TryReadBit(out var bottomFieldPicOrderInFramePresentFlag) ||
            !reader.TryReadUe(out var numSliceGroupsMinus1) || numSliceGroupsMinus1 > MaxSliceGroupsMinus1)
        {
            return false;
        }

        if (numSliceGroupsMinus1 > 0)
        {
            if (!reader.TryReadUe(out var sliceGroupMapType) || sliceGroupMapType > 6)
                return false;

            switch (sliceGroupMapType)
            {
                case 0:
                    for (var i = 0U; i <= numSliceGroupsMinus1; i++)
                    {
                        if (!reader.TrySkipUe())
                            return false;
                    }
                    break;

                case 2:
                    for (var i = 0U; i < numSliceGroupsMinus1; i++)
                    {
                        if (!reader.TrySkipUe() || !reader.TrySkipUe())
                            return false;
                    }
                    break;

                case 3 or 4 or 5:
                    if (!reader.TrySkipBits(1) || !reader.TrySkipUe())
                        return false;
                    break;

                case 6:
                    if (!reader.TryReadUe(out var picSizeInMapUnitsMinus1))
                        return false;

                    var groupIdBits = BitOperations.Log2(numSliceGroupsMinus1) + 1;
                    var totalBits = (picSizeInMapUnitsMinus1 + 1L) * groupIdBits;
                    if (!reader.TrySkipBits(totalBits))
                        return false;
                    break;
            }
        }

        if (!reader.TryReadUe(out var numRefIdxL0Minus1) || numRefIdxL0Minus1 > 31 ||
            !reader.TryReadUe(out var numRefIdxL1Minus1) || numRefIdxL1Minus1 > 31 ||
            !reader.TryReadBit(out var weightedPredFlag) ||
            !reader.TryReadBits(2, out var weightedBipredIdc) ||
            !reader.TryReadSe(out var picInitQpMinus26) ||
            !reader.TrySkipSe() || // pic_init_qs_minus26
            !reader.TryReadSe(out var chromaQpIndexOffset) ||
            !reader.TryReadBit(out var deblockingFilterControlPresentFlag) ||
            !reader.TryReadBit(out var constrainedIntraPredFlag) ||
            !reader.TryReadBit(out var redundantPicCntPresentFlag))
        {
            return false;
        }

        var transform8X8ModeFlag = false;
        if (reader.HasMoreRbspData())
        {
            if (!reader.TryReadBit(out transform8X8ModeFlag) ||
                !reader.TryReadBit(out var picScalingMatrixPresentFlag))
            {
                return false;
            }

            if (picScalingMatrixPresentFlag)
            {
                var referencedSps = primarySpsTable[spsId] ?? fallbackSpsTable?[spsId];
                var chromaFormatIdc = referencedSps?.ChromaFormatIdc ?? 1;
                var readerBeforeScaling = reader;

                if (!TrySkipPpsScalingMatrices(ref reader, transform8X8ModeFlag, chromaFormatIdc) ||
                    !reader.TryReadSe(out _) || // second_chroma_qp_index_offset
                    !reader.ValidateRbspTrailingBits())
                {
                    if (referencedSps is not null || !transform8X8ModeFlag)
                        return false;

                    // Out-of-order 4:4:4 PPS arriving before its SPS has 12 scaling lists instead of 8.
                    reader = readerBeforeScaling;
                    if (!TrySkipPpsScalingMatrices(ref reader, transform8X8ModeFlag: true, chromaFormatIdc: 3) ||
                        !reader.TryReadSe(out _) ||
                        !reader.ValidateRbspTrailingBits())
                    {
                        return false;
                    }
                }
            }
            else
            {
                if (!reader.TryReadSe(out _) || // second_chroma_qp_index_offset
                    !reader.ValidateRbspTrailingBits())
                {
                    return false;
                }
            }
        }
        else if (!reader.ValidateRbspTrailingBits())
        {
            return false;
        }

        pps = new PicParameterSet(
            PpsId: (byte)ppsId,
            SpsId: (byte)spsId,
            EntropyCodingModeFlag: entropyCodingModeFlag,
            BottomFieldPicOrderInFramePresentFlag: bottomFieldPicOrderInFramePresentFlag,
            NumSliceGroupsMinus1: numSliceGroupsMinus1,
            NumRefIdxL0DefaultActiveMinus1: (byte)numRefIdxL0Minus1,
            NumRefIdxL1DefaultActiveMinus1: (byte)numRefIdxL1Minus1,
            WeightedPredFlag: weightedPredFlag,
            WeightedBipredIdc: (byte)weightedBipredIdc,
            PicInitQpMinus26: picInitQpMinus26,
            ChromaQpIndexOffset: chromaQpIndexOffset,
            DeblockingFilterControlPresentFlag: deblockingFilterControlPresentFlag,
            ConstrainedIntraPredFlag: constrainedIntraPredFlag,
            RedundantPicCntPresentFlag: redundantPicCntPresentFlag,
            Transform8X8ModeFlag: transform8X8ModeFlag);

        return true;
    }

    private static bool TrySkipPpsScalingMatrices(
        ref RbspBitReader reader,
        bool transform8X8ModeFlag,
        byte chromaFormatIdc)
    {
        var count = 6 + (transform8X8ModeFlag ? (chromaFormatIdc != 3 ? 2 : 6) : 0);
        for (var i = 0; i < count; i++)
        {
            if (!reader.TryReadBit(out var listPresent))
                return false;

            if (listPresent && !TrySkipScalingList(ref reader, i < 6 ? 16 : 64))
                return false;
        }

        return true;
    }

    // NAL 6 - sei_rbsp() (ITU-T H.264 7.3.2.3)
    private static void ParseSei(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        // Validate and reserve byte-aligned rbsp_trailing_bits() (0x80) plus any trailing Annex B 0x00 bytes.
        var effectiveEnd = rbsp.Length;
        while (effectiveEnd > 0 && rbsp[effectiveEnd - 1] == 0x00)
            effectiveEnd--;

        if (effectiveEnd <= 0 || rbsp[effectiveEnd - 1] != 0x80)
            return;

        effectiveEnd--;
        var seiData = rbsp[..effectiveEnd];
        var offset = 0;

        while (offset < seiData.Length)
        {
            var payloadType = 0UL;
            while (true)
            {
                if (offset >= seiData.Length)
                    return;

                var b = seiData[offset++];
                payloadType += b;
                if (b != 0xFF)
                    break;
            }

            var payloadSize = 0UL;
            while (true)
            {
                if (offset >= seiData.Length)
                    return;

                var b = seiData[offset++];
                payloadSize += b;
                if (b != 0xFF)
                    break;
            }

            if (payloadSize > (ulong)(seiData.Length - offset))
                return;

            var msgLen = (int)payloadSize;
            var payload = seiData.Slice(offset, msgLen);
            offset += msgLen;

            if (payloadType <= uint.MaxValue)
            {
                DispatchSeiPayload((AvcSeiPayloadType)payloadType, payload, context);
            }
        }
    }

    private static void DispatchSeiPayload(
        AvcSeiPayloadType payloadType,
        ReadOnlySpan<byte> payload,
        ExtendedDataSet context)
    {
        switch (payloadType)
        {
            case AvcSeiPayloadType.BUFFERING_PERIOD:
                ParseSeiBufferingPeriod(payload, context);
                break;

            case AvcSeiPayloadType.PIC_TIMING:
                ParseSeiPicTiming(payload, context);
                break;

            case AvcSeiPayloadType.USER_DATA_UNREGISTERED:
                ParseSeiUserDataUnregistered(payload, context);
                break;

            case AvcSeiPayloadType.RECOVERY_POINT:
                ParseSeiRecoveryPoint(payload, context);
                break;

            case AvcSeiPayloadType.FRAME_PACKING_ARRANGEMENT:
                ParseSeiFramePackingArrangement(payload, context);
                break;
        }
    }

    // SEI 0 - buffering_period (ITU-T H.264 Annex D.1.1)
    private static void ParseSeiBufferingPeriod(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(payload);
        if (!reader.TryReadUe(out var spsId) || spsId >= MaxSpsCount)
            return;

        context.LastBufferingPeriodSpsId = (int)spsId;
        if (context.ActiveSpsId < 0 && context.SeqParameterSets[spsId] is not null)
        {
            context.MetadataDirty = true;
        }
    }

    // SEI 1 - pic_timing (ITU-T H.264 Annex D.1.2)
    private static void ParseSeiPicTiming(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        SeqParameterSet? sps = null;
        if ((uint)context.LastBufferingPeriodSpsId < MaxSpsCount)
            sps = context.SeqParameterSets[context.LastBufferingPeriodSpsId];
        sps ??= context.GetActiveSps();

        if (sps is null)
            return;

        var reader = new RbspBitReader(payload);
        if (sps.Vui.CpbDpbDelaysPresentFlag)
        {
            var hrd = sps.Vui.NalHrd ?? sps.Vui.VclHrd;
            if (hrd is null)
                return;

            var delayBits = hrd.CpbRemovalDelayLengthMinus1 + 1L + hrd.DpbOutputDelayLengthMinus1 + 1L;
            if (!reader.TrySkipBits(delayBits))
                return;
        }

        if (!sps.Vui.PicStructPresentFlag ||
            !reader.TryReadBits(4, out var picStruct) ||
            picStruct > 8 ||
            context.PicStruct == (byte)picStruct)
        {
            return;
        }

        context.PicStruct = (byte)picStruct;
        context.MetadataDirty = true;
    }

    // SEI 5 - user_data_unregistered (ITU-T H.264 Annex D.1.6)
    private static void ParseSeiUserDataUnregistered(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        if (payload.Length <= 16 || !string.IsNullOrEmpty(context.EncoderInfo))
            return;

        var uuid = payload[..16];
        var userData = payload[16..];

        var isX264Uuid = uuid.SequenceEqual(X264SeiUuid);
        if (!isX264Uuid && !userData.StartsWith("x264"u8))
            return;

        var end = Math.Min(userData.Length, MaxEncoderInfoLength);
        while (end > 0 && userData[end - 1] is 0x00 or 0x80)
            end--;

        if (end <= 0)
            return;

        context.IsX264 = true;
        context.EncoderInfo = Encoding.UTF8.GetString(userData[..end]);
    }

    // SEI 6 - recovery_point (ITU-T H.264 Annex D.1.7)
    private static void ParseSeiRecoveryPoint(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(payload);
        if (reader.TrySkipUe() && reader.TrySkipBits(4))
        {
            context.HasOpenGopRecoveryPoints = true;
        }
    }

    // SEI 45 - frame_packing_arrangement (ITU-T H.264 Annex D.1.25)
    private static void ParseSeiFramePackingArrangement(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(payload);
        if (!reader.TrySkipUe() || // frame_packing_arrangement_id
            !reader.TryReadBit(out var cancelFlag) ||
            cancelFlag ||
            !reader.TryReadBits(7, out var arrangementType))
        {
            return;
        }

        context.FramePackingArrangementType = (byte)arrangementType;
    }

    private static void FinalizeScanState(
        TSVideoStream stream,
        ExtendedDataSet context,
        bool isEndOfStream = false)
    {
        stream.IsVBR = true;

        var activeSps = context.GetActiveSps();
        if (activeSps is null)
            return;

        if (context.MetadataDirty || string.IsNullOrEmpty(stream.EncodingProfile))
        {
            ApplyStreamMetadata(stream, context, activeSps);
            context.MetadataDirty = false;
        }

        if (!stream.IsInitialized &&
            (isEndOfStream ||
             context.HasConfirmedActiveSps ||
             context.PesPacketsScanned >= MaxInitPesPackets))
        {
            stream.IsInitialized = true;
        }
    }

    private static void ApplyStreamMetadata(TSVideoStream stream, ExtendedDataSet context, SeqParameterSet sps)
    {
        if ((stream.Width == 0 || stream.WidthFromBitstream) && sps.CroppedWidth is > 0 and <= int.MaxValue)
        {
            stream.Width = (int)sps.CroppedWidth;
            stream.WidthFromBitstream = true;
        }

        if ((stream.Height == 0 || stream.HeightFromBitstream) && sps.CroppedHeight is > 0 and <= int.MaxValue)
        {
            stream.Height = (int)sps.CroppedHeight;
            stream.HeightFromBitstream = true;
        }

        if (stream.VideoFormat == TSVideoFormat.Unknown || stream.IsInterlacedFromBitstream)
        {
            stream.IsInterlaced = !sps.FrameMbsOnlyFlag ||
                                  context.FieldPicturesSeen ||
                                  context.PicStruct is 1 or 2 or 3 or 4;
            stream.IsInterlacedFromBitstream = true;
        }

        // H.264 Annex E Eq. E-2 & Table D-1: VUI time_scale counts field/clock ticks (2 ticks per frame).
        if (stream.FrameRateEnumerator == 0 || stream.FrameRateDenominator == 0 || stream.FrameRateFromBitstream)
        {
            var timingApplied = false;
            if (sps.Vui is { TimingInfoPresentFlag: true, NumUnitsInTick: > 0, TimeScale: > 0 })
            {
                var numerator = (ulong)sps.Vui.TimeScale;
                var denominator = sps.Vui.NumUnitsInTick * 2UL;
                var gcd = TSH26XCommon.GreatestCommonDivisor(numerator, denominator);
                if (gcd > 1)
                {
                    numerator /= gcd;
                    denominator /= gcd;
                }

                if (numerator is > 0 and <= int.MaxValue && denominator is > 0 and <= int.MaxValue)
                {
                    stream.FrameRateEnumerator = (int)numerator;
                    stream.FrameRateDenominator = (int)denominator;
                    stream.FrameRateFromBitstream = true;
                    timingApplied = true;
                }
            }

            if (!timingApplied && stream.FrameRateFromBitstream)
            {
                stream.FrameRateEnumerator = 0;
                stream.FrameRateDenominator = 0;
                stream.FrameRateFromBitstream = false;
            }
        }

        if (stream.AspectRatio == TSAspectRatio.Unknown || stream.AspectRatioFromBitstream)
        {
            var resolvedAspect = TSAspectRatio.Unknown;
            if (sps is { CroppedWidth: > 0, CroppedHeight: > 0 })
            {
                var (sarW, sarH) = TSH26XCommon.ResolveSampleAspectRatio(
                    sps.Vui.AspectRatioInfoPresentFlag,
                    sps.Vui.AspectRatioIdc,
                    sps.Vui.SarWidth,
                    sps.Vui.SarHeight);
                var dar = (double)sps.CroppedWidth * sarW / ((double)sps.CroppedHeight * sarH);
                if (Math.Abs(dar - 16.0 / 9.0) < 0.06)
                    resolvedAspect = TSAspectRatio.ASPECT_16_9;
                else if (Math.Abs(dar - 4.0 / 3.0) < 0.06)
                    resolvedAspect = TSAspectRatio.ASPECT_4_3;
                else if (Math.Abs(dar - 2.21) < 0.06)
                    resolvedAspect = TSAspectRatio.ASPECT_2_21;
            }

            if (resolvedAspect != TSAspectRatio.Unknown || stream.AspectRatioFromBitstream)
            {
                stream.AspectRatio = resolvedAspect;
                stream.AspectRatioFromBitstream = resolvedAspect != TSAspectRatio.Unknown;
            }
        }

        stream.EncodingProfile = FormatEncodingProfile(sps.ProfileIdc, sps.Constraints, sps.LevelIdc);

        if (context.HasConfirmedActiveSps)
        {
            context.RecordConfirmedFormat(new AppliedFormatSignature(
                stream.Width,
                stream.Height,
                stream.IsInterlaced,
                stream.FrameRateEnumerator,
                stream.FrameRateDenominator,
                stream.AspectRatio,
                stream.EncodingProfile));
        }
    }

    internal static string FormatEncodingProfile(byte profileIdc, ConstraintFlags constraints, byte levelIdc)
    {
        var profile = profileIdc switch
        {
            44 => "CAVLC 4:4:4 Intra Profile",
            66 => constraints.Set1 ? "Constrained Baseline Profile" : "Baseline Profile",
            77 => "Main Profile",
            83 => constraints.Set5 ? "Scalable Constrained Baseline Profile" : "Scalable Baseline Profile",
            86 => constraints.Set3
                ? "Scalable High Intra Profile"
                : constraints.Set5
                    ? "Scalable Constrained High Profile"
                    : "Scalable High Profile",
            88 => "Extended Profile",
            100 => constraints.Set3 ? "High Intra Profile" : "High Profile",
            110 => constraints.Set3 ? "High 10 Intra Profile" : "High 10 Profile",
            118 => "Multiview High Profile",
            122 => constraints.Set3 ? "High 4:2:2 Intra Profile" : "High 4:2:2 Profile",
            128 => "Stereo High Profile",
            134 => "MFC High Profile",
            135 => "MFC Depth High Profile",
            138 => "Multiview Depth High Profile",
            139 => "Enhanced Multiview Depth High Profile",
            144 => "High 4:4:4 Profile",
            244 => constraints.Set3 ? "High 4:4:4 Intra Profile" : "High 4:4:4 Predictive Profile",
            _ => "Unknown Profile"
        };

        if (levelIdc == 0)
            return profile;

        // ITU-T H.264 Annex A / 7.4.2.1.1:
        // Level 1b is signaled by (level_idc == 11 && constraint_set3_flag == 1) ONLY for profiles 66, 77, 88,
        // and by level_idc == 9 for High / FRExt profiles (where constraint_set3_flag == 1 means Intra profile).
        var isLevel1B = levelIdc == 9 ||
                        (levelIdc == 11 && constraints.Set3 && profileIdc is 66 or 77 or 88);

        var level = isLevel1B
            ? "1b"
            : string.Create(CultureInfo.InvariantCulture, $"{levelIdc / 10}.{levelIdc % 10}");

        return $"{profile} {level}";
    }
}
