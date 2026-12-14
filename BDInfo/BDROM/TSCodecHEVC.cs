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

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BDInfoLib.BDROM;

public static class TSCodecHEVC
{
    private const int MaxVpsCount = 16;
    private const int MaxSpsCount = 16;
    private const int MaxPpsCount = 64;
    private const int MaxSubLayersMinus1 = 6;
    private const int MaxLayerSetsMinus1 = 1023;
    private const int MaxHrdParameterSets = 1024;
    private const int MaxShortTermRpsCount = 64;
    private const int MaxDpbSize = 16;
    private const int MaxLongTermRefPicsSps = 32;
    private const int MaxTileColumnsMinus1 = 63;
    private const int MaxTileRowsMinus1 = 63;
    private const int MaxCpbCountMinus1 = 31;

    private const int FastScanChunkBytes = 4096;
    private const int SliceHeaderMaxBytes = 64;
    private const int MaxInitPesPackets = 64;
    private const int MaxLeaderMetadataFrames = 300;
    private const int MaxEncoderInfoLength = 2048;

    private const byte UnknownPicStruct = 0xFF;
    private const byte UnspecifiedTransferCharacteristic = 2;
    private const byte TransferCharacteristicPq = 16;
    private const byte TransferCharacteristicHlg = 18;
    private const byte ColourPrimariesBt2020 = 9;

    private const byte DolbyVisionRpuNalPrefix = 0x19;
    private const byte DolbyVisionStandardRpuType = 2;
    private const byte MpegTsRegistrationDescriptorTag = 0x05;
    private const byte MpegTsDoviStreamDescriptorTag = 0xB0;
    private const ushort UhdBdDolbyVisionElPid = 0x1015; // 4117

    private const byte ItuTt35CountryCodeUs = 0xB5;
    private const byte ItuTt35CountryCodeExtension = 0xFF;
    private const ushort ItuTt35ProviderSamsungHdr10Plus = 0x003C;
    private const ushort ItuTt35ProviderOrientedHdr10Plus = 0x0001;
    private const byte Hdr10PlusApplicationIdentifier = 4;
    private const ushort ItuTt35ProviderDolby = 0x003B;
    private const uint ItuTt35ProviderOrientedDolbyVision = 0x00000800;

    private static ReadOnlySpan<byte> DoviFormatIdentifier => "DOVI"u8;

    // x265 user_data_unregistered UUID: 2ca2de09-b517-47db-bb55-a4fe7fc2fc4e
    private static ReadOnlySpan<byte> X265SeiUuid =>
    [
        0x2C, 0xA2, 0xDE, 0x09, 0xB5, 0x17, 0x47, 0xDB,
        0xBB, 0x55, 0xA4, 0xFE, 0x7F, 0xC2, 0xFC, 0x4E
    ];

    private enum HevcNalUnitType : byte
    {
        TRAIL_N = 0,
        RASL_R = 9,
        BLA_W_LP = 16,
        RSV_IRAP_VCL23 = 23,
        VPS_NUT = 32,
        SPS_NUT = 33,
        PPS_NUT = 34,
        AUD_NUT = 35,
        EOS_NUT = 36,
        EOB_NUT = 37,
        PREFIX_SEI_NUT = 39,
        SUFFIX_SEI_NUT = 40,
        DOLBY_VISION_RPU = 62,
        DOLBY_VISION_EL = 63
    }

    private enum HevcSeiPayloadType : uint
    {
        BUFFERING_PERIOD = 0,
        PIC_TIMING = 1,
        USER_DATA_REGISTERED_ITU_T_T35 = 4,
        USER_DATA_UNREGISTERED = 5,
        RECOVERY_POINT = 6,
        ACTIVE_PARAMETER_SETS = 129,
        MASTERING_DISPLAY_COLOUR_VOLUME = 137,
        CONTENT_LIGHT_LEVEL_INFO = 144,
        ALTERNATIVE_TRANSFER_CHARACTERISTICS = 147
    }

    internal readonly record struct MasteringDisplayPreset(
        byte Code,
        ushort Gx,
        ushort Gy,
        ushort Bx,
        ushort By,
        ushort Rx,
        ushort Ry,
        ushort Wx,
        ushort Wy);

    private static readonly MasteringDisplayPreset[] MasteringDisplayPresets =
    [
        new(Code: 1, Gx: 15000, Gy: 30000, Bx: 7500, By: 3000, Rx: 32000, Ry: 16500, Wx: 15635, Wy: 16450), // BT.709
        new(Code: 9, Gx: 8500, Gy: 39850, Bx: 6550, By: 2300, Rx: 35400, Ry: 14600, Wx: 15635, Wy: 16450), // BT.2020
        new(Code: 11, Gx: 13250, Gy: 34500, Bx: 7500, By: 3000, Rx: 34000, Ry: 16000, Wx: 15700, Wy: 17550), // DCI P3
        new(Code: 12, Gx: 13250, Gy: 34500, Bx: 7500, By: 3000, Rx: 34000, Ry: 16000, Wx: 15635,
            Wy: 16450) // Display P3
    ];

    internal readonly record struct HrdSchedSelEntry(
        ulong BitRateValue,
        ulong CpbSizeValue,
        bool CbrFlag);

    internal sealed record SubLayerHrdParameters(
        IReadOnlyList<HrdSchedSelEntry> SchedSel);

    internal sealed record HrdCommonParameters(
        bool NalHrdParametersPresentFlag,
        bool VclHrdParametersPresentFlag,
        bool SubPicHrdParamsPresentFlag,
        byte BitRateScale,
        byte CpbSizeScale,
        byte DuCpbRemovalDelayIncrementLengthMinus1,
        byte DpbOutputDelayDuLengthMinus1,
        byte InitialCpbRemovalDelayLengthMinus1,
        byte AuCpbRemovalDelayLengthMinus1,
        byte DpbOutputDelayLengthMinus1);

    internal sealed record VuiParameters(
        SubLayerHrdParameters? NalHrd,
        SubLayerHrdParameters? VclHrd,
        HrdCommonParameters? HrdCommon,
        uint NumUnitsInTick,
        uint TimeScale,
        uint NumTicksPocDiffOneMinus1,
        uint ElementalDurationInTcMinus1,
        ushort SarWidth,
        ushort SarHeight,
        byte AspectRatioIdc,
        byte VideoFormat,
        byte VideoFullRangeFlag,
        byte ColourPrimaries,
        byte TransferCharacteristics,
        byte MatrixCoefficients,
        bool AspectRatioInfoPresentFlag,
        bool VideoSignalTypePresentFlag,
        bool FieldSeqFlag,
        bool FrameFieldInfoPresentFlag,
        bool ColourDescriptionPresentFlag,
        bool TimingInfoPresentFlag,
        bool PocProportionalToTimingFlag,
        bool HasFixedElementalDuration)
    {
        internal static VuiParameters Default { get; } = new(
            NalHrd: null,
            VclHrd: null,
            HrdCommon: null,
            NumUnitsInTick: 0,
            TimeScale: 0,
            NumTicksPocDiffOneMinus1: 0,
            ElementalDurationInTcMinus1: 0,
            SarWidth: 0,
            SarHeight: 0,
            AspectRatioIdc: 0,
            VideoFormat: 5,
            VideoFullRangeFlag: 0,
            ColourPrimaries: 2,
            TransferCharacteristics: UnspecifiedTransferCharacteristic,
            MatrixCoefficients: 2,
            AspectRatioInfoPresentFlag: false,
            VideoSignalTypePresentFlag: false,
            FieldSeqFlag: false,
            FrameFieldInfoPresentFlag: false,
            ColourDescriptionPresentFlag: false,
            TimingInfoPresentFlag: false,
            PocProportionalToTimingFlag: false,
            HasFixedElementalDuration: false);
    }

    internal readonly record struct ProfileTierLevelInfo(
        byte ProfileSpace,
        bool TierFlag,
        byte ProfileIdc,
        uint ProfileCompatibilityFlags,
        byte LevelIdc,
        bool ProgressiveSourceFlag,
        bool InterlacedSourceFlag,
        bool FrameOnlyConstraintFlag);

    internal sealed record VideoParameterSet(
        byte VpsId,
        byte VpsMaxSubLayersMinus1,
        ushort NumLayerSetsMinus1,
        bool TimingInfoPresentFlag = false,
        uint NumUnitsInTick = 0,
        uint TimeScale = 0,
        bool PocProportionalToTimingFlag = false,
        uint NumTicksPocDiffOneMinus1 = 0,
        bool HasFixedElementalDuration = false,
        uint ElementalDurationInTcMinus1 = 0);

    internal sealed record SeqParameterSet(
        byte SpsId,
        byte VpsId,
        ProfileTierLevelInfo ProfileTierLevel,
        VuiParameters Vui,
        uint PicWidthInLumaSamples,
        uint PicHeightInLumaSamples,
        uint ConfWinLeftOffset,
        uint ConfWinRightOffset,
        uint ConfWinTopOffset,
        uint ConfWinBottomOffset,
        byte ChromaFormatIdc,
        bool SeparateColourPlaneFlag,
        byte Log2MaxPicOrderCntLsbMinus4,
        byte BitDepthLumaMinus8,
        byte BitDepthChromaMinus8)
    {
        internal bool NalHrdBpPresentFlag => Vui.NalHrd is not null;
        internal bool VclHrdBpPresentFlag => Vui.VclHrd is not null;
        internal bool CpbDpbDelaysPresentFlag =>
            Vui.HrdCommon is { NalHrdParametersPresentFlag: true } or { VclHrdParametersPresentFlag: true };
        internal byte ChromaArrayType => SeparateColourPlaneFlag ? (byte)0 : ChromaFormatIdc;

        internal uint CroppedWidth
        {
            get
            {
                var subWidthC = ChromaArrayType is 1 or 2 ? 2U : 1U;
                var crop = ((ulong)ConfWinLeftOffset + ConfWinRightOffset) * subWidthC;
                return crop < PicWidthInLumaSamples ? PicWidthInLumaSamples - (uint)crop : PicWidthInLumaSamples;
            }
        }

        internal uint CroppedHeight
        {
            get
            {
                var subHeightC = ChromaArrayType == 1 ? 2U : 1U;
                var crop = ((ulong)ConfWinTopOffset + ConfWinBottomOffset) * subHeightC;
                return crop < PicHeightInLumaSamples ? PicHeightInLumaSamples - (uint)crop : PicHeightInLumaSamples;
            }
        }
    }

    internal sealed record PicParameterSet(
        byte PpsId,
        byte SpsId,
        byte NumRefIdxL0DefaultActiveMinus1,
        byte NumRefIdxL1DefaultActiveMinus1,
        byte NumExtraSliceHeaderBits,
        bool DependentSliceSegmentsEnabledFlag);

    internal enum DolbyVisionElType : byte
    {
        NONE = 0,
        MEL = 1,
        FEL = 2
    }

    internal enum Hdr10PlusProfile : byte
    {
        None = 0,
        ProfileA = 1,
        ProfileB = 2
    }

    internal readonly record struct AppliedFormatSignature(
        int Width,
        int Height,
        bool IsInterlaced,
        int FrameRateEnumerator,
        int FrameRateDenominator,
        TSAspectRatio AspectRatio,
        string EncodingProfile,
        byte ChromaFormatIdc,
        byte BitDepthLumaMinus8);

    internal sealed class ExtendedDataSet
    {
        private AppliedFormatSignature? _lastConfirmedFormat;

        internal VideoParameterSet?[] VideoParamSets { get; } = new VideoParameterSet?[MaxVpsCount];
        internal SeqParameterSet?[] SeqParameterSets { get; } = new SeqParameterSet?[MaxSpsCount];
        internal PicParameterSet?[] PicParameterSets { get; } = new PicParameterSet?[MaxPpsCount];

        internal int ActiveSpsId { get; set; } = -1;
        internal int ActivePpsId { get; set; } = -1;
        internal int LastParsedPpsId { get; set; } = -1;
        internal int LastBufferingPeriodSpsId { get; set; } = -1;

        internal string MasteringDisplayColorPrimaries { get; set; } = string.Empty;
        internal string MasteringDisplayLuminance { get; set; } = string.Empty;
        internal uint MasteringDisplayMaxLuminanceNits { get; set; }
        internal uint MaximumContentLightLevel { get; set; }
        internal uint MaximumFrameAverageLightLevel { get; set; }
        internal bool LightLevelAvailable { get; set; }

        internal byte PreferredTransferCharacteristics { get; set; } = UnspecifiedTransferCharacteristic;

        internal bool IsHdr10Plus { get; set; }
        internal bool HasHdr10PlusApplicationVersion { get; set; }
        internal byte Hdr10PlusApplicationVersion { get; set; }
        internal Hdr10PlusProfile Hdr10PlusProfile { get; set; }
        internal bool IsDolbyVision { get; set; }
        internal bool HasTrustedDoviSignaling { get; set; }
        internal bool HasDolbyVisionEnhancementLayer { get; set; }
        internal bool SawCandidateEnhancementNal { get; set; }
        internal DolbyVisionElType DolbyVisionElType { get; set; }
        internal byte DolbyVisionProfile { get; set; }
        internal byte DolbyVisionLevel { get; set; }
        internal byte DolbyVisionBlCompatibilityId { get; set; }

        internal byte PicStruct { get; set; } = UnknownPicStruct;
        internal byte SourceScanType { get; set; } = 0xFF;
        internal bool DuplicateFlag { get; set; }

        internal bool HasOpenGopRecoveryPoints { get; set; }
        internal int LastRecoveryPocCnt { get; set; }
        internal bool RecoveryExactMatchFlag { get; set; }
        internal bool RecoveryBrokenLinkFlag { get; set; }

        internal bool IsX265 { get; set; }
        internal string EncoderInfo { get; set; } = string.Empty;

        internal int PesPacketsScanned { get; set; }
        internal int PicturesSeen { get; set; }
        internal int FormatChangeCount { get; private set; }
        internal bool FirstAccessUnitCompleted { get; set; }
        internal bool DescriptorsChecked { get; set; }
        internal bool MetadataDirty { get; set; }

        internal List<string> ExtendedFormatInfo { get; set; } = [];

        internal bool HasConfirmedActiveSps =>
            (uint)ActiveSpsId < MaxSpsCount && SeqParameterSets[ActiveSpsId] is not null;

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

    private static bool TrySkipDoviCoef(ref RbspBitReader reader, uint coefDataType, uint coefLog2Denom) =>
        coefDataType switch
        {
            0 => coefLog2Denom <= 32 && reader.TrySkipUe() && reader.TrySkipBits(coefLog2Denom),
            1 => reader.TrySkipBits(32),
            _ => false
        };

    private static bool TryReadDoviUeCoef(
        ref RbspBitReader reader,
        uint coefDataType,
        uint coefLog2Denom,
        out uint intPart,
        out uint fracPart)
    {
        intPart = 0;
        fracPart = 0;

        switch (coefDataType)
        {
            case 0:
                if (coefLog2Denom > 32 || !reader.TryReadUe(out intPart))
                    return false;

                return coefLog2Denom == 0 || reader.TryReadBits((int)coefLog2Denom, out fracPart);

            case 1:
                return reader.TryReadBits(32, out fracPart);

            default:
                return false;
        }
    }

