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

using System.Text;

namespace BDInfoLib.BDROM;

public static partial class TSCodecMVC
{
    private const int MaxMvcViews = 64;
    private const int MaxMvcOperationPoints = 1024;
    private const int MaxMvcLevelsSignalled = 64;
    private const int MaxOfmdSequences = 64;
    private const int OfmdHeaderBytes = 14;
    private const byte OfmdUndefinedDepthByte = 0x80;
    private const int MaxSeiNestingDepth = 4;

    internal const int MaxQuickScanOfmdPesPackets = 8;

    // Blu-ray 3D Offset Metadata (OFMD) user_data_unregistered UUID:
    // 17ee8c60-f84d-11d9-8cd6-0800200c9a66
    internal static ReadOnlySpan<byte> BlurayOfmdSeiUuid =>
    [
        0x17, 0xEE, 0x8C, 0x60, 0xF8, 0x4D, 0x11, 0xD9,
        0x8C, 0xD6, 0x08, 0x00, 0x20, 0x0C, 0x9A, 0x66
    ];

    private static ReadOnlySpan<byte> OfmdSignature => "OFMD"u8;

    private enum MvcNalUnitType : byte
    {
        CODED_SLICE_NON_IDR = 1,
        CODED_SLICE_DATA_PARTITION_A = 2,
        CODED_SLICE_IDR = 5,
        SEI = 6,
        SEQ_PARAMETER_SET = 7,
        PIC_PARAMETER_SET = 8,
        ACCESS_UNIT_DELIMITER = 9,
        PREFIX_NAL_UNIT = 14,
        SUBSET_SEQ_PARAMETER_SET = 15,
        CODED_SLICE_EXTENSION = 20,
        DEPENDENT_UNIT_DELIMITER = 24
    }

    private enum MvcSeiPayloadType : uint
    {
        BUFFERING_PERIOD = 0,
        PIC_TIMING = 1,
        USER_DATA_UNREGISTERED = 5,
        RECOVERY_POINT = 6,
        MVC_SCALABLE_NESTING = 37,
        VIEW_SCALABILITY_INFO = 38
    }

    internal static bool NeedsQuickScanMetadata(TSVideoStream? stream)
    {
        if (stream is not { StreamType: TSStreamType.MVC_VIDEO, ExtendedData: ExtendedDataSet ctx })
            return false;

        return (!ctx.HasConfirmedActiveSps || !ctx.HasOffsetMetadata) &&
               ctx.PesPacketsScanned < MaxQuickScanOfmdPesPackets;
    }

    internal static void CompleteStreamAtEof(TSVideoStream? stream)
    {
        if (stream is not { StreamType: TSStreamType.MVC_VIDEO })
            return;

        if (stream.ExtendedData is not ExtendedDataSet context)
        {
            context = new ExtendedDataSet();
            stream.ExtendedData = context;
        }

        FinalizeScanState(stream, context, isEndOfStream: true);
        if (!stream.IsInitialized)
            stream.IsInitialized = true;
    }

    internal static void ApplyContainerOffsetSequenceCount(TSVideoStream? stream, int offsetSequenceCount)
    {
        if (stream is not { StreamType: TSStreamType.MVC_VIDEO } || offsetSequenceCount <= 0)
            return;

        if (stream.ExtendedData is not ExtendedDataSet context)
        {
            context = new ExtendedDataSet();
            stream.ExtendedData = context;
        }

        if (offsetSequenceCount > context.ContainerOffsetSequenceCount)
        {
            context.ContainerOffsetSequenceCount = offsetSequenceCount;
            context.RefreshExtendedFormatInfo();
        }
    }

    public static void Scan(TSVideoStream? stream, TSStreamBuffer? buffer, ref string? tag) =>
        Scan(stream, buffer, ref tag, isFullScan: false, isEndOfStream: false);

    public static void Scan(
        TSVideoStream? stream,
        TSStreamBuffer? buffer,
        ref string? tag,
        bool isFullScan,
        bool isEndOfStream = false) =>
        Scan(stream, buffer, ref tag, isFullScan, isEndOfStream, pesPts90KHz: null);

    internal static void Scan(
        TSVideoStream? stream,
        TSStreamBuffer? buffer,
        ref string? tag,
        bool isFullScan,
        bool isEndOfStream,
        ulong? pesPts90KHz)
    {
        if (stream is null || buffer is null)
            return;

        if (stream.ExtendedData is not ExtendedDataSet context)
        {
            context = new ExtendedDataSet();
            stream.ExtendedData = context;
        }

        if (isFullScan && !context.HasFullScanOffsetStats)
        {
            context.HasFullScanOffsetStats = true;
            context.MetadataDirty = true;
        }

        var payloadSpan = buffer.UnreadSpan;
        if (payloadSpan.Length < 4)
        {
            FinalizeScanState(stream, context, isEndOfStream);
            return;
        }

        context.PesPacketsScanned++;
        context.CurrentPesPts90KHz = pesPts90KHz;
        if (pesPts90KHz is { } observedPts)
            context.RecordObservedPesPts(observedPts);
        try
        {
            if (stream.IsInitialized && !isFullScan && !NeedsQuickScanMetadata(stream))
            {
                ScanSliceTagFast(stream, buffer, payloadSpan, context, ref tag);
                return;
            }

            ScanNalStream(context, payloadSpan, ref tag);
            buffer.Seek(payloadSpan.Length, SeekOrigin.Current);

            FinalizeScanState(stream, context, isEndOfStream);
        }
        finally
        {
            context.CurrentPesPts90KHz = null;
        }
    }

    private static bool NeedsLeaderMetadataCheck(ExtendedDataSet context) =>
        !context.HasOffsetMetadata ||
        context.PicStruct == TSCodecAVC.UnknownPicStruct ||
        string.IsNullOrEmpty(context.EncoderInfo);

    private struct FastScanState
    {
        public int ResumeOffset;
        public int DelimiterCount;
        public string? DelimiterFallbackTag;
        public string? NonFirstMbSliceFallbackTag;
    }

