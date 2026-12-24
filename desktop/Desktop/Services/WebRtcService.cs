using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services.Audio;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Files.FilesProtocol;
using Desktop.Services.Interfaces;
using Desktop.Services.Permissions;
using Desktop.Services.Video;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.FFmpeg;

namespace Desktop.Services;

/// <summary>
/// WebRTC peer connection lifecycle, signaling, and screen streaming.
/// When an IScreenCaptureService is provided, captures the screen and encodes
/// H.264 (preferred) or VP8 (fallback) frames via FFmpegVideoEncoder from SIPSorceryMedia.FFmpeg.
/// </summary>
public sealed class WebRtcService : IDisposable
{
    // Converts Stopwatch ticks to microseconds. All per-frame stage timings use this.
    private static readonly double _tsToUs = 1_000_000.0 / Stopwatch.Frequency;

    private readonly LogService _log;
    private readonly Func<string, Task> _sendSignal;
    private readonly IScreenCaptureService? _screenCapture;
    private readonly Func<Task<List<RTCIceServer>>>? _fetchIceServers;

    private RTCPeerConnection? _pc;
    private FFmpegVideoSource? _videoSource;
    private AudioSource? _audioSource;
    private volatile bool _disposed;
    private readonly List<RTCIceCandidateInit> _pendingCandidates = new();
    // Serializes HandleOfferAsync end-to-end. Inbound commands are dispatched
    // on detached thread-pool tasks (MainViewModel.OnMessageReceived) with no
    // ordering guarantee, so two interleaved offers would both run
    // CleanupPeerConnection and race assignments to _pc/_videoSource — the
    // first offer's continuation then operates on the second offer's peer.
    private readonly SemaphoreSlim _offerLock = new SemaphoreSlim(1, 1);
    // True once setRemoteDescription has been applied to the CURRENT _pc.
    // Guarded by lock(_pendingCandidates): HandleIceCandidate must buffer
    // candidates that arrive between `_pc = new RTCPeerConnection(...)` and
    // setRemoteDescription — adding them directly to a pc with no remote
    // description corrupts ICE state.
    private bool _remoteDescriptionSet;

    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;
    // Serializes Start/Stop/Restart so concurrent resolution-change and
    // connection-state transitions cannot corrupt _captureCts/_captureTask.
    private readonly SemaphoreSlim _captureLock = new SemaphoreSlim(1, 1);
    // The newest picture of the screen, kept across restarts and connections: a still screen gives
    // no new one, and a fresh encoder or viewer needs a picture at once.
    private volatile ScreenFrame? _lastFrame;
    // A frame to overwrite. Taken out while a capture uses it, so two loops can never share it.
    private ScreenFrame? _spareFrame;
    private volatile PictureSize? _lastPictureSize;
    private readonly Func<Dictionary<string, string>, IVideoEncoder> _createEncoder;

    // Audio lives in its own controller (Phase 48, D-11) with its own lock: audio code
    // never acquires _captureLock, and video code never touches the audio lock.
    private readonly AudioStreamController _audio;
    private readonly CapabilityStatusReporter _displayStatus;
    private readonly CapabilityStatusReporter? _clipboardStatus;
    // Audio and video share the connection-state handler and teardown; each step is guarded so
    // a failure on one side can never skip the other's cleanup (Phase 48, R48-02). Rate-limited
    // so a step that fails on every reconnect does not flood the log.
    private readonly RateLimitedLog _stepLog;
    private EncodedSampleDelegate? _audioSendHandler;

    /// <summary>Test seam: set once the video half of CleanupPeerConnection has run.</summary>
    internal bool VideoTeardownRanForTest { get; private set; }

    /// <summary>
    /// Whether audio capture is currently enabled (remembered across reconnects
    /// per D-07, cleared by <see cref="Stop"/> and <see cref="Dispose"/>). Internal so
    /// <c>Desktop.Tests</c> can observe it.
    /// </summary>
    internal bool AudioEnabled => _audio.Enabled;

    private volatile int _targetFps = 24;
    private volatile int _targetResolution = 1080;
    // Null-frame streak recovery. _needsRecovery is set from the capture
    // loop thread and read at the top of the loop body on the next iteration.
    // _nullStreakStart is only ever read/written from the capture-loop thread
    // (DateTime? cannot be volatile), so no cross-thread races.
    private volatile bool _needsRecovery;
    private DateTime? _nullStreakStart;

    private DirtyDetector? _dirtyDetector;
    private readonly KeyframeScheduler _keyframes = new();
    private RTCDataChannel? _statsChannel;
    private long _lastStatsSendMs;

    // files-ctl / files-data are created on the offerer side (frontend); the desktop
    // consumes them via pc.ondatachannel and NEVER calls createDataChannel for these
    // labels. This sidesteps a SIPSorcery RTCDataChannelInit reliability issue (#701)
    // that affects answerer-created channels.
    private FileOperationsService? _fileOps;
    private Func<IReadOnlyDictionary<string, Func<JsonElement, Task<object?>>>> _filesCommandHandlersFactory;
    private FilesCtlChannel? _filesCtl;
    private FilesDataChannel? _filesData;
    // Raw RTCDataChannel handle for files-data, surfaced via the public
    // FilesDataChannel property below so the FilesCommandHandlers factory's
    // accessor closure can hand it to DownloadSender.
    private RTCDataChannel? _filesDataRtc;
    // Process-wide registry of in-flight transfers. Provided by
    // CommandDispatcher; constructed there and shared so the registry's
    // counter survives WebRtcService construction order.
    private readonly TransferRegistry? _transferRegistry;
    // 60s orphan-sweeper for .partial files. Created on first offer (when
    // we have a registry) and disposed in CleanupPeerConnection.
    private PartialFileSweeper? _partialSweeper;
    // 1s stall watchdog: pushes files.transfer.error STALLED for receivers
    // idle > 10s. Lifecycle co-located with the sweeper / registry-CancelAll
    // teardown so all transfer-side timers go away together.
    private StallMonitor? _stallMonitor;
    private ClipboardCtlChannel? _clipboardCtl;
    private ClipboardSyncService? _clipboardSync;
    private string? _clipboardOriginId;
    // Mouse and keyboard straight from the viewer. The lock keeps a channel that arrives while its
    // connection is being dropped from being taken for the next one.
    private DirectInputChannel? _directInput;
    private readonly object _directInputLock = new();
    // While set, nothing runs from the input channel: the viewer is a guest, and what they may do now
    // is unknown. Changed under _offerLock.
    private volatile bool _directInputSuspended;

    // Active peer's permission snapshot. Seeded from the `permissions` field
    // of the inbound webrtc.offer envelope, refreshed by permissions.update.
    // ClipboardCtlChannel and FilesCtlChannel read this holder before
    // processing each inbound message.
    private readonly PeerPermissionsHolder _peerPermissions = new();
    private readonly HostMode _mode;
    private readonly AccessEnd _accessEnd = new();

