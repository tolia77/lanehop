using System.Diagnostics;
using Desktop.Commands;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Audio;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using Desktop.WebSocket;
using SIPSorcery.Net;

namespace Desktop.Tests.Host;

/// <summary>A real host, connection and dispatcher around fake system services. No window anywhere.</summary>
internal sealed class HostKit : IDisposable
{
    private volatile bool _subscribed;
    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;

    public HostKit(string cableUrl, bool signedIn = true, ITerminalService? terminal = null, string apiUrl = "http://127.0.0.1:1",
        HostMode? mode = null, bool acceptsOffers = false, TimeSpan? silenceLimit = null)
    {
        Tokens.SignedIn = signedIn;
        Terminal = terminal ?? new RecordingTerminal(Steps);
        Display = new RecordingDisplay(Steps);
        Audio = new RecordingAudio(Steps);
        var auth = new AuthService(new ApiClient(apiUrl, Log), Tokens, Log, new SystemInfo());
        WebSocket = new WebSocketClient(
            Log, cableUrl, () => Task.FromResult(Tokens.GetAccessToken()), () => Refresh(), silenceLimit);
        WebSocket.Subscribed += () => _subscribed = true;
        WebSocket.ConnectionStatusChanged += connected => { if (!connected) _subscribed = false; };
        var tracker = new InputStateTracker(Log);
        Dispatcher = new CommandDispatcher(
            new CommandJsonParser(), Log, WebSocket.SendAsync, Terminal, new ProcessService(Log),
            Power, Display.Keyboard, Display.Mouse, tracker,
            new AllowlistService(Log, Path.Combine(_dir, "allowlist.json")), Display,
            // Unless a test connects a viewer: ends every offer; the status reports start before this.
            fetchIceServers: () => acceptsOffers
                ? Task.FromResult(new List<RTCIceServer>())
                : Task.FromException<List<RTCIceServer>>(new InvalidOperationException("no offer")),
            audioCapture: Audio, mode: mode);
        Clipboard.OnDispose = () => Steps.Add("clipboard");
        Host = new DeviceHost(auth, WebSocket, Dispatcher, Terminal, tracker, Display, Clipboard, Log, Audio);
    }

    public LogService Log { get; } = TestLog.Create();
    public FakeTokens Tokens { get; } = new();
    public ITerminalService Terminal { get; }
    public FakePowerService Power { get; } = new();
    public RecordingDisplay Display { get; }
    public RecordingAudio Audio { get; }
    public FakeClipboard Clipboard { get; } = new();
    public WebSocketClient WebSocket { get; }
    public CommandDispatcher Dispatcher { get; }
    public DeviceHost Host { get; }

    /// <summary>What was pressed and released, in order.</summary>
    public StepList Steps { get; } = new();

    /// <summary>The answer to a request for a new access token.</summary>
    public Func<Task<bool>> Refresh { get; set; } = () => Task.FromResult(false);

    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"Never happened: {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Connected and confirmed by the backend: until then the device does not answer.</summary>
    public Task ConnectedAsync() =>
        UntilAsync(() => Host.Connection == HostConnection.Connected && _subscribed, "connected and confirmed");

    public void Dispose()
    {
        Host.Shutdown();
        Directory.Delete(_dir, recursive: true);
    }

    internal sealed class StepList
    {
        private readonly List<string> _steps = [];
        public void Add(string step) { lock (_steps) _steps.Add(step); }
        public string[] All { get { lock (_steps) return _steps.ToArray(); } }
    }

    internal sealed class RecordingTerminal(StepList steps) : FakeTerminalService, ITerminalService
    {
        void ITerminalService.DisposeAllSessions() => steps.Add("terminals");
    }

    internal sealed class RecordingAudio(StepList steps) : IAudioCaptureService
    {
        public int SampleRate => 48000;
        public int Channels => 1;
        public AudioCaptureStatus Status { get; private set; } = AudioCaptureStatus.Off;
        public event Action<byte[], int>? OnAudioFrame { add { } remove { } }
        public event Action<AudioCaptureStatus>? StatusChanged;

        public void Start() => Change(AudioCaptureStatus.Capturing);

        public void Stop()
        {
            steps.Add("sound stopped");
            Change(AudioCaptureStatus.Off);
        }

        public void Dispose() => steps.Add("sound capture");

        private void Change(AudioCaptureStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(status);
        }
    }

    internal sealed class RecordingDisplay(StepList steps) : IDisplayBackend
    {
        private readonly ChangingDisplay _display = new();

        public string Name => "recording";
        public CapabilityStatus ScreenStatus => _display.ScreenStatus;
        public CapabilityStatus InputStatus => _display.InputStatus;
        public event Action? StatusChanged
        {
            add => _display.StatusChanged += value;
            remove => _display.StatusChanged -= value;
        }

        public IScreenCaptureService? Screen => null;
        public IKeyboardService Keyboard { get; } = new RecordingKeyboard(steps);
        public RecordingKeyboard FakeKeyboard => (RecordingKeyboard)Keyboard;
        public IMouseService Mouse => _display.Mouse;
        public FakeMouseService FakeMouse => (FakeMouseService)_display.Mouse;
        public Exception? DisposeFailure { get; set; }

        public void Change(CapabilityStatus screen) => _display.Change(screen);

        public void Dispose()
        {
            steps.Add("display");
            if (DisposeFailure is not null) throw DisposeFailure;
        }
    }

    internal sealed class RecordingKeyboard(StepList steps) : IKeyboardService
    {
        /// <summary>When set, a press lasts until this is.</summary>
        public ManualResetEventSlim? HoldPress { get; set; }

        public void KeyDown(ushort vk) => steps.Add($"down {vk}");
        public void KeyUp(ushort vk) => steps.Add($"up {vk}");
        public void Press(ushort vk, int holdMs = 30)
        {
            steps.Add($"press {vk}");
            if (HoldPress is { } hold) hold.Wait();
            else Thread.Sleep(holdMs);
            steps.Add($"pressed {vk}");
        }

        public void TypeText(string text)
        {
            lock (_typed) _typed.Append(text);
            if (TypeFailure is not null) throw TypeFailure;
        }

        private readonly System.Text.StringBuilder _typed = new();
        public string Typed { get { lock (_typed) return _typed.ToString(); } }
        public Exception? TypeFailure { get; set; }
    }

    internal sealed class FakeTokens : ITokenStorageService
    {
        public bool SignedIn { get; set; }
        public void Save(TokenData data) => SignedIn = data.AccessToken.Length > 0;
        public TokenData? Load() => SignedIn ? new TokenData("user", "device", "a", "r") : null;
        public void Clear() => SignedIn = false;
        public string? GetAccessToken() => Load()?.AccessToken;
        public string? GetRefreshToken() => Load()?.RefreshToken;
        public string? GetDeviceId() => "device";
        public string? GetUserId() => "user";
    }

    internal sealed class SystemInfo : ISystemInfoService
    {
        public string GetPlatformName() => "linux";
        public string GetPlatformVersion() => "1";
        public string GetMachineName() => "machine";
        public string GetLocalIpAddress() => "127.0.0.1";
    }
}
