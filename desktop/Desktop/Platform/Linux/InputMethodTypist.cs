using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Display;
using Tmds.DBus.Protocol;

namespace Desktop.Platform.Linux;

/// <summary>
/// Types through IBus, the input method service that GNOME always runs. For the length of one text
/// the app is the active input method, which may hand any characters to the text field in focus,
/// whatever the keyboard layout is. Afterwards the user's own input method is active again.
/// </summary>
/// <param name="findAddress">Where the service listens, or null when it does not run.</param>
internal sealed class InputMethodTypist(Func<string?> findAddress)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a text field may take to accept the input method.</summary>
    private static readonly TimeSpan FocusTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// After which a key press helps along. GNOME does not tell a service that has just started, or
    /// restarted, about the field that is in focus already; with any key the service finds out itself.
    /// </summary>
    private static readonly TimeSpan TapDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Between two pieces. Desktop and application handle them only later: a second text at once
    /// could replace the first, and Enter or Tab can move the focus.
    /// </summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(50);

    /// <summary>In UTF-8. A Wayland message holds 4096 bytes, and a longer one ends the application.</summary>
    private const int MaxPieceBytes = 2000;

    /// <summary>The kernel's numbers of the keys.</summary>
    private const uint EnterKey = 28, TabKey = 15;

    private readonly object _oneTextAtATime = new();

    /// <summary>The address of the service that belongs to this session, or null.</summary>
    public static string? FindAddress() => FindAddress(Environment.GetEnvironmentVariable, path =>
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    /// <summary>The service writes its address to a file, with a name for each desktop of each machine.</summary>
    /// <param name="readFile">Null when the file cannot be read.</param>
    public static string? FindAddress(Func<string, string?> getVariable, Func<string, string?> readFile)
    {
        if (getVariable("IBUS_ADDRESS") is { Length: > 0 } address) return address;
        if (getVariable("WAYLAND_DISPLAY") is not { Length: > 0 } display) display = "wayland-0";
        string? machine = readFile("/var/lib/dbus/machine-id") ?? readFile("/etc/machine-id");
        string? settings = getVariable("XDG_CONFIG_HOME") is { Length: > 0 } path ? path
            : getVariable("HOME") is { Length: > 0 } home ? home + "/.config" : null;
        if (machine == null || settings == null) return null;
        const string Key = "IBUS_ADDRESS=";
        return readFile($"{settings}/ibus/bus/{machine.Trim()}-unix-{display}")?.Split('\n')
            .FirstOrDefault(line => line.StartsWith(Key, StringComparison.Ordinal))?[Key.Length..].Trim();
    }

    /// <summary>Returns once everything was handed to the text field in focus.</summary>
    /// <param name="requireAvailable">Asked before every piece; throws when typing has to stop.</param>
    /// <param name="tapShift">
    /// Presses Shift once on the keyboard that the viewer's keys go through. Called at most once, and
    /// only when the service names no text field.
    /// </param>
    /// <exception cref="DisplayUnavailableException">The text was not typed, or not all of it.</exception>
    public void Type(string text, Action requireAvailable, Action tapShift)
    {
        var pieces = Split(text);
        if (pieces.Count == 0) return;
        lock (_oneTextAtATime)
            Task.Run(() => TypeAsync(pieces, requireAvailable, tapShift)).GetAwaiter().GetResult();
    }

    private async Task TypeAsync(List<string> pieces, Action requireAvailable, Action tapShift)
    {
        string address = findAddress() ?? throw NotSupported();
        try
        {
            using var service = new Service(address);
            await service.ConnectAsync();
            string? usersEngine = await service.ReadActiveEngineAsync();
            var typing = new TypingEngine(address);
            try
            {
                await typing.ActivateAsync();
                for (int i = 0; i < pieces.Count; i++)
                {
                    if (i > 0) await Task.Delay(SettleTime);
                    requireAvailable();
                    // Later the field is known, and one that is gone then has really lost the focus.
                    await typing.WaitForTextFieldAsync(i == 0 ? tapShift : null);
                    if (pieces[i] == "\n") typing.PressKey(Keysyms.Enter, EnterKey);
                    else if (pieces[i] == "\t") typing.PressKey(Keysyms.Tab, TabKey);
                    else typing.Commit(pieces[i]);
                }
                await typing.FlushAsync();
            }
            finally
            {
                await RestoreAsync(service, typing, usersEngine);
            }
        }
        catch (Exception ex) when (ex is not DisplayUnavailableException)
        {
            throw new DisplayUnavailableException(
                UnavailableReason.Error, "The device's input method service does not answer, so the text was not typed completely.");
        }
    }

    /// <summary>
    /// The service leaves the user without any input method when an application that offers one hangs
    /// up. So that has to be over before the user's own one is activated.
    /// </summary>
    private static async Task RestoreAsync(Service service, TypingEngine typing, string? usersEngine)
    {
        try
        {
            // The user may have chosen another one in the meantime.
            if (await service.ReadActiveEngineAsync() is { } active and not TypingEngine.Id) usersEngine = active;
        }
        catch (Exception)
        {
            // The one from before is the best guess.
        }
        string? name = typing.Name;
        typing.Dispose();
        try
        {
            var waited = Stopwatch.StartNew();
            while (name != null && waited.Elapsed < CallTimeout && await service.IsConnectedAsync(name))
                await Task.Delay(5);
            if (usersEngine != null) await service.ActivateEngineAsync(usersEngine);
        }
        catch (Exception)
        {
            // What happened to the text is what counts for the sender.
        }
    }

    private static DisplayUnavailableException NotSupported() => new(
        UnavailableReason.UnsupportedSession, "Typing text is not supported in this device's desktop session.");

    /// <summary>
    /// Texts that fit into one message, with every Enter and Tab on its own. Other control characters
    /// are left out, and so are halves of characters. "\r\n" is one line end.
    /// </summary>
    internal static List<string> Split(string text)
    {
        var pieces = new List<string>();
        var piece = new StringBuilder();
        int bytes = 0;
        void End()
        {
            if (piece.Length > 0) pieces.Add(piece.ToString());
            piece.Clear();
            bytes = 0;
        }
        void Add(string part)
        {
            int size = Encoding.UTF8.GetByteCount(part);
            if (bytes + size > MaxPieceBytes) End();
            piece.Append(part);
            bytes += size;
        }

        var kept = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogatePair(text, i)) kept.Append(text, i++, 2);
            else if (text[i] is '\n' or '\t' || !(char.IsControl(text[i]) || char.IsSurrogate(text[i]))) kept.Append(text[i]);
        }
        var characters = StringInfo.GetTextElementEnumerator(kept.ToString());
        while (characters.MoveNext())
        {
            string character = characters.GetTextElement();
            if (character is "\n" or "\t")
            {
                End();
                pieces.Add(character);
                continue;
            }
            if (Encoding.UTF8.GetByteCount(character) <= MaxPieceBytes) Add(character);
            else // endless accents on one letter
                foreach (var part in character.EnumerateRunes()) Add(part.ToString());
        }
        End();
        return pieces;
    }

    private delegate void WriteArguments(ref MessageWriter writer);

    /// <summary>A connection to the service.</summary>
    private class Service(string address) : IDisposable
    {
        private const string Root = "/org/freedesktop/IBus", ServiceInterface = "org.freedesktop.IBus";

        protected Connection Bus { get; } = new(address);

        /// <summary>What the service calls this connection, or null before it is one.</summary>
        public string? Name => Bus.UniqueName;

        public Task ConnectAsync() => Bus.ConnectAsync().AsTask().WaitAsync(CallTimeout);

        /// <summary>The input method that is active now, or null without one.</summary>
        public async Task<string?> ReadActiveEngineAsync()
        {
            try
            {
                return await Bus.CallMethodAsync(
                    Call(Root, "org.freedesktop.DBus.Properties", "Get", "ss", (ref MessageWriter w) =>
                    {
                        w.WriteString(ServiceInterface);
                        w.WriteString("GlobalEngine");
                    }),
                    static (Message message, object? _) =>
                    {
                        // Field by field, because the library reads no structure as long as this one.
                        var reader = message.GetBodyReader();
                        reader.ReadSignature(); // a variant in a variant
                        reader.ReadSignature();
                        reader.AlignStruct();
                        reader.ReadString();
                        reader.ReadDictionaryOfStringToVariantValue();
                        return reader.ReadString();
                    }, null).WaitAsync(CallTimeout);
            }
            catch (DBusException)
            {
                return null;
            }
        }

        public Task ActivateEngineAsync(string engine) =>
            CallAsync("SetGlobalEngine", "s", (ref MessageWriter w) => w.WriteString(engine));

        public Task<bool> IsConnectedAsync(string name) => Bus.CallMethodAsync(
            Call("/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s", (ref MessageWriter w) => w.WriteString(name)),
            static (Message message, object? _) => message.GetBodyReader().ReadBool(), null).WaitAsync(CallTimeout);

        protected Task CallAsync(string member, string signature, WriteArguments write) =>
            Bus.CallMethodAsync(Call(Root, ServiceInterface, member, signature, write)).WaitAsync(CallTimeout);

        private MessageBuffer Call(string path, string name, string member, string signature, WriteArguments write)
        {
            var writer = Bus.GetMessageWriter();
            writer.WriteMethodCallHeader(
                path == Root ? "org.freedesktop.IBus" : "org.freedesktop.DBus", path, name, member, signature);
            write(ref writer);
            return writer.CreateMessage();
        }

        public void Dispose() => Bus.Dispose();
    }

    /// <summary>The input method that the app offers to the service, on a connection of its own.</summary>
    private sealed class TypingEngine(string address) : Service(address), IMethodHandler
    {
        public const string Id = "lanehop";

        private const string EnginePath = "/org/freedesktop/IBus/Engine/Lanehop";
        private const uint Released = 1u << 30;

        /// <summary>The service's stand-in while no text field is in focus.</summary>
        private const string NoField = "fake";

        private readonly object _sync = new();
        private TaskCompletionSource _focused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _learnsField;

        public async Task ActivateAsync()
        {
            await ConnectAsync();
            Bus.AddMethodHandler(new Factory());
            Bus.AddMethodHandler(this);
            await CallAsync("RegisterComponent", "v", WriteComponent);
            await ActivateEngineAsync(Id);
        }

        /// <param name="tapShift">Called when the field takes long. Null once a part of the text was typed.</param>
        /// <exception cref="DisplayUnavailableException">There is none in focus.</exception>
        public async Task WaitForTextFieldAsync(Action? tapShift)
        {
            Task focused;
            lock (_sync) focused = _focused.Task;
            var waited = Stopwatch.StartNew();
            try
            {
                if (tapShift != null && await Task.WhenAny(focused, Task.Delay(TapDelay)) != focused && _learnsField)
                    try
                    {
                        tapShift();
                    }
                    catch (Exception)
                    {
                        // Then the field stays unknown, unless it gets the focus by itself.
                    }
                var left = FocusTimeout - waited.Elapsed;
                await focused.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }
            catch (TimeoutException)
            {
                // Before 1.5.27 the service does not tell whether there is a text field.
                throw _learnsField
                    ? new DisplayUnavailableException(
                        UnavailableReason.Error,
                        tapShift != null
                            ? "Text cannot be typed because no text field is in focus on the device."
                            : "The text was not typed completely, because no text field is in focus on the device any more.")
                    : NotSupported();
            }
        }

        public void Commit(string text) => Emit("CommitText", "v", (ref MessageWriter w) => WriteText(ref w, text));

        public void PressKey(uint keysym, uint key)
        {
            foreach (uint state in new uint[] { 0, Released })
                Emit("ForwardKeyEvent", "uuu", (ref MessageWriter w) =>
                {
                    w.WriteUInt32(keysym);
                    w.WriteUInt32(key);
                    w.WriteUInt32(state);
                });
        }

        /// <summary>Returns once the service has received everything, or throws when it is gone.</summary>
        public Task FlushAsync() => ReadActiveEngineAsync();

        string IMethodHandler.Path => EnginePath;

        bool IMethodHandler.RunMethodHandlerSynchronously(Message message) => true;

        ValueTask IMethodHandler.HandleMethodAsync(MethodContext context)
        {
            var arguments = context.Request.GetBodyReader();
            MessageWriter answer;
            switch (context.Request.MemberAsString)
            {
                case "ProcessKeyEvent": // somebody types on the device: the application gets the key
                    answer = context.CreateReplyWriter("b");
                    answer.WriteBool(false);
                    break;
                case "Get":
                    arguments.ReadString();
                    bool isFieldQuestion = arguments.ReadString() == "FocusId";
                    _learnsField |= isFieldQuestion;
                    answer = context.CreateReplyWriter("v");
                    answer.WriteSignature("b");
                    answer.WriteBool(isFieldQuestion);
                    break;
                case "GetAll":
                    answer = context.CreateReplyWriter("a{sv}");
                    answer.WriteDictionary(new Dictionary<string, VariantValue>());
                    break;
                case "FocusInId":
                    arguments.ReadString();
                    SetFocus(arguments.ReadString() != NoField);
                    goto default;
                case "FocusOut" or "FocusOutId" or "Disable":
                    SetFocus(false);
                    goto default;
                default:
                    answer = context.CreateReplyWriter(null);
                    break;
            }
            context.Reply(answer.CreateMessage());
            return default;
        }

        private void SetFocus(bool focused)
        {
            lock (_sync)
            {
                if (focused) _focused.TrySetResult();
                else if (_focused.Task.IsCompleted) _focused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private void Emit(string member, string signature, WriteArguments write)
        {
            var writer = Bus.GetMessageWriter();
            writer.WriteSignalHeader(null, EnginePath, "org.freedesktop.IBus.Engine", member, signature);
            write(ref writer);
            if (!Bus.TrySendMessage(writer.CreateMessage())) throw new IOException("The input method service is gone.");
        }

        // The service's own objects: a structure with its name, attachments, and its fields.

        private static void WriteText(ref MessageWriter w, string text)
        {
            StartObject(ref w, "(sa{sv}sv)", "IBusText");
            w.WriteString(text);
            StartObject(ref w, "(sa{sv}av)", "IBusAttrList");
            WriteNothing(ref w);
        }

        private static void WriteComponent(ref MessageWriter w)
        {
            StartObject(ref w, "(sa{sv}ssssssssavav)", "IBusComponent");
            // Name, description, version, license, author, homepage, program, translations.
            WriteStrings(ref w, "org.freedesktop.IBus.Lanehop", "Lanehop", "", "", "", "", "", "");
            WriteNothing(ref w); // files to watch
            var engines = w.WriteArrayStart(DBusType.Variant);
            StartObject(ref w, "(sa{sv}ssssssssussssssss)", "IBusEngineDesc");
            // Id, name, description, language, license, author, icon, keyboard layout.
            WriteStrings(ref w, Id, "Lanehop", "", "", "", "", "", "default");
            w.WriteUInt32(0); // rank
            // Hotkeys, symbol, setup, layout variant and option, version, translations, icon property.
            WriteStrings(ref w, "", "", "", "", "", "", "", "");
            w.WriteArrayEnd(engines);
        }

        private static void StartObject(ref MessageWriter w, string signature, string name)
        {
            w.WriteSignature(signature);
            w.WriteStructureStart();
            w.WriteString(name);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
        }

        private static void WriteStrings(ref MessageWriter w, params ReadOnlySpan<string> values)
        {
            foreach (string value in values) w.WriteString(value);
        }

        private static void WriteNothing(ref MessageWriter w) => w.WriteArrayEnd(w.WriteArrayStart(DBusType.Variant));

        /// <summary>The service asks here for the input method.</summary>
        private sealed class Factory : IMethodHandler
        {
            public string Path => "/org/freedesktop/IBus/Factory";

            public bool RunMethodHandlerSynchronously(Message message) => true;

            public ValueTask HandleMethodAsync(MethodContext context)
            {
                if (context.Request.MemberAsString != "CreateEngine") return default;
                var answer = context.CreateReplyWriter("o");
                answer.WriteObjectPath(EnginePath);
                context.Reply(answer.CreateMessage());
                return default;
            }
        }
    }
}
