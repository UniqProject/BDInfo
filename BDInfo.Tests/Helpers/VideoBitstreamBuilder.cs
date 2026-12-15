using System.Buffers.Binary;
using System.Text;

namespace BDInfo.Tests.Helpers;

internal static class VideoBitstreamBuilder
{
    public static readonly byte[] X264Uuid =
    [
        0xDC, 0x45, 0xE9, 0xBD, 0xE6, 0xD9, 0x48, 0xB7,
        0x96, 0x2C, 0xD8, 0x20, 0xD9, 0x23, 0xEE, 0xEF
    ];

    public static readonly byte[] X265Uuid =
    [
        0x2C, 0xA2, 0xDE, 0x09, 0xB5, 0x17, 0x47, 0xDB,
        0xBB, 0x55, 0xA4, 0xFE, 0x7F, 0xC2, 0xFC, 0x4E
    ];

    public static byte[] BuildAvcAudNal(byte primaryPicType = 0)
    {
        var writer = new BitWriter();
        writer.WriteBits(primaryPicType, 3);
        writer.WriteRbspTrailingBits();
        return BitWriter.WrapAvcNal(0, 9, writer.ToArray());
    }

    public static byte[] BuildAvcSpsRbsp(
        byte spsId = 0,
        byte profileIdc = 100,
        byte levelIdc = 41,
        uint width = 1920,
        uint height = 1080,
        bool frameMbsOnlyFlag = true,
        bool mbAdaptiveFrameFieldFlag = false,
        byte aspectRatioIdc = 1,
        ushort sarWidth = 0,
        ushort sarHeight = 0,
        bool includeVui = true,
        bool timingInfoPresent = true,
        uint numUnitsInTick = 1001,
        uint timeScale = 48000,
        bool fixedFrameRateFlag = true,
        bool includeNalHrd = true,
        bool picStructPresentFlag = true,
        byte chromaFormatIdc = 1,
        bool appendTrailingBits = true)
    {
        var writer = new BitWriter();
        writer.WriteBits(profileIdc, 8);
        writer.WriteBits(0x00, 8); // constraint flags
        writer.WriteBits(levelIdc, 8);
        writer.WriteUe(spsId);

        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135 or 144)
        {
            writer.WriteUe(chromaFormatIdc);
            if (chromaFormatIdc == 3)
            {
                writer.WriteBit(false); // separate_colour_plane_flag
            }

            writer.WriteUe(0); // bit_depth_luma_minus8
            writer.WriteUe(0); // bit_depth_chroma_minus8
            writer.WriteBit(false); // qpprime_y_zero_transform_bypass_flag
            writer.WriteBit(false); // seq_scaling_matrix_present_flag
        }

        writer.WriteUe(0); // log2_max_frame_num_minus4
        writer.WriteUe(0); // pic_order_cnt_type
        writer.WriteUe(0); // log2_max_pic_order_cnt_lsb_minus4
        writer.WriteUe(4); // max_num_ref_frames
        writer.WriteBit(false); // gaps_in_frame_num_value_allowed_flag

        var widthInMbs = (width + 15U) / 16U;
        var mapUnitHeight = frameMbsOnlyFlag ? 16U : 32U;
        var heightInMapUnits = (height + mapUnitHeight - 1U) / mapUnitHeight;
        var codedWidth = widthInMbs * 16U;
        var codedHeight = heightInMapUnits * mapUnitHeight;

        writer.WriteUe(widthInMbs - 1U);
        writer.WriteUe(heightInMapUnits - 1U);
        writer.WriteBit(frameMbsOnlyFlag);
        if (!frameMbsOnlyFlag)
        {
            writer.WriteBit(mbAdaptiveFrameFieldFlag);
        }

        writer.WriteBit(true); // direct_8x8_inference_flag

        var cropRightBytes = codedWidth - width;
        var cropBottomBytes = codedHeight - height;
        var cropUnitX = chromaFormatIdc is 1 or 2 ? 2U : 1U;
        var subHeightC = chromaFormatIdc == 1 ? 2U : 1U;
        var cropUnitY = subHeightC * (frameMbsOnlyFlag ? 1U : 2U);
        var hasCrop = cropRightBytes > 0 || cropBottomBytes > 0;
        writer.WriteBit(hasCrop);
        if (hasCrop)
        {
            writer.WriteUe(0);
            writer.WriteUe(cropRightBytes / cropUnitX);
            writer.WriteUe(0);
            writer.WriteUe(cropBottomBytes / cropUnitY);
        }