    public static bool IsDolbyVisionStream(TSStream? stream) =>
        stream is TSVideoStream { ExtendedData: ExtendedDataSet { IsDolbyVision: true } };

    internal static bool NeedsQuickScanMetadata(TSVideoStream? stream) =>
        stream is { StreamType: TSStreamType.HEVC_VIDEO, ExtendedData: ExtendedDataSet context } &&
        context.PesPacketsScanned < MaxInitPesPackets &&
        NeedsLeaderMetadataCheck(context);

    internal static void CompleteStreamAtEof(TSVideoStream? stream)
    {
        if (stream is { StreamType: TSStreamType.HEVC_VIDEO, IsInitialized: false, ExtendedData: ExtendedDataSet context })
        {
            FinalizeScanState(stream, context, isEndOfStream: true);
        }
    }

    internal static void PropagateBaseLayerMetadata(TSVideoStream? baseStream, TSVideoStream? enhancementStream)
    {
        if (baseStream is not { StreamType: TSStreamType.HEVC_VIDEO, ExtendedData: ExtendedDataSet baseCtx } ||
            enhancementStream is not { StreamType: TSStreamType.HEVC_VIDEO, ExtendedData: ExtendedDataSet elCtx } ||
            !elCtx.IsDolbyVision)
        {
            return;
        }

        if (elCtx.MasteringDisplayMaxLuminanceNits == 0 && baseCtx.MasteringDisplayMaxLuminanceNits > 0)
        {
            elCtx.MasteringDisplayMaxLuminanceNits = baseCtx.MasteringDisplayMaxLuminanceNits;
            if (elCtx.GetActiveSps() is { } elSps)
            {
                ApplyStreamMetadata(enhancementStream, elCtx, elSps);
            }
        }
    }

    internal static void SyncToPlaylistStream(TSVideoStream? source, TSVideoStream? target)
    {
        if (source is not { StreamType: TSStreamType.HEVC_VIDEO } ||
            target is not { StreamType: TSStreamType.HEVC_VIDEO } ||
            ReferenceEquals(source, target))
        {
            return;
        }

        if (source.ExtendedData is not ExtendedDataSet srcCtx || srcCtx.GetActiveSps() is not { } srcActiveSps)
            return;

        if (!string.IsNullOrEmpty(source.EncodingProfile) && target.EncodingProfile != source.EncodingProfile)
            target.EncodingProfile = source.EncodingProfile;

        if ((target.Width == 0 || target.WidthFromBitstream) && source.Width > 0)
        {
            target.Width = source.Width;
            target.WidthFromBitstream = true;
        }

        if ((target.Height == 0 || target.HeightFromBitstream) && source.Height > 0)
        {
            target.Height = source.Height;
            target.HeightFromBitstream = true;
        }

        if (target.VideoFormat == TSVideoFormat.Unknown || target.IsInterlacedFromBitstream)
        {
            target.IsInterlaced = source.IsInterlaced;
            target.IsInterlacedFromBitstream = true;
        }

        if (target.FrameRateEnumerator == 0 || target.FrameRateDenominator == 0 || target.FrameRateFromBitstream)
        {
            if (source is { FrameRateEnumerator: > 0, FrameRateDenominator: > 0 })
            {
                target.FrameRateEnumerator = source.FrameRateEnumerator;
                target.FrameRateDenominator = source.FrameRateDenominator;
                target.FrameRateFromBitstream = true;
            }
            else if (target.FrameRateFromBitstream)
            {
                target.FrameRateEnumerator = 0;
                target.FrameRateDenominator = 0;
                target.FrameRateFromBitstream = false;
            }
        }

        if (target.AspectRatio == TSAspectRatio.Unknown || target.AspectRatioFromBitstream)
        {
            target.AspectRatio = source.AspectRatio;
            target.AspectRatioFromBitstream = source.AspectRatio != TSAspectRatio.Unknown;
        }

        if (target.ExtendedData is not ExtendedDataSet dstCtx || dstCtx.GetActiveSps() is null)
        {
            target.ExtendedData = srcCtx;
            return;
        }

        if (ReferenceEquals(srcCtx, dstCtx))
            return;

        var changed = false;
        if (srcCtx.HasConfirmedActiveSps &&
            (!dstCtx.HasConfirmedActiveSps || dstCtx.GetActiveSps() != srcActiveSps))
        {
            dstCtx.SeqParameterSets[srcActiveSps.SpsId] = srcActiveSps;
            dstCtx.ActiveSpsId = srcActiveSps.SpsId;
            changed = true;
        }

        dstCtx.AbsorbFormatHistory(srcCtx);
        if (srcCtx.IsDolbyVision && !dstCtx.IsDolbyVision)
        {
            dstCtx.IsDolbyVision = true;
            changed = true;
        }

        if (srcCtx.HasDolbyVisionEnhancementLayer && !dstCtx.HasDolbyVisionEnhancementLayer)
        {
            dstCtx.HasDolbyVisionEnhancementLayer = true;
            changed = true;
        }

        if (srcCtx.DolbyVisionElType > dstCtx.DolbyVisionElType)
        {
            dstCtx.DolbyVisionElType = srcCtx.DolbyVisionElType;
            changed = true;
        }

        if (dstCtx.DolbyVisionProfile == 0 && srcCtx.DolbyVisionProfile > 0)
        {
            dstCtx.DolbyVisionProfile = srcCtx.DolbyVisionProfile;
            changed = true;
        }

        if (dstCtx.DolbyVisionLevel == 0 && srcCtx.DolbyVisionLevel > 0)
        {
            dstCtx.DolbyVisionLevel = srcCtx.DolbyVisionLevel;
            changed = true;
        }

        if (srcCtx.IsHdr10Plus)
        {
            if (!dstCtx.IsHdr10Plus)
            {
                dstCtx.IsHdr10Plus = true;
                dstCtx.Hdr10PlusApplicationVersion = srcCtx.Hdr10PlusApplicationVersion;
                dstCtx.HasHdr10PlusApplicationVersion = srcCtx.HasHdr10PlusApplicationVersion;
                changed = true;
            }
            else if (srcCtx.HasHdr10PlusApplicationVersion &&
                     (!dstCtx.HasHdr10PlusApplicationVersion ||
                      srcCtx.Hdr10PlusApplicationVersion > dstCtx.Hdr10PlusApplicationVersion))
            {
                dstCtx.Hdr10PlusApplicationVersion = srcCtx.Hdr10PlusApplicationVersion;
                dstCtx.HasHdr10PlusApplicationVersion = true;
                changed = true;
            }

            if (srcCtx.Hdr10PlusProfile > dstCtx.Hdr10PlusProfile)
            {
                dstCtx.Hdr10PlusProfile = srcCtx.Hdr10PlusProfile;
                changed = true;
            }
        }

        if (dstCtx.MasteringDisplayMaxLuminanceNits == 0 && srcCtx.MasteringDisplayMaxLuminanceNits > 0)
        {
            dstCtx.MasteringDisplayMaxLuminanceNits = srcCtx.MasteringDisplayMaxLuminanceNits;
            changed = true;
        }

        if (string.IsNullOrEmpty(dstCtx.MasteringDisplayColorPrimaries) &&
            !string.IsNullOrEmpty(srcCtx.MasteringDisplayColorPrimaries))
        {
            dstCtx.MasteringDisplayColorPrimaries = srcCtx.MasteringDisplayColorPrimaries;
            dstCtx.MasteringDisplayLuminance = srcCtx.MasteringDisplayLuminance;
            changed = true;
        }

        if (!dstCtx.LightLevelAvailable && srcCtx.LightLevelAvailable)
        {
            dstCtx.MaximumContentLightLevel = srcCtx.MaximumContentLightLevel;
            dstCtx.MaximumFrameAverageLightLevel = srcCtx.MaximumFrameAverageLightLevel;
            dstCtx.LightLevelAvailable = true;
            changed = true;
        }

        if (dstCtx.PicStruct == UnknownPicStruct && srcCtx.PicStruct != UnknownPicStruct)
        {
            dstCtx.PicStruct = srcCtx.PicStruct;
            dstCtx.SourceScanType = srcCtx.SourceScanType;
            dstCtx.DuplicateFlag = srcCtx.DuplicateFlag;
            changed = true;
        }

        if (!dstCtx.HasOpenGopRecoveryPoints && srcCtx.HasOpenGopRecoveryPoints)
        {
            dstCtx.HasOpenGopRecoveryPoints = true;
            dstCtx.LastRecoveryPocCnt = srcCtx.LastRecoveryPocCnt;
            dstCtx.RecoveryExactMatchFlag = srcCtx.RecoveryExactMatchFlag;
            dstCtx.RecoveryBrokenLinkFlag = srcCtx.RecoveryBrokenLinkFlag;
        }

        if (!dstCtx.IsX265 && srcCtx.IsX265)
        {
            dstCtx.IsX265 = true;
        }

        if (string.IsNullOrEmpty(dstCtx.EncoderInfo) && !string.IsNullOrEmpty(srcCtx.EncoderInfo))
        {
            dstCtx.EncoderInfo = srcCtx.EncoderInfo;
        }

        if (changed && dstCtx.GetActiveSps() is { } dstSps)
        {
            ApplyStreamMetadata(target, dstCtx, dstSps);
        }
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

        if (!context.DescriptorsChecked)
        {
            InspectStreamDescriptors(stream, context);
            context.DescriptorsChecked = true;
        }

        var availableLong = buffer.Length - buffer.Position;
        if (availableLong is <= 4 or > int.MaxValue)
        {
            FinalizeScanState(stream, context, isEndOfStream);
            return;
        }

        var totalBytes = (int)availableLong;
        context.PesPacketsScanned++;

        if (!isFullScan && stream.IsInitialized && context.FirstAccessUnitCompleted)
        {
            ScanSliceTagFast(stream, buffer, totalBytes, context, ref tag);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var bytesRead = buffer.Read(rented.AsSpan(0, totalBytes));
            if (bytesRead > 4)
            {
                ScanNalStream(
                    stream,
                    context,
                    rented.AsSpan(0, bytesRead),
                    sliceOnly: false,
                    countPictures: !stream.IsInitialized,
                    ref tag);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        if (context.MetadataDirty || !stream.IsInitialized)
        {
            FinalizeScanState(stream, context, isEndOfStream);
        }
    }

    private static void ScanSliceTagFast(
        TSVideoStream stream,
        TSStreamBuffer buffer,
        int totalBytes,
        ExtendedDataSet context,
        ref string? tag)
    {
        var inspectLeaderMetadata = context.PesPacketsScanned <= MaxLeaderMetadataFrames && NeedsLeaderMetadataCheck(context);

        // When leader metadata is still incomplete, inspect the full PES in one contiguous buffer so
        // SEI or RPU NAL units starting near or crossing the 4 KB boundary are never split or missed.
        var chunkLength = inspectLeaderMetadata ? totalBytes : Math.Min(totalBytes, FastScanChunkBytes);
        var chunkRented = ArrayPool<byte>.Shared.Rent(chunkLength);
        try
        {
            var bytesRead = buffer.Read(chunkRented.AsSpan(0, chunkLength));
            if (bytesRead <= 4)
                return;

            var needMoreData = ScanFastPrefixForSlice(
                stream,
                context,
                chunkRented.AsSpan(0, bytesRead),
                isCompleteBuffer: bytesRead >= totalBytes,
                inspectLeaderMetadata,
                ref tag);

            if (needMoreData && bytesRead < totalBytes)
            {
                var remaining = totalBytes - bytesRead;
                var fullRented = ArrayPool<byte>.Shared.Rent(totalBytes);
                try
                {
                    chunkRented.AsSpan(0, bytesRead).CopyTo(fullRented);
                    var tailRead = buffer.Read(fullRented.AsSpan(bytesRead, remaining));
                    ScanFastPrefixForSlice(
                        stream,
                        context,
                        fullRented.AsSpan(0, bytesRead + tailRead),
                        isCompleteBuffer: true,
                        inspectLeaderMetadata,
                        ref tag);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(fullRented);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkRented);
        }

        if (context.MetadataDirty)
        {
            FinalizeScanState(stream, context);
        }
    }

    private static bool NeedsLeaderMetadataCheck(ExtendedDataSet context) =>
        !context.IsDolbyVision ||
        (context.DolbyVisionProfile is 7 or 4 && context.DolbyVisionElType != DolbyVisionElType.FEL) ||
        !context.IsHdr10Plus ||
        context.Hdr10PlusProfile != Hdr10PlusProfile.ProfileB ||
        !context.LightLevelAvailable ||
        context.MasteringDisplayMaxLuminanceNits == 0;

    private static bool ScanFastPrefixForSlice(
        TSVideoStream stream,
        ExtendedDataSet context,
        ReadOnlySpan<byte> data,
        bool isCompleteBuffer,
        bool inspectLeaderMetadata,
        ref string? tag)
    {
        var searchOffset = 0;
        while (TSH26XCommon.TryReadNextAnnexBNal(data, ref searchOffset, minNalBytes: 2, out var nalSpan, out var hasNextStartCode))
        {
            if (nalSpan.Length < 2 || (nalSpan[0] & 0x80) != 0 || (nalSpan[1] & 0x07) == 0)
                continue;

            var nalType = (HevcNalUnitType)((nalSpan[0] >> 1) & 0x3F);

            // Parse mid-stream VPS/SPS/PPS updates (e.g., multi-PPS encoders using PPS 1 for P/B slices
            // or seamless-branched GOP headers) so slice headers never fail lookup during Full Scan.
            if (nalType is HevcNalUnitType.VPS_NUT or HevcNalUnitType.SPS_NUT or HevcNalUnitType.PPS_NUT)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                string? ignoredParamTag = null;
                ProcessNalUnit(stream, context, nalSpan, sliceOnly: false, depth: 0, countPictures: false, ref ignoredParamTag);
                continue;
            }

            if (inspectLeaderMetadata &&
                nalType is HevcNalUnitType.PREFIX_SEI_NUT
                    or HevcNalUnitType.SUFFIX_SEI_NUT
                    or HevcNalUnitType.DOLBY_VISION_RPU
                    or HevcNalUnitType.DOLBY_VISION_EL)
            {
                if (!hasNextStartCode && !isCompleteBuffer)
                    return true;

                string? ignoredMetaTag = null;
                ProcessNalUnit(stream, context, nalSpan, sliceOnly: false, depth: 0, countPictures: false, ref ignoredMetaTag);
                continue;
            }

            if (!IsVclSliceNal(nalType))
                continue;

            // Ensure the slice header is not truncated at the end of the 4 KB fast-path prefix.
            if (!hasNextStartCode && !isCompleteBuffer && nalSpan.Length < SliceHeaderMaxBytes)
                return true;

            if (tag is null)
            {
                var sliceTag = ParseSliceSegmentHeader(context, nalSpan[2..], nalType, countPicture: false);
                if (sliceTag is not null)
                {
                    tag = sliceTag;
                    if (!inspectLeaderMetadata || !isCompleteBuffer)
                        return false;
                }
            }
        }

        return tag is null && !isCompleteBuffer;
    }

    private static void ScanNalStream(
        TSVideoStream stream,
        ExtendedDataSet context,
        ReadOnlySpan<byte> data,
        bool sliceOnly,
        bool countPictures,
        ref string? tag)
    {
        var searchOffset = 0;
        while (TSH26XCommon.TryReadNextAnnexBNal(data, ref searchOffset, minNalBytes: 2, out var nalSpan, out _))
        {
            ProcessNalUnit(stream, context, nalSpan, sliceOnly, depth: 0, countPictures, ref tag);

            if (sliceOnly && tag is not null)
                return;
        }
    }

    private static void ProcessNalUnit(
        TSVideoStream stream,
        ExtendedDataSet context,
        ReadOnlySpan<byte> nalSpan,
        bool sliceOnly,
        int depth,
        bool countPictures,
        ref string? tag)
    {
        if (nalSpan.Length < 2)
            return;

        // H.265 7.3.1.2: forbidden_zero_bit (bit 7 of byte 0) must be 0,
        // and nuh_temporal_id_plus1 (bits 0..2 of byte 1) must be non-zero.
        if ((nalSpan[0] & 0x80) != 0 || (nalSpan[1] & 0x07) == 0)
            return;

        var nalType = (HevcNalUnitType)((nalSpan[0] >> 1) & 0x3F);
        var rawPayload = nalSpan[2..];

        if (IsVclSliceNal(nalType))
        {
            if (depth == 0 && (tag is null || countPictures || !context.HasConfirmedActiveSps))
            {
                var sliceTag = ParseSliceSegmentHeader(context, rawPayload, nalType, countPicture: countPictures);
                if (tag is null && sliceTag is not null)
                    tag = sliceTag;
            }
            return;
        }

        if (sliceOnly)
            return;

        switch (nalType)
        {
            case HevcNalUnitType.VPS_NUT:
                if (depth == 0)
                    TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseVideoParameterSet);
                break;

            case HevcNalUnitType.SPS_NUT:
                if (depth == 0)
                    TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSeqParameterSet);
                break;

            case HevcNalUnitType.PPS_NUT:
                if (depth == 0)
                    TSH26XCommon.ParseWithRbsp(rawPayload, context, ParsePicParameterSet);
                break;

            case HevcNalUnitType.AUD_NUT:
            case HevcNalUnitType.EOS_NUT:
            case HevcNalUnitType.EOB_NUT:
                if (depth == 0 && context.PicturesSeen >= 1)
                    context.FirstAccessUnitCompleted = true;
                break;

            case HevcNalUnitType.PREFIX_SEI_NUT:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSei);
                break;

            case HevcNalUnitType.SUFFIX_SEI_NUT:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, ParseSei);
                break;

