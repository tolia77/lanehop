using System;
using System.Text.Json;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services.Permissions;
using SIPSorcery.Net;

namespace Desktop.Services;

/// <summary>
/// The desktop's side of the <c>input</c> data channel: mouse and keyboard straight from the viewer.
/// Requests and answers have the same JSON shape as on the WebSocket. What arrives is only handed on;
/// it runs in the same queue as relayed input.
///
/// Never logs the content of a message: it can be what somebody types.
/// Do NOT call <c>dc.close()</c> from here; channel teardown is driven by pc.close().
/// </summary>
internal sealed class DirectInputChannel
{
    /// <summary>Tells the browser that input on this channel is handled. Older desktops never send it.</summary>
    internal const string Ready = """{"command":"input.ready"}""";

    private readonly RTCDataChannel _dc;
    private readonly LogService _log;
    private readonly Func<PeerPermissions> _permissions;
    private readonly Action<BaseRequest> _received;
    private readonly Action<InputSource> _ended;
    private readonly object _gate = new();
    private InputSource? _source; // null once closed

    /// <param name="received">Gets every request, permitted or not, in the order sent.</param>
    /// <param name="ended">Called when nothing more runs from a source, to release what it holds.</param>
    public DirectInputChannel(
        RTCDataChannel dc, LogService log, Func<PeerPermissions> permissions,
        Action<BaseRequest> received, Action<InputSource> ended)
    {
        _dc = dc ?? throw new ArgumentNullException(nameof(dc));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _permissions = permissions ?? throw new ArgumentNullException(nameof(permissions));
        _received = received ?? throw new ArgumentNullException(nameof(received));
        _ended = ended ?? throw new ArgumentNullException(nameof(ended));
        _source = NewSource();
    }

    /// <summary>Starts to listen, then confirms it to the browser.</summary>
    public void Open()
    {
        _dc.onmessage += OnMessage;
        _dc.onclose += Close;
        _dc.send(Ready);
        _log.Info("input: ready");
    }

    /// <summary>
    /// Ends what was sent so far, because the viewer cannot be reached or may not go on for now: held
    /// input is released and waiting input dropped. The channel stays usable for when that is over.
    /// </summary>
    public void Interrupt() => EndSource(NewSource());

    /// <summary>Nothing runs from this channel any more. May be called more than once.</summary>
    public void Close() => EndSource(null);

    private void EndSource(InputSource? next)
    {
        InputSource? ended;
        lock (_gate)
        {
            if (_source is null) return;
            ended = _source;
            _source = next;
            ended.End();
        }

        _log.Info(next is null ? "input: closed" : "input: interrupted");
        _ended(ended);
    }

    private InputSource NewSource() => new(Permits, Answer);

    private bool Permits(string command) =>
        command.StartsWith("mouse.", StringComparison.Ordinal) ? _permissions().AccessMouse
        : command.StartsWith("keyboard.", StringComparison.Ordinal) && _permissions().AccessKeyboard;

    private void Answer(string json)
    {
        try { _dc.send(json); }
        catch (Exception ex) { _log.Warning($"input: sending an answer failed: {ex.GetType().Name}"); }
    }

    private void OnMessage(RTCDataChannel channel, DataChannelPayloadProtocols type, byte[] data)
    {
        // Runs on the connection's receive thread: nothing may escape.
        try
        {
            if (type != DataChannelPayloadProtocols.WebRTC_String)
            {
                Ignore("not text", data);
                return;
            }

            using var json = JsonDocument.Parse(data);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                Ignore("not a command", data);
                return;
            }

            var request = DeviceHost.ReadRequest(json.RootElement);
            if (request.Command.Length == 0)
            {
                Ignore("no command", data);
                return;
            }

            lock (_gate)
            {
                if (_source is null) return;
                request.Source = _source;
            }

            _received(request);
        }
        catch (Exception ex)
        {
            Ignore(ex is JsonException ? "not JSON" : ex.GetType().Name, data);
        }
    }

    private void Ignore(string why, byte[]? data) =>
        _log.Warning($"input: ignored a message ({why}, {data?.Length ?? 0} bytes)");
}
