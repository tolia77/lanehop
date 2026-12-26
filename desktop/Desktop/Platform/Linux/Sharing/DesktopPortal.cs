using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// Screen sharing through xdg-desktop-portal: one combined session of its RemoteDesktop and
/// ScreenCast interfaces, with the pictures coming over PipeWire.
/// </summary>
/// <param name="wheelStep">What the desktop takes for one click of the wheel.</param>
/// <param name="positionsArePixels">Whether pointer positions count the pixels of the picture.</param>
internal sealed class DesktopPortal(int wheelStep = 1, bool positionsArePixels = false) : ISharingPortal
{
    /// <summary>Name of the installed .desktop file, so that the permission belongs to the app.</summary>
    private const string AppId = "lanehop";

    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Root = "/org/freedesktop/portal/desktop";
    private const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop";
    private const string ScreenCast = "org.freedesktop.portal.ScreenCast";
    private const string Request = "org.freedesktop.portal.Request";
    private const string Session = "org.freedesktop.portal.Session";

    private const uint Keyboard = 1, Pointer = 2, Monitor = 1, EmbeddedCursor = 2, UntilRevoked = 2;

    // Answers to a request.
    private const uint Granted = 0, RefusedByUser = 1;

    /// <summary>For everything before the dialog together.</summary>
    private static readonly TimeSpan PrepareTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The wheel step that a desktop expects. KDE passes the number on as a distance, and one click
    /// is 15 there; the others count clicks, as the interface is documented.
    /// </summary>
    public static int WheelStepFor(string? currentDesktop) =>
        currentDesktop?.Contains("KDE", StringComparison.OrdinalIgnoreCase) == true ? 15 : 1;

    /// <summary>
    /// GNOME counts the pixels of the picture, also when the desktop is scaled. The others count in the
    /// unit of the monitor's size, as the interface is documented.
    /// </summary>
    public static bool PositionsArePixelsOn(string? currentDesktop) =>
        currentDesktop?.Contains("GNOME", StringComparison.OrdinalIgnoreCase) == true;

    public async Task<string?> FindProblemAsync()
    {
        if (!PipeWireNative.IsAvailable) return "libpipewire-0.3 is not installed";
        try
        {
            using var limit = new CancellationTokenSource(PrepareTimeout);
            using var bus = new Bus();
            await bus.ConnectAsync(limit.Token);
            foreach (string name in new[] { RemoteDesktop, ScreenCast }) await bus.ReadVersionAsync(name, limit.Token);
            return null;
        }
        catch (Exception ex)
        {
            return $"the desktop offers no screen sharing with control ({ex.GetType().Name})";
        }
    }

