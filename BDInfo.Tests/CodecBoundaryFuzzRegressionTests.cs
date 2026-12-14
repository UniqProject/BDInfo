using BDInfo.Tests.Helpers;
using BDInfoLib.BDROM;

namespace BDInfo.Tests;

public sealed class CodecBoundaryFuzzRegressionTests
{
    [Fact]
    public void AvcAndHevc_TruncatedPrefixesAndBoundaryCrossings_NeverThrowOrExceedBufferLength()
    {
        var avcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildAvcAudNal(),
            VideoBitstreamBuilder.BuildAvcSpsNal(width: 1920, height: 1080, includeNalHrd: true),
            VideoBitstreamBuilder.BuildAvcPpsNal(picScalingMatrixPresentFlag: true),
            VideoBitstreamBuilder.BuildAvcSeiNal(
                true,
                (5U, VideoBitstreamBuilder.BuildX264UserDataPayload()),
                (1U, VideoBitstreamBuilder.BuildAvcPicTimingPayload(picStruct: 0))),
            VideoBitstreamBuilder.BuildAvcSliceNal(3, 5, firstMbInSlice: 0, sliceType: 7));

        // Sweep every prefix length 0..avcAu.Length across cold and warm paths.
        for (var len = 0; len <= avcAu.Length; len++)
        {
            var coldStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
            var buffer = TestBufferHelper.CreateReadBuffer(avcAu.AsSpan(0, len));
            string? tag = null;
            TSCodecAVC.Scan(coldStream, buffer, ref tag, isFullScan: false);
            Assert.InRange(buffer.Position, 0, buffer.Length);
        }

        var hevcAu = BitWriter.Concat(
            VideoBitstreamBuilder.BuildHevcAudNal(),
            VideoBitstreamBuilder.BuildHevcVpsNal(vpsTimingInfoPresent: true, hrdCount: 2, secondHrdInheritsCommon: true),
            VideoBitstreamBuilder.BuildHevcSpsNal(width: 3840, height: 2160, includeHrd: true),
            VideoBitstreamBuilder.BuildHevcPpsNal(),
            VideoBitstreamBuilder.BuildHevcSeiNal(
                39,
                true,
                (4U, VideoBitstreamBuilder.BuildHevcHdr10PlusItuTt35Payload()),
                (5U, VideoBitstreamBuilder.BuildX265UserDataPayload()),
                (137U, VideoBitstreamBuilder.BuildHevcMasteringDisplayPayload(1000)),
                (144U, VideoBitstreamBuilder.BuildHevcContentLightLevelPayload(1000, 400))),
            VideoBitstreamBuilder.BuildValidDolbyVisionRpuNal(),
            VideoBitstreamBuilder.BuildHevcSliceNal(19, sliceType: 2));

        for (var len = 0; len <= hevcAu.Length; len++)
        {
            var coldStream = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
            var buffer = TestBufferHelper.CreateReadBuffer(hevcAu.AsSpan(0, len));
            string? tag = null;
            TSCodecHEVC.Scan(coldStream, buffer, ref tag, isFullScan: false);
            Assert.InRange(buffer.Position, 0, buffer.Length);
        }

        // Shift Annex B start codes directly across the 64, 512, 2048, and 4096-byte fast-path boundaries on warm streams.
        var warmAvc = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.AVC_VIDEO };
        string? initAvcTag = null;
        TSCodecAVC.Scan(warmAvc, TestBufferHelper.CreateReadBuffer(avcAu), ref initAvcTag, isFullScan: false);
        Assert.True(warmAvc.IsInitialized);

        var warmHevc = new TSVideoStream { PID = 0x1011, StreamType = TSStreamType.HEVC_VIDEO };
        string? initHevcTag = null;
        TSCodecHEVC.Scan(warmHevc, TestBufferHelper.CreateReadBuffer(hevcAu), ref initHevcTag, isFullScan: false, isEndOfStream: true);
        Assert.True(warmHevc.IsInitialized);

        var avcSlice = VideoBitstreamBuilder.BuildAvcSliceNal(2, 1, firstMbInSlice: 0, sliceType: 5, frameNum: 1);
        var hevcSlice = VideoBitstreamBuilder.BuildHevcSliceNal(1, sliceType: 1);

        int[] boundaries = [64, 512, 2048, 4096];
        foreach (var boundary in boundaries)
        {
            for (var shift = -6; shift <= 6; shift++)
            {
                var padLen = Math.Max(0, boundary + shift);
                var avcShifted = BitWriter.Concat(new byte[padLen], avcSlice, new byte[64]);
                var avcBuf = TestBufferHelper.CreateReadBuffer(avcShifted);
                string? avcTag = null;
                TSCodecAVC.Scan(warmAvc, avcBuf, ref avcTag, isFullScan: false);
                Assert.Equal("P", avcTag);
                Assert.InRange(avcBuf.Position, 0, avcBuf.Length);

                var hevcShifted = BitWriter.Concat(new byte[padLen], hevcSlice, new byte[64]);
                var hevcBuf = TestBufferHelper.CreateReadBuffer(hevcShifted);
                string? hevcTag = null;
                TSCodecHEVC.Scan(warmHevc, hevcBuf, ref hevcTag, isFullScan: false);
                Assert.Equal("P", hevcTag);
                Assert.InRange(hevcBuf.Position, 0, hevcBuf.Length);
            }
        }
    }
}