    private static void ScanSliceTagFast(
        TSVideoStream stream,
        TSStreamBuffer buffer,
        ReadOnlySpan<byte> payloadSpan,
        ExtendedDataSet context,
        ref string? tag)
    {
        var inspectLeaderMetadata = context.PesPacketsScanned <= TSCodecAVC.MaxLeaderMetadataFrames &&
                                    NeedsLeaderMetadataCheck(context);

        var fastState = default(FastScanState);
        var prefixLength = Math.Min(payloadSpan.Length, TSCodecAVC.FastScanChunkBytes);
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

            var nalType = (MvcNalUnitType)(nalSpan[0] & 0x1F);

            if (nalType is MvcNalUnitType.SUBSET_SEQ_PARAMETER_SET
                or MvcNalUnitType.SEQ_PARAMETER_SET
                or MvcNalUnitType.PIC_PARAMETER_SET)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                ProcessNonVclNalUnit(context, nalType, nalSpan);
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (inspectLeaderMetadata && nalType == MvcNalUnitType.SEI)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                ProcessNonVclNalUnit(context, nalType, nalSpan);
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (nalType is MvcNalUnitType.DEPENDENT_UNIT_DELIMITER or MvcNalUnitType.ACCESS_UNIT_DELIMITER)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                state.DelimiterCount++;
                if (state.DelimiterCount > 1 && (tag is not null || state.DelimiterFallbackTag is not null))
                    break;

                if (state.DelimiterFallbackTag is null)
                    state.DelimiterFallbackTag = TryParseDelimiterPicType(nalType, nalSpan[1..]);

                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (nalType == MvcNalUnitType.PREFIX_NAL_UNIT)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                ProcessPrefixNalUnit(context, nalSpan);
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (!IsMvcVclSliceNal(nalType))
            {
                if (hasNextStartCode)
                    state.ResumeOffset = searchOffset;
                continue;
            }

            if (!hasNextStartCode && !isCompleteBuffer && nalSpan.Length < TSCodecAVC.SliceHeaderMaxBytes)
                return true;

            if (tag is null)
            {
                var sliceTag = TryParseMvcSliceHeader(context, nalSpan, nalType, out var isFirstMbInSlice);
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

        tag ??= state.NonFirstMbSliceFallbackTag ?? state.DelimiterFallbackTag;
        return false;
    }

    private static void ScanNalStream(
        ExtendedDataSet context,
        ReadOnlySpan<byte> data,
        ref string? tag)
    {
        string? delimiterFallbackTag = null;
        string? nonFirstMbSliceFallbackTag = null;
        var delimiterCount = 0;
        var primaryPictureLocked = false;

        var searchOffset = 0;
        while (TSH26XCommon.TryReadNextAnnexBNal(data, ref searchOffset, minNalBytes: 1, out var nalSpan, out _))
        {
            if (nalSpan.IsEmpty || (nalSpan[0] & 0x80) != 0)
                continue;

            var nalType = (MvcNalUnitType)(nalSpan[0] & 0x1F);

            if (nalType is MvcNalUnitType.DEPENDENT_UNIT_DELIMITER or MvcNalUnitType.ACCESS_UNIT_DELIMITER)
            {
                delimiterCount++;
                if (delimiterCount > 1 &&
                    (tag is not null || nonFirstMbSliceFallbackTag is not null || delimiterFallbackTag is not null))
                {
                    tag ??= nonFirstMbSliceFallbackTag ?? delimiterFallbackTag;
                    primaryPictureLocked = true;
                }

                if (!primaryPictureLocked && delimiterFallbackTag is null)
                    delimiterFallbackTag = TryParseDelimiterPicType(nalType, nalSpan[1..]);

                continue;
            }

            if (IsMvcVclSliceNal(nalType))
            {
                var (activeSps, _) = context.GetActiveSpsPair();
                var needFieldCheck = !context.FieldPicturesSeen &&
                                     activeSps is { FrameMbsOnlyFlag: false };

                if ((!primaryPictureLocked && tag is null) || !context.HasConfirmedActiveSps || needFieldCheck)
                {
                    var sliceTag = TryParseMvcSliceHeader(context, nalSpan, nalType, out var isFirstMbInSlice);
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

            ProcessNonVclNalUnit(context, nalType, nalSpan);
        }

        tag ??= nonFirstMbSliceFallbackTag ?? delimiterFallbackTag;
    }

    private static void ProcessNonVclNalUnit(
        ExtendedDataSet context,
        MvcNalUnitType nalType,
        ReadOnlySpan<byte> nalSpan)
    {
        if (nalSpan.Length < 1)
            return;

        var rawPayload = nalSpan[1..];
        switch (nalType)
        {
            case MvcNalUnitType.SUBSET_SEQ_PARAMETER_SET:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSubsetSeqParameterSet);
                break;

            case MvcNalUnitType.SEQ_PARAMETER_SET:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseBaseSeqParameterSet);
                break;

            case MvcNalUnitType.PIC_PARAMETER_SET:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParsePicParameterSet);
                break;

            case MvcNalUnitType.SEI:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSei);
                break;

            case MvcNalUnitType.PREFIX_NAL_UNIT:
                ProcessPrefixNalUnit(context, nalSpan);
                break;
        }
    }

    private static void ProcessPrefixNalUnit(ExtendedDataSet context, ReadOnlySpan<byte> nalSpan)
    {
        context.HasPrefixNalUnits = true;
        if (MvcNalHeaderExtension.TryParse(nalSpan, out var mvcHeader))
        {
            RecordMvcNalExtensionHeader(context, mvcHeader);
        }
    }

    private static void RecordMvcNalExtensionHeader(ExtendedDataSet context, MvcNalHeaderExtension mvcHeader)
    {
        if (context.ActiveViewId != mvcHeader.ViewId && context.ActiveViewId < 0)
        {
            context.ActiveViewId = mvcHeader.ViewId;
            context.MetadataDirty = true;
        }

        if (mvcHeader.AnchorPicFlag)
            context.AnchorFramesSeen = true;
        if (mvcHeader.InterViewFlag)
            context.InterViewFramesSeen = true;
        if (!mvcHeader.NonIdrFlag)
            context.IdrViewComponentsSeen = true;
    }

    private static bool IsMvcVclSliceNal(MvcNalUnitType nalType) =>
        nalType is MvcNalUnitType.CODED_SLICE_EXTENSION
            or MvcNalUnitType.CODED_SLICE_NON_IDR
            or MvcNalUnitType.CODED_SLICE_DATA_PARTITION_A
            or MvcNalUnitType.CODED_SLICE_IDR;

    private static string? TryParseDelimiterPicType(MvcNalUnitType nalType, ReadOnlySpan<byte> rawPayload)
    {
        if (rawPayload.IsEmpty)
            return null;

        if (nalType == MvcNalUnitType.ACCESS_UNIT_DELIMITER)
            return TSCodecAVC.ParseAudPrimaryPicType(rawPayload[0]);

        // NAL 24 (0x18) Dependent Unit Delimiter: either bare delimiter or 3-bit primary_pic_type + stop bit (0bxxx1_0000).
        return (rawPayload[0] & 0x1F) == 0x10
            ? TSCodecAVC.ParseAudPrimaryPicType(rawPayload[0])
            : null;
    }

    // ITU-T H.264 7.3.2.13 & Annex H: slice_layer_extension_rbsp() -> slice_header() when svc_extension_flag == 0
    private static string? TryParseMvcSliceHeader(
        ExtendedDataSet context,
        ReadOnlySpan<byte> nalSpan,
        MvcNalUnitType nalType,
        out bool isFirstMbInSlice)
    {
        isFirstMbInSlice = false;

        ReadOnlySpan<byte> rawSlicePayload;
        if (nalType == MvcNalUnitType.CODED_SLICE_EXTENSION)
        {
            if (!MvcNalHeaderExtension.TryParse(nalSpan, out var mvcHeader))
                return null;

            RecordMvcNalExtensionHeader(context, mvcHeader);
            rawSlicePayload = nalSpan[4..];
        }
        else
        {
            rawSlicePayload = nalSpan[1..];
        }

        if (rawSlicePayload.IsEmpty)
            return null;

        Span<byte> headerRbsp = stackalloc byte[TSCodecAVC.SliceHeaderMaxBytes];
        var sliceSourceLen = Math.Min(rawSlicePayload.Length, TSCodecAVC.SliceHeaderMaxBytes);
        var rbspLen = TSH26XCommon.UnescapeRbsp(rawSlicePayload[..sliceSourceLen], headerRbsp);

        var reader = new RbspBitReader(headerRbsp[..rbspLen]);

        if (!reader.TryReadUe(out var firstMbInSlice) ||
            !reader.TryReadUe(out var sliceType) ||
            !reader.TryReadUe(out var ppsId) ||
            ppsId >= TSCodecAVC.MaxPpsCount)
        {
            return null;
        }

        isFirstMbInSlice = firstMbInSlice == 0;

        // ITU-T H.264 Table 7-6:
        // 0, 5 = P; 1, 6 = B; 2, 7 = I; 3, 8 = SP; 4, 9 = SI
        // Note: In MVC dependent views (Annex H.7.4.3), even IDR/anchor view components (non_idr_flag == 0)
        // commonly use P or B slices via inter-view prediction from the base view in the same access unit.
        var tag = sliceType switch
        {
            0 or 5 or 3 or 8 => "P",
            1 or 6 => "B",
            2 or 7 or 4 or 9 => "I",
            _ => null
        };

        if (tag is null)
            return null;

        if (nalType == MvcNalUnitType.CODED_SLICE_IDR && tag != "I")
            return null;

        TSCodecAVC.SeqParameterSet? activeSps = null;
        if (context.PicParameterSets[ppsId] is { } pps)
        {
            var subsetSps = context.SubsetSeqParameterSets[pps.SpsId];
            var baseSps = subsetSps?.BaseSps ?? context.BaseSeqParameterSets[pps.SpsId];
            if (baseSps is not null)
            {
                activeSps = baseSps;
                var isSubset = subsetSps is not null;
                if ((isFirstMbInSlice || context.ActiveSpsId < 0) &&
                    (context.ActiveSpsId != pps.SpsId || context.ActiveSpsIsSubset != isSubset))
                {
                    context.ActivePpsId = (int)ppsId;
                    context.ActiveSpsId = pps.SpsId;
                    context.ActiveSpsIsSubset = isSubset;
                    context.MetadataDirty = true;
                }
                else if (isFirstMbInSlice)
                {
                    context.ActivePpsId = (int)ppsId;
                }
            }
        }

        activeSps ??= context.GetActiveSpsPair().Sps;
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

    // NAL 15 - subset_seq_parameter_set_rbsp() (ITU-T H.264 7.3.2.1.3 & Annex H.7.3.2.1.4)
    private static void ParseSubsetSeqParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        if (rbsp.Length < 4)
            return;

        var reader = new RbspBitReader(rbsp);
        if (!TSCodecAVC.TryParseSeqParameterSetData(ref reader, out var baseSps) || baseSps is null)
            return;

        IReadOnlyList<ushort> viewIds = [];
        IReadOnlyList<byte> signalledLevels = [];
        IReadOnlyList<MvcVuiOperationPoint> mvcVuiOps = [];

        if (baseSps.ProfileIdc is 118 or 128 or 134)
        {
            // bit_equal_to_one (f(1), must be 1)
            if (!reader.TryReadBit(out var bitEqualToOne) || !bitEqualToOne)
                return;

            if (!TryParseSeqParameterSetMvcExtension(ref reader, out viewIds, out signalledLevels))
                return;

            if (baseSps.ProfileIdc == 134)
            {
                // MFC High Profile (Annex J) carries mfc_format_idc and additional extension syntax before trailing bits.
                if (!reader.ValidateRbspTrailingBits(allowExtensionData: true))
                    return;
            }
            else
            {
                if (!reader.TryReadBit(out var mvcVuiPresent))
                    return;

                if (mvcVuiPresent && !TryParseMvcVuiParametersExtension(ref reader, out mvcVuiOps))
                    return;

                if (!reader.TryReadBit(out var additionalExtension2Flag))
                    return;

                if (!reader.ValidateRbspTrailingBits(allowExtensionData: additionalExtension2Flag))
                    return;
            }
        }
        else if (baseSps.ProfileIdc is 138 or 139 or 135)
        {
            if (!reader.ValidateRbspTrailingBits(allowExtensionData: true))
                return;
        }
        else if (baseSps.ProfileIdc is 83 or 86)
        {
            // SVC (Annex G) subset SPS is not valid for an MVC (0x20) stream.
            return;
        }
        else
        {
            if (!reader.ValidateRbspTrailingBits(allowExtensionData: true))
                return;
        }

        var subsetSps = new SubsetSeqParameterSet(
            BaseSps: baseSps,
            ViewIds: viewIds,
            SignalledLevels: signalledLevels,
            MvcVuiOperationPoints: mvcVuiOps);

        var previous = context.SubsetSeqParameterSets[baseSps.SpsId];
        context.SubsetSeqParameterSets[baseSps.SpsId] = subsetSps;
        context.SubsetBaseSpsTable[baseSps.SpsId] = baseSps;

        if (viewIds.Count > context.ViewCount)
        {
            context.ViewCount = viewIds.Count;
            context.ViewIds = viewIds;
            context.MetadataDirty = true;
        }

        if (previous != subsetSps)
        {
            context.MetadataDirty = true;
        }
    }

    // ITU-T H.264 Annex H.7.3.2.1.4: seq_parameter_set_mvc_extension()
    private static bool TryParseSeqParameterSetMvcExtension(
        ref RbspBitReader reader,
        out IReadOnlyList<ushort> viewIds,
        out IReadOnlyList<byte> signalledLevels)
    {
        viewIds = [];
        signalledLevels = [];

        if (!reader.TryReadUe(out var numViewsMinus1) || numViewsMinus1 >= MaxMvcViews)
            return false;

        var viewCount = (int)numViewsMinus1 + 1;
        var parsedViewIds = new ushort[viewCount];
        for (var i = 0; i < viewCount; i++)
        {
            if (!reader.TryReadUe(out var viewId) || viewId > 1023)
                return false;

            parsedViewIds[i] = (ushort)viewId;
        }

        // Anchor inter-view reference lists for views 1..num_views_minus1
        for (var i = 1; i < viewCount; i++)
        {
            var maxRefs = (uint)Math.Min(15, i);
            if (!reader.TryReadUe(out var numAnchorRefsL0) || numAnchorRefsL0 > maxRefs)
                return false;

            for (var j = 0U; j < numAnchorRefsL0; j++)
            {
                if (!reader.TryReadUe(out var refViewId) || refViewId > 1023)
                    return false;
            }

            if (!reader.TryReadUe(out var numAnchorRefsL1) || numAnchorRefsL1 > maxRefs)
                return false;

            for (var j = 0U; j < numAnchorRefsL1; j++)
            {
                if (!reader.TryReadUe(out var refViewId) || refViewId > 1023)
                    return false;
            }
        }

        // Non-anchor inter-view reference lists for views 1..num_views_minus1
        for (var i = 1; i < viewCount; i++)
        {
            var maxRefs = (uint)Math.Min(15, i);
            if (!reader.TryReadUe(out var numNonAnchorRefsL0) || numNonAnchorRefsL0 > maxRefs)
                return false;

            for (var j = 0U; j < numNonAnchorRefsL0; j++)
            {
                if (!reader.TryReadUe(out var refViewId) || refViewId > 1023)
                    return false;
            }

            if (!reader.TryReadUe(out var numNonAnchorRefsL1) || numNonAnchorRefsL1 > maxRefs)
                return false;

            for (var j = 0U; j < numNonAnchorRefsL1; j++)
            {
                if (!reader.TryReadUe(out var refViewId) || refViewId > 1023)
                    return false;
            }
        }

        if (!reader.TryReadUe(out var numLevelsMinus1) || numLevelsMinus1 >= MaxMvcLevelsSignalled)
            return false;

        var levelCount = (int)numLevelsMinus1 + 1;
        var parsedLevels = new byte[levelCount];
        for (var i = 0; i < levelCount; i++)
        {
            if (!reader.TryReadBits(8, out var levelIdc) ||
                !reader.TryReadUe(out var numApplicableOpsMinus1) ||
                numApplicableOpsMinus1 >= MaxMvcOperationPoints)
            {
                return false;
            }

            parsedLevels[i] = (byte)levelIdc;
            for (var j = 0U; j <= numApplicableOpsMinus1; j++)
            {
                if (!reader.TrySkipBits(3) || // applicable_op_temporal_id[i][j]
                    !reader.TryReadUe(out var numTargetViewsMinus1) ||
                    numTargetViewsMinus1 >= MaxMvcViews)
                {
                    return false;
                }

                for (var k = 0U; k <= numTargetViewsMinus1; k++)
                {
                    if (!reader.TryReadUe(out var targetViewId) || targetViewId > 1023)
                        return false;
                }

                if (!reader.TryReadUe(out var numViewsInOpMinus1) || numViewsInOpMinus1 >= MaxMvcViews)
                    return false;
            }
        }

        viewIds = parsedViewIds;
        signalledLevels = parsedLevels;
        return true;
    }

    // ITU-T H.264 Annex H.14.1: mvc_vui_parameters_extension()
    private static bool TryParseMvcVuiParametersExtension(
        ref RbspBitReader reader,
        out IReadOnlyList<MvcVuiOperationPoint> operationPoints)
    {
        operationPoints = [];

        if (!reader.TryReadUe(out var numOpsMinus1) || numOpsMinus1 >= MaxMvcOperationPoints)
            return false;

        var opCount = (int)numOpsMinus1 + 1;
        var ops = new List<MvcVuiOperationPoint>(opCount);

        for (var i = 0; i < opCount; i++)
        {
            if (!reader.TryReadBits(3, out var temporalId) ||
                !reader.TryReadUe(out var numTargetViewsMinus1) ||
                numTargetViewsMinus1 >= MaxMvcViews)
            {
                return false;
            }

            var targetViewIds = new ushort[(int)numTargetViewsMinus1 + 1];
            for (var j = 0; j < targetViewIds.Length; j++)
            {
                if (!reader.TryReadUe(out var targetViewId) || targetViewId > 1023)
                    return false;

                targetViewIds[j] = (ushort)targetViewId;
            }

            if (!reader.TryReadBit(out var timingPresent))
                return false;

            var numUnitsInTick = 0U;
            var timeScale = 0U;
            var fixedFrameRate = false;
            if (timingPresent)
            {
                if (!reader.TryReadBits(32, out numUnitsInTick) ||
                    !reader.TryReadBits(32, out timeScale) ||
                    !reader.TryReadBit(out fixedFrameRate))
                {
                    return false;
                }
            }

            if (!reader.TryReadBit(out var nalHrdPresent))
                return false;

            TSCodecAVC.HrdParameters? nalHrd = null;
            if (nalHrdPresent && !TSCodecAVC.TryParseHrdParameters(ref reader, out nalHrd))
                return false;

            if (!reader.TryReadBit(out var vclHrdPresent))
                return false;

            TSCodecAVC.HrdParameters? vclHrd = null;
            if (vclHrdPresent && !TSCodecAVC.TryParseHrdParameters(ref reader, out vclHrd))
                return false;

            var lowDelayHrd = false;
            if ((nalHrdPresent || vclHrdPresent) && !reader.TryReadBit(out lowDelayHrd))
                return false;

            if (!reader.TryReadBit(out var picStructPresent))
                return false;

            ops.Add(new MvcVuiOperationPoint(
                TemporalId: (byte)temporalId,
                TargetViewIds: targetViewIds,
                TimingInfoPresentFlag: timingPresent,
                NumUnitsInTick: numUnitsInTick,
                TimeScale: timeScale,
                FixedFrameRateFlag: fixedFrameRate,
                NalHrd: nalHrd,
                VclHrd: vclHrd,
                LowDelayHrdFlag: lowDelayHrd,
                PicStructPresentFlag: picStructPresent));
        }

        operationPoints = ops;
        return true;
    }

    // NAL 7 - seq_parameter_set_rbsp() fallback in case base SPS is present in stream
    private static void ParseBaseSeqParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        if (rbsp.Length < 4)
            return;

        var reader = new RbspBitReader(rbsp);
        if (!TSCodecAVC.TryParseSeqParameterSetData(ref reader, out var sps) ||
            sps is null ||
            !reader.ValidateRbspTrailingBits())
        {
            return;
        }

        var previous = context.BaseSeqParameterSets[sps.SpsId];
        context.BaseSeqParameterSets[sps.SpsId] = sps;
        if (previous != sps)
            context.MetadataDirty = true;
    }

    // NAL 8 - pic_parameter_set_rbsp() (ITU-T H.264 7.3.2.2)
    private static void ParsePicParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        if (!TSCodecAVC.TryParsePicParameterSet(
                rbsp,
                context.SubsetBaseSpsTable,
                context.BaseSeqParameterSets,
                out var pps) ||
            pps is null)
        {
            return;
        }

        context.PicParameterSets[pps.PpsId] = pps;
        context.LastParsedPpsId = pps.PpsId;
        if (context.ActiveSpsId < 0 &&
            (context.SubsetSeqParameterSets[pps.SpsId] is not null || context.BaseSeqParameterSets[pps.SpsId] is not null))
        {
            context.MetadataDirty = true;
        }
    }

    // NAL 6 - sei_rbsp() (ITU-T H.264 7.3.2.3)
    private static void ParseSei(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        var effectiveEnd = rbsp.Length;
        while (effectiveEnd > 0 && rbsp[effectiveEnd - 1] == 0x00)
            effectiveEnd--;

        if (effectiveEnd <= 0 || rbsp[effectiveEnd - 1] != 0x80)
            return;

        effectiveEnd--;
        ParseSeiMessageSequence(rbsp[..effectiveEnd], context, nestingDepth: 0, allowOptionalTrailingStopByte: false);
    }

    private static void ParseSeiMessageSequence(
        ReadOnlySpan<byte> seiData,
        ExtendedDataSet context,
        int nestingDepth,
        bool allowOptionalTrailingStopByte)
    {
        if (nestingDepth > MaxSeiNestingDepth)
            return;

        var offset = 0;
        while (offset < seiData.Length)
        {
            if (allowOptionalTrailingStopByte && seiData[offset] == 0x80)
            {
                var onlyPaddingRemains = true;
                for (var k = offset + 1; k < seiData.Length; k++)
                {
                    if (seiData[k] != 0x00)
                    {
                        onlyPaddingRemains = false;
                        break;
                    }
                }

                if (onlyPaddingRemains)
                    return;
            }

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
                DispatchSeiPayload((MvcSeiPayloadType)payloadType, payload, context, nestingDepth);
            }
        }
    }

    private static void DispatchSeiPayload(
        MvcSeiPayloadType payloadType,
        ReadOnlySpan<byte> payload,
        ExtendedDataSet context,
        int nestingDepth)
    {
        switch (payloadType)
        {
            case MvcSeiPayloadType.BUFFERING_PERIOD:
                ParseSeiBufferingPeriod(payload, context);
                break;

            case MvcSeiPayloadType.PIC_TIMING:
                ParseSeiPicTiming(payload, context);
                break;

            case MvcSeiPayloadType.USER_DATA_UNREGISTERED:
                ParseSeiUserDataUnregistered(payload, context);
                break;

            case MvcSeiPayloadType.RECOVERY_POINT:
                ParseSeiRecoveryPoint(payload, context);
                break;

            case MvcSeiPayloadType.MVC_SCALABLE_NESTING:
                ParseSeiMvcScalableNesting(payload, context, nestingDepth);
                break;

            case MvcSeiPayloadType.VIEW_SCALABILITY_INFO:
                ParseSeiViewScalabilityInfo(payload, context);
                break;
        }
    }

    // SEI 37 - mvc_scalable_nesting (ITU-T H.264 Annex H.7.3.2.3.1 / H.13.1.1)
    private static void ParseSeiMvcScalableNesting(
        ReadOnlySpan<byte> payload,
        ExtendedDataSet context,
        int nestingDepth)
    {
        if (payload.IsEmpty || nestingDepth >= MaxSeiNestingDepth)
            return;

        var reader = new RbspBitReader(payload);
        if (!reader.TryReadBit(out var operationPointFlag))
            return;

        if (!operationPointFlag)
        {
            if (!reader.TryReadBit(out var allViewComponentsInAuFlag))
                return;

            if (!allViewComponentsInAuFlag)
            {
                if (!reader.TryReadUe(out var numViewComponentsMinus1) || numViewComponentsMinus1 >= MaxMvcViews)
                    return;

                for (var i = 0U; i <= numViewComponentsMinus1; i++)
                {
                    if (!reader.TryReadBits(10, out _)) // sei_view_id[i] u(10)
                        return;
                }
            }
        }
        else
        {
            if (!reader.TryReadUe(out var numViewComponentsOpMinus1) || numViewComponentsOpMinus1 >= MaxMvcViews)
                return;

            for (var i = 0U; i <= numViewComponentsOpMinus1; i++)
            {
                if (!reader.TryReadBits(10, out _)) // sei_op_view_id[i] u(10)
                    return;
            }

            if (!reader.TryReadBits(3, out _)) // sei_op_temporal_id u(3)
                return;
        }

        // ITU-T H.264 Annex H.7.3.2.3.1 specifies zero alignment bits (while (!byte_aligned()) sei_nesting_zero_bit).
        // Some real-world Blu-ray 3D encoders (e.g. NTM-3D Big Buck Bunny subtitle demo) emit rbsp_trailing_bits()
        // alignment (a 1 stop-bit followed by 0 bits to the byte boundary, e.g. 0x60 instead of 0x40).
        var remBits = (int)((8 - (reader.BitOffset & 7)) & 7);
        var alignBits = 0U;
        if (remBits > 0 && !reader.TryReadBits(remBits, out alignBits))
            return;

        var nestedByteOffset = (int)(reader.BitOffset >> 3);
        if (nestedByteOffset >= payload.Length)
            return;

        var nestedPayload = payload[nestedByteOffset..];
        if (alignBits != 0)
        {
            var rbspStopAlignment = 1U << (remBits - 1);
            if (alignBits != rbspStopAlignment || !IsWellFormedNestedSeiSequence(nestedPayload))
                return;
        }

        context.HasMvcScalableNestingSei = true;
        ParseSeiMessageSequence(
            nestedPayload,
            context,
            nestingDepth + 1,
            allowOptionalTrailingStopByte: true);
    }

    private static bool IsWellFormedNestedSeiSequence(ReadOnlySpan<byte> seiData)
    {
        if (seiData.IsEmpty)
            return false;

        var offset = 0;
        var messageCount = 0;
        while (offset < seiData.Length)
        {
            if (messageCount > 0 && seiData[offset] == 0x80)
            {
                for (var k = offset + 1; k < seiData.Length; k++)
                {
                    if (seiData[k] != 0x00)
                        return false;
                }

                return true;
            }

            var payloadType = 0UL;
            while (true)
            {
                if (offset >= seiData.Length)
                    return false;

                var b = seiData[offset++];
                payloadType += b;
                if (b != 0xFF)
                    break;
            }

            if (payloadType > uint.MaxValue)
                return false;

            var payloadSize = 0UL;
            while (true)
            {
                if (offset >= seiData.Length)
                    return false;

                var b = seiData[offset++];
                payloadSize += b;
                if (b != 0xFF)
                    break;
            }

            if (payloadSize > (ulong)(seiData.Length - offset))
                return false;

            offset += (int)payloadSize;
            messageCount++;
        }

        return messageCount > 0;
    }

    // SEI 38 - view_scalability_info (ITU-T H.264 Annex H.7.3.2.3.2 / H.13.1.2)
    private static void ParseSeiViewScalabilityInfo(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        if (payload.IsEmpty)
            return;

        var reader = new RbspBitReader(payload);
        if (!reader.TryReadUe(out var numOpsMinus1) || numOpsMinus1 >= MaxMvcOperationPoints)
            return;

        var opCount = (int)numOpsMinus1 + 1;
        if (opCount > context.ViewScalabilityOperationPointCount)
            context.ViewScalabilityOperationPointCount = opCount;
    }

    // SEI 0 - buffering_period (ITU-T H.264 Annex D.1.1)
    private static void ParseSeiBufferingPeriod(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(payload);
        if (!reader.TryReadUe(out var spsId) || spsId >= TSCodecAVC.MaxSpsCount)
            return;

        context.LastBufferingPeriodSpsId = (int)spsId;
        if (context.ActiveSpsId < 0 &&
            (context.SubsetSeqParameterSets[spsId] is not null || context.BaseSeqParameterSets[spsId] is not null))
        {
            context.MetadataDirty = true;
        }
    }

    // SEI 1 - pic_timing (ITU-T H.264 Annex D.1.2 & Annex H MVC VUI extension)
    private static void ParseSeiPicTiming(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        TSCodecAVC.SeqParameterSet? sps = null;
        SubsetSeqParameterSet? subsetSps = null;
        if ((uint)context.LastBufferingPeriodSpsId < TSCodecAVC.MaxSpsCount)
        {
            subsetSps = context.SubsetSeqParameterSets[context.LastBufferingPeriodSpsId];
            sps = subsetSps?.BaseSps ?? context.BaseSeqParameterSets[context.LastBufferingPeriodSpsId];
        }

        if (sps is null)
            (sps, subsetSps) = context.GetActiveSpsPair();

        if (sps is null)
            return;

        var mvcOp = SelectBestMvcVuiOperationPoint(subsetSps, context.ActiveViewId);
        var hrd = sps.Vui.NalHrd ?? sps.Vui.VclHrd ?? mvcOp?.NalHrd ?? mvcOp?.VclHrd;
        var cpbDpbDelaysPresent = sps.Vui.CpbDpbDelaysPresentFlag || (mvcOp?.CpbDpbDelaysPresentFlag ?? false);
        var picStructPresent = sps.Vui.PicStructPresentFlag || (mvcOp?.PicStructPresentFlag ?? false);

        var reader = new RbspBitReader(payload);
        if (cpbDpbDelaysPresent)
        {
            if (hrd is null)
                return;

            var delayBits = hrd.CpbRemovalDelayLengthMinus1 + 1L + hrd.DpbOutputDelayLengthMinus1 + 1L;
            if (!reader.TrySkipBits(delayBits))
                return;
        }

        if (!picStructPresent ||
            !reader.TryReadBits(4, out var picStruct) ||
            picStruct > 8 ||
            context.PicStruct == (byte)picStruct)
        {
            return;
        }

        context.PicStruct = (byte)picStruct;
        context.MetadataDirty = true;
    }

    // SEI 5 - user_data_unregistered (Blu-ray 3D OFMD offset_metadata & encoder identification)
    private static void ParseSeiUserDataUnregistered(ReadOnlySpan<byte> payload, ExtendedDataSet context)
    {
        if (payload.Length <= 16)
            return;

        var uuid = payload[..16];
        var userData = payload[16..];

        if (uuid.SequenceEqual(BlurayOfmdSeiUuid))
        {
            ParseBlurayOffsetMetadata(userData, context);
            return;
        }

        if (!string.IsNullOrEmpty(context.EncoderInfo))
            return;

        var isX264Uuid = uuid.SequenceEqual(TSCodecAVC.X264SeiUuid);
        if (!isX264Uuid && !userData.StartsWith("x264"u8))
            return;

        var end = Math.Min(userData.Length, TSCodecAVC.MaxEncoderInfoLength);
        while (end > 0 && userData[end - 1] is 0x00 or 0x80)
            end--;

        if (end <= 0)
            return;

        context.IsX264 = true;
        context.EncoderInfo = Encoding.UTF8.GetString(userData[..end]);
    }

    // Blu-ray 3D offset_metadata() ("OFMD"):
    //   Bytes 0..3   : "OFMD" (0x4F 0x46 0x4D 0x44)
    //   Byte  4      : marker_bit(1) | reserved(3) | frame_rate(4)
    //   Byte  5      : reserved(5) | PTS[32..30](3)
    //   Bytes 6..7   : marker_bit(1) | PTS[29..15](15)
    //   Bytes 8..9   : marker_bit(1) | PTS[14..0](15)
    //   Byte  10     : marker_bit(1) | reserved(1) | number_of_offset_sequences(6)
    //   Byte  11     : number_of_displayed_frames_in_GOP(8)
    //   Bytes 12..13 : reserved(16)
    //   Bytes 14..   : [number_of_offset_sequences][number_of_displayed_frames_in_GOP]
    //                  where each byte = Plane_offset_direction_flag(1) | Plane_offset_value(7), 0x80 = undefined (-0).
    private static void ParseBlurayOffsetMetadata(ReadOnlySpan<byte> ofmd, ExtendedDataSet context)
    {
        if (ofmd.Length < OfmdHeaderBytes || !ofmd[..4].SequenceEqual(OfmdSignature))
            return;

        // Validate marker bits in PTS and sequence-count header bytes.
        if ((ofmd[6] & 0x80) == 0 || (ofmd[8] & 0x80) == 0)
            return;

        var sequenceCount = ofmd[10] & 0x3F;
        var framesInGop = (int)ofmd[11];
        if (sequenceCount <= 0 || sequenceCount > MaxOfmdSequences || framesInGop <= 0)
            return;

        var matrixBytes = sequenceCount * framesInGop;
        if (ofmd.Length < OfmdHeaderBytes + matrixBytes)
            return;

        var frameRateCode = (TSFrameRate)(ofmd[4] & 0x0F);
        var pts = ((ulong)(ofmd[5] & 0x07) << 30) |
                  ((ulong)(ofmd[6] & 0x7F) << 23) |
                  ((ulong)ofmd[7] << 15) |
                  ((ulong)(ofmd[8] & 0x7F) << 8) |
                  ofmd[9];

        var previousSeqCount = context.OffsetSequenceCount;
        var previousDefinedMask = context.DefinedOffsetPlanesMask;
        var wasPresent = context.HasOffsetMetadata;

        context.HasOffsetMetadata = true;
        context.OffsetMetadataBlockCount++;
        if (sequenceCount > context.OffsetSequenceCount)
            context.OffsetSequenceCount = sequenceCount;
        if (context.OfmdFrameRate == TSFrameRate.Unknown && frameRateCode != TSFrameRate.Unknown)
            context.OfmdFrameRate = frameRateCode;
        context.OffsetMetadataFirstPts ??= pts;

        var dataOffset = OfmdHeaderBytes;
        for (var planeId = 0; planeId < sequenceCount; planeId++)
        {
            var planeSlice = ofmd.Slice(dataOffset, framesInGop);
            dataOffset += framesInGop;

            foreach (var raw in planeSlice)
            {
                if (raw == OfmdUndefinedDepthByte)
                    continue;

                var magnitude = raw & 0x7F;
                var signedOffset = (raw & 0x80) != 0
                    ? (sbyte)(-magnitude)
                    : (sbyte)magnitude;
                context.RecordPlaneOffsetSample(planeId, signedOffset);
            }
        }

        context.OfmdBlocks.Add(new OfmdBlock(
            Pts90KHz: pts,
            EnclosingPesPts90KHz: context.CurrentPesPts90KHz,
            FrameRate: frameRateCode,
            SequenceCount: (byte)sequenceCount,
            FramesInGop: (byte)framesInGop,
            RawMatrix: ofmd.Slice(OfmdHeaderBytes, matrixBytes).ToArray()));

        if (!wasPresent ||
            context.OffsetSequenceCount != previousSeqCount ||
            (context.HasFullScanOffsetStats && context.DefinedOffsetPlanesMask != previousDefinedMask))
        {
            context.MetadataDirty = true;
        }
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

    private static MvcVuiOperationPoint? SelectBestMvcVuiOperationPoint(
        SubsetSeqParameterSet? subsetSps,
        int activeViewId)
    {
        if (subsetSps is not { MvcVuiOperationPoints.Count: > 0 })
            return null;

        if (activeViewId >= 0)
        {
            var targetId = (ushort)activeViewId;
            foreach (var op in subsetSps.MvcVuiOperationPoints)
            {
                foreach (var viewId in op.TargetViewIds)
                {
                    if (viewId == targetId)
                        return op;
                }
            }
        }

        return subsetSps.MvcVuiOperationPoints[^1];
    }

    private static void FinalizeScanState(
        TSVideoStream stream,
        ExtendedDataSet context,
        bool isEndOfStream = false)
    {
        stream.IsVBR = true;
        context.RefreshExtendedFormatInfo();

        var (activeSps, activeSubset) = context.GetActiveSpsPair();
        if (activeSps is null)
        {
            if (!stream.IsInitialized &&
                (isEndOfStream || context.PesPacketsScanned >= TSCodecAVC.MaxInitPesPackets))
            {
                stream.IsInitialized = true;
            }
            return;
        }

        if (context.MetadataDirty || string.IsNullOrEmpty(stream.EncodingProfile))
        {
            ApplyStreamMetadata(stream, context, activeSps, activeSubset);
            context.MetadataDirty = false;
        }

        if (!stream.IsInitialized &&
            (isEndOfStream ||
             context.HasConfirmedActiveSps ||
             context.PesPacketsScanned >= TSCodecAVC.MaxInitPesPackets))
        {
            stream.IsInitialized = true;
        }
    }

    private static void ApplyStreamMetadata(
        TSVideoStream stream,
        ExtendedDataSet context,
        TSCodecAVC.SeqParameterSet sps,
        SubsetSeqParameterSet? subsetSps)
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

        var mvcOp = SelectBestMvcVuiOperationPoint(subsetSps, context.ActiveViewId);

        if (stream.FrameRateEnumerator == 0 || stream.FrameRateDenominator == 0 || stream.FrameRateFromBitstream)
        {
            var timingApplied = false;
            var numUnitsInTick = 0U;
            var timeScale = 0U;

            if (sps.Vui is { TimingInfoPresentFlag: true, NumUnitsInTick: > 0, TimeScale: > 0 })
            {
                numUnitsInTick = sps.Vui.NumUnitsInTick;
                timeScale = sps.Vui.TimeScale;
            }
            else if (mvcOp is { TimingInfoPresentFlag: true, NumUnitsInTick: > 0, TimeScale: > 0 })
            {
                numUnitsInTick = mvcOp.NumUnitsInTick;
                timeScale = mvcOp.TimeScale;
            }

            if (numUnitsInTick > 0 && timeScale > 0)
            {
                var numerator = (ulong)timeScale;
                var denominator = numUnitsInTick * 2UL;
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
            else if (context.OfmdFrameRate != TSFrameRate.Unknown)
            {
                var (enumVal, denomVal) = ResolveFrameRateFromCode(context.OfmdFrameRate);
                if (enumVal > 0 && denomVal > 0)
                {
                    stream.FrameRateEnumerator = enumVal;
                    stream.FrameRateDenominator = denomVal;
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

        var effectiveLevelIdc = sps.LevelIdc;
        if (effectiveLevelIdc == 0 && subsetSps is { SignalledLevels.Count: > 0 })
            effectiveLevelIdc = subsetSps.SignalledLevels[0];

        stream.EncodingProfile = TSCodecAVC.FormatEncodingProfile(sps.ProfileIdc, sps.Constraints, effectiveLevelIdc);
        context.RefreshExtendedFormatInfo();

        if (context.HasConfirmedActiveSps)
        {
            context.RecordConfirmedFormat(new TSCodecAVC.AppliedFormatSignature(
                stream.Width,
                stream.Height,
                stream.IsInterlaced,
                stream.FrameRateEnumerator,
                stream.FrameRateDenominator,
                stream.AspectRatio,
                stream.EncodingProfile));
        }
    }

    private static (int Enumerator, int Denominator) ResolveFrameRateFromCode(TSFrameRate frameRate) =>
        frameRate switch
        {
            TSFrameRate.FRAMERATE_23_976 => (24000, 1001),
            TSFrameRate.FRAMERATE_24 => (24000, 1000),
            TSFrameRate.FRAMERATE_25 => (25000, 1000),
            TSFrameRate.FRAMERATE_29_97 => (30000, 1001),
            TSFrameRate.FRAMERATE_50 => (50000, 1000),
            TSFrameRate.FRAMERATE_59_94 => (60000, 1001),
            _ => (0, 0)
        };

    private static (ulong TickNumerator, ulong TickDenominator) ResolveFrameDurationTicks90KHz(TSFrameRate frameRate) =>
        frameRate switch
        {
            TSFrameRate.FRAMERATE_23_976 => (15015UL, 4UL),
            TSFrameRate.FRAMERATE_24 => (3750UL, 1UL),
            TSFrameRate.FRAMERATE_25 => (3600UL, 1UL),
            TSFrameRate.FRAMERATE_29_97 => (3003UL, 1UL),
            TSFrameRate.FRAMERATE_50 => (1800UL, 1UL),
            TSFrameRate.FRAMERATE_59_94 => (3003UL, 2UL),
            _ => (0UL, 1UL)
        };
}
