using System.Text.RegularExpressions;
using SIPSorcery.Net;

namespace ReControl.Desktop.Services.Video;

/// <summary>Lets the browser ask for a new full picture over RTCP when it cannot decode the video.</summary>
internal static class VideoFeedback
{
    private static readonly Regex H264Rtpmap = new(@"^a=rtpmap:(\d+) H264/90000\r?\n", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>
    /// Adds <c>nack pli</c> to the H.264 formats of an answer. SIPSorcery only lists
    /// <c>transport-cc</c>, and a browser never sends feedback the answer does not offer.
    /// </summary>
    public static string AllowKeyframeRequests(string sdp) =>
        H264Rtpmap.Replace(sdp, m =>
        {
            var line = $"a=rtcp-fb:{m.Groups[1].Value} nack pli";
            return sdp.Contains(line) ? m.Value : $"{m.Value}{line}\r\n";
        });

    public static bool IsKeyframeRequest(RTCPFeedback? feedback) =>
        feedback?.Header is { PacketType: RTCPReportTypesEnum.PSFB } header &&
        header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR;
}