    /// <summary>
    /// The raw <see cref="RTCDataChannel"/> for files-data, exposed for the
    /// file transfer engine (DownloadSender pushes chunks here directly).
    /// Null until the frontend's SDP offer creates the channel and our
    /// ondatachannel handler runs.
    /// </summary>
    public RTCDataChannel? FilesDataChannel => _filesDataRtc;

    /// <summary>
    /// The files-ctl wrapper, exposed so the file transfer engine can
    /// push <c>files.download.complete</c> / <c>files.transfer.error</c>
    /// events from outside the request/response flow. Null until the
    /// frontend's SDP offer creates the channel.
    /// </summary>
    public FilesCtlChannel? FilesCtlChannel => _filesCtl;

    /// <summary>
    /// Live read-only view of the active peer's permissions. Before the first offer arrives,
    /// everything that the host's mode allows.
    /// </summary>
    public PeerPermissions Permissions => _peerPermissions.Current;

    /// <summary>
    /// Applies a changed snapshot. Called when a `permissions.update` command arrives.
    /// Idempotent and thread-safe. Waits for a connection request in progress, whose
    /// own snapshot can be older.
    /// </summary>
    /// <param name="recipientId">
    /// Whose permissions changed. A change for anybody but the connected viewer is ignored.
    /// </param>
    public async Task UpdatePermissionsAsync(PeerPermissions snapshot, string? recipientId)
    {
        await _offerLock.WaitAsync();
        try
        {
            var viewerId = _peerPermissions.Current.ViewerId;
            if (viewerId is not null && recipientId is not null && viewerId != recipientId) return;

            ApplyPermissions(snapshot with { ViewerId = viewerId });
            // An update that names nobody can be about somebody else.
            if (recipientId is not null) _directInputSuspended = false;
            // Without the viewer's id the change may be meant for somebody else.
            if (viewerId is not null && !snapshot.SeeScreen) EndAccess();
        }
        finally
        {
            _offerLock.Release();
        }
    }

    /// <summary>
    /// Stops a guest's input channel until their permissions arrive again, in an update or with a new
    /// offer: without the backend nobody can say whether they changed. What the guest holds is
    /// released. The picture, files and clipboard go on.
    /// </summary>
    /// <param name="ownerId">The owner of the device, who is left alone. Null when unknown.</param>
    public async Task SuspendGuestInputAsync(string? ownerId)
    {
        await _offerLock.WaitAsync();
        try
        {
            if (ownerId is not null && _peerPermissions.Current.ViewerId == ownerId) return;

            _directInputSuspended = true; // before the interruption, which lets new input in
            DirectInputChannel? input;
            lock (_directInputLock) input = _directInput;
            if (input is null) return;
            _log.Info("WebRtcService: a guest's direct input is suspended until their permissions are known");
            input.Interrupt();
        }
        finally
        {
            _offerLock.Release();
        }
    }

    /// <summary>
    /// Asks the backend for the permissions of a guest whose input is suspended. They come as a usual
    /// update. Never throws; without an answer the input stays suspended.
    /// </summary>
    public async Task RequestSuspendedPermissionsAsync()
    {
        string? viewerId;
        await _offerLock.WaitAsync();
        try
        {
            viewerId = _peerPermissions.Current.ViewerId;
            if (!_directInputSuspended || _pc is null || viewerId is null) return;
        }
        finally
        {
            _offerLock.Release();
        }

        await SendSignalSafe(JsonSerializer.Serialize(
            new { command = "permissions.request", payload = new { viewer_id = viewerId } }));
    }

    /// <summary>Raised with the new snapshot whenever the viewer's permissions are set.</summary>
    public event Action<PeerPermissions>? PermissionsChanged;

    /// <summary>
    /// Raised for everything that arrives on the viewer's input channel, in the order sent. Nothing
    /// is checked yet: <see cref="BaseRequest.Source"/> tells what the viewer may do.
    /// </summary>
    public event Action<BaseRequest>? DirectInputReceived;

    /// <summary>Raised when nothing more runs from a source, so what it holds has to be released.</summary>
    public event Action<InputSource>? DirectInputEnded;

    internal bool HasPeerForTest => _pc is not null;

    private void ApplyPermissions(PeerPermissions requested)
    {
        // The only way into the holder, so the mode holds whatever the backend sends.
        var snapshot = _mode.Limit(requested);
        _peerPermissions.Set(snapshot);
        _accessEnd.Set(snapshot.ExpiresIn, () => _ = ExpireAsync(snapshot));
        PermissionsChanged?.Invoke(snapshot);
    }

    private async Task ExpireAsync(PeerPermissions expired)
    {
        await _offerLock.WaitAsync();
        try
        {
            // Somebody else connected, or the permissions changed, while this waited.
            if (!ReferenceEquals(_peerPermissions.Current, expired)) return;

            ApplyPermissions(PeerPermissions.None with { ViewerId = expired.ViewerId });
            EndAccess();
        }
        catch (Exception ex)
        {
            _log.Error("WebRtcService: ending an expired session failed", ex);
        }
        finally
        {
            _offerLock.Release();
        }
    }

    private void EndAccess()
    {
        _log.Info("WebRtcService: the viewer's access ended");
        Stop();
    }

    public WebRtcService(
        LogService log,
        Func<string, Task> sendSignal,
        IDisplayBackend display,
        IScreenCaptureService? screenCapture = null,
        FileOperationsService? fileOps = null,
        Func<IReadOnlyDictionary<string, Func<JsonElement, Task<object?>>>>? filesCommandHandlersFactory = null,
        TransferRegistry? transferRegistry = null,
        ClipboardSyncService? clipboardSync = null,
        Func<Task<List<RTCIceServer>>>? fetchIceServers = null,
        IAudioCaptureService? audioCapture = null,
        HostMode? mode = null)
        : this(log, sendSignal, display, options => new FFmpegVideoEncoder(options), screenCapture, fileOps,
            filesCommandHandlersFactory, transferRegistry, clipboardSync, fetchIceServers, audioCapture, mode)
    {
    }

