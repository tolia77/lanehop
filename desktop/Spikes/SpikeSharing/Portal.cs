using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

/// <summary>What the person at the device allowed.</summary>
internal sealed record Allowed(uint Node, int Width, int Height, uint Devices, string? Token);

/// <summary>One combined RemoteDesktop and ScreenCast portal session.</summary>
internal sealed class Portal : IDisposable
{
    private const string Service = "org.freedesktop.portal.Desktop", Root = "/org/freedesktop/portal/desktop";
    private const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop", ScreenCast = "org.freedesktop.portal.ScreenCast";
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(5);

    private readonly Connection _bus = new(Address.Session ?? throw new InvalidOperationException("No session bus."));
    private int _requests;
    private string _session = "";

    public bool Closed { get; private set; }

    public async Task<string> ConnectAsync()
    {
        await _bus.ConnectAsync();
        try
        {
            await _bus.CallMethodAsync(Call("org.freedesktop.host.portal.Registry", "Register", "sa{sv}",
                (ref MessageWriter w) => { w.WriteString("lanehop"); w.WriteDictionary(new Dictionary<string, VariantValue>()); })).WaitAsync(Quick);
            return "registered as lanehop";
        }
        catch (DBusException ex)
        {
            return $"not registered: {ex.ErrorName}: {ex.ErrorMessage}";
        }
    }

    public Task<uint> VersionAsync(string name, string property = "version") => _bus.CallMethodAsync(
        Call("org.freedesktop.DBus.Properties", "Get", "ss",
            (ref MessageWriter w) => { w.WriteString($"org.freedesktop.portal.{name}"); w.WriteString(property); }),
        static (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32(), null).WaitAsync(Quick);

    /// <summary>Creates the session and says what is wanted. Opens no dialog.</summary>
    public async Task PrepareAsync(string? token)
    {
        var (code, created) = await RequestAsync(RemoteDesktop, "CreateSession", "a{sv}", null,
            new() { ["session_handle_token"] = $"lanehop{Environment.ProcessId}" }, Quick);
        if (code != 0) throw new InvalidOperationException($"CreateSession answered {code}.");
        _session = created["session_handle"].GetString();
        await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Path = _session, Interface = "org.freedesktop.portal.Session", Member = "Closed" },
            static (Message _, object? _) => true, (Exception? _, bool _, object? _, object? _) => Closed = true, null, null, false, ObserverFlags.None);

        var devices = new Dictionary<string, VariantValue> { ["types"] = 1u | 2u, ["persist_mode"] = 2u };
        if (token != null) devices["restore_token"] = token;
        (code, _) = await RequestAsync(RemoteDesktop, "SelectDevices", "oa{sv}", Session, devices, Quick);
        if (code != 0) throw new InvalidOperationException($"SelectDevices answered {code}.");
        (code, _) = await RequestAsync(ScreenCast, "SelectSources", "oa{sv}", Session,
            new() { ["types"] = 1u, ["multiple"] = false, ["cursor_mode"] = 2u }, Quick);
        if (code != 0) throw new InvalidOperationException($"SelectSources answered {code}.");
    }

    /// <summary>Opens the dialog unless the stored permission is enough. Null when it is refused.</summary>
    public async Task<Allowed?> StartAsync()
    {
        var (code, answer) = await RequestAsync(RemoteDesktop, "Start", "osa{sv}",
            (ref MessageWriter w) => { w.WriteObjectPath(_session); w.WriteString(""); }, [], TimeSpan.FromMinutes(3));
        if (code != 0) return null;
        var stream = answer["streams"].GetItem(0);
        int width = 0, height = 0;
        var properties = stream.GetItem(1);
        for (int i = 0; i < properties.Count; i++)
        {
            var (key, value) = properties.GetDictionaryEntry(i);
            if (key.GetString() == "size") (width, height) = (value.GetItem(0).GetInt32(), value.GetItem(1).GetInt32());
        }
        return new Allowed(stream.GetItem(0).GetUInt32(), width, height,
            answer.TryGetValue("devices", out var devices) ? devices.GetUInt32() : 0,
            answer.TryGetValue("restore_token", out var token) ? token.GetString() : null);
    }

    public async Task<int> OpenPipeWireAsync()
    {
        using var handle = await _bus.CallMethodAsync(
            Call(ScreenCast, "OpenPipeWireRemote", "oa{sv}", (ref MessageWriter w) => { Session(ref w); w.WriteDictionary(new Dictionary<string, VariantValue>()); }),
            static (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>()!, null).WaitAsync(Quick);
        int fd = (int)handle.DangerousGetHandle();
        handle.SetHandleAsInvalid(); // PipeWire closes it
        return fd;
    }

    public Task MoveAsync(uint node, double x, double y) => _bus.CallMethodAsync(
        Call(RemoteDesktop, "NotifyPointerMotionAbsolute", "oa{sv}udd", (ref MessageWriter w) =>
        {
            Session(ref w);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            w.WriteUInt32(node);
            w.WriteDouble(x);
            w.WriteDouble(y);
        })).WaitAsync(Quick);

    public Task NudgeAsync(double x) => _bus.CallMethodAsync(
        Call(RemoteDesktop, "NotifyPointerMotion", "oa{sv}dd", (ref MessageWriter w) =>
        {
            Session(ref w);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            w.WriteDouble(x);
            w.WriteDouble(0);
        })).WaitAsync(Quick);

    public Task KeyAsync(int code, bool down) => _bus.CallMethodAsync(
        Call(RemoteDesktop, "NotifyKeyboardKeycode", "oa{sv}iu", (ref MessageWriter w) =>
        {
            Session(ref w);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            w.WriteInt32(code);
            w.WriteUInt32(down ? 1u : 0u);
        })).WaitAsync(Quick);

    public async Task CloseAsync()
    {
        if (_session == "" || Closed) return;
        await _bus.CallMethodAsync(Call("org.freedesktop.portal.Session", "Close", null, null, _session)).WaitAsync(Quick);
    }

    public void Dispose() => _bus.Dispose();

    private delegate void Write(ref MessageWriter writer);

    private void Session(ref MessageWriter writer) => writer.WriteObjectPath(_session);

    private MessageBuffer Call(string name, string member, string? signature, Write? write, string path = Root)
    {
        var writer = _bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, path, name, member, signature);
        write?.Invoke(ref writer);
        return writer.CreateMessage();
    }

    /// <summary>The answer arrives as a signal on an object whose path is known beforehand.</summary>
    private async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
        string name, string member, string signature, Write? before, Dictionary<string, VariantValue> options, TimeSpan timeout)
    {
        string token = $"lanehop{Environment.ProcessId}_{++_requests}";
        string sender = _bus.UniqueName![1..].Replace('.', '_');
        var answered = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var match = await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Path = $"{Root}/request/{sender}/{token}", Interface = "org.freedesktop.portal.Request", Member = "Response" },
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
            },
            (Exception? ex, (uint, Dictionary<string, VariantValue>) answer, object? _, object? _) =>
            {
                if (ex != null) answered.TrySetException(ex);
                else answered.TrySetResult(answer);
            }, null, null, false, ObserverFlags.None);
        options["handle_token"] = token;
        await _bus.CallMethodAsync(Call(name, member, signature,
            (ref MessageWriter w) => { before?.Invoke(ref w); w.WriteDictionary(options); })).WaitAsync(Quick);
        return await answered.Task.WaitAsync(timeout);
    }
}