            case HevcNalUnitType.DOLBY_VISION_RPU:
                TSH26XCommon.ParseWithRbsp(rawPayload, context, stream.PID, ParseDolbyVisionRpu);
                if (context.PicturesSeen >= 1)
                    context.FirstAccessUnitCompleted = true;
                break;

            case HevcNalUnitType.DOLBY_VISION_EL:
                HandleDolbyVisionEnhancementNal(stream, context, rawPayload, depth);
                break;
        }
    }

    private static bool IsVclSliceNal(HevcNalUnitType nalType) =>
        nalType is >= HevcNalUnitType.TRAIL_N and <= HevcNalUnitType.RASL_R
            or >= HevcNalUnitType.BLA_W_LP and <= HevcNalUnitType.RSV_IRAP_VCL23;

    private static void InspectStreamDescriptors(TSVideoStream stream, ExtendedDataSet context)
    {
        if (stream.Descriptors is not { Count: > 0 })
            return;

        foreach (var descriptor in stream.Descriptors)
        {
            if (descriptor?.Value is not { Length: > 0 } val)
                continue;

            if (descriptor.Name == MpegTsRegistrationDescriptorTag &&
                val.Length >= 4 &&
                val.AsSpan(0, 4).SequenceEqual(DoviFormatIdentifier))
            {
                context.HasTrustedDoviSignaling = true;
                if (!context.IsDolbyVision)
                {
                    context.IsDolbyVision = true;
                    context.MetadataDirty = true;
                }
            }
            else if (descriptor.Name == MpegTsDoviStreamDescriptorTag && val.Length >= 5)
            {
                // Dolby Vision Streams Within the MPEG-2 Transport Stream Format: DOVI_video_stream_descriptor
                // dv_version_major (8), dv_version_minor (8), dv_profile (7), dv_level (6),
                // rpu_present_flag (1), el_present_flag (1), bl_present_flag (1)
                var word = BinaryPrimitives.ReadUInt16BigEndian(val.AsSpan(2, 2));
                var dvProfile = (byte)((word >> 9) & 0x7F);
                var dvLevel = (byte)((word >> 3) & 0x3F);
                var rpuPresent = ((word >> 2) & 0x01) != 0;
                var elPresent = ((word >> 1) & 0x01) != 0;
                var blPresent = (word & 0x01) != 0;

                var nextOffset = 4;
                if (!blPresent && val.Length >= nextOffset + 2)
                {
                    nextOffset += 2; // dependency_pid (13 bits) + reserved (3 bits)
                }

                byte blCompatId = 0;
                if (val.Length > nextOffset)
                {
                    blCompatId = (byte)((val[nextOffset] >> 4) & 0x0F);
                }

                if (rpuPresent || elPresent || dvProfile > 0)
                {
                    context.HasTrustedDoviSignaling = true;
                    context.IsDolbyVision = true;
                    if (elPresent)
                        context.HasDolbyVisionEnhancementLayer = true;
                    if (dvProfile > 0)
                        context.DolbyVisionProfile = dvProfile;
                    if (dvLevel > 0)
                        context.DolbyVisionLevel = dvLevel;
                    if (blCompatId > 0)
                        context.DolbyVisionBlCompatibilityId = blCompatId;
                    context.MetadataDirty = true;
                }
            }
        }
    }

    private static void HandleDolbyVisionEnhancementNal(
        TSVideoStream stream,
        ExtendedDataSet context,
        ReadOnlySpan<byte> rawPayload,
        int depth)
    {
        // Prevent nested UNSPEC63 recursion beyond a single encapsulation layer and reject header-only NALs.
        if (depth > 0 || rawPayload.Length < 3)
            return;

        // Single-track dual-layer UNSPEC63 wraps an inner EL HEVC NAL unit (optionally prefixed by a raw or escaped start code).
        var inner = rawPayload switch
        {
            [0x00, 0x00, 0x01, ..] when rawPayload.Length >= 6 => rawPayload[3..],
            [0x00, 0x00, 0x00, 0x01, ..] when rawPayload.Length >= 7 => rawPayload[4..],
            [0x00, 0x00, 0x03, 0x01, ..] when rawPayload.Length >= 7 => rawPayload[4..],
            [0x00, 0x00, 0x03, 0x00, 0x01, ..] when rawPayload.Length >= 8 => rawPayload[5..],
            _ => rawPayload
        };

        if (inner.Length < 3 || (inner[0] & 0x80) != 0 || (inner[1] & 0x07) == 0)
            return;

        var innerType = (HevcNalUnitType)((inner[0] >> 1) & 0x3F);
        var innerPayload = inner[2..];

        switch (innerType)
        {
            case HevcNalUnitType.DOLBY_VISION_RPU:
            {
                TSH26XCommon.ParseWithRbsp(innerPayload, context, stream.PID, ParseDolbyVisionRpu);
                if (context.IsDolbyVision && !context.HasDolbyVisionEnhancementLayer)
                {
                    context.HasDolbyVisionEnhancementLayer = true;
                    context.MetadataDirty = true;
                }
                return;
            }

            case HevcNalUnitType.VPS_NUT:
            case HevcNalUnitType.SPS_NUT:
            case HevcNalUnitType.PPS_NUT:
            {
                var scratch = new ExtendedDataSet();
                switch (innerType)
                {
                    case HevcNalUnitType.VPS_NUT:
                        TSH26XCommon.ParseWithRbsp(innerPayload, scratch, ParseVideoParameterSet);
                        if (!Array.Exists(scratch.VideoParamSets, static v => v is not null))
                            return;
                        break;

                    case HevcNalUnitType.SPS_NUT:
                        TSH26XCommon.ParseWithRbsp(innerPayload, scratch, ParseSeqParameterSet);
                        if (!Array.Exists(scratch.SeqParameterSets, static s => s is not null))
                            return;
                        break;

                    case HevcNalUnitType.PPS_NUT:
                        TSH26XCommon.ParseWithRbsp(innerPayload, scratch, ParsePicParameterSet);
                        if (!Array.Exists(scratch.PicParameterSets, static p => p is not null))
                            return;
                        break;
                }

                if (!context.IsDolbyVision || !context.HasDolbyVisionEnhancementLayer)
                {
                    context.IsDolbyVision = true;
                    context.HasDolbyVisionEnhancementLayer = true;
                    context.MetadataDirty = true;
                }
                return;
            }

            case HevcNalUnitType.PREFIX_SEI_NUT:
            case HevcNalUnitType.SUFFIX_SEI_NUT:
            {
                string? ignoredElTag = null;
                ProcessNalUnit(stream, context, inner, sliceOnly: false, depth: depth + 1, countPictures: false, ref ignoredElTag);
                if (context.IsDolbyVision || context.HasTrustedDoviSignaling)
                {
                    if (!context.IsDolbyVision || !context.HasDolbyVisionEnhancementLayer)
                    {
                        context.IsDolbyVision = true;
                        context.HasDolbyVisionEnhancementLayer = true;
                        context.MetadataDirty = true;
                    }
                }
                else
                {
                    context.SawCandidateEnhancementNal = true;
                }
                return;
            }

            default:
            {
                if (!IsVclSliceNal(innerType) && innerType != HevcNalUnitType.AUD_NUT)
                    return;

                if (context.IsDolbyVision || context.HasTrustedDoviSignaling)
                {
                    if (!context.IsDolbyVision || !context.HasDolbyVisionEnhancementLayer)
                    {
                        context.IsDolbyVision = true;
                        context.HasDolbyVisionEnhancementLayer = true;
                        context.MetadataDirty = true;
                    }
                }
                else
                {
                    context.SawCandidateEnhancementNal = true;
                }
                return;
            }
        }
    }

    private static void ParseDolbyVisionRpu(ReadOnlySpan<byte> rbsp, ExtendedDataSet context, ushort streamPid)
    {
        // Mandatory Dolby Vision RPU prefix byte 0x19 (25), header, 32-bit CRC, and RBSP trailing stop bit.
        if (rbsp.Length < 10 || rbsp[0] != DolbyVisionRpuNalPrefix)
            return;

        var reader = new RbspBitReader(rbsp[1..]);
        if (!reader.HasValidStopBit ||
            !reader.TryReadBits(6, out var rpuType) ||
            rpuType != DolbyVisionStandardRpuType ||
            !reader.TryReadBits(11, out var rpuFormat) ||
            !reader.TryReadBits(4, out var vdrRpuProfile) ||
            vdrRpuProfile > 2 ||
            !reader.TryReadBits(4, out var vdrRpuLevel) ||
            !reader.TryReadBit(out var vdrSeqInfoPresent))
        {
            return;
        }

        if (!vdrSeqInfoPresent)
        {
            // Frames without vdr_seq_info must reuse a previous frame's sequence info and retain trailing CRC32.
            if (!reader.TryReadBit(out _) || // vdr_dm_metadata_present_flag
                !reader.TryReadBit(out var usePrevVdrRpu) ||
                !usePrevVdrRpu ||
                reader.BitOffset + 32 > reader.RbspPayloadBits ||
                (!context.IsDolbyVision && !context.HasTrustedDoviSignaling))
            {
                return;
            }

            if (context.DolbyVisionLevel == 0 && vdrRpuLevel > 0)
                context.DolbyVisionLevel = (byte)vdrRpuLevel;
            return;
        }

        if (!reader.TryReadBit(out _) || // chroma_resampling_explicit_filter_flag
            !reader.TryReadBits(2, out var coefDataType))
        {
            return;
        }

        var coefLog2Denom = 0U;
        if (coefDataType == 0)
        {
            if (!reader.TryReadUe(out coefLog2Denom) || coefLog2Denom > 32)
                return;
        }
        else if (coefDataType > 1)
        {
            return;
        }

        if (!reader.TrySkipBits(2) || // vdr_rpu_normalized_idc
            !reader.TryReadBit(out var blVideoFullRangeFlag))
        {
            return;
        }

        var blBitDepth = 10U;
        var elBitDepth = 10U;
        var vdrBitDepth = 12U;
        var elSpatialResamplingFilterFlag = false;
        var disableResidualFlag = true;
        var hasExtendedSeqFields = (rpuFormat & 0x700) == 0;

        if (hasExtendedSeqFields)
        {
            if (!reader.TryReadUe(out var blBitDepthMinus8) ||
                !reader.TryReadUe(out var elBitDepthMinus8) || // may carry ext_mapping_idc in upper byte
                !reader.TryReadUe(out var vdrBitDepthMinus8) ||
                !reader.TryReadBit(out _) || // spatial_resampling_filter_flag
                !reader.TrySkipBits(3) || // reserved_zero_3bits
                !reader.TryReadBit(out elSpatialResamplingFilterFlag) ||
                !reader.TryReadBit(out disableResidualFlag))
            {
                return;
            }

            var blMinus8 = blBitDepthMinus8 & 0xFFU;
            var elMinus8 = elBitDepthMinus8 & 0xFFU;
            var vdrMinus8 = vdrBitDepthMinus8 & 0xFFU;
            if (blMinus8 > 8 || elMinus8 > 8 || vdrMinus8 > 8)
                return;

            blBitDepth = blMinus8 + 8;
            elBitDepth = elMinus8 + 8;
            vdrBitDepth = vdrMinus8 + 8;
        }

        // At least the 32-bit rpu_data_crc32 must remain before rbsp_stop_one_bit.
        if (reader.BitOffset + 32 > reader.RbspPayloadBits)
            return;

        if (!context.IsDolbyVision)
        {
            context.IsDolbyVision = true;
            context.MetadataDirty = true;
        }

        if (context.SawCandidateEnhancementNal && !context.HasDolbyVisionEnhancementLayer)
        {
            context.HasDolbyVisionEnhancementLayer = true;
            context.MetadataDirty = true;
        }

        if (context.DolbyVisionLevel == 0 && vdrRpuLevel > 0)
            context.DolbyVisionLevel = (byte)vdrRpuLevel;

        var inferredProfile = InferDolbyVisionProfile(
            vdrRpuProfile,
            blVideoFullRangeFlag,
            elSpatialResamplingFilterFlag,
            disableResidualFlag,
            vdrBitDepth,
            context.HasDolbyVisionEnhancementLayer,
            streamPid);

        if (context.DolbyVisionProfile == 0 && inferredProfile > 0)
        {
            context.DolbyVisionProfile = inferredProfile;
            context.MetadataDirty = true;
        }

        var effectiveProfile = context.DolbyVisionProfile > 0 ? context.DolbyVisionProfile : inferredProfile;
        if (effectiveProfile is not (7 or 4) &&
            !context.HasDolbyVisionEnhancementLayer &&
            streamPid != UhdBdDolbyVisionElPid)
        {
            return;
        }

        if (disableResidualFlag || !hasExtendedSeqFields)
        {
            if (context.DolbyVisionElType == DolbyVisionElType.NONE)
            {
                context.DolbyVisionElType = DolbyVisionElType.MEL;
                context.MetadataDirty = true;
            }
            return;
        }

        var parsedElType = TryParseDolbyVisionNlqElType(
            ref reader,
            coefDataType,
            coefLog2Denom,
            (int)blBitDepth,
            (int)elBitDepth);

        if (parsedElType != DolbyVisionElType.NONE && parsedElType > context.DolbyVisionElType)
        {
            context.DolbyVisionElType = parsedElType;
            context.MetadataDirty = true;
        }
    }

    private static DolbyVisionElType TryParseDolbyVisionNlqElType(
        ref RbspBitReader reader,
        uint coefDataType,
        uint coefLog2Denom,
        int blBitDepth,
        int elBitDepth)
    {
        if (!reader.TryReadBit(out _) || // vdr_dm_metadata_present_flag
            !reader.TryReadBit(out var usePrevVdrRpuFlag))
        {
            return DolbyVisionElType.NONE;
        }

        if (usePrevVdrRpuFlag)
            return DolbyVisionElType.NONE;

        if (!reader.TrySkipUeMulti(3)) // vdr_rpu_id, mapping_color_space, mapping_chroma_format_idc
            return DolbyVisionElType.NONE;

        Span<uint> numPivotsMinus2 = stackalloc uint[3];
        for (var c = 0; c < 3; c++)
        {
            if (!reader.TryReadUe(out var pivotsMinus2) || pivotsMinus2 > 16)
                return DolbyVisionElType.NONE;

            numPivotsMinus2[c] = pivotsMinus2;
            var pivotBits = (long)(pivotsMinus2 + 2) * blBitDepth;
            if (!reader.TrySkipBits(pivotBits)) // pred_pivot_value[c][0..num_pivots-1]
                return DolbyVisionElType.NONE;
        }

        // NLQ header fields (present when use_nlq is active): nlq_method_idc u(3) + 2 * nlq_pivots u(bl_bit_depth)
        if (!reader.TryReadBits(3, out var nlqMethodIdc) || nlqMethodIdc != 0 ||
            !reader.TrySkipBits(2L * blBitDepth))
        {
            return DolbyVisionElType.NONE;
        }

        if (!reader.TryReadUe(out var numXPartitionsMinus1) ||
            !reader.TryReadUe(out var numYPartitionsMinus1) ||
            numXPartitionsMinus1 != 0 ||
            numYPartitionsMinus1 != 0)
        {
            return DolbyVisionElType.NONE;
        }

        // Skip rpu_data_mapping(0, 0) across Y, Cb, Cr components
        for (var c = 0; c < 3; c++)
        {
            for (var i = 0U; i <= numPivotsMinus2[c]; i++)
            {
                if (!reader.TryReadUe(out var mappingIdc))
                    return DolbyVisionElType.NONE;

                switch (mappingIdc)
                {
                    case 0: // AV_DOVI_MAPPING_POLYNOMIAL
                    {
                        if (!reader.TryReadUe(out var polyOrderMinus1) || polyOrderMinus1 > 1)
                            return DolbyVisionElType.NONE;

                        if (polyOrderMinus1 == 0)
                        {
                            if (!reader.TryReadBit(out var linearInterpFlag) || linearInterpFlag)
                                return DolbyVisionElType.NONE;
                        }

                        var coefCount = polyOrderMinus1 + 2;
                        for (var j = 0U; j < coefCount; j++)
                        {
                            if (!TrySkipDoviCoef(ref reader, coefDataType, coefLog2Denom))
                                return DolbyVisionElType.NONE;
                        }

                        break;
                    }

                    case 1: // AV_DOVI_MAPPING_MMR
                    {
                        if (!reader.TryReadBits(2, out var mmrOrderMinus1) || mmrOrderMinus1 > 2)
                            return DolbyVisionElType.NONE;

                        var coefCount = 1U + (mmrOrderMinus1 + 1U) * 7U;
                        for (var j = 0U; j < coefCount; j++)
                        {
                            if (!TrySkipDoviCoef(ref reader, coefDataType, coefLog2Denom))
                                return DolbyVisionElType.NONE;
                        }

                        break;
                    }

                    default:
                        return DolbyVisionElType.NONE;
                }
            }
        }

        // Parse rpu_data_nlq(0, 0) and apply libdovi's RpuDataNlq::is_mel predicate across Y, Cb, Cr.
        var isMel = true;
        for (var c = 0; c < 3; c++)
        {
            if (!reader.TryReadBits(elBitDepth, out var nlqOffset) ||
                !TryReadDoviUeCoef(ref reader, coefDataType, coefLog2Denom, out var vdrInMaxInt, out var vdrInMaxFrac) ||
                !TryReadDoviUeCoef(ref reader, coefDataType, coefLog2Denom, out var dzSlopeInt, out var dzSlopeFrac) ||
                !TryReadDoviUeCoef(ref reader, coefDataType, coefLog2Denom, out var dzThreshInt, out var dzThreshFrac))
            {
                return DolbyVisionElType.NONE;
            }

            var componentNeutral = coefDataType == 0
                ? nlqOffset == 0 &&
                  vdrInMaxInt == 1 && vdrInMaxFrac == 0 &&
                  dzSlopeInt == 0 && dzSlopeFrac == 0 &&
                  dzThreshInt == 0 && dzThreshFrac == 0
                : nlqOffset == 0 &&
                  vdrInMaxFrac == 0x3F800000U &&
                  (dzSlopeFrac & 0x7FFFFFFFU) == 0 &&
                  (dzThreshFrac & 0x7FFFFFFFU) == 0;

            if (!componentNeutral)
                isMel = false;
        }

        return isMel ? DolbyVisionElType.MEL : DolbyVisionElType.FEL;
    }

    private static byte InferDolbyVisionProfile(
        uint vdrRpuProfile,
        bool blVideoFullRangeFlag,
        bool elSpatialResamplingFilterFlag,
        bool disableResidualFlag,
        uint vdrBitDepth,
        bool hasEnhancementLayerNal,
        ushort streamPid) =>
        vdrRpuProfile switch
        {
            0 when blVideoFullRangeFlag => 5,
            1 when (elSpatialResamplingFilterFlag && !disableResidualFlag) || hasEnhancementLayerNal ||
                   streamPid == UhdBdDolbyVisionElPid
                => vdrBitDepth == 12 ? (byte)7 : (byte)4,
            1 => 8,
            _ => 0
        };

    private static string? ParseSliceSegmentHeader(
        ExtendedDataSet context,
        ReadOnlySpan<byte> rawPayload,
        HevcNalUnitType nalType,
        bool countPicture)
    {
        if (rawPayload.IsEmpty)
            return null;

        Span<byte> headerRbsp = stackalloc byte[SliceHeaderMaxBytes];
        var sliceSourceLen = Math.Min(rawPayload.Length, SliceHeaderMaxBytes);
        var rbspLen = TSH26XCommon.UnescapeRbsp(rawPayload[..sliceSourceLen], headerRbsp);

        var reader = new RbspBitReader(headerRbsp[..rbspLen]);

        if (!reader.TryReadBit(out var firstSliceSegmentInPicFlag))
            return null;

        if (nalType is >= HevcNalUnitType.BLA_W_LP and <= HevcNalUnitType.RSV_IRAP_VCL23)
        {
            if (!reader.TrySkipBits(1)) // no_output_of_prior_pics_flag
                return null;
        }

        if (!reader.TryReadUe(out var slicePpsId) || slicePpsId >= MaxPpsCount)
            return null;

        var pps = context.PicParameterSets[slicePpsId];
        if (pps is null)
        {
            if (countPicture && firstSliceSegmentInPicFlag &&
                nalType is >= HevcNalUnitType.BLA_W_LP and <= HevcNalUnitType.RSV_IRAP_VCL23)
            {
                context.PicturesSeen++;
                if (context.PicturesSeen >= 2)
                    context.FirstAccessUnitCompleted = true;
            }

            // Fallback for IRAP keyframes if PPS has not yet been parsed.
            return firstSliceSegmentInPicFlag &&
                   nalType is >= HevcNalUnitType.BLA_W_LP and <= HevcNalUnitType.RSV_IRAP_VCL23
                ? "I"
                : null;
        }

        if (!firstSliceSegmentInPicFlag)
        {
            if (context.ActiveSpsId < 0 && context.SeqParameterSets[pps.SpsId] is not null)
            {
                context.LastParsedPpsId = (int)slicePpsId;
                context.MetadataDirty = true;
            }

            return null;
        }

        if (!reader.TrySkipBits(pps.NumExtraSliceHeaderBits) ||
            !reader.TryReadUe(out var sliceType) ||
            sliceType > 2)
        {
            return null;
        }

        if (countPicture)
        {
            context.PicturesSeen++;
            if (context.PicturesSeen >= 2)
                context.FirstAccessUnitCompleted = true;
        }

        context.ActivePpsId = (int)slicePpsId;
        if (context.SeqParameterSets[pps.SpsId] is not null && context.ActiveSpsId != pps.SpsId)
        {
            context.ActiveSpsId = pps.SpsId;
            context.MetadataDirty = true;
        }

        // ITU-T H.265 Table 7-7: 0 = B, 1 = P, 2 = I
        return sliceType switch
        {
            0 => "B",
            1 => "P",
            2 => "I",
            _ => null
        };
    }

    // NAL 32 - video_parameter_set_rbsp (H.265 7.3.2.1)
    private static void ParseVideoParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(rbsp);

        if (!reader.TryReadBits(4, out var vpsId) || vpsId >= MaxVpsCount ||
            !reader.TrySkipBits(8) ||
            !reader.TryReadBits(3, out var maxSubLayersMinus1) || maxSubLayersMinus1 > MaxSubLayersMinus1 ||
            !reader.TrySkipBits(17))
        {
            return;
        }

        if (!TryParseProfileTierLevel(ref reader, maxSubLayersMinus1, out _))
            return;

        if (!reader.TryReadBit(out var subLayerOrderingInfoPresent))
            return;

        for (var i = subLayerOrderingInfoPresent ? 0U : maxSubLayersMinus1; i <= maxSubLayersMinus1; i++)
        {
            if (!reader.TrySkipUeMulti(3))
                return;
        }

        if (!reader.TryReadBits(6, out var vpsMaxLayerId) ||
            !reader.TryReadUe(out var vpsNumLayerSetsMinus1) ||
            vpsNumLayerSetsMinus1 > MaxLayerSetsMinus1)
        {
            return;
        }

        var layerIdFlagsCount = (long)vpsNumLayerSetsMinus1 * (vpsMaxLayerId + 1);
        if (!reader.TrySkipBits(layerIdFlagsCount))
            return;

        if (!reader.TryReadBit(out var vpsTimingInfoPresent))
            return;

        var vpsNumUnitsInTick = 0U;
        var vpsTimeScale = 0U;
        var vpsPocProportionalToTiming = false;
        var vpsNumTicksPocDiffOneMinus1 = 0U;
        var vpsHasFixedElementalDuration = false;
        var vpsElementalDurationMinus1 = 0U;

        if (vpsTimingInfoPresent)
        {
            if (!reader.TryReadBits(32, out vpsNumUnitsInTick) ||
                !reader.TryReadBits(32, out vpsTimeScale) ||
                !reader.TryReadBit(out vpsPocProportionalToTiming))
            {
                return;
            }

            if (vpsPocProportionalToTiming && !reader.TryReadUe(out vpsNumTicksPocDiffOneMinus1))
                return;

            if (!reader.TryReadUe(out var vpsNumHrdParameters) || vpsNumHrdParameters > MaxHrdParameterSets)
                return;

            HrdCommonParameters? hrdCommon = null;
            for (var hrdPos = 0U; hrdPos < vpsNumHrdParameters; hrdPos++)
            {
                if (!reader.TrySkipUe()) // hrd_layer_set_idx[i]
                    return;

                var cprmsPresentFlag = true;
                if (hrdPos > 0 && !reader.TryReadBit(out cprmsPresentFlag))
                    return;

                SubLayerHrdParameters? nalHrd = null;
                SubLayerHrdParameters? vclHrd = null;
                if (!TryParseHrdParameters(
                        ref reader,
                        cprmsPresentFlag,
                        maxSubLayersMinus1,
                        ref hrdCommon,
                        ref nalHrd,
                        ref vclHrd,
                        out var fixedDuration,
                        out var elemDurationMinus1))
                {
                    return;
                }

                if (hrdPos == 0 && fixedDuration)
                {
                    vpsHasFixedElementalDuration = true;
                    vpsElementalDurationMinus1 = elemDurationMinus1;
                }
            }
        }

        if (!reader.TryReadBit(out var vpsExtensionFlag) ||
            !reader.ValidateRbspTrailingBits(allowExtensionData: vpsExtensionFlag))
        {
            return;
        }

        var parsedVps = new VideoParameterSet(
            (byte)vpsId,
            (byte)maxSubLayersMinus1,
            (ushort)vpsNumLayerSetsMinus1,
            vpsTimingInfoPresent,
            vpsNumUnitsInTick,
            vpsTimeScale,
            vpsPocProportionalToTiming,
            vpsNumTicksPocDiffOneMinus1,
            vpsHasFixedElementalDuration,
            vpsElementalDurationMinus1);

        if (context.VideoParamSets[vpsId] != parsedVps)
        {
            context.VideoParamSets[vpsId] = parsedVps;
            context.MetadataDirty = true;
        }
    }

    // NAL 33 - seq_parameter_set_rbsp (H.265 7.3.2.2.1)
    private static void ParseSeqParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(rbsp);

        if (!reader.TryReadBits(4, out var vpsId) || vpsId >= MaxVpsCount ||
            !reader.TryReadBits(3, out var maxSubLayersMinus1) || maxSubLayersMinus1 > MaxSubLayersMinus1 ||
            !reader.TrySkipBits(1)) // sps_temporal_id_nesting_flag
        {
            return;
        }

        if (!TryParseProfileTierLevel(ref reader, maxSubLayersMinus1, out var ptl))
            return;

        if (!reader.TryReadUe(out var spsId) || spsId >= MaxSpsCount ||
            !reader.TryReadUe(out var chromaFormatIdc) || chromaFormatIdc >= 4)
        {
            return;
        }

        var separateColourPlaneFlag = false;
        if (chromaFormatIdc == 3 && !reader.TryReadBit(out separateColourPlaneFlag))
            return;

        if (!reader.TryReadUe(out var picWidthInLumaSamples) || picWidthInLumaSamples == 0 ||
            !reader.TryReadUe(out var picHeightInLumaSamples) || picHeightInLumaSamples == 0 ||
            !reader.TryReadBit(out var conformanceWindowFlag))
        {
            return;
        }

        uint confWinLeft = 0, confWinRight = 0, confWinTop = 0, confWinBottom = 0;
        if (conformanceWindowFlag)
        {
            if (!reader.TryReadUe(out confWinLeft) ||
                !reader.TryReadUe(out confWinRight) ||
                !reader.TryReadUe(out confWinTop) ||
                !reader.TryReadUe(out confWinBottom))
            {
                return;
            }
        }

        if (!reader.TryReadUe(out var bitDepthLumaMinus8) || bitDepthLumaMinus8 > 8 ||
            !reader.TryReadUe(out var bitDepthChromaMinus8) || bitDepthChromaMinus8 > 8 ||
            !reader.TryReadUe(out var log2MaxPicOrderCntLsbMinus4) || log2MaxPicOrderCntLsbMinus4 > 12 ||
            !reader.TryReadBit(out var subLayerOrderingInfoPresent))
        {
            return;
        }

        for (var i = subLayerOrderingInfoPresent ? 0U : maxSubLayersMinus1; i <= maxSubLayersMinus1; i++)
        {
            if (!reader.TrySkipUeMulti(3))
                return;
        }

        if (!reader.TrySkipUeMulti(6) ||
            !reader.TryReadBit(out var scalingListEnabledFlag))
        {
            return;
        }

        if (scalingListEnabledFlag)
        {
            if (!reader.TryReadBit(out var spsScalingListDataPresentFlag))
                return;

            if (spsScalingListDataPresentFlag && !TrySkipScalingListData(ref reader))
                return;
        }

        if (!reader.TrySkipBits(2) || // amp_enabled_flag, sample_adaptive_offset_enabled_flag
            !reader.TryReadBit(out var pcmEnabledFlag))
        {
            return;
        }

        if (pcmEnabledFlag)
        {
            if (!reader.TrySkipBits(8) ||
                !reader.TrySkipUeMulti(2) ||
                !reader.TrySkipBits(1))
            {
                return;
            }
        }

        if (!reader.TryReadUe(out var numShortTermRefPicSets) || numShortTermRefPicSets > MaxShortTermRpsCount ||
            !TrySkipShortTermRefPicSets(ref reader, numShortTermRefPicSets) ||
            !reader.TryReadBit(out var longTermRefPicsPresentFlag))
        {
            return;
        }

        if (longTermRefPicsPresentFlag)
        {
            if (!reader.TryReadUe(out var numLongTermRefPicsSps) || numLongTermRefPicsSps > MaxLongTermRefPicsSps)
                return;

            var ltBits = (long)numLongTermRefPicsSps * (log2MaxPicOrderCntLsbMinus4 + 5);
            if (!reader.TrySkipBits(ltBits))
                return;
        }

        if (!reader.TrySkipBits(2) || // sps_temporal_mvp_enabled_flag, strong_intra_smoothing_enabled_flag
            !reader.TryReadBit(out var vuiParametersPresentFlag))
        {
            return;
        }

        var vui = VuiParameters.Default;
        if (vuiParametersPresentFlag && !TryParseVuiParameters(ref reader, maxSubLayersMinus1, out vui))
            return;

        if (!reader.TryReadBit(out var spsExtensionPresentFlag))
            return;

        var allowSpsExtensionData = false;
        if (spsExtensionPresentFlag)
        {
            if (!reader.TryReadBits(8, out var spsExtFlags))
                return;

            allowSpsExtensionData = spsExtFlags != 0;
        }

        if (!reader.ValidateRbspTrailingBits(allowExtensionData: allowSpsExtensionData))
            return;

        var parsedSps = new SeqParameterSet(
            SpsId: (byte)spsId,
            VpsId: (byte)vpsId,
            ProfileTierLevel: ptl,
            Vui: vui,
            PicWidthInLumaSamples: picWidthInLumaSamples,
            PicHeightInLumaSamples: picHeightInLumaSamples,
            ConfWinLeftOffset: confWinLeft,
            ConfWinRightOffset: confWinRight,
            ConfWinTopOffset: confWinTop,
            ConfWinBottomOffset: confWinBottom,
            ChromaFormatIdc: (byte)chromaFormatIdc,
            SeparateColourPlaneFlag: separateColourPlaneFlag,
            Log2MaxPicOrderCntLsbMinus4: (byte)log2MaxPicOrderCntLsbMinus4,
            BitDepthLumaMinus8: (byte)bitDepthLumaMinus8,
            BitDepthChromaMinus8: (byte)bitDepthChromaMinus8);

        if (context.SeqParameterSets[spsId] != parsedSps)
        {
            context.SeqParameterSets[spsId] = parsedSps;
            context.MetadataDirty = true;
        }
    }

    // NAL 34 - pic_parameter_set_rbsp (H.265 7.3.2.3.1)
    private static void ParsePicParameterSet(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(rbsp);

        if (!reader.TryReadUe(out var ppsId) || ppsId >= MaxPpsCount ||
            !reader.TryReadUe(out var spsId) || spsId >= MaxSpsCount ||
            !reader.TryReadBit(out var dependentSliceSegmentsEnabledFlag) ||
            !reader.TrySkipBits(1) || // output_flag_present_flag
            !reader.TryReadBits(3, out var numExtraSliceHeaderBits) ||
            !reader.TrySkipBits(2) || // sign_data_hiding_enabled_flag, cabac_init_present_flag
            !reader.TryReadUe(out var numRefIdxL0DefaultActiveMinus1) || numRefIdxL0DefaultActiveMinus1 >= MaxDpbSize ||
            !reader.TryReadUe(out var numRefIdxL1DefaultActiveMinus1) || numRefIdxL1DefaultActiveMinus1 >= MaxDpbSize ||
            !reader.TrySkipUe() || // init_qp_minus26
            !reader.TrySkipBits(2) || // constrained_intra_pred_flag, transform_skip_enabled_flag
            !reader.TryReadBit(out var cuQpDeltaEnabledFlag))
        {
            return;
        }

        if (cuQpDeltaEnabledFlag && !reader.TrySkipUe()) // diff_cu_qp_delta_depth
            return;

        if (!reader.TrySkipUeMulti(2) || // pps_cb_qp_offset, pps_cr_qp_offset
            !reader.TrySkipBits(4) || // chroma_qp_offsets, weighted_pred, weighted_bipred, transquant_bypass
            !reader.TryReadBit(out var tilesEnabledFlag) ||
            !reader.TrySkipBits(1)) // entropy_coding_sync_enabled_flag
        {
            return;
        }

        if (tilesEnabledFlag)
        {
            if (!reader.TryReadUe(out var numTileColumnsMinus1) || numTileColumnsMinus1 > MaxTileColumnsMinus1 ||
                !reader.TryReadUe(out var numTileRowsMinus1) || numTileRowsMinus1 > MaxTileRowsMinus1 ||
                !reader.TryReadBit(out var uniformSpacingFlag))
            {
                return;
            }

            if (!uniformSpacingFlag)
            {
                if (!reader.TrySkipUeMulti((int)numTileColumnsMinus1) ||
                    !reader.TrySkipUeMulti((int)numTileRowsMinus1))
                {
                    return;
                }
            }

            if (!reader.TrySkipBits(1)) // loop_filter_across_tiles_enabled_flag
                return;
        }

        if (!reader.TrySkipBits(1) || // pps_loop_filter_across_slices_enabled_flag
            !reader.TryReadBit(out var deblockingFilterControlPresentFlag))
        {
            return;
        }

        if (deblockingFilterControlPresentFlag)
        {
            if (!reader.TrySkipBits(1) || // deblocking_filter_override_enabled_flag
                !reader.TryReadBit(out var ppsDisableDeblockingFilterFlag))
            {
                return;
            }

            if (!ppsDisableDeblockingFilterFlag && !reader.TrySkipUeMulti(2))
                return;
        }

        if (!reader.TryReadBit(out var ppsScalingListDataPresentFlag))
            return;

        if (ppsScalingListDataPresentFlag && !TrySkipScalingListData(ref reader))
            return;

        if (!reader.TrySkipBits(1) || // lists_modification_present_flag
            !reader.TrySkipUe() || // log2_parallel_merge_level_minus2
            !reader.TrySkipBits(1) || // slice_segment_header_extension_present_flag
            !reader.TryReadBit(out var ppsExtensionPresentFlag))
        {
            return;
        }

        var allowPpsExtensionData = false;
        if (ppsExtensionPresentFlag)
        {
            if (!reader.TryReadBits(8, out var ppsExtFlags))
                return;

            allowPpsExtensionData = ppsExtFlags != 0;
        }

        if (!reader.ValidateRbspTrailingBits(allowExtensionData: allowPpsExtensionData))
            return;

        context.PicParameterSets[ppsId] = new PicParameterSet(
            PpsId: (byte)ppsId,
            SpsId: (byte)spsId,
            NumRefIdxL0DefaultActiveMinus1: (byte)numRefIdxL0DefaultActiveMinus1,
            NumRefIdxL1DefaultActiveMinus1: (byte)numRefIdxL1DefaultActiveMinus1,
            NumExtraSliceHeaderBits: (byte)numExtraSliceHeaderBits,
            DependentSliceSegmentsEnabledFlag: dependentSliceSegmentsEnabledFlag);

        context.LastParsedPpsId = (int)ppsId;
        if (context.ActiveSpsId < 0 && context.SeqParameterSets[spsId] is not null)
        {
            context.MetadataDirty = true;
        }
    }

    // NAL 39 & 40 - sei_rbsp (H.265 7.3.2.4 & Annex D)
    private static void ParseSei(ReadOnlySpan<byte> rbsp, ExtendedDataSet context)
    {
        // Validate and reserve trailing RBSP stop bit byte (0x80) plus any Annex B zero padding bytes.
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
            var msgPayload = seiData.Slice(offset, msgLen);
            offset += msgLen;

            if (payloadType <= uint.MaxValue)
            {
                DispatchSeiMessage((HevcSeiPayloadType)payloadType, msgPayload, context);
            }
        }
    }

    private static void DispatchSeiMessage(
        HevcSeiPayloadType payloadType,
        ReadOnlySpan<byte> msgPayload,
        ExtendedDataSet context)
    {
        switch (payloadType)
        {
            case HevcSeiPayloadType.BUFFERING_PERIOD:
                ParseSeiBufferingPeriod(msgPayload, context);
                break;

            case HevcSeiPayloadType.PIC_TIMING:
                ParseSeiPicTiming(msgPayload, context);
                break;

            case HevcSeiPayloadType.USER_DATA_REGISTERED_ITU_T_T35:
                ParseSeiUserDataRegisteredItuTt35(msgPayload, context);
                break;

            case HevcSeiPayloadType.USER_DATA_UNREGISTERED:
                ParseSeiUserDataUnregistered(msgPayload, context);
                break;

            case HevcSeiPayloadType.RECOVERY_POINT:
                ParseSeiRecoveryPoint(msgPayload, context);
                break;

            case HevcSeiPayloadType.ACTIVE_PARAMETER_SETS:
                ParseSeiActiveParameterSets(msgPayload, context);
                break;

            case HevcSeiPayloadType.MASTERING_DISPLAY_COLOUR_VOLUME:
                ParseSeiMasteringDisplayColourVolume(msgPayload, context);
                break;

            case HevcSeiPayloadType.CONTENT_LIGHT_LEVEL_INFO:
                ParseSeiContentLightLevel(msgPayload, context);
                break;

            case HevcSeiPayloadType.ALTERNATIVE_TRANSFER_CHARACTERISTICS:
                ParseSeiAlternativeTransferCharacteristics(msgPayload, context);
                break;
        }
    }

    // SEI 0 - buffering_period
    private static void ParseSeiBufferingPeriod(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(msgPayload);
        if (!reader.TryReadUe(out var bpSpsId) || bpSpsId >= MaxSpsCount)
            return;

        context.LastBufferingPeriodSpsId = (int)bpSpsId;
        if (context.ActiveSpsId < 0 && context.SeqParameterSets[bpSpsId] is not null)
        {
            context.MetadataDirty = true;
        }
    }

    // SEI 1 - pic_timing (H.265 Annex D.2.3)
    private static void ParseSeiPicTiming(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        var sps = (uint)context.LastBufferingPeriodSpsId < MaxSpsCount
            ? context.SeqParameterSets[context.LastBufferingPeriodSpsId]
            : null;
        sps ??= context.GetActiveSps();

        if (sps is null)
            return;

        var reader = new RbspBitReader(msgPayload);
        if (!sps.Vui.FrameFieldInfoPresentFlag &&
            sps.ProfileTierLevel is not { ProgressiveSourceFlag: true, InterlacedSourceFlag: true })
        {
            return;
        }

        if (!reader.TryReadBits(4, out var picStruct) ||
            picStruct > 12 ||
            !reader.TryReadBits(2, out var sourceScanType) ||
            !reader.TryReadBit(out var duplicateFlag))
        {
            return;
        }

        var prevPicStruct = context.PicStruct;
        context.PicStruct = (byte)picStruct;
        context.SourceScanType = (byte)sourceScanType;
        context.DuplicateFlag = duplicateFlag;
        if (prevPicStruct != (byte)picStruct)
        {
            context.MetadataDirty = true;
        }
    }

    // SEI 4 - user_data_registered_itu_t_t35 (HDR10+ SMPTE ST 2094-40 & Dolby Vision EMDF)
    private static void ParseSeiUserDataRegisteredItuTt35(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        if (msgPayload.Length < 4)
            return;

        var offset = 0;
        var countryCode = msgPayload[offset++];
        if (countryCode == ItuTt35CountryCodeExtension)
        {
            if (offset >= msgPayload.Length)
                return;
            offset++; // itu_t_t35_country_code_extension_byte
        }

        if (msgPayload.Length - offset < 2)
            return;

        var terminalProviderCode = BinaryPrimitives.ReadUInt16BigEndian(msgPayload.Slice(offset, 2));
        offset += 2;

        if (countryCode != ItuTt35CountryCodeUs)
            return;

        switch (terminalProviderCode)
        {
            case ItuTt35ProviderSamsungHdr10Plus:
            {
                if (context.IsHdr10Plus &&
                    context.HasHdr10PlusApplicationVersion &&
                    context.Hdr10PlusProfile == Hdr10PlusProfile.ProfileB)
                {
                    break;
                }

                // SMPTE ST 2094-40 (HDR10+):
                // terminal_provider_oriented_code (16) == 0x0001, application_identifier (8) == 4,
                // application_version (8), followed by ST 2094-40 dynamic metadata bit payload.
                if (msgPayload.Length - offset < 5)
                    return;

                var providerOrientedCode = BinaryPrimitives.ReadUInt16BigEndian(msgPayload.Slice(offset, 2));
                var applicationId = msgPayload[offset + 2];
                var applicationVersion = msgPayload[offset + 3];

                if (providerOrientedCode != ItuTt35ProviderOrientedHdr10Plus ||
                    applicationId != Hdr10PlusApplicationIdentifier)
                {
                    return;
                }

                var dynamicPayload = msgPayload[(offset + 4)..];
                if (!TryParseHdr10PlusPayload(dynamicPayload, out var profile))
                {
                    // Forward-compatibility fallback for future ST 2094-40 application_version >= 2 revisions
                    // whose body syntax may diverge while preserving valid header and num_windows (1..3).
                    var fallbackWindows = (byte)((dynamicPayload[0] >> 6) & 0x03);
                    if (applicationVersion < 2 || dynamicPayload.Length < 15 || fallbackWindows is < 1 or > 3)
                        return;

                    profile = Hdr10PlusProfile.None;
                }

                var changed = false;
                if (!context.IsHdr10Plus)
                {
                    context.IsHdr10Plus = true;
                    changed = true;
                }

                if (!context.HasHdr10PlusApplicationVersion ||
                    applicationVersion > context.Hdr10PlusApplicationVersion)
                {
                    context.Hdr10PlusApplicationVersion = applicationVersion;
                    context.HasHdr10PlusApplicationVersion = true;
                    changed = true;
                }

                if (profile > context.Hdr10PlusProfile)
                {
                    context.Hdr10PlusProfile = profile;
                    changed = true;
                }

                if (changed)
                {
                    context.MetadataDirty = true;
                }

                break;
            }

            case ItuTt35ProviderDolby:
            {
                // Dolby ITU-T T.35 provider_oriented_code == 0x00000800 indicates Dolby Vision metadata.
                if (msgPayload.Length - offset < 4)
                    return;

                var providerOrientedCode = BinaryPrimitives.ReadUInt32BigEndian(msgPayload.Slice(offset, 4));
                if (providerOrientedCode == ItuTt35ProviderOrientedDolbyVision && !context.IsDolbyVision)
                {
                    context.IsDolbyVision = true;
                    context.MetadataDirty = true;
                }

                break;
            }
        }
    }

    // SEI 5 - user_data_unregistered (H.265 Annex D.2.7)
    private static void ParseSeiUserDataUnregistered(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        if (msgPayload.Length <= 16 || !string.IsNullOrEmpty(context.EncoderInfo))
            return;

        var uuid = msgPayload[..16];
        var userData = msgPayload[16..];

        var end = Math.Min(userData.Length, MaxEncoderInfoLength);
        while (end > 0 && userData[end - 1] == 0x00)
            end--;

        if (end <= 0)
            return;

        var trimmed = userData[..end];
        var isX265 = uuid.SequenceEqual(X265SeiUuid) || trimmed.StartsWith("x265"u8);
        if (!isX265 && (end < 4 || !IsPrintableAsciiText(trimmed)))
            return;

        if (isX265)
            context.IsX265 = true;
        context.EncoderInfo = Encoding.UTF8.GetString(trimmed);
    }

    private static bool IsPrintableAsciiText(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b is (< 0x20 or > 0x7E) and not ((byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }

        return true;
    }

    // SEI 6 - recovery_point (H.265 Annex D.2.8)
    private static void ParseSeiRecoveryPoint(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(msgPayload);
        if (!reader.TryReadSe(out var recoveryPocCnt) ||
            !reader.TryReadBit(out var exactMatchFlag) ||
            !reader.TryReadBit(out var brokenLinkFlag))
        {
            return;
        }

        context.HasOpenGopRecoveryPoints = true;
        context.LastRecoveryPocCnt = recoveryPocCnt;
        context.RecoveryExactMatchFlag = exactMatchFlag;
        context.RecoveryBrokenLinkFlag = brokenLinkFlag;
    }

    // SEI 129 - active_parameter_sets
    private static void ParseSeiActiveParameterSets(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        var reader = new RbspBitReader(msgPayload);
        if (!reader.TrySkipBits(6) ||
            !reader.TryReadUe(out var numSpsIdsMinus1) ||
            numSpsIdsMinus1 >= MaxSpsCount)
        {
            return;
        }

        if (!reader.TryReadUe(out var firstActiveSpsId) || firstActiveSpsId >= MaxSpsCount)
            return;

        if (context.ActiveSpsId != (int)firstActiveSpsId && context.SeqParameterSets[firstActiveSpsId] is not null)
        {
            context.ActiveSpsId = (int)firstActiveSpsId;
            context.MetadataDirty = true;
        }
    }

    // SEI 137 - mastering_display_colour_volume (SMPTE ST 2086 / H.265 D.2.28)
    private static void ParseSeiMasteringDisplayColourVolume(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        if (msgPayload.Length < 24)
            return;

        Span<ushort> primaries = stackalloc ushort[8];
        for (var i = 0; i < 8; i++)
        {
            primaries[i] = BinaryPrimitives.ReadUInt16BigEndian(msgPayload.Slice(i * 2, 2));
        }

        var maxLuminance = BinaryPrimitives.ReadUInt32BigEndian(msgPayload.Slice(16, 4));
        var minLuminance = BinaryPrimitives.ReadUInt32BigEndian(msgPayload.Slice(20, 4));

        // Reorder primaries to RGB indices regardless of encoder channel ordering (GBR per spec vs RGB).
        int r = 4, g = 4, b = 4;
        for (var c = 0; c < 3; c++)
        {
            var x = primaries[c * 2];
            var y = primaries[c * 2 + 1];
            if (x < 17500 && y < 17500)
                b = c;
            else if (y >= x)
                g = c;
            else
                r = c;
        }

        if ((r | g | b) >= 4)
        {
            g = 0;
            b = 1;
            r = 2;
        }

        var primariesValid = false;
        for (var i = 0; i < 8; i++)
        {
            if (primaries[i] > 50000)
            {
                primariesValid = false;
                break;
            }

            if (primaries[i] > 0)
                primariesValid = true;
        }

        var formattedPrimaries = string.Empty;
        if (primariesValid)
        {
            foreach (var preset in MasteringDisplayPresets)
            {
                if (MatchesPrimaryPair(primaries[g * 2], primaries[g * 2 + 1], preset.Gx, preset.Gy, tolerance: 25) &&
                    MatchesPrimaryPair(primaries[b * 2], primaries[b * 2 + 1], preset.Bx, preset.By, tolerance: 25) &&
                    MatchesPrimaryPair(primaries[r * 2], primaries[r * 2 + 1], preset.Rx, preset.Ry, tolerance: 25) &&
                    MatchesWhitePoint(primaries[6], primaries[7], preset.Wx, preset.Wy))
                {
                    formattedPrimaries = FormatColourPrimaries(preset.Code);
                    break;
                }
            }

            if (string.IsNullOrEmpty(formattedPrimaries))
            {
                var rx = primaries[r * 2] / 50000.0;
                var ry = primaries[r * 2 + 1] / 50000.0;
                var gx = primaries[g * 2] / 50000.0;
                var gy = primaries[g * 2 + 1] / 50000.0;
                var bx = primaries[b * 2] / 50000.0;
                var by = primaries[b * 2 + 1] / 50000.0;
                var wx = primaries[6] / 50000.0;
                var wy = primaries[7] / 50000.0;

                formattedPrimaries = string.Create(
                    CultureInfo.InvariantCulture,
                    $"R: x={rx:0.000000} y={ry:0.000000}, G: x={gx:0.000000} y={gy:0.000000}, B: x={bx:0.000000} y={by:0.000000}, White point: x={wx:0.000000} y={wy:0.000000}");
            }
        }

        var maxLuminanceNits = maxLuminance >= 10000
            ? (uint)Math.Round(maxLuminance / 10000.0)
            : 0U;

        var formattedLuminance = maxLuminance > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"min: {minLuminance / 10000.0:0.0000} cd/m2, max: {maxLuminance / 10000.0:0.0000} cd/m2")
            : string.Empty;

        if (context.MasteringDisplayColorPrimaries != formattedPrimaries ||
            context.MasteringDisplayLuminance != formattedLuminance ||
            context.MasteringDisplayMaxLuminanceNits != maxLuminanceNits)
        {
            context.MasteringDisplayColorPrimaries = formattedPrimaries;
            context.MasteringDisplayLuminance = formattedLuminance;
            if (maxLuminanceNits > 0)
                context.MasteringDisplayMaxLuminanceNits = maxLuminanceNits;
            context.MetadataDirty = true;
        }
    }

    private static bool MatchesPrimaryPair(
        ushort actualX,
        ushort actualY,
        ushort targetX,
        ushort targetY,
        int tolerance) =>
        actualX >= targetX - tolerance && actualX < targetX + tolerance &&
        actualY >= targetY - tolerance && actualY < targetY + tolerance;

    private static bool MatchesWhitePoint(ushort actualX, ushort actualY, ushort targetX, ushort targetY) =>
        actualX >= targetX - 2 && actualX < targetX + 3 &&
        actualY >= targetY - 2 && actualY < targetY + 3;

    // SEI 144 - content_light_level_info (H.265 D.2.35)
    private static void ParseSeiContentLightLevel(ReadOnlySpan<byte> msgPayload, ExtendedDataSet context)
    {
        if (msgPayload.Length < 4)
            return;

        uint maxCll = BinaryPrimitives.ReadUInt16BigEndian(msgPayload[..2]);
        uint maxFall = BinaryPrimitives.ReadUInt16BigEndian(msgPayload.Slice(2, 2));

        if (!context.LightLevelAvailable ||
            context.MaximumContentLightLevel != maxCll ||
            context.MaximumFrameAverageLightLevel != maxFall)
        {
            context.MaximumContentLightLevel = maxCll;
            context.MaximumFrameAverageLightLevel = maxFall;
            context.LightLevelAvailable = true;
            context.MetadataDirty = true;
        }
    }

    // SEI 147 - alternative_transfer_characteristics (H.265 D.2.38)
    private static void ParseSeiAlternativeTransferCharacteristics(
        ReadOnlySpan<byte> msgPayload,
        ExtendedDataSet context)
    {
        if (msgPayload.IsEmpty)
            return;

        var preferred = msgPayload[0];
        if (context.PreferredTransferCharacteristics != preferred)
        {
            context.PreferredTransferCharacteristics = preferred;
            context.MetadataDirty = true;
        }
    }

    // vui_parameters (H.265 Annex E.2.1)
    private static bool TryParseVuiParameters(
        ref RbspBitReader reader,
        uint maxNumSubLayersMinus1,
        out VuiParameters vui)
    {
        vui = VuiParameters.Default;

        var numUnitsInTick = 0U;
        var timeScale = 0U;
        ushort sarWidth = 0;
        ushort sarHeight = 0;
        byte aspectRatioIdc = 0;
        byte videoFormat = 5;
        byte videoFullRangeFlag = 0;
        byte colourPrimaries = 2;
        var transferCharacteristics = UnspecifiedTransferCharacteristic;
        byte matrixCoefficients = 2;
        var colourDescriptionPresentFlag = false;

        if (!reader.TryReadBit(out var aspectRatioInfoPresentFlag))
            return false;

        if (aspectRatioInfoPresentFlag)
        {
            if (!reader.TryReadBits(8, out var arIdc))
                return false;

            aspectRatioIdc = (byte)arIdc;
            if (aspectRatioIdc == 0xFF)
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

        if (!reader.TryReadBit(out var overscanInfoPresentFlag))
            return false;

        if (overscanInfoPresentFlag && !reader.TrySkipBits(1))
            return false;

        if (!reader.TryReadBit(out var videoSignalTypePresentFlag))
            return false;

        if (videoSignalTypePresentFlag)
        {
            if (!reader.TryReadBits(3, out var vf) ||
                !reader.TryReadBits(1, out var fullRange) ||
                !reader.TryReadBit(out colourDescriptionPresentFlag))
            {
                return false;
            }

            videoFormat = (byte)vf;
            videoFullRangeFlag = (byte)fullRange;

            if (colourDescriptionPresentFlag)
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

        if (!reader.TryReadBit(out var chromaLocInfoPresentFlag))
            return false;

        if (chromaLocInfoPresentFlag && !reader.TrySkipUeMulti(2))
            return false;

        if (!reader.TrySkipBits(1) || // neutral_chroma_indication_flag
            !reader.TryReadBit(out var fieldSeqFlag) ||
            !reader.TryReadBit(out var frameFieldInfoPresentFlag) ||
            !reader.TryReadBit(out var defaultDisplayWindowFlag))
        {
            return false;
        }

        if (defaultDisplayWindowFlag && !reader.TrySkipUeMulti(4))
            return false;

        if (!reader.TryReadBit(out var timingInfoPresentFlag))
            return false;

        HrdCommonParameters? hrdCommon = null;
        SubLayerHrdParameters? nalHrd = null;
        SubLayerHrdParameters? vclHrd = null;
        var vuiPocProportionalToTimingFlag = false;
        var vuiNumTicksPocDiffOneMinus1 = 0U;
        var hasFixedElementalDuration = false;
        var elementalDurationInTcMinus1 = 0U;

        if (timingInfoPresentFlag)
        {
            if (!reader.TryReadBits(32, out numUnitsInTick) ||
                !reader.TryReadBits(32, out timeScale) ||
                !reader.TryReadBit(out vuiPocProportionalToTimingFlag))
            {
                return false;
            }

            if (vuiPocProportionalToTimingFlag && !reader.TryReadUe(out vuiNumTicksPocDiffOneMinus1))
                return false;

            if (!reader.TryReadBit(out var hrdParametersPresentFlag))
                return false;

            if (hrdParametersPresentFlag &&
                !TryParseHrdParameters(
                    ref reader,
                    commonInfPresentFlag: true,
                    maxNumSubLayersMinus1,
                    ref hrdCommon,
                    ref nalHrd,
                    ref vclHrd,
                    out hasFixedElementalDuration,
                    out elementalDurationInTcMinus1))
            {
                return false;
            }
        }

        if (!reader.TryReadBit(out var bitstreamRestrictionFlag))
            return false;

        if (bitstreamRestrictionFlag)
        {
            if (!reader.TrySkipBits(3) || !reader.TrySkipUeMulti(5))
                return false;
        }

        vui = new VuiParameters(
            NalHrd: nalHrd,
            VclHrd: vclHrd,
            HrdCommon: hrdCommon,
            NumUnitsInTick: numUnitsInTick,
            TimeScale: timeScale,
            NumTicksPocDiffOneMinus1: vuiNumTicksPocDiffOneMinus1,
            ElementalDurationInTcMinus1: elementalDurationInTcMinus1,
            SarWidth: sarWidth,
            SarHeight: sarHeight,
            AspectRatioIdc: aspectRatioIdc,
            VideoFormat: videoFormat,
            VideoFullRangeFlag: videoFullRangeFlag,
            ColourPrimaries: colourPrimaries,
            TransferCharacteristics: transferCharacteristics,
            MatrixCoefficients: matrixCoefficients,
            AspectRatioInfoPresentFlag: aspectRatioInfoPresentFlag,
            VideoSignalTypePresentFlag: videoSignalTypePresentFlag,
            FieldSeqFlag: fieldSeqFlag,
            FrameFieldInfoPresentFlag: frameFieldInfoPresentFlag,
            ColourDescriptionPresentFlag: colourDescriptionPresentFlag,
            TimingInfoPresentFlag: timingInfoPresentFlag,
            PocProportionalToTimingFlag: vuiPocProportionalToTimingFlag,
            HasFixedElementalDuration: hasFixedElementalDuration);

        return true;
    }

    // st_ref_pic_set (H.265 7.3.7)
    private static bool TrySkipShortTermRefPicSets(ref RbspBitReader reader, uint numShortTermRefPicSets)
    {
        var numDeltaPocsPrev = 0U;

        for (var stRpsIdx = 0U; stRpsIdx < numShortTermRefPicSets; stRpsIdx++)
        {
            var interRefPicSetPredictionFlag = false;
            if (stRpsIdx > 0 && !reader.TryReadBit(out interRefPicSetPredictionFlag))
                return false;

            if (interRefPicSetPredictionFlag)
            {
                if (!reader.TrySkipBits(1) || // delta_rps_sign
                    !reader.TrySkipUe()) // abs_delta_rps_minus1
                {
                    return false;
                }

                var numDeltaPocs = 0U;
                for (var j = 0U; j <= numDeltaPocsPrev; j++)
                {
                    if (!reader.TryReadBit(out var usedByCurrPicFlag))
                        return false;

                    if (usedByCurrPicFlag)
                    {
                        numDeltaPocs++;
                    }
                    else
                    {
                        if (!reader.TryReadBit(out var useDeltaFlag))
                            return false;

                        if (useDeltaFlag)
                            numDeltaPocs++;
                    }
                }

                if (numDeltaPocs > MaxDpbSize)
                    return false;

                numDeltaPocsPrev = numDeltaPocs;
            }
            else
            {
                if (!reader.TryReadUe(out var numNegativePics) ||
                    !reader.TryReadUe(out var numPositivePics) ||
                    (ulong)numNegativePics + numPositivePics > MaxDpbSize)
                {
                    return false;
                }

                numDeltaPocsPrev = numNegativePics + numPositivePics;
                for (var i = 0U; i < numDeltaPocsPrev; i++)
                {
                    if (!reader.TrySkipUe() || !reader.TrySkipBits(1))
                        return false;
                }
            }
        }

        return true;
    }

    // scaling_list_data (H.265 7.3.4)
    private static bool TrySkipScalingListData(ref RbspBitReader reader)
    {
        for (var sizeId = 0; sizeId < 4; sizeId++)
        {
            var matrixCount = sizeId == 3 ? 2 : 6;
            for (var matrixId = 0; matrixId < matrixCount; matrixId++)
            {
                if (!reader.TryReadBit(out var scalingListPredModeFlag))
                    return false;

                if (!scalingListPredModeFlag)
                {
                    if (!reader.TrySkipUe()) // scaling_list_pred_matrix_id_delta
                        return false;
                }
                else
                {
                    var coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1 && !reader.TrySkipUe()) // scaling_list_dc_coef_minus8 (se(v))
                        return false;

                    if (!reader.TrySkipUeMulti(coefNum)) // scaling_list_delta_coef (se(v))
                        return false;
                }
            }
        }

        return true;
    }

    // profile_tier_level (H.265 7.3.3)
    private static bool TryParseProfileTierLevel(
        ref RbspBitReader reader,
        uint maxNumSubLayersMinus1,
        out ProfileTierLevelInfo ptl)
    {
        ptl = default;
        if (maxNumSubLayersMinus1 > MaxSubLayersMinus1)
            return false;

        if (!reader.TryReadBits(2, out var profileSpace) ||
            !reader.TryReadBit(out var tierFlag) ||
            !reader.TryReadBits(5, out var profileIdc) ||
            !reader.TryReadBits(32, out var profileCompatibilityFlags) ||
            !reader.TryReadBit(out var progressiveSourceFlag) ||
            !reader.TryReadBit(out var interlacedSourceFlag) ||
            !reader.TrySkipBits(1) || // general_non_packed_constraint_flag
            !reader.TryReadBit(out var frameOnlyConstraintFlag) ||
            !reader.TrySkipBits(44) || // general_reserved_zero_44bits / RExt constraint flags
            !reader.TryReadBits(8, out var levelIdc))
        {
            return false;
        }

        Span<bool> subLayerProfilePresent = stackalloc bool[MaxSubLayersMinus1];
        Span<bool> subLayerLevelPresent = stackalloc bool[MaxSubLayersMinus1];

        for (var i = 0; i < (int)maxNumSubLayersMinus1; i++)
        {
            if (!reader.TryReadBit(out subLayerProfilePresent[i]) ||
                !reader.TryReadBit(out subLayerLevelPresent[i]))
            {
                return false;
            }
        }

        // H.265 7.3.3: for (i = maxNumSubLayersMinus1; i < 8; i++) reserved_zero_2bits[i]
        if (maxNumSubLayersMinus1 > 0 && !reader.TrySkipBits((8 - (int)maxNumSubLayersMinus1) * 2))
            return false;

        for (var i = 0; i < (int)maxNumSubLayersMinus1; i++)
        {
            if (subLayerProfilePresent[i] && !reader.TrySkipBits(88))
                return false;

            if (subLayerLevelPresent[i] && !reader.TrySkipBits(8))
                return false;
        }

        ptl = new ProfileTierLevelInfo(
            ProfileSpace: (byte)profileSpace,
            TierFlag: tierFlag,
            ProfileIdc: (byte)profileIdc,
            ProfileCompatibilityFlags: profileCompatibilityFlags,
            LevelIdc: (byte)levelIdc,
            ProgressiveSourceFlag: progressiveSourceFlag,
            InterlacedSourceFlag: interlacedSourceFlag,
            FrameOnlyConstraintFlag: frameOnlyConstraintFlag);

        return true;
    }

    // hrd_parameters (H.265 Annex E.2.2)
    private static bool TryParseHrdParameters(
        ref RbspBitReader reader,
        bool commonInfPresentFlag,
        uint maxNumSubLayersMinus1,
        ref HrdCommonParameters? hrdCommon,
        ref SubLayerHrdParameters? nalHrd,
        ref SubLayerHrdParameters? vclHrd,
        out bool hasFixedElementalDuration,
        out uint elementalDurationInTcMinus1)
    {
        hasFixedElementalDuration = false;
        elementalDurationInTcMinus1 = 0U;

        if (maxNumSubLayersMinus1 > MaxSubLayersMinus1)
            return false;

        byte bitRateScale = 0;
        byte cpbSizeScale = 0;
        bool nalHrdPresent;
        bool vclHrdPresent;
        var subPicHrdParamsPresent = false;

        if (commonInfPresentFlag)
        {
            if (!reader.TryReadBit(out nalHrdPresent) ||
                !reader.TryReadBit(out vclHrdPresent))
            {
                return false;
            }

            byte duCpbRemovalDelayIncrementLengthMinus1 = 0;
            byte dpbOutputDelayDuLengthMinus1 = 0;
            byte initDelay = 0;
            byte auDelay = 0;
            byte dpbDelay = 0;

            if (nalHrdPresent || vclHrdPresent)
            {
                if (!reader.TryReadBit(out subPicHrdParamsPresent))
                    return false;

                if (subPicHrdParamsPresent)
                {
                    if (!reader.TrySkipBits(8) || // tick_divisor_minus2
                        !reader.TryReadBits(5, out var duInc) ||
                        !reader.TrySkipBits(1) || // sub_pic_cpb_params_in_pic_timing_sei_flag
                        !reader.TryReadBits(5, out var dpbDu))
                    {
                        return false;
                    }

                    duCpbRemovalDelayIncrementLengthMinus1 = (byte)duInc;
                    dpbOutputDelayDuLengthMinus1 = (byte)dpbDu;
                }

                if (!reader.TryReadBits(4, out var brs) ||
                    !reader.TryReadBits(4, out var css))
                {
                    return false;
                }

                bitRateScale = (byte)brs;
                cpbSizeScale = (byte)css;

                if (subPicHrdParamsPresent && !reader.TrySkipBits(4)) // cpb_size_du_scale
                    return false;

                if (!reader.TryReadBits(5, out var initDelayRaw) ||
                    !reader.TryReadBits(5, out var auDelayRaw) ||
                    !reader.TryReadBits(5, out var dpbDelayRaw))
                {
                    return false;
                }

                initDelay = (byte)initDelayRaw;
                auDelay = (byte)auDelayRaw;
                dpbDelay = (byte)dpbDelayRaw;
            }

            hrdCommon = new HrdCommonParameters(
                nalHrdPresent,
                vclHrdPresent,
                subPicHrdParamsPresent,
                bitRateScale,
                cpbSizeScale,
                duCpbRemovalDelayIncrementLengthMinus1,
                dpbOutputDelayDuLengthMinus1,
                initDelay,
                auDelay,
                dpbDelay);
        }
        else
        {
            // H.265 E.3.2: When commonInfPresentFlag == 0, common HRD syntax elements are inherited
            // from the immediately preceding hrd_parameters() syntax structure in the same VPS.
            if (hrdCommon is null)
                return false;

            nalHrdPresent = hrdCommon.NalHrdParametersPresentFlag;
            vclHrdPresent = hrdCommon.VclHrdParametersPresentFlag;
            subPicHrdParamsPresent = hrdCommon.SubPicHrdParamsPresentFlag;
            bitRateScale = hrdCommon.BitRateScale;
            cpbSizeScale = hrdCommon.CpbSizeScale;
        }

        for (var subLayer = 0U; subLayer <= maxNumSubLayersMinus1; subLayer++)
        {
            if (!reader.TryReadBit(out var fixedPicRateGeneralFlag))
                return false;

            var fixedPicRateWithinCvsFlag = true;
            if (!fixedPicRateGeneralFlag && !reader.TryReadBit(out fixedPicRateWithinCvsFlag))
                return false;

            var lowDelayHrdFlag = false;
            var subLayerElemDurationMinus1 = 0U;
            if (fixedPicRateWithinCvsFlag)
            {
                if (!reader.TryReadUe(out subLayerElemDurationMinus1)) // elemental_duration_in_tc_minus1
                    return false;
            }
            else if (!reader.TryReadBit(out lowDelayHrdFlag))
            {
                return false;
            }

            if (subLayer == maxNumSubLayersMinus1)
            {
                hasFixedElementalDuration = fixedPicRateWithinCvsFlag;
                elementalDurationInTcMinus1 = subLayerElemDurationMinus1;
            }

            var cpbCntMinus1 = 0U;
            if (!lowDelayHrdFlag)
            {
                if (!reader.TryReadUe(out cpbCntMinus1) || cpbCntMinus1 > MaxCpbCountMinus1)
                    return false;
            }

            if (nalHrdPresent &&
                !TryParseSubLayerHrdParameters(
                    ref reader,
                    subPicHrdParamsPresent,
                    bitRateScale,
                    cpbSizeScale,
                    cpbCntMinus1,
                    out nalHrd))
            {
                return false;
            }

            if (vclHrdPresent &&
                !TryParseSubLayerHrdParameters(
                    ref reader,
                    subPicHrdParamsPresent,
                    bitRateScale,
                    cpbSizeScale,
                    cpbCntMinus1,
                    out vclHrd))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseSubLayerHrdParameters(
        ref RbspBitReader reader,
        bool subPicHrdParamsPresent,
        byte bitRateScale,
        byte cpbSizeScale,
        uint cpbCntMinus1,
        out SubLayerHrdParameters? hrdParams)
    {
        hrdParams = null;
        var schedSel = new List<HrdSchedSelEntry>((int)cpbCntMinus1 + 1);

        var bitRateShift = 6 + bitRateScale;
        var cpbSizeShift = 4 + cpbSizeScale;

        for (var i = 0U; i <= cpbCntMinus1; i++)
        {
            if (!reader.TryReadUe(out var bitRateValueMinus1) ||
                !reader.TryReadUe(out var cpbSizeValueMinus1))
            {
                return false;
            }

            if (subPicHrdParamsPresent && !reader.TrySkipUeMulti(2))
                return false;

            if (!reader.TryReadBit(out var cbrFlag))
                return false;

            var bitRateValue = (bitRateValueMinus1 + 1UL) << bitRateShift;
            var cpbSizeValue = (cpbSizeValueMinus1 + 1UL) << cpbSizeShift;
            schedSel.Add(new HrdSchedSelEntry(bitRateValue, cpbSizeValue, cbrFlag));
        }

        hrdParams = new SubLayerHrdParameters(schedSel);
        return true;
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
             (context.HasConfirmedActiveSps && context.FirstAccessUnitCompleted) ||
             context.PesPacketsScanned >= MaxInitPesPackets))
        {
            context.FirstAccessUnitCompleted = true;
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

        var isFieldPicStruct = context.PicStruct is 1 or 2 or 9 or 10 or 11 or 12;
        var isFieldCoded = sps.Vui.FieldSeqFlag || isFieldPicStruct;

        if (stream.VideoFormat == TSVideoFormat.Unknown || stream.IsInterlacedFromBitstream)
        {
            stream.IsInterlaced = isFieldCoded ||
                                  sps.ProfileTierLevel is { InterlacedSourceFlag: true, ProgressiveSourceFlag: false };
            stream.IsInterlacedFromBitstream = true;
        }

        if (stream.FrameRateEnumerator == 0 || stream.FrameRateDenominator == 0 || stream.FrameRateFromBitstream)
        {
            var timingApplied = false;
            if (TryResolveHevcFrameRate(context, sps, out var fpsNum, out var fpsDen))
            {
                stream.FrameRateEnumerator = fpsNum;
                stream.FrameRateDenominator = fpsDen;
                stream.FrameRateFromBitstream = true;
                timingApplied = true;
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
            if (sps.CroppedWidth > 0 && sps.CroppedHeight > 0)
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

        if (sps.ProfileTierLevel.ProfileSpace != 0)
            return;

        stream.EncodingProfile = FormatEncodingProfile(sps);

        if (context.HasConfirmedActiveSps)
        {
            context.RecordConfirmedFormat(new AppliedFormatSignature(
                stream.Width,
                stream.Height,
                stream.IsInterlaced,
                stream.FrameRateEnumerator,
                stream.FrameRateDenominator,
                stream.AspectRatio,
                stream.EncodingProfile,
                sps.ChromaFormatIdc,
                sps.BitDepthLumaMinus8));
        }

        var extendedDiagnostics = BDInfoLibSettings.ExtendedStreamDiagnostics;
        var formatInfo = new List<string>();

        var chromaFormat = sps.ChromaFormatIdc switch
        {
            1 => "4:2:0",
            2 => "4:2:2",
            3 => "4:4:4",
            _ => string.Empty
        };

        if (!string.IsNullOrEmpty(chromaFormat))
            formatInfo.Add(chromaFormat);

        if (sps.BitDepthLumaMinus8 == sps.BitDepthChromaMinus8 || sps.ChromaFormatIdc == 0)
        {
            formatInfo.Add(string.Create(CultureInfo.InvariantCulture, $"{sps.BitDepthLumaMinus8 + 8} bits"));
        }

        if (context.MasteringDisplayMaxLuminanceNits > 0)
        {
            formatInfo.Add(string.Create(CultureInfo.InvariantCulture, $"{context.MasteringDisplayMaxLuminanceNits}nits"));
        }

        AppendDynamicRangeFormatInfo(formatInfo, context, sps);

        if (sps.Vui.VideoSignalTypePresentFlag)
        {
            if (extendedDiagnostics)
            {
                formatInfo.Add(sps.Vui.VideoFullRangeFlag == 1 ? "Full Range" : "Limited Range");
            }

            if (sps.Vui.ColourDescriptionPresentFlag)
            {
                var primaries = FormatColourPrimaries(sps.Vui.ColourPrimaries);
                if (!string.IsNullOrEmpty(primaries))
                    formatInfo.Add(primaries);

                if (extendedDiagnostics)
                {
                    var transfer = FormatTransferCharacteristics(sps.Vui.TransferCharacteristics);
                    if (!string.IsNullOrEmpty(transfer))
                        formatInfo.Add(transfer);

                    var matrix = FormatMatrixCoefficients(sps.Vui.MatrixCoefficients);
                    if (!string.IsNullOrEmpty(matrix))
                        formatInfo.Add(matrix);
                }
            }
        }

        if (extendedDiagnostics)
        {
            if (!string.IsNullOrEmpty(context.MasteringDisplayColorPrimaries))
            {
                formatInfo.Add("Mastering display color primaries: " + context.MasteringDisplayColorPrimaries);
            }

            if (!string.IsNullOrEmpty(context.MasteringDisplayLuminance))
            {
                formatInfo.Add("Mastering display luminance: " + context.MasteringDisplayLuminance);
            }

            if (context.LightLevelAvailable && context.MaximumContentLightLevel > 0)
            {
                formatInfo.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Maximum Content Light Level: {context.MaximumContentLightLevel} cd / m2"));
                formatInfo.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Maximum Frame-Average Light Level: {context.MaximumFrameAverageLightLevel} cd/m2"));
            }
        }

        // Atomic reference swap so concurrent readers on UI threads never observe an in-progress list mutation.
        context.ExtendedFormatInfo = formatInfo;
    }

    private static bool TryResolveHevcFrameRate(
        ExtendedDataSet context,
        SeqParameterSet sps,
        out int numeratorOut,
        out int denominatorOut)
    {
        numeratorOut = 0;
        denominatorOut = 0;

        uint timeScale;
        uint numUnitsInTick;
        bool pocProportional;
        uint numTicksPocDiffOneMinus1;
        bool hasFixedElementalDuration;
        uint elementalDurationMinus1;

        if (sps.Vui is { TimingInfoPresentFlag: true, NumUnitsInTick: > 0, TimeScale: > 0 })
        {
            timeScale = sps.Vui.TimeScale;
            numUnitsInTick = sps.Vui.NumUnitsInTick;
            pocProportional = sps.Vui.PocProportionalToTimingFlag;
            numTicksPocDiffOneMinus1 = sps.Vui.NumTicksPocDiffOneMinus1;
            hasFixedElementalDuration = sps.Vui.HasFixedElementalDuration;
            elementalDurationMinus1 = sps.Vui.ElementalDurationInTcMinus1;
        }
        else if (sps.VpsId < MaxVpsCount &&
                 context.VideoParamSets[sps.VpsId] is
                 {
                     TimingInfoPresentFlag: true,
                     NumUnitsInTick: > 0,
                     TimeScale: > 0
                 } vps)
        {
            timeScale = vps.TimeScale;
            numUnitsInTick = vps.NumUnitsInTick;
            pocProportional = vps.PocProportionalToTimingFlag;
            numTicksPocDiffOneMinus1 = vps.NumTicksPocDiffOneMinus1;
            hasFixedElementalDuration = vps.HasFixedElementalDuration;
            elementalDurationMinus1 = vps.ElementalDurationInTcMinus1;
        }
        else
        {
            return false;
        }

        // H.265 Annex E (E.3.2 / E.3.3): apply elemental duration or POC-proportional tick multiplier,
        // and double ticks per frame when pictures are coded as fields (field_seq_flag).
        var ticksPerPicture = hasFixedElementalDuration
            ? (ulong)elementalDurationMinus1 + 1UL
            : pocProportional
                ? (ulong)numTicksPocDiffOneMinus1 + 1UL
                : 1UL;

        var fieldFactor = sps.Vui.FieldSeqFlag ? 2UL : 1UL;

        var denominator128 = (UInt128)numUnitsInTick * ticksPerPicture * fieldFactor;
        if (denominator128 == 0 || denominator128 > ulong.MaxValue)
            return false;

        var numerator = (ulong)timeScale;
        var denominator = (ulong)denominator128;
        var gcd = TSH26XCommon.GreatestCommonDivisor(numerator, denominator);
        if (gcd > 1)
        {
            numerator /= gcd;
            denominator /= gcd;
        }

        if (numerator is 0 or > int.MaxValue || denominator is 0 or > int.MaxValue)
            return false;

        numeratorOut = (int)numerator;
        denominatorOut = (int)denominator;
        return true;
    }

    private static void AppendDynamicRangeFormatInfo(
        List<string> formatInfo,
        ExtendedDataSet context,
        SeqParameterSet sps)
    {
        var vuiTransfer = sps.Vui is { VideoSignalTypePresentFlag: true, ColourDescriptionPresentFlag: true }
            ? sps.Vui.TransferCharacteristics
            : UnspecifiedTransferCharacteristic;

        var effectiveTransfer = context.PreferredTransferCharacteristics != UnspecifiedTransferCharacteristic
            ? context.PreferredTransferCharacteristics
            : vuiTransfer;

        var is10BitOrHigher = sps.BitDepthLumaMinus8 + 8 >= 10;
        var isBt2020 = sps.Vui is
        {
            VideoSignalTypePresentFlag: true,
            ColourDescriptionPresentFlag: true,
            ColourPrimaries: ColourPrimariesBt2020
        };

        var isPqHdr = is10BitOrHigher && isBt2020 &&
                      (vuiTransfer == TransferCharacteristicPq || effectiveTransfer == TransferCharacteristicPq);
        var isHlgHdr = is10BitOrHigher && isBt2020 && effectiveTransfer == TransferCharacteristicHlg;

        if (context.IsDolbyVision)
        {
            var dvLabel = context.DolbyVisionElType switch
            {
                DolbyVisionElType.FEL => "Dolby Vision FEL",
                DolbyVisionElType.MEL => "Dolby Vision MEL",
                _ => "Dolby Vision"
            };
            formatInfo.Add(dvLabel);
            if (context.IsHdr10Plus)
                formatInfo.Add(FormatHdr10PlusLabel(context));
        }
        else if (context.IsHdr10Plus)
        {
            formatInfo.Add(FormatHdr10PlusLabel(context));
        }
        else if (isPqHdr)
        {
            formatInfo.Add("HDR10");
        }
        else if (isHlgHdr)
        {
            formatInfo.Add("HLG");
        }
    }

    private static bool TryParseHdr10PlusPayload(ReadOnlySpan<byte> payload, out Hdr10PlusProfile profile)
    {
        profile = Hdr10PlusProfile.None;
        var reader = new RbspBitReader(payload);

        // SMPTE ST 2094-40 / CTA-861-G Annex S: num_windows u(2), valid range 1..3.
        if (!reader.TryReadBits(2, out var numWindows) || numWindows is < 1 or > 3)
            return false;

        // Window geometry for secondary windows w = 1..num_windows - 1:
        // 4 corner coords * u(16) + 2 ellipse centers * u(16) + rotation_angle u(8) +
        // 3 ellipse semiaxes * u(16) + overlap_process_option u(1) = 153 bits per window.
        if (numWindows > 1 && !reader.TrySkipBits((numWindows - 1L) * 153L))
            return false;

        if (!reader.TryReadBits(27, out var targetedDisplayMaxLuminance) ||
            !reader.TryReadBit(out var targetedActualPeakLuminanceFlag))
        {
            return false;
        }

        if (targetedActualPeakLuminanceFlag)
        {
            if (!reader.TryReadBits(5, out var numRowsTargeted) ||
                !reader.TryReadBits(5, out var numColsTargeted) ||
                !reader.TrySkipBits((long)numRowsTargeted * numColsTargeted * 4L))
            {
                return false;
            }
        }

        for (var w = 0U; w < numWindows; w++)
        {
            // maxscl[w][0..2] (3 * u(17) = 51 bits) + average_maxrgb[w] u(17) = 68 bits
            if (!reader.TrySkipBits(68) ||
                !reader.TryReadBits(4, out var numDistributionPercentiles) ||
                // distribution_maxrgb_percentages[w][i] u(7) + distribution_maxrgb_percentiles[w][i] u(17) = 24 bits each
                !reader.TrySkipBits(numDistributionPercentiles * 24L) ||
                // fraction_bright_pixels[w] u(10)
                !reader.TrySkipBits(10))
            {
                return false;
            }
        }

        if (!reader.TryReadBit(out var masteringActualPeakLuminanceFlag))
            return false;

        if (masteringActualPeakLuminanceFlag)
        {
            if (!reader.TryReadBits(5, out var numRowsMastering) ||
                !reader.TryReadBits(5, out var numColsMastering) ||
                !reader.TrySkipBits((long)numRowsMastering * numColsMastering * 4L))
            {
                return false;
            }
        }

        var anyToneMappingFlag = false;
        var hasProfileBToneMapping = false;

        for (var w = 0U; w < numWindows; w++)
        {
            if (!reader.TryReadBit(out var toneMappingFlag))
                return false;

            if (toneMappingFlag)
            {
                anyToneMappingFlag = true;
                // knee_point_x[w] u(12) + knee_point_y[w] u(12) = 24 bits, num_bezier_curve_anchors[w] u(4)
                if (!reader.TrySkipBits(24) ||
                    !reader.TryReadBits(4, out var numBezierAnchors) ||
                    // bezier_curve_anchors[w][i] u(10)
                    !reader.TrySkipBits(numBezierAnchors * 10L))
                {
                    return false;
                }

                if (targetedDisplayMaxLuminance > 0 && numBezierAnchors > 0)
                {
                    hasProfileBToneMapping = true;
                }
            }

            if (!reader.TryReadBit(out var colorSaturationMappingFlag))
                return false;

            if (colorSaturationMappingFlag && !reader.TrySkipBits(6))
                return false;
        }

        if (hasProfileBToneMapping)
        {
            profile = Hdr10PlusProfile.ProfileB;
        }
        else if (targetedDisplayMaxLuminance == 0 && !anyToneMappingFlag)
        {
            profile = Hdr10PlusProfile.ProfileA;
        }

        return true;
    }

    private static string FormatHdr10PlusLabel(ExtendedDataSet context)
    {
        if (!context.HasHdr10PlusApplicationVersion)
        {
            return context.Hdr10PlusProfile switch
            {
                Hdr10PlusProfile.ProfileB => "HDR10+ Profile B",
                Hdr10PlusProfile.ProfileA => "HDR10+ Profile A",
                _ => "HDR10+"
            };
        }

        return (context.Hdr10PlusApplicationVersion, context.Hdr10PlusProfile) switch
        {
            (1, Hdr10PlusProfile.ProfileB) => "HDR10+ v1 Profile B",
            (1, Hdr10PlusProfile.ProfileA) => "HDR10+ v1 Profile A",
            (1, _) => "HDR10+ v1",
            (0, Hdr10PlusProfile.ProfileB) => "HDR10+ v0 Profile B",
            (0, Hdr10PlusProfile.ProfileA) => "HDR10+ v0 Profile A",
            (0, _) => "HDR10+ v0",
            (var version, Hdr10PlusProfile.ProfileB) =>
                string.Create(CultureInfo.InvariantCulture, $"HDR10+ v{version} Profile B"),
            (var version, Hdr10PlusProfile.ProfileA) =>
                string.Create(CultureInfo.InvariantCulture, $"HDR10+ v{version} Profile A"),
            (var version, _) =>
                string.Create(CultureInfo.InvariantCulture, $"HDR10+ v{version}")
        };
    }

    private static string FormatEncodingProfile(SeqParameterSet sps)
    {
        var profileIdc = ResolveEffectiveProfileIdc(sps.ProfileTierLevel);
        var bitDepth = sps.BitDepthLumaMinus8 + 8;

        var profile = profileIdc switch
        {
            1 => "Main",
            2 => "Main 10",
            3 => "Main Still",
            4 => FormatRangeExtensionsProfile(sps.ChromaFormatIdc, bitDepth),
            5 => "High Throughput",
            6 => "Multiview Main",
            7 => bitDepth >= 10 ? "Scalable Main 10" : "Scalable Main",
            8 => "3D Main",
            9 => "Screen-Extended Main",
            10 => "Scalable Format Range Extensions",
            11 => "High Throughput Screen-Extended",
            _ => string.Empty
        };

        var levelIdc = sps.ProfileTierLevel.LevelIdc;
        if (levelIdc == 0)
            return profile;

        var levelMajor = levelIdc / 30;
        var levelMinor = levelIdc % 30 / 3;
        var levelText = levelMinor > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{levelMajor}.{levelMinor}")
            : levelMajor.ToString(CultureInfo.InvariantCulture);

        var tierText = sps.ProfileTierLevel.TierFlag ? "High" : "Main";

        return string.IsNullOrEmpty(profile)
            ? $"Level {levelText} @ {tierText}"
            : $"{profile} @ Level {levelText} @ {tierText}";
    }

    private static byte ResolveEffectiveProfileIdc(ProfileTierLevelInfo ptl)
    {
        if (ptl.ProfileIdc > 0)
            return ptl.ProfileIdc;

        // H.265 7.3.3: general_profile_compatibility_flag[j] for j = 0..31 (MSB is j = 0).
        for (byte j = 1; j <= 11; j++)
        {
            if ((ptl.ProfileCompatibilityFlags & (1U << (31 - j))) != 0)
                return j;
        }

        return 0;
    }

    private static string FormatRangeExtensionsProfile(byte chromaFormatIdc, int bitDepth) =>
        (chromaFormatIdc, bitDepth) switch
        {
            (0, <= 8) => "Monochrome",
            (0, <= 12) => "Monochrome 12",
            (0, _) => "Monochrome 16",
            (1, <= 8) => "Main",
            (1, 10) => "Main 10",
            (1, 12) => "Main 12",
            (2, <= 10) => "Main 4:2:2 10",
            (2, 12) => "Main 4:2:2 12",
            (3, <= 8) => "Main 4:4:4",
            (3, 10) => "Main 4:4:4 10",
            (3, 12) => "Main 4:4:4 12",
            (3, _) => "Main 4:4:4 16",
            _ => "Format Range Extensions"
        };

    private static string FormatColourPrimaries(byte colourPrimaries) =>
        colourPrimaries switch
        {
            1 => "BT.709",
            4 => "BT.470 System M",
            5 => "BT.601 PAL",
            6 => "BT.601 NTSC",
            7 => "SMPTE 240M",
            8 => "Generic film",
            9 => "BT.2020",
            10 => "XYZ",
            11 => "DCI P3",
            12 => "Display P3",
            22 => "EBU Tech 3213",
            _ => string.Empty
        };

    private static string FormatTransferCharacteristics(byte transferCharacteristics) =>
        transferCharacteristics switch
        {
            1 => "BT.709",
            4 => "BT.470 System M",
            5 => "BT.470 System B/G",
            6 => "BT.601",
            7 => "SMPTE 240M",
            8 => "Linear",
            9 => "Logarithmic (100:1)",
            10 => "Logarithmic (316.22777:1)",
            11 => "xvYCC",
            12 => "BT.1361",
            13 => "sRGB/sYCC",
            14 => "BT.2020 (10-bit)",
            15 => "BT.2020 (12-bit)",
            16 => "PQ",
            17 => "SMPTE 428M",
            18 => "HLG",
            _ => string.Empty
        };

    private static string FormatMatrixCoefficients(byte matrixCoefficients) =>
        matrixCoefficients switch
        {
            0 => "Identity",
            1 => "BT.709",
            4 => "FCC 73.682",
            5 => "BT.470 System B/G",
            6 => "BT.601",
            7 => "SMPTE 240M",
            8 => "YCgCo",
            9 => "BT.2020 non-constant",
            10 => "BT.2020 constant",
            11 => "Y'D'zD'x",
            12 => "Chromaticity-derived non-constant",
            13 => "Chromaticity-derived constant",
            14 => "ICtCp",
            _ => string.Empty
        };
}