        writer.WriteBit(includeVui);
        if (includeVui)
        {
            var hasSar = aspectRatioIdc > 0;
            writer.WriteBit(hasSar);
            if (hasSar)
            {
                writer.WriteBits(aspectRatioIdc, 8);
                if (aspectRatioIdc == 0xFF)
                {
                    writer.WriteBits(sarWidth, 16);
                    writer.WriteBits(sarHeight, 16);
                }
            }

            writer.WriteBit(false); // overscan_info_present_flag
            writer.WriteBit(false); // video_signal_type_present_flag
            writer.WriteBit(false); // chroma_loc_info_present_flag

            writer.WriteBit(timingInfoPresent);
            if (timingInfoPresent)
            {
                writer.WriteBits(numUnitsInTick, 32);
                writer.WriteBits(timeScale, 32);
                writer.WriteBit(fixedFrameRateFlag);
            }

            writer.WriteBit(includeNalHrd);
            if (includeNalHrd)
            {
                writer.WriteUe(0); // cpb_cnt_minus1
                writer.WriteBits(4, 4); // bit_rate_scale
                writer.WriteBits(4, 4); // cpb_size_scale
                writer.WriteUe(39062); // bit_rate_value_minus1 (~40 Mbps)
                writer.WriteUe(117187); // cpb_size_value_minus1 (~30 Mb)
                writer.WriteBit(false); // cbr_flag (VBR)
                writer.WriteBits(23, 5); // initial_cpb_removal_delay_length_minus1
                writer.WriteBits(23, 5); // cpb_removal_delay_length_minus1
                writer.WriteBits(23, 5); // dpb_output_delay_length_minus1
                writer.WriteBits(24, 5); // time_offset_length
            }

            writer.WriteBit(false); // vcl_hrd_parameters_present_flag
            if (includeNalHrd)
            {
                writer.WriteBit(false); // low_delay_hrd_flag
            }

            writer.WriteBit(picStructPresentFlag);
            writer.WriteBit(true); // bitstream_restriction_flag
            writer.WriteBit(true); // motion_vectors_over_pic_boundaries_flag
            writer.WriteUe(0); // max_bytes_per_pic_denom
            writer.WriteUe(0); // max_bits_per_mb_denom
            writer.WriteUe(11); // log2_max_mv_length_horizontal
            writer.WriteUe(11); // log2_max_mv_length_vertical
            writer.WriteUe(2); // max_num_reorder_frames
            writer.WriteUe(4); // max_dec_frame_buffering
        }

        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return writer.ToArray();
    }

    public static byte[] BuildAvcSpsNal(
        byte spsId = 0,
        byte profileIdc = 100,
        byte levelIdc = 41,
        uint width = 1920,
        uint height = 1080,
        bool frameMbsOnlyFlag = true,
        byte aspectRatioIdc = 1,
        uint numUnitsInTick = 1001,
        uint timeScale = 48000,
        bool includeNalHrd = true,
        bool picStructPresentFlag = true,
        byte chromaFormatIdc = 1,
        bool appendTrailingBits = true) =>
        BitWriter.WrapAvcNal(
            3,
            7,
            BuildAvcSpsRbsp(
                spsId: spsId,
                profileIdc: profileIdc,
                levelIdc: levelIdc,
                width: width,
                height: height,
                frameMbsOnlyFlag: frameMbsOnlyFlag,
                aspectRatioIdc: aspectRatioIdc,
                numUnitsInTick: numUnitsInTick,
                timeScale: timeScale,
                includeNalHrd: includeNalHrd,
                picStructPresentFlag: picStructPresentFlag,
                chromaFormatIdc: chromaFormatIdc,
                appendTrailingBits: appendTrailingBits));

    public static byte[] BuildAvcPpsRbsp(
        byte ppsId = 0,
        byte spsId = 0,
        bool entropyCodingModeFlag = true,
        bool includeHighProfileFields = true,
        bool transform8X8ModeFlag = true,
        bool picScalingMatrixPresentFlag = false,
        byte chromaFormatIdc = 1,
        int secondChromaQpIndexOffset = -2,
        bool appendTrailingBits = true)
    {
        var writer = new BitWriter();
        writer.WriteUe(ppsId);
        writer.WriteUe(spsId);
        writer.WriteBit(entropyCodingModeFlag);
        writer.WriteBit(false); // bottom_field_pic_order_in_frame_present_flag
        writer.WriteUe(0); // num_slice_groups_minus1
        writer.WriteUe(2); // num_ref_idx_l0_default_active_minus1
        writer.WriteUe(1); // num_ref_idx_l1_default_active_minus1
        writer.WriteBit(true); // weighted_pred_flag
        writer.WriteBits(2, 2); // weighted_bipred_idc
        writer.WriteSe(0); // pic_init_qp_minus26
        writer.WriteSe(0); // pic_init_qs_minus26
        writer.WriteSe(-2); // chroma_qp_index_offset
        writer.WriteBit(true); // deblocking_filter_control_present_flag
        writer.WriteBit(false); // constrained_intra_pred_flag
        writer.WriteBit(false); // redundant_pic_cnt_present_flag

        if (includeHighProfileFields)
        {
            writer.WriteBit(transform8X8ModeFlag);
            writer.WriteBit(picScalingMatrixPresentFlag);
            if (picScalingMatrixPresentFlag)
            {
                var listCount = 6 + (transform8X8ModeFlag ? (chromaFormatIdc != 3 ? 2 : 6) : 0);
                for (var i = 0; i < listCount; i++)
                {
                    // Make list 0 and the first 8x8 list explicitly coded (useDefaultScalingMatrix via delta_scale = -8 -> nextScale = 0).
                    var present = i is 0 or 6;
                    writer.WriteBit(present);
                    if (present)
                    {
                        writer.WriteSe(-8);
                    }
                }
            }

            writer.WriteSe(secondChromaQpIndexOffset);
        }

        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return writer.ToArray();
    }

    public static byte[] BuildAvcPpsNal(
        byte ppsId = 0,
        byte spsId = 0,
        bool includeHighProfileFields = true,
        bool transform8X8ModeFlag = true,
        bool picScalingMatrixPresentFlag = false,
        byte chromaFormatIdc = 1,
        int secondChromaQpIndexOffset = -2,
        bool appendTrailingBits = true) =>
        BitWriter.WrapAvcNal(
            3,
            8,
            BuildAvcPpsRbsp(
                ppsId: ppsId,
                spsId: spsId,
                includeHighProfileFields: includeHighProfileFields,
                transform8X8ModeFlag: transform8X8ModeFlag,
                picScalingMatrixPresentFlag: picScalingMatrixPresentFlag,
                chromaFormatIdc: chromaFormatIdc,
                secondChromaQpIndexOffset: secondChromaQpIndexOffset,
                appendTrailingBits: appendTrailingBits));

    public static byte[] BuildAvcSliceNal(
        byte nalRefIdc,
        byte nalUnitType,
        uint firstMbInSlice,
        uint sliceType,
        uint ppsId = 0,
        uint frameNum = 0,
        bool? fieldPicFlag = null)
    {
        var writer = new BitWriter();
        writer.WriteUe(firstMbInSlice);
        writer.WriteUe(sliceType);
        writer.WriteUe(ppsId);
        writer.WriteBits(frameNum, 4); // log2_max_frame_num_minus4 == 0 => 4 bits
        if (fieldPicFlag is { } isField)
        {
            writer.WriteBit(isField);
            if (isField)
            {
                writer.WriteBit(false); // bottom_field_flag
            }
        }

        if (nalUnitType == 5)
        {
            writer.WriteUe(0); // idr_pic_id
        }

        writer.WriteBits(0, 4); // pic_order_cnt_lsb
        writer.WriteRbspTrailingBits();
        return BitWriter.WrapAvcNal(nalRefIdc, nalUnitType, writer.ToArray());
    }

    public static byte[] BuildAvcSeiNal(
        bool appendTrailingStopByte = true,
        params (uint PayloadType, byte[] Payload)[] messages)
    {
        var rbsp = BuildSeiRbsp(appendTrailingStopByte, messages);
        return BitWriter.WrapAvcNal(0, 6, rbsp);
    }

    public static byte[] BuildAvcTruncatedSeiNal(
        uint payloadType,
        uint declaredPayloadSize,
        ReadOnlySpan<byte> partialPayload,
        bool appendTrailingStopByte = true)
    {
        var rbsp = BuildRawSeiRbsp(payloadType, declaredPayloadSize, partialPayload, appendTrailingStopByte);
        return BitWriter.WrapAvcNal(0, 6, rbsp);
    }

    public static byte[] BuildX264UserDataPayload(string options = "cabac=1 ref=4 deblock=1:0:0")
    {
        var text = $"x264 - core 164 r3108 - H.264/MPEG-4 AVC codec - options: {options}\0";
        var textBytes = Encoding.ASCII.GetBytes(text);
        var payload = new byte[16 + textBytes.Length];
        Buffer.BlockCopy(X264Uuid, 0, payload, 0, 16);
        Buffer.BlockCopy(textBytes, 0, payload, 16, textBytes.Length);
        return payload;
    }

    public static byte[] BuildAvcPicTimingPayload(
        byte picStruct,
        bool cpbDpbDelaysPresent = true,
        int cpbRemovalDelayBits = 24,
        int dpbOutputDelayBits = 24)
    {
        var writer = new BitWriter();
        if (cpbDpbDelaysPresent)
        {
            writer.WriteBits(2, cpbRemovalDelayBits);
            writer.WriteBits(2, dpbOutputDelayBits);
        }

        writer.WriteBits(picStruct, 4);
        writer.WriteBits(0, 3); // clock_timestamp_flag[i] = 0
        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false);
        }

        return writer.ToArray();
    }

    public static byte[] BuildMvcDependentDelimiterNal(byte? primaryPicType = 0)
    {
        if (primaryPicType is not { } picType)
        {
            return BitWriter.WrapAvcNal(0, 24, []);
        }

        var writer = new BitWriter();
        writer.WriteBits(picType, 3);
        writer.WriteRbspTrailingBits();
        return BitWriter.WrapAvcNal(0, 24, writer.ToArray());
    }

    public static byte[] BuildMvcSubsetSpsNal(
        byte spsId = 1,
        byte profileIdc = 128,
        byte levelIdc = 41,
        uint width = 1920,
        uint height = 1080,
        bool frameMbsOnlyFlag = true,
        byte aspectRatioIdc = 1,
        bool includeBaseVui = true,
        bool baseTimingInfoPresent = true,
        uint numUnitsInTick = 1001,
        uint timeScale = 48000,
        bool includeBaseNalHrd = true,
        bool basePicStructPresentFlag = true,
        ushort[]? viewIds = null,
        bool includeMvcVui = true,
        bool mvcVuiTimingInfoPresent = true,
        uint mvcVuiNumUnitsInTick = 1001,
        uint mvcVuiTimeScale = 48000,
        bool includeMvcVuiNalHrd = false,
        bool mvcVuiPicStructPresent = true,
        bool appendTrailingBits = true)
    {
        var views = viewIds ?? [0, 1];
        var writer = new BitWriter();

        // 1. seq_parameter_set_data() without trailing bits
        writer.WriteBits(profileIdc, 8);
        writer.WriteBits(0x00, 8);
        writer.WriteBits(levelIdc, 8);
        writer.WriteUe(spsId);

        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135 or 144)
        {
            writer.WriteUe(1); // chroma_format_idc = 1 (4:2:0)
            writer.WriteUe(0); // bit_depth_luma_minus8
            writer.WriteUe(0); // bit_depth_chroma_minus8
            writer.WriteBit(false); // qpprime_y_zero_transform_bypass_flag
            writer.WriteBit(false); // seq_scaling_matrix_present_flag
        }

        writer.WriteUe(0); // log2_max_frame_num_minus4
        writer.WriteUe(0); // pic_order_cnt_type
        writer.WriteUe(0); // log2_max_pic_order_cnt_lsb_minus4
        writer.WriteUe(4); // max_num_ref_frames
        writer.WriteBit(false); // gaps_in_frame_num_value_allowed_flag

        var widthInMbs = (width + 15U) / 16U;
        var mapUnitHeight = frameMbsOnlyFlag ? 16U : 32U;
        var heightInMapUnits = (height + mapUnitHeight - 1U) / mapUnitHeight;
        var codedWidth = widthInMbs * 16U;
        var codedHeight = heightInMapUnits * mapUnitHeight;

        writer.WriteUe(widthInMbs - 1U);
        writer.WriteUe(heightInMapUnits - 1U);
        writer.WriteBit(frameMbsOnlyFlag);
        if (!frameMbsOnlyFlag)
        {
            writer.WriteBit(false); // mb_adaptive_frame_field_flag
        }

        writer.WriteBit(true); // direct_8x8_inference_flag

        var cropRightBytes = codedWidth - width;
        var cropBottomBytes = codedHeight - height;
        var cropUnitX = 2U;
        var cropUnitY = 2U * (frameMbsOnlyFlag ? 1U : 2U);
        var hasCrop = cropRightBytes > 0 || cropBottomBytes > 0;
        writer.WriteBit(hasCrop);
        if (hasCrop)
        {
            writer.WriteUe(0);
            writer.WriteUe(cropRightBytes / cropUnitX);
            writer.WriteUe(0);
            writer.WriteUe(cropBottomBytes / cropUnitY);
        }

        writer.WriteBit(includeBaseVui);
        if (includeBaseVui)
        {
            var hasSar = aspectRatioIdc > 0;
            writer.WriteBit(hasSar);
            if (hasSar)
            {
                writer.WriteBits(aspectRatioIdc, 8);
            }

            writer.WriteBit(false); // overscan_info_present_flag
            writer.WriteBit(false); // video_signal_type_present_flag
            writer.WriteBit(false); // chroma_loc_info_present_flag

            writer.WriteBit(baseTimingInfoPresent);
            if (baseTimingInfoPresent)
            {
                writer.WriteBits(numUnitsInTick, 32);
                writer.WriteBits(timeScale, 32);
                writer.WriteBit(true); // fixed_frame_rate_flag
            }

            writer.WriteBit(includeBaseNalHrd);
            if (includeBaseNalHrd)
            {
                WriteAvcHrdBlock(writer);
            }

            writer.WriteBit(false); // vcl_hrd_parameters_present_flag
            if (includeBaseNalHrd)
            {
                writer.WriteBit(false); // low_delay_hrd_flag
            }

            writer.WriteBit(basePicStructPresentFlag);
            writer.WriteBit(false); // bitstream_restriction_flag
        }

        // 2. subset_seq_parameter_set_rbsp() MVC extension (profile_idc == 118 || 128)
        if (profileIdc is 118 or 128)
        {
            writer.WriteBit(true); // bit_equal_to_one
            writer.WriteUe((uint)(views.Length - 1));
            foreach (var v in views)
            {
                writer.WriteUe(v);
            }

            // Anchor refs for views 1..N-1
            for (var i = 1; i < views.Length; i++)
            {
                writer.WriteUe(1); // num_anchor_refs_l0[i] = 1
                writer.WriteUe(views[0]);
                writer.WriteUe(0); // num_anchor_refs_l1[i] = 0
            }

            // Non-anchor refs for views 1..N-1
            for (var i = 1; i < views.Length; i++)
            {
                writer.WriteUe(1); // num_non_anchor_refs_l0[i] = 1
                writer.WriteUe(views[0]);
                writer.WriteUe(0); // num_non_anchor_refs_l1[i] = 0
            }

            // num_level_values_signalled_minus1 = 0
            writer.WriteUe(0);
            writer.WriteBits(levelIdc > 0 ? levelIdc : 41U, 8);
            writer.WriteUe(0); // num_applicable_ops_minus1 = 0
            writer.WriteBits(0, 3); // applicable_op_temporal_id
            writer.WriteUe((uint)(views.Length - 1)); // applicable_op_num_target_views_minus1
            foreach (var v in views)
            {
                writer.WriteUe(v);
            }
            writer.WriteUe((uint)(views.Length - 1)); // applicable_op_num_views_minus1

            writer.WriteBit(includeMvcVui);
            if (includeMvcVui)
            {
                writer.WriteUe(0); // vui_mvc_num_ops_minus1 = 0
                writer.WriteBits(0, 3); // vui_mvc_temporal_id[0]
                writer.WriteUe((uint)(views.Length - 1)); // vui_mvc_num_target_views_minus1[0]
                foreach (var v in views)
                {
                    writer.WriteUe(v);
                }

                writer.WriteBit(mvcVuiTimingInfoPresent);
                if (mvcVuiTimingInfoPresent)
                {
                    writer.WriteBits(mvcVuiNumUnitsInTick, 32);
                    writer.WriteBits(mvcVuiTimeScale, 32);
                    writer.WriteBit(true); // vui_mvc_fixed_frame_rate_flag
                }

                writer.WriteBit(includeMvcVuiNalHrd);
                if (includeMvcVuiNalHrd)
                {
                    WriteAvcHrdBlock(writer);
                }

                writer.WriteBit(false); // vui_mvc_vcl_hrd_parameters_present_flag
                if (includeMvcVuiNalHrd)
                {
                    writer.WriteBit(false); // vui_mvc_low_delay_hrd_flag
                }

                writer.WriteBit(mvcVuiPicStructPresent);
            }

            writer.WriteBit(false); // additional_extension2_flag = 0
        }

        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return BitWriter.WrapAvcNal(3, 15, writer.ToArray());
    }

    private static void WriteAvcHrdBlock(BitWriter writer)
    {
        writer.WriteUe(0); // cpb_cnt_minus1
        writer.WriteBits(4, 4); // bit_rate_scale
        writer.WriteBits(4, 4); // cpb_size_scale
        writer.WriteUe(39062); // bit_rate_value_minus1
        writer.WriteUe(117187); // cpb_size_value_minus1
        writer.WriteBit(false); // cbr_flag
        writer.WriteBits(23, 5); // initial_cpb_removal_delay_length_minus1
        writer.WriteBits(23, 5); // cpb_removal_delay_length_minus1
        writer.WriteBits(23, 5); // dpb_output_delay_length_minus1
        writer.WriteBits(24, 5); // time_offset_length
    }

    public static byte[] BuildMvcSliceExtensionNal(
        byte nalRefIdc,
        uint firstMbInSlice,
        uint sliceType,
        uint ppsId = 1,
        uint frameNum = 0,
        bool nonIdrFlag = true,
        ushort viewId = 1,
        byte temporalId = 0,
        bool anchorPicFlag = false,
        bool interViewFlag = false,
        bool svcExtensionFlag = false,
        bool? fieldPicFlag = null)
    {
        var writer = new BitWriter();
        writer.WriteUe(firstMbInSlice);
        writer.WriteUe(sliceType);
        writer.WriteUe(ppsId);
        writer.WriteBits(frameNum, 4);
        if (fieldPicFlag is { } isField)
        {
            writer.WriteBit(isField);
            if (isField)
            {
                writer.WriteBit(false); // bottom_field_flag
            }
        }

        if (!nonIdrFlag)
        {
            writer.WriteUe(0); // idr_pic_id
        }

        writer.WriteBits(0, 4); // pic_order_cnt_lsb
        writer.WriteRbspTrailingBits();

        return BitWriter.WrapMvcNal(
            nalRefIdc: nalRefIdc,
            nalUnitType: 20,
            nonIdrFlag: nonIdrFlag,
            priorityId: 0,
            viewId: viewId,
            temporalId: temporalId,
            anchorPicFlag: anchorPicFlag,
            interViewFlag: interViewFlag,
            rbsp: writer.ToArray(),
            svcExtensionFlag: svcExtensionFlag);
    }

    public static byte[] BuildMvcScalableNestingPayload(
        bool operationPointFlag = false,
        bool allViewComponentsInAu = false,
        ushort[]? viewIds = null,
        byte opTemporalId = 0,
        params (uint PayloadType, byte[] Payload)[] nestedMessages)
    {
        var ids = viewIds ?? [1];
        var writer = new BitWriter();
        writer.WriteBit(operationPointFlag);
        if (!operationPointFlag)
        {
            writer.WriteBit(allViewComponentsInAu);
            if (!allViewComponentsInAu)
            {
                writer.WriteUe((uint)(ids.Length - 1));
                foreach (var id in ids)
                {
                    writer.WriteBits(id, 10); // sei_view_id[i] u(10)
                }
            }
        }
        else
        {
            writer.WriteUe((uint)(ids.Length - 1));
            foreach (var id in ids)
            {
                writer.WriteBits(id, 10); // sei_op_view_id[i] u(10)
            }

            writer.WriteBits(opTemporalId, 3); // sei_op_temporal_id u(3)
        }

        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false); // sei_nesting_zero_bit = 0
        }

        var nestedBytes = BuildSeiRbsp(appendTrailingStopByte: false, nestedMessages);
        return BitWriter.Concat(writer.ToArray(), nestedBytes);
    }

    public static byte[] BuildBlurayOfmdUserDataPayload(
        int sequenceCount = 32,
        int framesInGop = 24,
        byte frameRateCode = (byte)BDInfoLib.BDROM.TSFrameRate.FRAMERATE_23_976,
        ulong pts90k = 54_000_000UL,
        IReadOnlyDictionary<int, sbyte[]>? planeOffsets = null)
    {
        var matrixBytes = sequenceCount * framesInGop;
        var payload = new byte[16 + 14 + matrixBytes];
        BDInfoLib.BDROM.TSCodecMVC.BlurayOfmdSeiUuid.CopyTo(payload.AsSpan(0, 16));

        var ofmd = payload.AsSpan(16);
        "OFMD"u8.CopyTo(ofmd[..4]);
        ofmd[4] = (byte)(0x80 | (frameRateCode & 0x0F));

        var pts = pts90k & 0x1_FFFF_FFFFUL;
        ofmd[5] = (byte)((pts >> 30) & 0x07);
        ofmd[6] = (byte)(0x80 | ((pts >> 23) & 0x7F));
        ofmd[7] = (byte)((pts >> 15) & 0xFF);
        ofmd[8] = (byte)(0x80 | ((pts >> 8) & 0x7F));
        ofmd[9] = (byte)(pts & 0xFF);
        ofmd[10] = (byte)(0x80 | (sequenceCount & 0x3F));
        ofmd[11] = (byte)framesInGop;
        ofmd[12] = 0x00;
        ofmd[13] = 0x00;

        // Default all planes to 0x80 (Blu-ray 3D undefined/empty depth).
        var matrix = ofmd.Slice(14, matrixBytes);
        matrix.Fill(0x80);

        if (planeOffsets is not null)
        {
            foreach (var (planeId, samples) in planeOffsets)
            {
                if ((uint)planeId >= (uint)sequenceCount || samples.Length == 0)
                    continue;

                var planeSpan = matrix.Slice(planeId * framesInGop, framesInGop);
                for (var f = 0; f < framesInGop; f++)
                {
                    var sample = samples[f % samples.Length];
                    planeSpan[f] = sample >= 0
                        ? (byte)(sample & 0x7F)
                        : (byte)(0x80 | (Math.Min(127, -sample) & 0x7F));
                }
            }
        }

        return payload;
    }

    public static byte[] BuildHevcAudNal(byte picType = 0)
    {
        var writer = new BitWriter();
        writer.WriteBits(picType, 3);
        writer.WriteRbspTrailingBits();
        return BitWriter.WrapHevcNal(35, writer.ToArray());
    }

    private static void WriteHevcProfileTierLevel(
        BitWriter writer,
        byte profileIdc,
        bool tierFlag,
        byte levelIdc,
        bool progressiveSourceFlag,
        bool interlacedSourceFlag,
        bool frameOnlyConstraintFlag)
    {
        writer.WriteBits(0, 2); // general_profile_space
        writer.WriteBit(tierFlag);
        writer.WriteBits(profileIdc, 5);
        var compatBit = profileIdc < 32 ? 1U << (31 - profileIdc) : 0U;
        writer.WriteBits(compatBit, 32);
        writer.WriteBit(progressiveSourceFlag);
        writer.WriteBit(interlacedSourceFlag);
        writer.WriteBit(false); // general_non_packed_constraint_flag
        writer.WriteBit(frameOnlyConstraintFlag);
        writer.WriteBits(0, 44); // general_reserved_zero_44bits
        writer.WriteBits(levelIdc, 8);
    }

    private static void WriteHevcHrdParameters(
        BitWriter writer,
        bool commonInfPresent,
        bool nalHrdPresent = true,
        bool vclHrdPresent = false,
        bool fixedPicRateWithinCvs = true,
        uint elementalDurationInTcMinus1 = 0)
    {
        if (commonInfPresent)
        {
            writer.WriteBit(nalHrdPresent);
            writer.WriteBit(vclHrdPresent);
            if (nalHrdPresent || vclHrdPresent)
            {
                writer.WriteBit(false); // sub_pic_hrd_params_present_flag
                writer.WriteBits(4, 4); // bit_rate_scale
                writer.WriteBits(4, 4); // cpb_size_scale
                writer.WriteBits(23, 5); // initial_cpb_removal_delay_length_minus1
                writer.WriteBits(23, 5); // au_cpb_removal_delay_length_minus1
                writer.WriteBits(23, 5); // dpb_output_delay_length_minus1
            }
        }

        // maxNumSubLayersMinus1 == 0 => 1 subLayer iteration
        writer.WriteBit(fixedPicRateWithinCvs); // fixed_pic_rate_general_flag
        if (!fixedPicRateWithinCvs)
        {
            writer.WriteBit(false); // fixed_pic_rate_within_cvs_flag
            writer.WriteBit(false); // low_delay_hrd_flag
        }
        else
        {
            writer.WriteUe(elementalDurationInTcMinus1);
        }

        writer.WriteUe(0); // cpb_cnt_minus1
        if (nalHrdPresent)
        {
            writer.WriteUe(50000); // bit_rate_value_minus1
            writer.WriteUe(120000); // cpb_size_value_minus1
            writer.WriteBit(false); // cbr_flag
        }

        if (vclHrdPresent)
        {
            writer.WriteUe(50000);
            writer.WriteUe(120000);
            writer.WriteBit(false);
        }
    }

    public static byte[] BuildHevcVpsRbsp(
        byte vpsId = 0,
        byte profileIdc = 2,
        bool tierFlag = true,
        byte levelIdc = 153,
        bool vpsTimingInfoPresent = false,
        uint numUnitsInTick = 1001,
        uint timeScale = 24000,
        bool pocProportionalToTiming = false,
        uint numTicksPocDiffOneMinus1 = 0,
        uint hrdCount = 0,
        bool secondHrdInheritsCommon = true,
        bool vpsExtensionFlag = false,
        bool appendTrailingBits = true)
    {
        var writer = new BitWriter();
        writer.WriteBits(vpsId, 4);
        writer.WriteBits(3, 2); // vps_base_layer_internal_flag, vps_base_layer_available_flag
        writer.WriteBits(0, 6); // vps_max_layers_minus1
        writer.WriteBits(0, 3); // vps_max_sub_layers_minus1
        writer.WriteBit(true); // vps_temporal_id_nesting_flag
        writer.WriteBits(0xFFFF, 16); // vps_reserved_0xffff_16bits

        WriteHevcProfileTierLevel(
            writer,
            profileIdc,
            tierFlag,
            levelIdc,
            progressiveSourceFlag: true,
            interlacedSourceFlag: false,
            frameOnlyConstraintFlag: true);

        writer.WriteBit(false); // vps_sub_layer_ordering_info_present_flag
        writer.WriteUe(4); // vps_max_dec_pic_buffering_minus1[0]
        writer.WriteUe(2); // vps_max_num_reorder_pics[0]
        writer.WriteUe(0); // vps_max_latency_increase_plus1[0]

        var numLayerSetsMinus1 = hrdCount > 1 ? 1U : 0U;
        writer.WriteBits(0, 6); // vps_max_layer_id
        writer.WriteUe(numLayerSetsMinus1);
        if (numLayerSetsMinus1 > 0)
        {
            writer.WriteBits(1, (int)numLayerSetsMinus1); // layer_id_included_flag[1][0]
        }

        writer.WriteBit(vpsTimingInfoPresent);
        if (vpsTimingInfoPresent)
        {
            writer.WriteBits(numUnitsInTick, 32);
            writer.WriteBits(timeScale, 32);
            writer.WriteBit(pocProportionalToTiming);
            if (pocProportionalToTiming)
            {
                writer.WriteUe(numTicksPocDiffOneMinus1);
            }

            writer.WriteUe(hrdCount);
            for (var i = 0U; i < hrdCount; i++)
            {
                writer.WriteUe(Math.Min(i, numLayerSetsMinus1)); // hrd_layer_set_idx[i]
                var cprmsPresent = true;
                if (i > 0)
                {
                    cprmsPresent = !secondHrdInheritsCommon;
                    writer.WriteBit(cprmsPresent);
                }

                WriteHevcHrdParameters(
                    writer,
                    commonInfPresent: cprmsPresent,
                    nalHrdPresent: true,
                    vclHrdPresent: false);
            }
        }

        writer.WriteBit(vpsExtensionFlag);
        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return writer.ToArray();
    }

    public static byte[] BuildHevcVpsNal(
        byte vpsId = 0,
        byte profileIdc = 2,
        bool tierFlag = true,
        byte levelIdc = 153,
        bool vpsTimingInfoPresent = false,
        uint numUnitsInTick = 1001,
        uint timeScale = 24000,
        bool pocProportionalToTiming = false,
        uint numTicksPocDiffOneMinus1 = 0,
        uint hrdCount = 0,
        bool secondHrdInheritsCommon = true,
        bool vpsExtensionFlag = false,
        bool appendTrailingBits = true) =>
        BitWriter.WrapHevcNal(
            32,
            BuildHevcVpsRbsp(
                vpsId: vpsId,
                profileIdc: profileIdc,
                tierFlag: tierFlag,
                levelIdc: levelIdc,
                vpsTimingInfoPresent: vpsTimingInfoPresent,
                numUnitsInTick: numUnitsInTick,
                timeScale: timeScale,
                pocProportionalToTiming: pocProportionalToTiming,
                numTicksPocDiffOneMinus1: numTicksPocDiffOneMinus1,
                hrdCount: hrdCount,
                secondHrdInheritsCommon: secondHrdInheritsCommon,
                vpsExtensionFlag: vpsExtensionFlag,
                appendTrailingBits: appendTrailingBits));

    public static byte[] BuildHevcSpsRbsp(
        byte spsId = 0,
        byte vpsId = 0,
        byte profileIdc = 2,
        bool tierFlag = true,
        byte levelIdc = 153,
        bool progressiveSourceFlag = true,
        bool interlacedSourceFlag = false,
        byte chromaFormatIdc = 1,
        uint width = 3840,
        uint height = 2160,
        byte bitDepthLumaMinus8 = 2,
        bool includeVui = true,
        bool aspectRatioInfoPresent = true,
        byte aspectRatioIdc = 1,
        ushort sarWidth = 0,
        ushort sarHeight = 0,
        bool colourDescriptionPresent = true,
        byte colourPrimaries = 9,
        byte transferCharacteristics = 16,
        byte matrixCoefficients = 9,
        bool fieldSeqFlag = false,
        bool frameFieldInfoPresentFlag = false,
        bool timingInfoPresent = true,
        uint numUnitsInTick = 1001,
        uint timeScale = 24000,
        bool pocProportionalToTiming = false,
        uint numTicksPocDiffOneMinus1 = 0,
        bool includeHrd = false,
        bool fixedPicRateWithinCvs = true,
        uint elementalDurationInTcMinus1 = 0,
        (uint NumNegativePics, uint NumPositivePics, uint WrittenEntryCount)? customShortTermRps = null,
        bool spsExtensionPresentFlag = false,
        byte spsExtensionFlags = 0,
        bool appendTrailingBits = true)
    {
        var writer = new BitWriter();
        writer.WriteBits(vpsId, 4);
        writer.WriteBits(0, 3); // sps_max_sub_layers_minus1
        writer.WriteBit(true); // sps_temporal_id_nesting_flag

        WriteHevcProfileTierLevel(
            writer,
            profileIdc,
            tierFlag,
            levelIdc,
            progressiveSourceFlag: progressiveSourceFlag,
            interlacedSourceFlag: interlacedSourceFlag,
            frameOnlyConstraintFlag: !interlacedSourceFlag);

        writer.WriteUe(spsId);
        writer.WriteUe(chromaFormatIdc);
        if (chromaFormatIdc == 3)
        {
            writer.WriteBit(false); // separate_colour_plane_flag
        }

        writer.WriteUe(width);
        writer.WriteUe(height);
        writer.WriteBit(false); // conformance_window_flag
        writer.WriteUe(bitDepthLumaMinus8);
        writer.WriteUe(bitDepthLumaMinus8);
        writer.WriteUe(4); // log2_max_pic_order_cnt_lsb_minus4
        writer.WriteBit(false); // sps_sub_layer_ordering_info_present_flag
        writer.WriteUe(4); // sps_max_dec_pic_buffering_minus1[0]
        writer.WriteUe(2); // sps_max_num_reorder_pics[0]
        writer.WriteUe(0); // sps_max_latency_increase_plus1[0]

        writer.WriteUe(0); // log2_min_luma_coding_block_size_minus3
        writer.WriteUe(3); // log2_diff_max_min_luma_coding_block_size
        writer.WriteUe(0); // log2_min_luma_transform_block_size_minus2
        writer.WriteUe(3); // log2_diff_max_min_luma_transform_block_size
        writer.WriteUe(2); // max_transform_hierarchy_depth_inter
        writer.WriteUe(2); // max_transform_hierarchy_depth_intra

        writer.WriteBit(false); // scaling_list_enabled_flag
        writer.WriteBit(true); // amp_enabled_flag
        writer.WriteBit(true); // sample_adaptive_offset_enabled_flag
        writer.WriteBit(false); // pcm_enabled_flag

        if (customShortTermRps is { } rps)
        {
            writer.WriteUe(1); // num_short_term_ref_pic_sets
            writer.WriteUe(rps.NumNegativePics);
            writer.WriteUe(rps.NumPositivePics);
            for (var i = 0U; i < rps.WrittenEntryCount; i++)
            {
                writer.WriteUe(0); // delta_poc_s0/s1_minus1
                writer.WriteBit(true); // used_by_curr_pic_s0/s1_flag
            }
        }
        else
        {
            writer.WriteUe(0); // num_short_term_ref_pic_sets
        }

        writer.WriteBit(false); // long_term_ref_pics_present_flag
        writer.WriteBit(true); // sps_temporal_mvp_enabled_flag
        writer.WriteBit(true); // strong_intra_smoothing_enabled_flag

        writer.WriteBit(includeVui);
        if (includeVui)
        {
            writer.WriteBit(aspectRatioInfoPresent);
            if (aspectRatioInfoPresent)
            {
                writer.WriteBits(aspectRatioIdc, 8);
                if (aspectRatioIdc == 0xFF)
                {
                    writer.WriteBits(sarWidth, 16);
                    writer.WriteBits(sarHeight, 16);
                }
            }

            writer.WriteBit(false); // overscan_info_present_flag
            writer.WriteBit(colourDescriptionPresent); // video_signal_type_present_flag
            if (colourDescriptionPresent)
            {
                writer.WriteBits(5, 3); // video_format (Unspecified)
                writer.WriteBit(false); // video_full_range_flag
                writer.WriteBit(true); // colour_description_present_flag
                writer.WriteBits(colourPrimaries, 8);
                writer.WriteBits(transferCharacteristics, 8);
                writer.WriteBits(matrixCoefficients, 8);
            }

            writer.WriteBit(false); // chroma_loc_info_present_flag
            writer.WriteBit(false); // neutral_chroma_indication_flag
            writer.WriteBit(fieldSeqFlag);
            writer.WriteBit(frameFieldInfoPresentFlag);
            writer.WriteBit(false); // default_display_window_flag

            writer.WriteBit(timingInfoPresent);
            if (timingInfoPresent)
            {
                writer.WriteBits(numUnitsInTick, 32);
                writer.WriteBits(timeScale, 32);
                writer.WriteBit(pocProportionalToTiming);
                if (pocProportionalToTiming)
                {
                    writer.WriteUe(numTicksPocDiffOneMinus1);
                }

                writer.WriteBit(includeHrd);
                if (includeHrd)
                {
                    WriteHevcHrdParameters(
                        writer,
                        commonInfPresent: true,
                        nalHrdPresent: true,
                        vclHrdPresent: false,
                        fixedPicRateWithinCvs: fixedPicRateWithinCvs,
                        elementalDurationInTcMinus1: elementalDurationInTcMinus1);
                }
            }

            writer.WriteBit(false); // bitstream_restriction_flag
        }

        writer.WriteBit(spsExtensionPresentFlag);
        if (spsExtensionPresentFlag)
        {
            writer.WriteBits(spsExtensionFlags, 8);
        }

        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return writer.ToArray();
    }

    public static byte[] BuildHevcSpsNal(
        byte spsId = 0,
        byte vpsId = 0,
        byte profileIdc = 2,
        bool tierFlag = true,
        byte levelIdc = 153,
        bool progressiveSourceFlag = true,
        bool interlacedSourceFlag = false,
        uint width = 3840,
        uint height = 2160,
        byte bitDepthLumaMinus8 = 2,
        bool aspectRatioInfoPresent = true,
        byte aspectRatioIdc = 1,
        ushort sarWidth = 0,
        ushort sarHeight = 0,
        bool colourDescriptionPresent = true,
        byte colourPrimaries = 9,
        byte transferCharacteristics = 16,
        byte matrixCoefficients = 9,
        bool fieldSeqFlag = false,
        bool frameFieldInfoPresentFlag = false,
        bool timingInfoPresent = true,
        uint numUnitsInTick = 1001,
        uint timeScale = 24000,
        bool pocProportionalToTiming = false,
        uint numTicksPocDiffOneMinus1 = 0,
        bool includeHrd = false,
        bool fixedPicRateWithinCvs = true,
        uint elementalDurationInTcMinus1 = 0,
        (uint NumNegativePics, uint NumPositivePics, uint WrittenEntryCount)? customShortTermRps = null,
        bool spsExtensionPresentFlag = false,
        byte spsExtensionFlags = 0,
        bool appendTrailingBits = true) =>
        BitWriter.WrapHevcNal(
            33,
            BuildHevcSpsRbsp(
                spsId: spsId,
                vpsId: vpsId,
                profileIdc: profileIdc,
                tierFlag: tierFlag,
                levelIdc: levelIdc,
                progressiveSourceFlag: progressiveSourceFlag,
                interlacedSourceFlag: interlacedSourceFlag,
                width: width,
                height: height,
                bitDepthLumaMinus8: bitDepthLumaMinus8,
                aspectRatioInfoPresent: aspectRatioInfoPresent,
                aspectRatioIdc: aspectRatioIdc,
                sarWidth: sarWidth,
                sarHeight: sarHeight,
                colourDescriptionPresent: colourDescriptionPresent,
                colourPrimaries: colourPrimaries,
                transferCharacteristics: transferCharacteristics,
                matrixCoefficients: matrixCoefficients,
                fieldSeqFlag: fieldSeqFlag,
                frameFieldInfoPresentFlag: frameFieldInfoPresentFlag,
                timingInfoPresent: timingInfoPresent,
                numUnitsInTick: numUnitsInTick,
                timeScale: timeScale,
                pocProportionalToTiming: pocProportionalToTiming,
                numTicksPocDiffOneMinus1: numTicksPocDiffOneMinus1,
                includeHrd: includeHrd,
                fixedPicRateWithinCvs: fixedPicRateWithinCvs,
                elementalDurationInTcMinus1: elementalDurationInTcMinus1,
                customShortTermRps: customShortTermRps,
                spsExtensionPresentFlag: spsExtensionPresentFlag,
                spsExtensionFlags: spsExtensionFlags,
                appendTrailingBits: appendTrailingBits));

    public static byte[] BuildHevcPpsRbsp(
        byte ppsId = 0,
        byte spsId = 0,
        bool ppsExtensionPresentFlag = false,
        byte ppsExtensionFlags = 0,
        bool appendTrailingBits = true)
    {
        var writer = new BitWriter();
        writer.WriteUe(ppsId);
        writer.WriteUe(spsId);
        writer.WriteBit(false); // dependent_slice_segments_enabled_flag
        writer.WriteBit(false); // output_flag_present_flag
        writer.WriteBits(0, 3); // num_extra_slice_header_bits
        writer.WriteBit(false); // sign_data_hiding_enabled_flag
        writer.WriteBit(false); // cabac_init_present_flag
        writer.WriteUe(0); // num_ref_idx_l0_default_active_minus1
        writer.WriteUe(0); // num_ref_idx_l1_default_active_minus1
        writer.WriteSe(0); // init_qp_minus26
        writer.WriteBit(false); // constrained_intra_pred_flag
        writer.WriteBit(false); // transform_skip_enabled_flag
        writer.WriteBit(false); // cu_qp_delta_enabled_flag
        writer.WriteSe(0); // pps_cb_qp_offset
        writer.WriteSe(0); // pps_cr_qp_offset
        writer.WriteBit(false); // pps_slice_chroma_qp_offsets_present_flag
        writer.WriteBit(false); // weighted_pred_flag
        writer.WriteBit(false); // weighted_bipred_flag
        writer.WriteBit(false); // transquant_bypass_enabled_flag
        writer.WriteBit(false); // tiles_enabled_flag
        writer.WriteBit(false); // entropy_coding_sync_enabled_flag
        writer.WriteBit(true); // pps_loop_filter_across_slices_enabled_flag
        writer.WriteBit(false); // deblocking_filter_control_present_flag
        writer.WriteBit(false); // pps_scaling_list_data_present_flag
        writer.WriteBit(false); // lists_modification_present_flag
        writer.WriteUe(0); // log2_parallel_merge_level_minus2
        writer.WriteBit(false); // slice_segment_header_extension_present_flag
        writer.WriteBit(ppsExtensionPresentFlag);
        if (ppsExtensionPresentFlag)
        {
            writer.WriteBits(ppsExtensionFlags, 8);
        }

        if (appendTrailingBits)
        {
            writer.WriteRbspTrailingBits();
        }

        return writer.ToArray();
    }

    public static byte[] BuildHevcPpsNal(
        byte ppsId = 0,
        byte spsId = 0,
        bool ppsExtensionPresentFlag = false,
        byte ppsExtensionFlags = 0,
        bool appendTrailingBits = true) =>
        BitWriter.WrapHevcNal(
            34,
            BuildHevcPpsRbsp(
                ppsId: ppsId,
                spsId: spsId,
                ppsExtensionPresentFlag: ppsExtensionPresentFlag,
                ppsExtensionFlags: ppsExtensionFlags,
                appendTrailingBits: appendTrailingBits));

    public static byte[] BuildHevcSliceNal(
        byte nalUnitType,
        uint sliceType,
        uint ppsId = 0,
        bool firstSliceSegmentInPicFlag = true)
    {
        // ITU-T H.265 Table 7-7: 0 = B, 1 = P, 2 = I
        var writer = new BitWriter();
        writer.WriteBit(firstSliceSegmentInPicFlag);
        if (nalUnitType is >= 16 and <= 23)
        {
            writer.WriteBit(false); // no_output_of_prior_pics_flag
        }

        writer.WriteUe(ppsId);
        if (firstSliceSegmentInPicFlag)
        {
            writer.WriteUe(sliceType);
        }

        writer.WriteBits(0, 8); // dummy slice payload bits
        writer.WriteRbspTrailingBits();
        return BitWriter.WrapHevcNal(nalUnitType, writer.ToArray());
    }

    public static byte[] BuildHevcSeiNal(
        byte nalUnitType = 39,
        bool appendTrailingStopByte = true,
        params (uint PayloadType, byte[] Payload)[] messages)
    {
        var rbsp = BuildSeiRbsp(appendTrailingStopByte, messages);
        return BitWriter.WrapHevcNal(nalUnitType, rbsp);
    }

    public static byte[] BuildHevcTruncatedSeiNal(
        uint payloadType,
        uint declaredPayloadSize,
        ReadOnlySpan<byte> partialPayload,
        bool appendTrailingStopByte = true)
    {
        var rbsp = BuildRawSeiRbsp(payloadType, declaredPayloadSize, partialPayload, appendTrailingStopByte);
        return BitWriter.WrapHevcNal(39, rbsp);
    }

    public static byte[] BuildHevcMasteringDisplayPayload(
        uint maxLuminanceNits = 1000,
        uint minLuminance10000ths = 1)
    {
        // Display P3 primaries in G, B, R order (in 0.00002 units) + D65 white point:
        // G(0.265, 0.690) = (13250, 34500), B(0.150, 0.060) = (7500, 3000), R(0.680, 0.320) = (34000, 16000), W(0.3127, 0.3290) = (15635, 16450)
        var payload = new byte[24];
        ushort[] primaries = [13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450];
        for (var i = 0; i < primaries.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(i * 2, 2), primaries[i]);
        }

        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16, 4), maxLuminanceNits * 10000U);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20, 4), minLuminance10000ths);
        return payload;
    }

    public static byte[] BuildHevcContentLightLevelPayload(ushort maxCll = 1000, ushort maxFall = 400)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0, 2), maxCll);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), maxFall);
        return payload;
    }

    public static byte[] BuildHevcHdr10PlusItuTt35Payload(
        byte applicationVersion = 1,
        byte numWindows = 1,
        uint targetedSystemDisplayMaxLuminance = 10_000_000U,
        bool targetedActualPeakLuminanceFlag = false,
        byte numDistributionPercentiles = 9,
        bool masteringActualPeakLuminanceFlag = false,
        bool toneMappingFlag = true,
        ushort kneePointX = 512,
        ushort kneePointY = 512,
        ushort[]? bezierCurveAnchors = null,
        bool colorSaturationMappingFlag = false,
        byte colorSaturationWeight = 32,
        uint maxSclValue = 10_000U)
    {
        var writer = new BitWriter();

        // ITU-T T.35 + SMPTE ST 2094-40 header
        writer.WriteBits(0xB5, 8);    // itu_t_t35_country_code (US)
        writer.WriteBits(0x003C, 16); // itu_t_t35_terminal_provider_code (Samsung / HDR10+ LLC)
        writer.WriteBits(0x0001, 16); // itu_t_t35_terminal_provider_oriented_code
        writer.WriteBits(4, 8);       // application_identifier (ST 2094-40)
        writer.WriteBits(applicationVersion, 8);

        // ST 2094-40 dynamic metadata body
        writer.WriteBits(numWindows, 2);
        for (var w = 1; w < numWindows; w++)
        {
            writer.WriteBits(0, 16);   // window_upper_left_corner_x
            writer.WriteBits(0, 16);   // window_upper_left_corner_y
            writer.WriteBits(960, 16); // window_lower_right_corner_x
            writer.WriteBits(540, 16); // window_lower_right_corner_y
            writer.WriteBits(480, 16); // center_of_ellipse_x
            writer.WriteBits(270, 16); // center_of_ellipse_y
            writer.WriteBits(0, 8);    // rotation_angle
            writer.WriteBits(200, 16); // semimajor_axis_internal_ellipse
            writer.WriteBits(400, 16); // semimajor_axis_external_ellipse
            writer.WriteBits(250, 16); // semiminor_axis_external_ellipse
            writer.WriteBit(false);    // overlap_process_option
        }

        writer.WriteBits(targetedSystemDisplayMaxLuminance, 27);
        writer.WriteBit(targetedActualPeakLuminanceFlag);
        if (targetedActualPeakLuminanceFlag)
        {
            writer.WriteBits(2, 5); // num_rows
            writer.WriteBits(2, 5); // num_cols
            for (var i = 0; i < 4; i++)
            {
                writer.WriteBits(8, 4);
            }
        }

        for (var w = 0; w < numWindows; w++)
        {
            writer.WriteBits(maxSclValue, 17); // maxscl[w][0]
            writer.WriteBits(maxSclValue, 17); // maxscl[w][1]
            writer.WriteBits(maxSclValue, 17); // maxscl[w][2]
            writer.WriteBits(maxSclValue / 2U, 17); // average_maxrgb[w]
            writer.WriteBits(numDistributionPercentiles, 4);
            for (var i = 0; i < numDistributionPercentiles; i++)
            {
                writer.WriteBits((uint)Math.Min(99, (i + 1) * 10), 7); // distribution_maxrgb_percentages
                writer.WriteBits((uint)((i + 1) * 1000), 17);          // distribution_maxrgb_percentiles
            }

            writer.WriteBits(0, 10); // fraction_bright_pixels[w]
        }

        writer.WriteBit(masteringActualPeakLuminanceFlag);
        if (masteringActualPeakLuminanceFlag)
        {
            writer.WriteBits(2, 5); // num_rows
            writer.WriteBits(2, 5); // num_cols
            for (var i = 0; i < 4; i++)
            {
                writer.WriteBits(10, 4);
            }
        }

        var anchors = bezierCurveAnchors ?? [102, 205, 307, 410, 512, 614, 717, 819, 922];
        for (var w = 0; w < numWindows; w++)
        {
            writer.WriteBit(toneMappingFlag);
            if (toneMappingFlag)
            {
                writer.WriteBits(kneePointX, 12);
                writer.WriteBits(kneePointY, 12);
                writer.WriteBits((uint)anchors.Length, 4);
                foreach (var anchor in anchors)
                {
                    writer.WriteBits(anchor, 10);
                }
            }

            writer.WriteBit(colorSaturationMappingFlag);
            if (colorSaturationMappingFlag)
            {
                writer.WriteBits(colorSaturationWeight, 6);
            }
        }

        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false);
        }

        return writer.ToArray();
    }

    public static byte[] BuildHevcPicTimingPayload(byte picStruct, byte sourceScanType = 1, bool duplicateFlag = false)
    {
        var writer = new BitWriter();
        writer.WriteBits(picStruct, 4);
        writer.WriteBits(sourceScanType, 2);
        writer.WriteBit(duplicateFlag);
        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false);
        }

        return writer.ToArray();
    }

    public static byte[] BuildHevcRecoveryPointPayload(int recoveryPocCnt, bool exactMatchFlag, bool brokenLinkFlag)
    {
        var writer = new BitWriter();
        writer.WriteSe(recoveryPocCnt);
        writer.WriteBit(exactMatchFlag);
        writer.WriteBit(brokenLinkFlag);
        while ((writer.BitLength & 7) != 0)
        {
            writer.WriteBit(false);
        }

        return writer.ToArray();
    }

    public static byte[] BuildX265UserDataPayload(string options = "cpuid=1111039 frame-threads=4", bool useX265Uuid = true)
    {
        var text = $"x265 (build 199) - 3.5+1-f0c1022b6:[Windows][GCC 10.2.0][64 bit] 10bit - H.265/HEVC codec - options: {options}";
        var textBytes = Encoding.ASCII.GetBytes(text);
        var payload = new byte[16 + textBytes.Length];
        if (useX265Uuid)
        {
            Buffer.BlockCopy(X265Uuid, 0, payload, 0, 16);
        }

        Buffer.BlockCopy(textBytes, 0, payload, 16, textBytes.Length);
        return payload;
    }

    public static byte[] BuildValidDolbyVisionRpuNal(
        byte vdrRpuProfile = 1,
        byte vdrRpuLevel = 6,
        bool blVideoFullRangeFlag = false,
        bool elSpatialResamplingFilterFlag = false,
        bool disableResidualFlag = true)
    {
        var writer = new BitWriter();
        writer.WriteBits(0x19, 8); // DolbyVisionRpuNalPrefix
        writer.WriteBits(2, 6); // rpu_type = 2
        writer.WriteBits(18, 11); // rpu_format = 18 ((rpu_format & 0x700) == 0 -> extended seq fields present)
        writer.WriteBits(vdrRpuProfile, 4);
        writer.WriteBits(vdrRpuLevel, 4);
        writer.WriteBit(true); // vdr_seq_info_present_flag
        writer.WriteBit(false); // chroma_resampling_explicit_filter_flag
        writer.WriteBits(0, 2); // coef_data_type = 0
        writer.WriteUe(23); // coef_log2_denom = 23
        writer.WriteBits(1, 2); // vdr_rpu_normalized_idc
        writer.WriteBit(blVideoFullRangeFlag);
        writer.WriteUe(2); // bl_bit_depth_minus8 (10-bit)
        writer.WriteUe(2); // el_bit_depth_minus8 (10-bit)
        writer.WriteUe(4); // vdr_bit_depth_minus8 (12-bit)
        writer.WriteBit(false); // spatial_resampling_filter_flag
        writer.WriteBits(0, 3); // reserved_zero_3bits
        writer.WriteBit(elSpatialResamplingFilterFlag);
        writer.WriteBit(disableResidualFlag);
        writer.WriteBit(false); // vdr_dm_metadata_present_flag
        writer.WriteBit(false); // vdr_rpu_id / use_prev_vdr_rpu_flag = 0 -> vdr_rpu_data_payload()
        writer.WriteUe(0); // vdr_rpu_id
        writer.WriteUe(1); // mapping_color_space
        writer.WriteUe(6); // mapping_chroma_format_idc

        // Minimal non-NLQ payload + 32-bit rpu_data_crc32 + rbsp_trailing_bits
        writer.WriteBits(0, 16);
        writer.WriteBits(0xDEADBEEFU, 32); // rpu_data_crc32
        writer.WriteRbspTrailingBits();

        return BitWriter.WrapHevcNal(62, writer.ToArray());
    }

    public static byte[] BuildDolbyVisionEnhancementNal(ReadOnlySpan<byte> innerNalOrPayload)
    {
        var inner = innerNalOrPayload switch
        {
            [0x00, 0x00, 0x00, 0x01, ..] => innerNalOrPayload[4..],
            [0x00, 0x00, 0x01, ..] => innerNalOrPayload[3..],
            _ => innerNalOrPayload
        };
        return BitWriter.WrapHevcNal(63, inner, escapeRbsp: false);
    }

    private static byte[] BuildSeiRbsp(
        bool appendTrailingStopByte,
        params (uint PayloadType, byte[] Payload)[] messages)
    {
        var buffer = new List<byte>();
        foreach (var (payloadType, payload) in messages)
        {
            WriteMultiByteValue(buffer, payloadType);
            WriteMultiByteValue(buffer, (uint)payload.Length);
            buffer.AddRange(payload);
        }

        if (appendTrailingStopByte)
        {
            buffer.Add(0x80);
        }

        return [.. buffer];
    }

    private static byte[] BuildRawSeiRbsp(
        uint payloadType,
        uint declaredPayloadSize,
        ReadOnlySpan<byte> partialPayload,
        bool appendTrailingStopByte)
    {
        var buffer = new List<byte>();
        WriteMultiByteValue(buffer, payloadType);
        WriteMultiByteValue(buffer, declaredPayloadSize);
        foreach (var b in partialPayload)
        {
            buffer.Add(b);
        }

        if (appendTrailingStopByte)
        {
            buffer.Add(0x80);
        }

        return [.. buffer];
    }

    private static void WriteMultiByteValue(List<byte> dest, uint value)
    {
        var remaining = value;
        while (remaining >= 0xFF)
        {
            dest.Add(0xFF);
            remaining -= 0xFF;
        }

        dest.Add((byte)remaining);
    }
}