    public async Task<bool> EndsWhileLockedAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(CallTimeout);
            using var bus = new Bus();
            await bus.ConnectAsync(limit.Token);
            return await bus.IsGnomeLockedAsync(limit.Token);
        }
        catch (Exception)
        {
            return false; // another desktop, or no answer
        }
    }

    public async Task<SharingAnswer> OpenAsync(string? token, CancellationToken cancel)
    {
        var bus = new Bus();
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                limit.CancelAfter(PrepareTimeout);
                await PrepareAsync(bus, token, limit.Token);
            }

            var (code, answer) = await bus.RequestAsync(RemoteDesktop, "Start", "osa{sv}",
                (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(bus.SessionPath);
                    w.WriteString(""); // no window to attach the dialog to
                }, [], cancel);
            if (code != Granted)
            {
                await bus.DisposeAsync();
                return new SharingAnswer(null, Refused: code == RefusedByUser);
            }

            string? newToken = answer.TryGetValue("restore_token", out var t) ? t.GetString() : null;
            uint devices = answer.TryGetValue("devices", out var d) ? d.GetUInt32() : 0;
            bool control = (devices & (Keyboard | Pointer)) == (Keyboard | Pointer);
            try
            {
                var (node, size) = ReadStream(answer["streams"]);
                int descriptor = await bus.OpenPipeWireAsync(cancel);
                var pictures = new PipeWireStream(descriptor, node);
                return new SharingAnswer(
                    new SharedDesktop(bus, pictures, node, size, control, wheelStep, positionsArePixels), newToken, ControlAllowed: control);
            }
            catch (Exception ex)
            {
                // The person has allowed it, and must not be asked again because of this.
                await bus.DisposeAsync();
                return new SharingAnswer(null, newToken, ControlAllowed: control, Problem: ex.GetType().Name);
            }
        }
        catch
        {
            // Closes the dialog as well, if it is open.
            await bus.DisposeAsync();
            throw;
        }
    }

    private static async Task PrepareAsync(Bus bus, string? token, CancellationToken cancel)
    {
        await bus.ConnectAsync(cancel);
        await bus.RegisterAsync(cancel);
        await bus.CreateSessionAsync(cancel);

        var devices = new Dictionary<string, VariantValue> { ["types"] = Keyboard | Pointer, ["persist_mode"] = UntilRevoked };
        if (token != null) devices["restore_token"] = token;
        await SelectAsync(bus, RemoteDesktop, "SelectDevices", devices, cancel);
        await SelectAsync(bus, ScreenCast, "SelectSources",
            new() { ["types"] = Monitor, ["multiple"] = false, ["cursor_mode"] = EmbeddedCursor }, cancel);
    }

    private static async Task SelectAsync(
        Bus bus, string name, string member, Dictionary<string, VariantValue> options, CancellationToken cancel)
    {
        var (code, _) = await bus.RequestAsync(name, member, "oa{sv}",
            (ref MessageWriter w) => w.WriteObjectPath(bus.SessionPath), options, cancel);
        if (code != Granted) throw new InvalidOperationException($"{member} answered {code}");
    }

    /// <summary>The first stream. More of them were not asked for.</summary>
    private static (uint Node, PictureSize? Size) ReadStream(VariantValue streams)
    {
        if (streams.Count == 0) throw new InvalidOperationException("The desktop shares no monitor.");
        var stream = streams.GetItem(0);
        var properties = stream.GetItem(1);
        PictureSize? size = null;
        for (int i = 0; i < properties.Count; i++)
        {
            var (key, value) = properties.GetDictionaryEntry(i);
            if (key.GetString() == "size") size = new PictureSize(value.GetItem(0).GetInt32(), value.GetItem(1).GetInt32());
        }
        return (stream.GetItem(0).GetUInt32(), size is { Width: > 0, Height: > 0 } ? size : null);
    }

    private delegate void WriteArguments(ref MessageWriter writer);

    /// <summary>
    /// A connection to the session bus for one portal session: the portal ends the session and closes
    /// its dialog when the connection ends.
    /// </summary>
    private sealed class Bus : IDisposable, IAsyncDisposable
    {
        private readonly Connection _bus =
            new(Address.Session ?? throw new InvalidOperationException("There is no session bus."));
        private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;
        private volatile bool _ended;

        public string SessionPath { get; private set; } = "";

        /// <summary>The portal closed the session.</summary>
        public bool Ended => _ended;

        /// <summary>The bus or the portal is gone, so nothing answers any more.</summary>
        public bool Lost => _lost.Task.IsCompleted;

        public async Task ConnectAsync(CancellationToken cancel)
        {
            await _bus.ConnectAsync().AsTask().WaitAsync(cancel);
            _ = _bus.DisconnectedAsync().ContinueWith(_ => _lost.TrySetResult(), TaskScheduler.Default);
        }

        public Task ReadVersionAsync(string name, CancellationToken cancel) => _bus.CallMethodAsync(
            Call("org.freedesktop.DBus.Properties", "Get", "ss", (ref MessageWriter w) =>
            {
                w.WriteString(name);
                w.WriteString("version");
            })).WaitAsync(cancel);

        /// <summary>Also true while GNOME's lock screen shows before it asks for the password.</summary>
        public Task<bool> IsGnomeLockedAsync(CancellationToken cancel)
        {
            const string name = "org.gnome.ScreenSaver";
            var writer = _bus.GetMessageWriter();
            writer.WriteMethodCallHeader(name, "/org/gnome/ScreenSaver", name, "GetActive");
            return _bus.CallMethodAsync(
                writer.CreateMessage(), static (Message message, object? _) => message.GetBodyReader().ReadBool(), null)
                .WaitAsync(cancel);
        }

        /// <summary>Has to be the first call to the portal on a connection. Older portals do not have it.</summary>
        public async Task RegisterAsync(CancellationToken cancel)
        {
            try
            {
                await _bus.CallMethodAsync(Call("org.freedesktop.host.portal.Registry", "Register", "sa{sv}",
                    (ref MessageWriter w) =>
                    {
                        w.WriteString(AppId);
                        w.WriteDictionary(new Dictionary<string, VariantValue>());
                    })).WaitAsync(cancel);
            }
            catch (DBusException)
            {
            }
        }

        public async Task CreateSessionAsync(CancellationToken cancel)
        {
            // Otherwise a portal that crashes would leave the question unanswered for ever.
            await _bus.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Path = "/org/freedesktop/DBus",
                    Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Service,
                },
                static (Message _, object? _) => true,
                (Exception? _, bool _, object? _, object? _) => _lost.TrySetResult(),
                null, null, false, ObserverFlags.None).AsTask().WaitAsync(cancel);

            var (code, answer) = await RequestAsync(RemoteDesktop, "CreateSession", "a{sv}", null,
                new() { ["session_handle_token"] = NewToken() }, cancel);
            if (code != Granted) throw new InvalidOperationException($"CreateSession answered {code}");
            SessionPath = answer["session_handle"].GetString();
            await _bus.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Sender = Service, Path = SessionPath, Interface = Session, Member = "Closed" },
                static (Message _, object? _) => true,
                (Exception? ex, bool _, object? _, object? _) => _ended |= ex == null,
                null, null, false, ObserverFlags.None).AsTask().WaitAsync(cancel);
        }

        /// <summary>The answer arrives as a signal on an object whose path is known beforehand.</summary>
        public async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
            string name, string member, string signature, WriteArguments? before,
            Dictionary<string, VariantValue> options, CancellationToken cancel)
        {
            string token = NewToken();
            string sender = _bus.UniqueName![1..].Replace('.', '_');
            string path = $"{Root}/request/{sender}/{token}";
            var answered = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var match = await _bus.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Sender = Service, Path = path, Interface = Request, Member = "Response" },
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
                },
                (Exception? ex, (uint, Dictionary<string, VariantValue>) answer, object? _, object? _) =>
                {
                    if (ex != null) answered.TrySetException(ex);
                    else answered.TrySetResult(answer);
                },
                null, null, false, ObserverFlags.None).AsTask().WaitAsync(cancel);

            options["handle_token"] = token;
            await _bus.CallMethodAsync(Call(name, member, signature, (ref MessageWriter w) =>
            {
                before?.Invoke(ref w);
                w.WriteDictionary(options);
            })).WaitAsync(CallTimeout, cancel);

            try
            {
                await Task.WhenAny(answered.Task, _lost.Task).WaitAsync(cancel);
            }
            catch (OperationCanceledException) when (answered.Task.IsCompleted)
            {
                // The answer was faster, and may carry a permission.
            }
            return answered.Task.IsCompleted
                ? await answered.Task
                : throw new InvalidOperationException("The portal is gone.");
        }

        public async Task<int> OpenPipeWireAsync(CancellationToken cancel)
        {
            using var handle = await _bus.CallMethodAsync(
                Call(ScreenCast, "OpenPipeWireRemote", "oa{sv}", (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(SessionPath);
                    w.WriteDictionary(new Dictionary<string, VariantValue>());
                }),
                static (Message message, object? _) => message.GetBodyReader().ReadHandle<SafeFileHandle>()
                    ?? throw new InvalidOperationException("The portal gives no connection to PipeWire."),
                null).WaitAsync(CallTimeout, cancel);
            int descriptor = (int)handle.DangerousGetHandle();
            handle.SetHandleAsInvalid(); // the stream closes it
            return descriptor;
        }

        /// <summary>Passes on an event. All of them start with the session and an empty set of options.</summary>
        public void Notify(string member, string signature, WriteArguments write) => _bus.CallMethodAsync(
            Call(RemoteDesktop, member, signature, (ref MessageWriter w) =>
            {
                w.WriteObjectPath(SessionPath);
                w.WriteDictionary(new Dictionary<string, VariantValue>());
                write(ref w);
            })).WaitAsync(CallTimeout).GetAwaiter().GetResult();

        private MessageBuffer Call(
            string name, string member, string? signature, WriteArguments? write, string path = Root)
        {
            var writer = _bus.GetMessageWriter();
            writer.WriteMethodCallHeader(Service, path, name, member, signature);
            write?.Invoke(ref writer);
            return writer.CreateMessage();
        }

        private string NewToken() => $"{AppId}{Environment.ProcessId}_{++_requests}";

        public void Dispose() => _bus.Dispose();

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (SessionPath != "" && !Ended && !Lost)
                    await _bus.CallMethodAsync(Call(Session, "Close", null, null, SessionPath)).WaitAsync(CallTimeout);
            }
            catch (Exception)
            {
                // Ending the connection does the same.
            }
            finally
            {
                _bus.Dispose();
            }
        }
    }

    private sealed class SharedDesktop : ISharedDesktop
    {
        private readonly Bus _bus;
        private readonly PipeWireStream _pictures;
        private readonly uint _node;
        private readonly PictureSize? _size;
        private readonly int _wheelStep;
        private readonly PixelPointer? _pixelPointer;
        private volatile bool _stuck;

        public SharedDesktop(
            Bus bus, PipeWireStream pictures, uint node, PictureSize? size, bool controlAllowed, int wheelStep,
            bool positionsArePixels)
        {
            (_bus, _pictures, _node) = (bus, pictures, node);
            (_size, _wheelStep, ControlAllowed) = (size, wheelStep, controlAllowed);
            if (positionsArePixels) _pixelPointer = new PixelPointer(MoveTo, MoveBy);
        }

        public bool ControlAllowed { get; }
        public bool Ended => _bus.Ended;
        public bool Failed => _stuck || _bus.Lost || _pictures.Failed;
        public PictureSize? Size => _pixelPointer == null ? _size : null;
        public IPictureStream Pictures => _pictures;

        public void Key(ushort code, bool pressed) => Send("NotifyKeyboardKeycode", "oa{sv}iu", (ref MessageWriter w) =>
        {
            w.WriteInt32(code);
            w.WriteUInt32(pressed ? 1u : 0);
        });

        public void Button(ushort code, bool pressed)
        {
            // A press that is refused is not held, and a release counts in any case.
            if (!pressed) _pixelPointer?.Button(code, pressed: false);
            Send("NotifyPointerButton", "oa{sv}iu", (ref MessageWriter w) =>
            {
                w.WriteInt32(code);
                w.WriteUInt32(pressed ? 1u : 0);
            });
            if (pressed) _pixelPointer?.Button(code, pressed: true);
        }

        public void Wheel(int clicks) => Send("NotifyPointerAxisDiscrete", "oa{sv}ui", (ref MessageWriter w) =>
        {
            w.WriteUInt32(0); // vertical
            w.WriteInt32(-clicks * _wheelStep); // down is positive
        });

        public void Move(double x, double y)
        {
            if (_pixelPointer != null && _pictures.Size is { } picture) _pixelPointer.Move(x, y, picture, _size);
            else MoveTo(x, y);
        }

        private void MoveBy(double x, double y) => Send("NotifyPointerMotion", "oa{sv}dd", (ref MessageWriter w) =>
        {
            w.WriteDouble(x);
            w.WriteDouble(y);
        });

        private void MoveTo(double x, double y) => Send("NotifyPointerMotionAbsolute", "oa{sv}udd", (ref MessageWriter w) =>
        {
            w.WriteUInt32(_node);
            w.WriteDouble(x);
            w.WriteDouble(y);
        });

        private void Send(string member, string signature, WriteArguments write)
        {
            try
            {
                _bus.Notify(member, signature, write);
            }
            catch (Exception ex)
            {
                // Whether the event got through is not known. It may have been a release, so the
                // session has to end. A refusal, however, is an answer.
                if (ex is not DBusException) _stuck = true;
                throw new DisplayUnavailableException(
                    UnavailableReason.Error, "The device's desktop did not take the mouse or keyboard input.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            _pictures.Dispose();
            await _bus.DisposeAsync();
        }
    }
}