    /// <summary>Test seam: lets tests run the video pipeline without the FFmpeg libraries.</summary>
    internal WebRtcService(
        LogService log,
        Func<string, Task> sendSignal,
        IDisplayBackend display,
        Func<Dictionary<string, string>, IVideoEncoder> createEncoder,
        IScreenCaptureService? screenCapture = null,
        FileOperationsService? fileOps = null,
        Func<IReadOnlyDictionary<string, Func<JsonElement, Task<object?>>>>? filesCommandHandlersFactory = null,
        TransferRegistry? transferRegistry = null,
        ClipboardSyncService? clipboardSync = null,
        Func<Task<List<RTCIceServer>>>? fetchIceServers = null,
        IAudioCaptureService? audioCapture = null,
        HostMode? mode = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _sendSignal = sendSignal ?? throw new ArgumentNullException(nameof(sendSignal));
        ArgumentNullException.ThrowIfNull(display);
        _createEncoder = createEncoder ?? throw new ArgumentNullException(nameof(createEncoder));
        _mode = mode ?? HostMode.UserSession;
        _peerPermissions.Set(_mode.Limit(_peerPermissions.Current));
        _screenCapture = screenCapture;
        _fileOps = fileOps;
        _fetchIceServers = fetchIceServers;
        // Default factory returns an empty dictionary (no command handlers); a real
        // factory returning { "files.list": ..., ... } is injected via DI.
        _filesCommandHandlersFactory = filesCommandHandlersFactory
            ?? (() => new Dictionary<string, Func<JsonElement, Task<object?>>>());
        _transferRegistry = transferRegistry;
        _clipboardSync = clipboardSync;
        _audio = new AudioStreamController(audioCapture, _log, _sendSignal);
        _stepLog = new RateLimitedLog(_log);
        _displayStatus = CapabilityStatusReporter.ForDisplay(display, _log, _sendSignal);
        _clipboardStatus = clipboardSync is null
            ? null
            : CapabilityStatusReporter.ForClipboard(clipboardSync, _log, _sendSignal);
    }

    /// <summary>
    /// Parse the `permissions` field of an inbound webrtc.offer envelope.
    /// Returns PeerPermissions.OwnerEquivalent if the element is a default
    /// (uninitialized) JsonElement -- supports backends that have not yet
    /// shipped the snapshot in their envelope.
    /// </summary>
    public static PeerPermissions ParsePermissionsSnapshot(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined || element.ValueKind == JsonValueKind.Null)
        {
            return PeerPermissions.OwnerEquivalent;
        }

        bool Get(string key) =>
            element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

