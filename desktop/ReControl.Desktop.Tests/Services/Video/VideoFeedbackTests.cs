using FluentAssertions;
using ReControl.Desktop.Services.Video;
using SIPSorcery.Net;

namespace ReControl.Desktop.Tests.Services.Video;

public class VideoFeedbackTests
{
    private const string Sdp =
        "v=0\r\nm=video 9 UDP/TLS/RTP/SAVP 102\r\na=rtpmap:102 H264/90000\r\na=rtcp-fb:102 transport-cc\r\n" +
        "m=audio 9 UDP/TLS/RTP/SAVP 111\r\na=rtpmap:111 opus/48000/2\r\n";

    [Fact]
    public void Answer_offers_keyframe_requests_for_video_only()
    {
        var lines = VideoFeedback.AllowKeyframeRequests(Sdp).Split("\r\n");

        lines.Count(l => l == "a=rtcp-fb:102 nack pli").Should().Be(1);
        Array.IndexOf(lines, "a=rtcp-fb:102 nack pli").Should().Be(Array.IndexOf(lines, "a=rtpmap:102 H264/90000") + 1);
        lines.Should().NotContain(l => l.StartsWith("a=rtcp-fb:111"));
    }

    [Fact]
    public void Adding_it_twice_changes_nothing()
    {
        var once = VideoFeedback.AllowKeyframeRequests(Sdp);
        VideoFeedback.AllowKeyframeRequests(once).Should().Be(once);
    }

    [Theory]
    [InlineData(PSFBFeedbackTypesEnum.PLI, true)]
    [InlineData(PSFBFeedbackTypesEnum.FIR, true)]
    [InlineData(PSFBFeedbackTypesEnum.AFB, false)]
    public void Recognises_keyframe_requests(PSFBFeedbackTypesEnum type, bool expected) =>
        VideoFeedback.IsKeyframeRequest(new RTCPFeedback(1, 2, type)).Should().Be(expected);

    [Fact]
    public void Other_reports_are_not_keyframe_requests()
    {
        VideoFeedback.IsKeyframeRequest(null).Should().BeFalse();
        VideoFeedback.IsKeyframeRequest(new RTCPFeedback(1, 2, RTCPFeedbackTypesEnum.NACK)).Should().BeFalse();
    }
}