        return new PeerPermissions(
            SeeScreen: Get("see_screen"),
            AccessMouse: Get("access_mouse"),
            AccessKeyboard: Get("access_keyboard"),
            AccessTerminal: Get("access_terminal"),
            ManagePower: Get("manage_power"),
            AccessClipboard: Get("access_clipboard"),
            FilesRead: Get("files_read"),
            FilesWrite: Get("files_write"))
        {
            ViewerId = element.TryGetProperty("viewer_id", out var viewer) && viewer.ValueKind == JsonValueKind.String
                ? viewer.GetString()
                : null,
            ExpiresIn = element.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromSeconds(expires.GetDouble())
                : null,
        };
    }

    public void SetTargetFps(int fps)
    {
        fps = Math.Clamp(fps, 1, 30);
        _targetFps = fps;
        _log.Info($"WebRtcService: target FPS changed to {fps}");
    }

    /// <summary>
    /// Enables or disables the audio capture pump (<c>audio.start</c>/<c>audio.stop</c>). The
    /// Opus track itself is always on the peer connection (L-01). Survives reconnect (D-07).
    /// </summary>
    public void SetAudioEnabled(bool enabled) => _audio.SetEnabled(enabled);

    /// <summary>Tells the browser that there is no sound, when the host's mode does not allow it.</summary>
    public void RefuseAudio() => _audio.RefuseStart();

    public void SetTargetResolution(int resolution)
    {
        resolution = resolution switch
        {
            480 or 720 or 1080 => resolution,
            _ => 1080
        };

        if (resolution == _targetResolution) return;
        _targetResolution = resolution;
        _log.Info($"WebRtcService: target resolution changed to {resolution}p");

        // If stream is running, restart capture loop with new resolution
        // This recreates the encoder to avoid FFmpeg crash on dimension change
        if (_captureCts != null)
        {
            RestartCapture();
        }
    }

    /// <summary>
    /// Makes the capture loop send an IDR keyframe right away, even when the screen
    /// has not changed. Called by <see cref="Desktop.Commands.WebRtc.WebRtcRequestKeyframeCommand"/>
    /// when the viewer signals an orientation change, resolving the black-frame
    /// stall the decoder shows while waiting for the next keyframe to arrive.
    /// </summary>
    public void RequestKeyframe()
    {
        _keyframes.Request();
    }

    public async Task HandleOfferAsync(string sdp, JsonElement permissions = default)
    {
        // Serialize the whole offer pipeline (see _offerLock). A second offer
        // arriving mid-handshake waits here until the first completes or fails.
        await _offerLock.WaitAsync();
        try
        {
            await HandleOfferLockedAsync(sdp, permissions);
        }
        finally
        {
            _offerLock.Release();
        }
    }

    private async Task HandleOfferLockedAsync(string sdp, JsonElement permissions)
    {
        _log.Info("WebRtcService: handling offer");
        CleanupPeerConnection();
        ApplyPermissions(ParsePermissionsSnapshot(permissions));
        _directInputSuspended = false;
        if (!_peerPermissions.Current.SeeScreen)
        {
            _log.Warning("WebRtcService: offer refused, the viewer may not see the screen");
            return;
        }

        // Before the slow part, so the browser can explain a missing picture even if the
        // connection then fails, and knows about the clipboard before its channel opens.
        await _displayStatus.OnConnectionRequestedAsync();
        // Somebody is about to need the clipboard, so a failed or lost watch gets another chance.
        _clipboardSync?.RetryWatching();
        if (_clipboardStatus is not null) await _clipboardStatus.OnConnectionRequestedAsync();

        // Fetch ephemeral ICE servers (Cloudflare TURN + STUN) from the backend.
        // Falls back to STUN-only inside TurnCredentialsService if the backend is
        // unreachable, so same-LAN peers still connect even when TURN is down.
        var iceServers = _fetchIceServers is not null
            ? await _fetchIceServers()
            : new List<RTCIceServer> { new RTCIceServer { urls = "stun:stun.l.google.com:19302" } };

        var config = new RTCConfiguration { iceServers = iceServers };

        var peer = new RTCPeerConnection(config);
        _pc = peer;

        // Wrap everything after _pc allocation so any failure path
        // (setRemoteDescription, data-channel setup, setLocalDescription, SendSignalSafe)
        // disposes the partially-created peer before propagating the exception.
        try
        {

        _statsChannel = await _pc.createDataChannel("stats");
        _dirtyDetector = new DirtyDetector();

        // Lazily start the .partial orphan sweeper the first time we have a
        // registry to attach it to. Disposed in CleanupPeerConnection so the
        // timer doesn't survive across reconnects (a fresh sweeper picks up
        // the registry's KnownParentDirs again from the next allocation).
        if (_transferRegistry is not null && _partialSweeper is null)
        {
            _partialSweeper = new PartialFileSweeper(_transferRegistry, _log);
        }

        // 1 s stall watchdog over active upload receivers. The
        // FilesCtlChannel handle is captured via a deferred getter because
        // _filesCtl is null until the frontend's ondatachannel for files-ctl
        // fires (which can happen AFTER this constructor in the offer flow).
        if (_transferRegistry is not null && _stallMonitor is null)
        {
            _stallMonitor = new StallMonitor(_transferRegistry, () => _filesCtl, _log);
        }

        // Route inbound data channels created by the frontend (files-ctl, files-data)
        // to their respective handlers. Registered BEFORE setRemoteDescription so the
        // handler is in place when SIPSorcery processes the offerer's SCTP m-section.
        //
        // Invariants:
        //  - Inbound channels arrive already in readyState=open -- do NOT wait on
        //    onopen here; attach onmessage immediately (FilesCtlChannel / FilesDataChannel
        //    subscribe to dc.onmessage in their constructors).
        //  - Never call dc.close() on these channels from the desktop side; tear-down
        //    is driven by pc.close() inside CleanupPeerConnection().
        //  - The existing "stats" channel is answerer-created (line above) and its
        //    on-the-wire id differs from files-ctl/files-data; all three coexist on
        //    the same SCTP association without renegotiation.
        _pc.ondatachannel += rdc =>
        {
            _log.Info($"WebRtcService: ondatachannel label={rdc.label} readyState={rdc.readyState}");
            switch (rdc.label)
            {
                case "files-ctl":
                    _filesCtl = new FilesCtlChannel(
                        rdc, _log, _filesCommandHandlersFactory(),
                        filesRead: () => _peerPermissions.Current.FilesRead,
                        filesWrite: () => _peerPermissions.Current.FilesWrite);
                    rdc.onopen += () => _log.Info("files-ctl: open");
                    rdc.onclose += () => _log.Info("files-ctl: closed");
                    break;
                case "files-data":
                    _filesDataRtc = rdc;
                    if (_transferRegistry is not null)
                    {
                        _filesData = new FilesDataChannel(rdc, _log, _transferRegistry);
                    }
                    else
                    {
                        // Fallback: registry not provided -> chunks get logged but
                        // not routed. Production wiring always supplies a registry
                        // through CommandDispatcher.
                        _log.Warning("files-data: no TransferRegistry; chunks will be dropped");
                    }
                    rdc.onopen += () => _log.Info("files-data: open");
                    rdc.onclose += () => _log.Info("files-data: closed");
                    break;
                case "clipboard":
                    if (_clipboardSync is null)
                    {
                        _log.Warning("clipboard: no ClipboardSyncService injected; clipboard channel ignored");
                        break;
                    }
                    _clipboardOriginId = Guid.NewGuid().ToString();
                    bool MayAccessClipboard() => _peerPermissions.Current.AccessClipboard;
                    _clipboardCtl = new ClipboardCtlChannel(
                        rdc, _log, _clipboardSync, accessClipboard: MayAccessClipboard);
                    _clipboardSync.AttachChannel(_clipboardCtl, _clipboardOriginId, MayAccessClipboard);
                    rdc.onopen += () => _log.Info("clipboard: open");
                    rdc.onclose += () => _log.Info("clipboard: closed");
                    break;
                case "input":
                    TryStep("input.open", () => OpenDirectInput(peer, rdc));
                    break;
                default:
                    _log.Warning($"WebRtcService: unknown data channel label '{rdc.label}' -- ignoring");
                    break;
            }
        };

        // Set up video encoding via FFmpeg with H.264 (preferred) + VP8 fallback
        _videoSource = CreateVideoSource();

        var videoTrack = new MediaStreamTrack(
            _videoSource.GetVideoSourceFormats(), MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(videoTrack);

        _videoSource.OnVideoSourceEncodedSample += _pc.SendVideo;
        _pc.OnVideoFormatsNegotiated += (negotiatedFormats) =>
        {
            var negotiated = negotiatedFormats.First();
            _log.Info($"WebRtcService: negotiated video codec: {negotiated.Codec} " +
                      $"(formatID={negotiated.FormatID}, params={negotiated.Parameters})");
            _videoSource.SetVideoSourceFormat(negotiated);
        };

        // Declare the Opus audio track unconditionally on every offer (L-01, ASTR-02,
        // Pitfall 13): the m=audio section must exist in every answer whether or not
        // audio is currently enabled. Only the capture *loop* is gated, via
        // SetAudioEnabled/StartAudioCaptureLoop — never this block.
        _audioSource = new AudioSource();
        var audioTrack = new MediaStreamTrack(
            _audioSource.GetAudioSourceFormats(), MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(audioTrack);

        _audioSendHandler = _pc.SendAudio;
        _audioSource.OnAudioSourceEncodedSample += _audioSendHandler;
        _audio.AttachSource(_audioSource);
        _pc.OnAudioFormatsNegotiated += (negotiatedAudioFormats) =>
        {
            var negotiatedAudio = negotiatedAudioFormats.First();
            _log.Info($"WebRtcService: negotiated audio codec: {negotiatedAudio.Codec} " +
                      $"(formatID={negotiatedAudio.FormatID}, params={negotiatedAudio.Parameters})");
            _audioSource.SetAudioSourceFormat(negotiatedAudio);
        };

        _pc.OnReceiveReport += (_, media, report) =>
        {
            if (media != SDPMediaTypesEnum.video || !VideoFeedback.IsKeyframeRequest(report.Feedback)) return;
            _log.Debug("WebRtcService: viewer asked for a full picture");
            _keyframes.Request();
        };

        _pc.onicecandidate += (candidate) =>
        {
            _log.Info("WebRtcService: local ICE candidate generated");
            var payload = new
            {
                command = "webrtc.ice_candidate",
                payload = new
                {
                    candidate = candidate.candidate,
                    sdpMid = candidate.sdpMid,
                    sdpMLineIndex = candidate.sdpMLineIndex
                }
            };
            _ = SendSignalSafe(System.Text.Json.JsonSerializer.Serialize(payload));
        };

        peer.onconnectionstatechange += (state) =>
        {
            // A dropped peer keeps reporting while it shuts down, even "connected" again. Acting on
            // that would stream to a dead peer or stop the one that replaced it.
            if (!ReferenceEquals(peer, _pc))
            {
                _log.Info($"WebRtcService: ignoring state {state} from a dropped connection");
                return;
            }
            _log.Info($"WebRtcService: connection state -> {state}");
            if (state == RTCPeerConnectionState.connected)
            {
                TryStep("video.start", () => StartCaptureLoop(peer));
                TryStep("audio.connected", _audio.OnPeerConnected);
            }
            else if (state == RTCPeerConnectionState.disconnected ||
                     state == RTCPeerConnectionState.failed ||
                     state == RTCPeerConnectionState.closed)
            {
                // First, because a key that stays down harms the user most.
                TryStep("input.end", () =>
                {
                    if (state == RTCPeerConnectionState.disconnected) _directInput?.Interrupt();
                    else _directInput?.Close();
                });
                TryStep("video.stop", () => StopCaptureLoop());
                // The pump stops but the audio enable flag is deliberately
                // preserved here (D-07) — only Stop()/Dispose() clear it.
                TryStep("audio.disconnected", _audio.OnPeerDisconnected);
            }
        };

        var remoteDesc = new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp };
        var setResult = _pc.setRemoteDescription(remoteDesc);
        if (setResult != SetDescriptionResultEnum.OK)
        {
            _log.Error($"WebRtcService: failed to set remote description: {setResult}");
            throw new InvalidOperationException($"Failed to set remote description: {setResult}");
        }

        lock (_pendingCandidates)
        {
            // Flip the flag inside the same lock that guards the buffer drain:
            // a concurrent HandleIceCandidate either sees the flag false and
            // buffers (drained below) or sees it true and adds directly —
            // no candidate can be stranded in the buffer after this drain.
            _remoteDescriptionSet = true;
            foreach (var pending in _pendingCandidates)
            {
                _log.Info("WebRtcService: adding buffered ICE candidate");
                _pc.addIceCandidate(pending);
            }
            _pendingCandidates.Clear();
        }

        var answer = _pc.createAnswer();
        await _pc.setLocalDescription(answer);

        var answerPayload = new
        {
            command = "webrtc.answer",
            payload = new { sdp = VideoFeedback.AllowKeyframeRequests(answer.sdp) }
        };
        await SendSignalSafe(System.Text.Json.JsonSerializer.Serialize(answerPayload));
        _log.Info("WebRtcService: answer sent");

        } // end try
        catch (Exception ex)
        {
            _log.Error("WebRtcService: HandleOfferAsync failed, cleaning up", ex);
            CleanupPeerConnection();
            throw;
        }
    }

    /// <summary>
    /// Takes the viewer's input channel into use. Without a confirmation the browser keeps sending
    /// input through the backend, which checks the permissions itself.
    /// </summary>
    private void OpenDirectInput(RTCPeerConnection peer, RTCDataChannel channel)
    {
        DirectInputChannel input;
        lock (_directInputLock)
        {
            if (!ReferenceEquals(peer, _pc)) return;
            if (_directInput is not null)
            {
                _log.Warning("input: ignored a second channel");
                return;
            }
            // Missing permissions count as an owner's elsewhere. They have no viewer either.
            if (string.IsNullOrEmpty(_peerPermissions.Current.ViewerId))
            {
                _log.Warning("input: not used, the backend did not say who connects");
                return;
            }

            input = new DirectInputChannel(
                channel, _log, () => _directInputSuspended ? PeerPermissions.None : _peerPermissions.Current,
                request => DirectInputReceived?.Invoke(request),
                source => DirectInputEnded?.Invoke(source));
            _directInput = input;
        }

        input.Open();
    }

    public void HandleIceCandidate(string candidate, string? sdpMid, ushort? sdpMLineIndex)
    {
        var iceCandidate = new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = sdpMid ?? "0",
            sdpMLineIndex = sdpMLineIndex ?? 0
        };

        RTCPeerConnection? pc;
        lock (_pendingCandidates)
        {
            // Buffer until the remote description is actually applied, not
            // merely until _pc is allocated — candidates added between pc
            // construction and setRemoteDescription corrupt ICE state.
            pc = _pc;
            if (pc == null || !_remoteDescriptionSet)
            {
                _log.Info("WebRtcService: buffering ICE candidate (peer connection not ready)");
                _pendingCandidates.Add(iceCandidate);
                return;
            }
        }

        _log.Info("WebRtcService: adding remote ICE candidate");
        pc.addIceCandidate(iceCandidate);
    }

    /// <summary>
    /// Sends the statuses that could not be sent while the backend was out of reach: the session with
    /// the browser goes on without it. Never throws.
    /// </summary>
    public async Task ResendFailedStatusAsync()
    {
        _audio.ResendFailedStatus();
        await _displayStatus.ResendFailedAsync();
        if (_clipboardStatus is not null) await _clipboardStatus.ResendFailedAsync();
    }

    /// <summary>
    /// Ends the session at once, and again after a connection request in progress, which could still
    /// start one. Returns after the first; never throws.
    /// </summary>
    public void EndSession()
    {
        TryStep("session.end", Stop);
        _ = EndAfterOfferAsync(_offerLock.WaitAsync());
    }

    private async Task EndAfterOfferAsync(Task turn)
    {
        await turn;
        try { if (_pc is not null) TryStep("session.end", Stop); }
        finally { _offerLock.Release(); }
    }

    public void Stop()
    {
        _log.Info("WebRtcService: stop requested");
        _displayStatus.OnConnectionStopped();
        _clipboardStatus?.OnConnectionStopped();
        StopCaptureLoop(wait: true);
        // D-07 landmine: webrtc.stop means the operator left the session, so the
        // remembered enable flag must NOT survive it — otherwise audio silently
        // resumes on the next offer and AUI-06 (Phase 47) breaks.
        TryStep("audio.reset", _audio.Reset);
        CleanupPeerConnection();
    }

    /// <param name="requestedBy">Token of the loop that asked for the restart; none for other callers.</param>
    private void RestartCapture(CancellationToken requestedBy = default)
    {
        // Acquire _captureLock ONCE and call the lockless Core helpers.
        // Must NOT call StartCaptureLoop/StopCaptureLoop (the locked wrappers) here —
        // SemaphoreSlim(1,1) is not reentrant and re-acquiring from the same thread deadlocks.
        _captureLock.Wait();
        try
        {
            // Stop/CleanupPeerConnection/Dispose may have won the race between
            // the scheduling check (recovery fires from a detached Task.Run) and
            // this lock acquisition. Restarting here would resurrect a capture
            // loop against a torn-down peer (no subscriber, runs until process
            // exit after Dispose). Bail out instead of resurrecting.
            if (_disposed || _pc == null) return;

            // Same for a loop that was stopped or replaced after it asked: loops are only cancelled
            // under this lock, so the answer cannot change any more.
            if (requestedBy.IsCancellationRequested) return;

            StopCaptureLoopCore(wait: true);

            // Unsubscribe old video source from peer connection
            if (_videoSource != null && _pc != null)
            {
                _videoSource.OnVideoSourceEncodedSample -= _pc.SendVideo;
                _videoSource.Dispose();
                _videoSource = null;
            }

            // Create a new encoder + video source: resizing a running one crashes FFmpeg
            _videoSource = CreateVideoSource();

            // Re-negotiate format (use the same negotiated format from the track)
            if (_pc != null)
            {
                _videoSource.OnVideoSourceEncodedSample += _pc.SendVideo;
                // Re-set the video source format from the existing negotiated format
                var formats = _videoSource.GetVideoSourceFormats();
                if (formats.Count > 0)
                    _videoSource.SetVideoSourceFormat(formats.First());
            }

            // Reset dirty detector so first frame of the new encoder is always encoded
            _dirtyDetector?.Dispose();
            _dirtyDetector = new DirtyDetector();

            StartCaptureLoopCore();
        }
        finally { _captureLock.Release(); }
    }

    private static string GetCrfForResolution(int resolution) => resolution switch
    {
        480 => "28",
        720 => "25",
        _ => "23"  // 1080p default
    };

    private FFmpegVideoSource CreateVideoSource()
    {
        var source = new FFmpegVideoSource(_createEncoder(new Dictionary<string, string>
        {
            { "preset", "ultrafast" },
            { "tune", "zerolatency" },
            { "crf", GetCrfForResolution(_targetResolution) }
        }));
        source.RestrictFormats(f => f.Codec == VideoCodecsEnum.H264);
        return source;
    }

    /// <summary>
    /// Size of the last picture sent, which is what the viewer's pointer positions refer to.
    /// Null until the first picture.
    /// </summary>
    public PictureSize? LastPictureSize => _lastPictureSize;

    /// <summary>One capture attempt. A new frame is also kept in <see cref="_lastFrame"/>.</summary>
    private ScreenCaptureOutcome CaptureNextFrame(IScreenCaptureService screen)
    {
        var spare = Interlocked.Exchange(ref _spareFrame, null);
        try
        {
            var result = screen.Capture(spare);
            if (result.Outcome == ScreenCaptureOutcome.New)
            {
                spare = _lastFrame;
                _lastFrame = result.Frame;
            }
            return result.Outcome;
        }
        catch (Exception ex)
        {
            _stepLog.Error("video.capture", "WebRtcService: screen capture failed, retrying", ex);
            return ScreenCaptureOutcome.Lost;
        }
        finally
        {
            Volatile.Write(ref _spareFrame, spare);
        }
    }

    // Thin locked wrapper — serializes callers via _captureLock.
    // forPeer is checked under the lock: teardown clears _pc before it stops the loop, so a late
    // "connected" from a dropped peer can never leave a loop running.
    internal void StartCaptureLoop(RTCPeerConnection? forPeer = null)
    {
        _captureLock.Wait();
        try
        {
            if (forPeer != null && !ReferenceEquals(forPeer, _pc)) return;
            StartCaptureLoopCore();
        }
        finally { _captureLock.Release(); }
    }

    // Lockless core; must only be called while _captureLock is held.
    private void StartCaptureLoopCore()
    {
        if (_screenCapture == null)
        {
            _log.Warning("WebRtcService: no screen capture service, skipping capture loop");
            return;
        }

        StopCaptureLoopCore(wait: true);

        // Clear any stale recovery flag left by a loop that was cancelled after
        // setting _needsRecovery but before consuming it — otherwise the fresh
        // loop's first iteration immediately exits and schedules one spurious
        // restart. Safe to write _nullStreakStart here: no loop is running
        // (StopCaptureLoopCore above) and we hold _captureLock.
        _needsRecovery = false;
        _nullStreakStart = null;

        // Reset the stats clock for the new loop: _lastStatsSendMs is compared
        // against a per-loop Stopwatch that restarts at 0, so a value carried
        // over from a previous (longer-lived) loop keeps the difference negative
        // and silences the stats channel for as long as the old loop had run.
        _lastStatsSendMs = 0;

        _captureCts = new CancellationTokenSource();
        var ct = _captureCts.Token;

        var screen = _screenCapture;
        var videoSource = _videoSource;
        var dirtyDetector = _dirtyDetector ??= new DirtyDetector();

        // INVARIANT: the Task.Run body below must NOT acquire _captureLock.
        // StopCaptureLoopCore's _captureTask?.Wait(2000) is safe because this task
        // never contends for the lock — re-acquiring would deadlock.
        _captureTask = Task.Run(async () =>
        {
            _log.Info($"WebRtcService: capture loop started at {_targetFps} FPS, {_targetResolution}p, videoSource={videoSource != null}");

            PictureSize? loggedSize = null;
            byte[]? pictureBuffer = null;
            // Set until a picture is really sent: a new loop has a new viewer or a new encoder, and
            // a still screen would otherwise leave it without one.
            var mustSend = true;
            long unchangedCount = 0;

            var frameCount = 0;
            var captureFailCount = 0;
            var lastLoggedCount = 0;
            var previousNullCount = videoSource?.NullCount ?? 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _keyframes.Restart();
            var lastEncodeMs = 0L;

            // Per-frame sequence counter and running RTP timestamp accumulator.
            // Declared as locals (not instance fields) because
            // RestartCapture holds _captureLock and spawns a new
            // Task.Run; racing instance fields would corrupt the measurements.
            long frameSeq = 0;
            long lastRtpTs = 0;

            // Per-interval timing accumulators for the 1-second stats drain.
            long captureUsSum = 0;
            long encodeUsSum = 0;
            int framesThisInterval = 0;
            long bytesThisInterval = 0;

            // log format state
            if (videoSource != null)
            {
                var fmts = videoSource.GetVideoSourceFormats();
                _log.Info($"WebRtcService: formats={fmts.Count}, hasSubs={videoSource.HasEncodedVideoSubscribers()}, paused={videoSource.IsVideoSourcePaused()}");
            }

            // Local flag set after the loop to fire a lockless recovery restart
            // from a separate Task.Run (avoids self-deadlock with StopCaptureLoopCore.Wait).
            var recover = false;

            while (!ct.IsCancellationRequested)
            {
                // Check at the top of each iteration so the loop exits cleanly
                // after the streak threshold fires and _needsRecovery is set.
                if (_needsRecovery)
                {
                    _needsRecovery = false;
                    _nullStreakStart = null;
                    recover = true;
                    _log.Info("WebRtcService: exiting capture loop for null-frame recovery restart");
                    break;
                }

                try
                {
                    var frameIntervalMs = 1000 / _targetFps;
                    var frameStart = sw.ElapsedMilliseconds;

                    // T0: capture stage start
                    long tCaptureStart = Stopwatch.GetTimestamp();
                    var outcome = CaptureNextFrame(screen);
                    long tCaptureEnd = Stopwatch.GetTimestamp();
                    int captureUs = (int)((tCaptureEnd - tCaptureStart) * _tsToUs);

                    if (outcome == ScreenCaptureOutcome.Lost || _lastFrame is not { } frame)
                    {
                        captureFailCount++;
                        var failElapsed = sw.ElapsedMilliseconds - frameStart;
                        var failSleep = frameIntervalMs - (int)failElapsed;
                        if (failSleep > 0) await Task.Delay(failSleep, ct);
                        continue;
                    }

                    var size = StreamPicture.SizeFor(frame.Width, frame.Height, _targetResolution);
                    if (size != loggedSize)
                    {
                        loggedSize = size;
                        _log.Info($"WebRtcService: screen {frame.Width}x{frame.Height}, sending {size.Width}x{size.Height}");
                    }
                    if (videoSource?.EncoderSize is { } encoderSize && encoderSize != size)
                    {
                        _log.Info("WebRtcService: exiting capture loop to restart the encoder at the new size");
                        recover = true;
                        break;
                    }

                    // Taken only now, so a request made while the screen is lost waits for its return.
                    bool keyframeDue = _keyframes.TakeDue(sw.ElapsedMilliseconds);
                    if (keyframeDue) videoSource?.ForceKeyFrame();

                    byte[]? picture = null;
                    int scaleUs = 0;
                    bool dirty = false;
                    if (outcome == ScreenCaptureOutcome.New || mustSend || keyframeDue)
                    {
                        long tScaleStart = Stopwatch.GetTimestamp();
                        picture = StreamPicture.Prepare(frame, size, ref pictureBuffer);
                        if (!ReferenceEquals(picture, frame.Pixels))
                            scaleUs = (int)((Stopwatch.GetTimestamp() - tScaleStart) * _tsToUs);
                    }

                    // Dirty detection on the picture that will be encoded (scaled or native)
                    if (outcome == ScreenCaptureOutcome.New)
                        dirty = dirtyDetector.IsFrameDirty(picture!, size.Width, size.Height, size.Width * 4);
                    else
                        unchangedCount++;
                    if (dirty) mustSend = true;

                    if (mustSend || keyframeDue)
                    {
                        var now = sw.ElapsedMilliseconds;
                        var actualDurationMs = (uint)Math.Max(now - lastEncodeMs, 1);
                        lastEncodeMs = now;

                        int encodedBefore = videoSource?.EncodedCount ?? 0;
                        videoSource?.ExternalVideoSourceRawSample(
                            actualDurationMs, size.Width, size.Height, picture!, VideoPixelFormatsEnum.Bgra);
                        if ((videoSource?.EncodedCount ?? 0) != encodedBefore)
                        {
                            mustSend = false;
                            if (_lastPictureSize != size) _lastPictureSize = size;
                        }
                        frameCount++;
                        frameSeq++;

                        // Accumulate RTP timestamp: durationRtpUnits mirrors what FFmpegVideoSource
                        // passes to OnVideoSourceEncodedSample.Invoke so the receiver can correlate.
                        uint durationRtpUnits = actualDurationMs > 0
                            ? 90000u * actualDurationMs / 1000u
                            : 90000u / (uint)Math.Max(_targetFps, 1);
                        lastRtpTs += durationRtpUnits;

                        // Read encode timing from FFmpegVideoSource volatile fields.
                        // Written by the capture thread (same thread — volatile fence ensures
                        // the assignment in ExternalVideoSourceRawSample is visible here).
                        int encUs = videoSource?.LastEncodeUs ?? 0;
                        int encBytes = videoSource?.LastEncodedBytes ?? 0;

                        // Accumulate per-interval stats for the 1-second drain.
                        captureUsSum += captureUs;
                        encodeUsSum += encUs;
                        framesThisInterval++;
                        bytesThisInterval += encBytes;

                        // Enqueue the per-frame timing entry into the lock-free queue.
                        // This is the ONLY logging call per frame — no file write, no lock.
                        _log.EnqueueTiming(new TimingEntry
                        {
                            Seq = frameSeq,
                            Area = "webrtc",
                            Event = "frame",
                            CaptureUs = captureUs,
                            ScaleUs = scaleUs,
                            EncodeUs = encUs,
                            SentBytes = encBytes,
                            DurationUs = (int)((Stopwatch.GetTimestamp() - tCaptureStart) * _tsToUs)
                        });

                        // Time-window null-frame streak detection. When NullCount keeps
                        // increasing the encoder is stalling; after ~2.5s of continuous
                        // stall, schedule a capture+encoder restart while keeping the
                        // peer connection.
                        var currentNullCount = videoSource?.NullCount ?? 0;
                        if (currentNullCount > previousNullCount)
                        {
                            _nullStreakStart ??= DateTime.UtcNow;
                            if ((DateTime.UtcNow - _nullStreakStart.Value).TotalSeconds >= 2.5 && !_needsRecovery)
                            {
                                _log.Warning("WebRtcService: null-frame streak > 2.5s, scheduling capture recovery");
                                _needsRecovery = true;
                            }
                        }
                        else
                        {
                            _nullStreakStart = null;
                        }
                        previousNullCount = currentNullCount;
                    }

                    // Stats delivery via data channel every ~1 second
                    if (sw.ElapsedMilliseconds - _lastStatsSendMs >= 1000 && _statsChannel?.IsOpened == true)
                    {
                        // Drain the timing queue (JSONL aggregation) — called ONCE per tick, not per frame.
                        _log.DrainTiming();

                        // Compute per-interval averages from the running sums.
                        int avgCaptureUs = framesThisInterval > 0 ? (int)(captureUsSum / framesThisInterval) : 0;
                        int avgEncodeUs  = framesThisInterval > 0 ? (int)(encodeUsSum  / framesThisInterval) : 0;

                        try
                        {
                            // Extend the existing payload in-place — single send, no second call.
                            var json = System.Text.Json.JsonSerializer.Serialize(new
                            {
                                skipped = dirtyDetector.FramesSkipped + unchangedCount,
                                resolution = _targetResolution,
                                seq = frameSeq,
                                rtpTs = lastRtpTs,
                                captureUs = avgCaptureUs,
                                encodeUs = avgEncodeUs,
                                fps = framesThisInterval,
                                nulls = videoSource?.NullCount ?? 0,
                                sentBytes = bytesThisInterval
                            });
                            _statsChannel.send(json);
                        }
                        catch { /* channel may close between check and send */ }

                        // Reset per-interval accumulators.
                        captureUsSum = 0;
                        encodeUsSum = 0;
                        framesThisInterval = 0;
                        bytesThisInterval = 0;

                        _lastStatsSendMs = sw.ElapsedMilliseconds;
                    }

                    // Only when the count moved: skipped frames would repeat the same line every tick.
                    int loopCount = frameCount + captureFailCount;
                    if (loopCount != lastLoggedCount && (loopCount <= 3 || loopCount % 60 == 0))
                    {
                        lastLoggedCount = loopCount;
                        _log.Info($"WebRtcService: frame={frameCount} captureFail={captureFailCount} dirty={dirty} skip={dirtyDetector.FramesSkipped + unchangedCount} enc={videoSource?.EncodedCount} null={videoSource?.NullCount} res={_targetResolution}p");
                    }

                    var elapsed = sw.ElapsedMilliseconds - frameStart;
                    var sleepMs = frameIntervalMs - (int)elapsed;
                    if (sleepMs > 0)
                        await Task.Delay(sleepMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _stepLog.Error("video.loop", "WebRtcService: capture loop error", ex);
                    // The picture was already compared, so nothing else would send it again.
                    mustSend = true;
                    try { await Task.Delay(100, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }

            _log.Info("WebRtcService: capture loop stopped");

            // If the loop exited to restart the encoder (null-frame recovery or a new size) and the
            // token is not cancelled (i.e. not a deliberate stop), fire the restart from
            // a separate Task.Run. Cannot call RestartCapture() directly
            // here — StopCaptureLoopCore would Wait() on THIS task, causing a deadlock.
            if (recover && !ct.IsCancellationRequested)
            {
                _log.Info("WebRtcService: restarting capture");
                _ = Task.Run(() => TryStep("video.restart", () => RestartCapture(ct)));
            }
        }, ct);
    }

    // Thin locked wrapper — serializes callers via _captureLock.
    internal void StopCaptureLoop(bool wait = false)
    {
        _captureLock.Wait();
        try { StopCaptureLoopCore(wait); }
        finally { _captureLock.Release(); }
    }

    // Lockless core; must only be called while _captureLock is held.
    private void StopCaptureLoopCore(bool wait = false)
    {
        _captureCts?.Cancel();
        if (wait && _captureTask != null)
        {
            try { _captureTask.Wait(2000); } catch { /* ignored */ }
            _captureTask = null;
        }
        // Without wait, _captureTask stays set: the loop may still be inside a frame, and a later
        // teardown must be able to wait for it before disposing the encoder and dirty detector.
        _captureCts?.Dispose();
        _captureCts = null;
    }

    // D-07: audio resumes by itself after a reconnect if it was remembered enabled.
    // Kept as a delegation because tests drive the connected transition through it.
    internal void ResumeAudioAfterConnect() => _audio.OnPeerConnected();

    private void CleanupPeerConnection()
    {
        // First, so state changes raised from here on are recognised as coming from a dropped peer.
        var pc = _pc;
        _pc = null;

        DirectInputChannel? directInput;
        lock (_directInputLock)
        {
            directInput = _directInput;
            _directInput = null;
        }
        TryStep("input.close", () => directInput?.Close());

        TryStep("video.stop", () => StopCaptureLoop(wait: true));
        TryStep("audio.disconnected", _audio.OnPeerDisconnected);
        TryStep("audio.detach", _audio.DetachSource);
        lock (_pendingCandidates)
        {
            _pendingCandidates.Clear();
            _remoteDescriptionSet = false;
        }
        _dirtyDetector?.Dispose();
        _dirtyDetector = null;
        _statsChannel = null;
        _lastStatsSendMs = 0;
        // The registry's CancelAll covers Stop / Disconnect / page-refresh
        // uniformly -- closes every open FileStream and deletes every .partial
        // the registry knows about. Runs BEFORE we drop our channel references
        // so any push attempt by a still-running DownloadSender can return cleanly.
        try { _transferRegistry?.CancelAll(); }
        catch (Exception ex) { _log.Error("WebRtcService: CancelAll threw", ex); }
        try { _partialSweeper?.Dispose(); }
        catch (Exception ex) { _log.Error("WebRtcService: sweeper dispose threw", ex); }
        _partialSweeper = null;
        // Dispose the stall watchdog AFTER CancelAll so a final tick cannot
        // race a half-cancelled receiver and push a stale STALLED.
        try { _stallMonitor?.Dispose(); }
        catch (Exception ex) { _log.Error("WebRtcService: stall monitor dispose threw", ex); }
        _stallMonitor = null;
        // Do NOT call dc.close() on _filesCtl / _filesData. The channels are torn
        // down transitively when _pc.close() runs below.
        _filesCtl = null;
        _filesData = null;
        _filesDataRtc = null;
        try { _clipboardSync?.DetachChannel(); }
        catch (Exception ex) { _log.Warning($"WebRtcService: DetachChannel threw: {ex.Message}"); }
        _clipboardCtl = null;
        _clipboardOriginId = null;
        // Note: do NOT null out _clipboardSync -- it's a DI-injected singleton with process lifetime.
        // The watcher subscription on _clipboardSync stays live across reconnects (watcher always-on).
        if (_videoSource != null)
        {
            var videoSource = _videoSource;
            _videoSource = null;
            TryStep("video.dispose", videoSource.Dispose);
        }
        VideoTeardownRanForTest = true;
        // L-08: audio source is disposed in the same teardown sequence as video, so a
        // dropped peer connection cannot leave a capture handle open. Do NOT reset the
        // remembered audio-enable flag here (see SetAudioEnabled) -- HandleOfferLockedAsync
        // calls CleanupPeerConnection on its first line, so clearing it here would wipe
        // the D-07 remembered state on every reconnect. Also do NOT dispose the audio capture service:
        // like _screenCapture and _clipboardSync it is a DI-injected singleton with
        // process lifetime; only Stop() it (done above via _audio.OnPeerDisconnected).
        if (_audioSource != null)
        {
            var audioSource = _audioSource;
            _audioSource = null;
            // Unhook before dispose so no encoded sample is sent into a closing peer.
            if (_audioSendHandler != null)
            {
                var handler = _audioSendHandler;
                TryStep("audio.unhook", () => audioSource.OnAudioSourceEncodedSample -= handler);
                _audioSendHandler = null;
            }
            TryStep("audio.dispose", audioSource.Dispose);
        }
        if (pc != null)
        {
            TryStep("pc.close", () => { pc.close(); pc.Dispose(); });
        }
    }

    private async Task SendSignalSafe(string message)
    {
        try { await _sendSignal(message); }
        catch (Exception ex) { _log.Error("WebRtcService: failed to send signaling message", ex); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _log.Info("WebRtcService: disposing");
        _accessEnd.Dispose();
        _displayStatus.Dispose();
        _clipboardStatus?.Dispose();
        // D-07: dispose is a hard exit path just like Stop() -- the remembered
        // enable flag must not survive it.
        TryStep("audio.dispose_controller", _audio.Dispose);
        CleanupPeerConnection();
    }

    private void TryStep(string key, Action step)
    {
        try { step(); }
        catch (Exception ex) { _stepLog.Error(key, $"WebRtcService: teardown step '{key}' failed", ex); }
    }
}
