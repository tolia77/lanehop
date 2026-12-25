using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Native;
using Desktop.Platform.Linux;
using Desktop.Services.Display;

namespace Desktop.Services.Clipboard.Platforms;

/// <summary>
/// The clipboard of a Wayland session, never the middle-click selection, through the interface that
/// desktops have for clipboard managers. Unlike an application's own clipboard it needs no window
/// and no focus. A desktop without the interface is reported as an unsupported session.
///
/// Wayland stores no clipboard contents: the program that copied last offers its text in several
/// types, and hands it over through a pipe to whoever asks. After a write this class is that program
/// until somebody else copies.
///
/// Everything runs on one thread, and no pipe may hold it up. Other threads only queue requests and
/// wake it.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class WaylandClipboard : SystemClipboardBase
{
    // Longer texts are refused later anyway. Twice the limit, because the limit counts bytes after
    // line endings were shortened.
    private const int MaxReadBytes = 4_000_000;
    // How long the desktop may take for an answer.
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);
    // How long the other program may take for its next step.
    private const long ReadStepTimeoutMs = 5_000;
    private const long SendStepTimeoutMs = 60_000;
    private const int TimeoutCheckMs = 500;

    /// <summary>Best first. All of them are UTF-8.</summary>
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];

    private readonly string? _socketPath;
    private Watch? _watch;

    /// <param name="socketPath">The desktop's socket, or null when the session names none.</param>
    public WaylandClipboard(LogService log, string? socketPath) : base(log)
    {
        _socketPath = socketPath;
    }

    protected override void OpenWatch()
    {
        if (_socketPath is null)
            throw new DisplayUnavailableException(UnavailableReason.NoDisplay, "The session names no desktop socket.");
        try
        {
            _watch = new Watch(this, _socketPath);
        }
        catch (DesktopUnreachableException ex)
        {
            throw new DisplayUnavailableException(UnavailableReason.NoDisplay, ex.Message);
        }
        Log.Info("clipboard: WaylandClipboard started");
    }

    protected override void CloseWatch()
    {
        _watch?.Close();
        _watch = null;
    }

    protected override void WakeThread() => _watch?.Wake();

    protected override void ReadText(TaskCompletionSource<string?> result) => _watch!.ReadText(result);

    protected override void WriteText(string text) => _watch!.WriteText(text);

    /// <summary>
    /// One connection with its thread, which releases everything when it ends. So a new watch is
    /// safe even while the thread of the one before is still held up.
    /// </summary>
    private sealed class Watch
    {
        // The newer name first. The messages are the same.
        private static readonly string[] ManagerInterfaces =
            ["ext_data_control_manager_v1", "zwlr_data_control_manager_v1"];
        private const uint ManagerVersion = 1;
        private const int ManagerNewSource = 0, ManagerDevice = 1;
        private const int DeviceSetSelection = 0;
        private const int DeviceNewOffer = 0, DeviceSelection = 1, DeviceFinished = 2, DevicePrimarySelection = 3;
        private const int SourceOffer = 0, SourceDestroy = 1;
        private const int SourceSend = 0, SourceCancelled = 1;
        private const int OfferReceive = 0, OfferDestroy = 1;
        private const int OfferType = 0;

        private readonly WaylandClipboard _clipboard;
        private readonly WaylandConnection _connection;
        private readonly uint _manager;
        private readonly uint _device;
        private readonly bool _opened;

        private readonly Thread _thread;
        private readonly object _wakeGate = new();
        private int _wakeFd = -1;
        private volatile bool _closing;
        /// <summary>A read or write found out that the connection cannot be used any more.</summary>
        private Exception? _failure;

        /// <summary>Announced by the desktop, and not yet known to be a selection.</summary>
        private readonly Dictionary<uint, List<string>> _newOffers = [];
        /// <summary>Every source so far: an event for a destroyed one may still be on its way.</summary>
        private readonly HashSet<uint> _sources = [];
        /// <summary>What another program has on the clipboard. While <see cref="_own"/> is set, that comes first.</summary>
        private Offer? _offer;
        private OwnText? _own;
        private Reading? _reading;
        private readonly List<Sending> _sendings = [];
        private readonly byte[] _buffer = new byte[64 * 1024];

        private sealed class Offer
        {
            public required uint Id;
            /// <summary>The type to read, null when it is not text.</summary>
            public required string? TextType;
            /// <summary>It came while the desktop had not yet confirmed our own text.</summary>
            public bool IsUnread;
        }

        private sealed class OwnText
        {
            public required uint Source;
            public required string Text;
            public required byte[] Bytes;
            /// <summary>
            /// Offered beside the text, to recognise it when the desktop reports it back to us. Another
            /// one for every write: a clipboard manager may offer an older text again with all its types.
            /// </summary>
            public readonly string Mark = $"application/x-{Guid.NewGuid():N}";
            /// <summary>The desktop has reported it as the current text.</summary>
            public bool IsConfirmed;
        }

        private sealed class Reading
        {
            public required int Pipe;
            public required bool Announce;
            public required List<TaskCompletionSource<string?>> Waiting;
            public readonly MemoryStream Data = new();
            public long Deadline = Environment.TickCount64 + ReadStepTimeoutMs;
        }

        private sealed class Sending
        {
            public required int Pipe;
            public required byte[] Data;
            public int Sent;
            public long Deadline = Environment.TickCount64 + SendStepTimeoutMs;
        }

        /// <summary>Returns once the desktop has confirmed that it has the interface.</summary>
        public Watch(WaylandClipboard clipboard, string socketPath)
        {
            _clipboard = clipboard;
            _connection = new WaylandConnection(socketPath, AnswerTimeout);
            try
            {
                var manager = ManagerInterfaces
                    .Select(name => _connection.Bind(name, ManagerVersion))
                    .FirstOrDefault(id => id is not null);
                if (manager is null || _connection.Bind("wl_seat", 1) is not { } seat)
                    throw new DisplayUnavailableException(
                        UnavailableReason.UnsupportedSession, "This desktop has no interface for clipboard managers.");

                _manager = manager.Value;
                _device = _connection.NewId();
                _connection.EventReceived += OnEvent;
                _connection.Request(
                    _manager, ManagerDevice, WaylandConnection.Word(_device), WaylandConnection.Word(seat));
                // Also brings the text that is on the clipboard now. That is not news.
                _connection.RoundTrip();
                _opened = true;

                _wakeFd = X11Interop.eventfd(0, X11Interop.EFD_NONBLOCK | X11Interop.EFD_CLOEXEC);
                if (_wakeFd < 0) throw new InvalidOperationException($"eventfd failed errno={Marshal.GetLastPInvokeError()}");
                _thread = new Thread(Run) { IsBackground = true, Name = "WaylandClipboard" };
                _thread.Start();
            }
            catch
            {
                Release();
                throw;
            }
        }

        public void Wake()
        {
            // Together with closing it: afterwards the number may belong to another file.
            lock (_wakeGate)
            {
                ulong one = 1;
                if (_wakeFd >= 0) X11Interop.write(_wakeFd, ref one, sizeof(ulong));
            }
        }

        public void Close()
        {
            _closing = true;
            Wake();
            _connection.Abort(); // ends waiting for an answer
            if (!_thread.Join(2000)) _clipboard.Log.Warning("clipboard: the Wayland thread did not end yet");
        }

        // Thread

        private void Run()
        {
            try
            {
                while (!_closing)
                {
                    _clipboard.RunRequests();
                    if (_failure is not null) throw _failure;
                    // Pipes do not block, so each is simply tried.
                    ContinueReading();
                    ContinueSending();
                    _connection.Flush();
                    if (WaitForEvents()) _connection.HandleEvents();
                }
            }
            catch (Exception ex)
            {
                if (!_closing) _clipboard.ReportLost($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Release();
            }
        }

        /// <summary>Until something can go on. Returns whether the desktop has sent something.</summary>
        private bool WaitForEvents()
        {
            var fds = new List<X11Interop.PollFd>
            {
                new() { fd = _connection.Descriptor, events = X11Interop.POLLIN },
                new() { fd = _wakeFd, events = X11Interop.POLLIN },
            };
            if (_reading is { } reading) fds.Add(new() { fd = reading.Pipe, events = X11Interop.POLLIN });
            foreach (var sending in _sendings) fds.Add(new() { fd = sending.Pipe, events = X11Interop.POLLOUT });

            var all = fds.ToArray();
            X11Interop.poll(all, (nuint)all.Length, all.Length > 2 ? TimeoutCheckMs : -1);
            ulong ignored = 0;
            X11Interop.read(_wakeFd, ref ignored, sizeof(ulong)); // resets it; does not block
            return all[0].revents != 0;
        }

        private void Release()
        {
            FinishReading(waiting => waiting.TrySetException(new InvalidOperationException("The clipboard was closed.")));
            foreach (var sending in _sendings) DescriptorInterop.Close(sending.Pipe);
            _sendings.Clear();
            _connection.Dispose();
            lock (_wakeGate)
            {
                if (_wakeFd >= 0) DescriptorInterop.Close(_wakeFd);
                _wakeFd = -1;
            }
        }

        private void OnEvent(uint sender, int opcode, ReadOnlySpan<byte> arguments)
        {
            if (sender == _device)
            {
                OnDeviceEvent(opcode, arguments);
            }
            else if (_newOffers.TryGetValue(sender, out var types))
            {
                if (opcode == OfferType) types.Add(WaylandConnection.ReadText(arguments, 0));
            }
            else if (_sources.Contains(sender))
            {
                if (opcode == SourceSend) StartSending(sender, WaylandConnection.ReadText(arguments, 0));
                else if (opcode == SourceCancelled) OnCancelled(sender);
            }
        }

        private void OnDeviceEvent(int opcode, ReadOnlySpan<byte> arguments)
        {
            if (opcode == DeviceFinished) throw new IOException("The desktop ended the access to the clipboard.");

            uint id = WaylandConnection.ReadWord(arguments, 0);
            switch (opcode)
            {
                case DeviceNewOffer:
                    _newOffers[id] = [];
                    break;
                case DevicePrimarySelection:
                    if (_newOffers.Remove(id)) _connection.Request(id, OfferDestroy);
                    break;
                case DeviceSelection:
                    _newOffers.Remove(id, out var types);
                    OnSelection(id, types);
                    break;
            }
        }

        // Whose text is current

        /// <param name="types">Null when the clipboard was emptied.</param>
        private void OnSelection(uint id, List<string>? types)
        {
            if (_offer is { } previous) _connection.Request(previous.Id, OfferDestroy);
            _offer = null;

            if (_own is { } own && types is not null && types.Contains(own.Mark))
            {
                _connection.Request(id, OfferDestroy);
                own.IsConfirmed = true;
                FinishReading(waiting => waiting.TrySetResult(own.Text));
                return;
            }

            if (_own is { IsConfirmed: true }) DropOwnText();
            if (types is not null)
                _offer = new Offer { Id = id, TextType = FindTextType(types), IsUnread = _opened };

            // An unconfirmed text of ours is newer than this: the desktop had not handled it yet.
            if (_own is null) ReadNewOffer();
        }

        private static string? FindTextType(List<string> types) =>
            TextTypes.Select(wanted => types.Find(t => string.Equals(t, wanted, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(t => t is not null);

        private void ReadNewOffer()
        {
            if (_offer is null)
            {
                // The owner quit and nobody took over: there is no text, and no answer to a running read.
                FinishReading(waiting => waiting.TrySetResult(null));
                return;
            }

            if (!_offer.IsUnread) return;
            _offer.IsUnread = false;
            StartReading(announce: true, waiting: []);
        }

        private void OnCancelled(uint source)
        {
            // Can come twice, and after the source was replaced.
            if (_own?.Source != source) return;
            DropOwnText();
            if (_offer is not null) ReadNewOffer();
        }

        private void DropOwnText()
        {
            _connection.Request(_own!.Source, SourceDestroy);
            _own = null;
        }

        // Reading

        public void ReadText(TaskCompletionSource<string?> result)
        {
            if (_failure is not null) throw _failure;

            if (_own is { } own) result.TrySetResult(own.Text);
            else if (_reading is { } current) current.Waiting.Add(result);
            else if (_offer is null) result.TrySetResult(null);
            else StartReading(announce: false, waiting: [result]);
        }

        /// <summary>
        /// Asks for the text of the current offer. Replaces a read that is still running: its text is
        /// outdated, so those who wait for it get the new one.
        /// </summary>
        private void StartReading(bool announce, List<TaskCompletionSource<string?>> waiting)
        {
            if (_reading is { } outdated)
            {
                waiting.AddRange(outdated.Waiting);
                DescriptorInterop.Close(outdated.Pipe);
                _reading = null;
            }

            if (_offer?.TextType is not { } type)
            {
                foreach (var result in waiting) result.TrySetResult(null);
                return;
            }

            if (!DescriptorInterop.TryCreatePipe(out int readEnd, out int writeEnd))
            {
                _clipboard.Log.Warning($"clipboard: no pipe for reading, errno={DescriptorInterop.LastError}");
                foreach (var result in waiting) result.TrySetException(new IOException("The clipboard could not be read."));
                return;
            }

            _reading = new Reading { Pipe = readEnd, Announce = announce, Waiting = waiting };
            try
            {
                if (!DescriptorInterop.TryStopBlocking(readEnd)) throw new IOException("A pipe could not be set up.");
                _connection.SendWithDescriptor(_offer.Id, OfferReceive, writeEnd, WaylandConnection.Text(type));
            }
            catch (Exception ex)
            {
                // The request may still be queued, and must not go out without its descriptor.
                _failure = ex;
                throw;
            }
            finally
            {
                // The text ends when nobody has this end open any more.
                DescriptorInterop.Close(writeEnd);
            }
        }

        private void ContinueReading()
        {
            if (_reading is not { } reading) return;

            int count;
            while ((count = DescriptorInterop.Read(reading.Pipe, _buffer)) > 0)
            {
                reading.Deadline = Environment.TickCount64 + ReadStepTimeoutMs;
                if (reading.Data.Length + count > MaxReadBytes)
                {
                    _clipboard.Log.Warning($"clipboard: skipped a text of more than {MaxReadBytes} bytes");
                    FinishReading(waiting => waiting.TrySetResult(null));
                    return;
                }
                reading.Data.Write(_buffer, 0, count);
            }

            if (count == 0)
            {
                // Nothing at all also means that the owner refused or quit.
                var text = reading.Data.Length == 0
                    ? null
                    : Encoding.UTF8.GetString(reading.Data.GetBuffer(), 0, (int)reading.Data.Length);
                FinishReading(waiting => waiting.TrySetResult(text));
                if (reading.Announce && text is not null) _clipboard.RaiseClipboardChanged(text);
            }
            else if (!MayTryAgain())
            {
                _clipboard.Log.Warning($"clipboard: reading failed, errno={DescriptorInterop.LastError}");
                FinishReading(waiting => waiting.TrySetException(new IOException("The clipboard could not be read.")));
            }
            else if (Environment.TickCount64 > reading.Deadline)
            {
                _clipboard.Log.Warning("clipboard: the program that owns the text did not send it in time");
                FinishReading(waiting => waiting.TrySetException(new TimeoutException("The clipboard owner did not answer.")));
            }
        }

        private void FinishReading(Action<TaskCompletionSource<string?>> complete)
        {
            var reading = _reading;
            _reading = null;
            if (reading is null) return;
            DescriptorInterop.Close(reading.Pipe);
            foreach (var waiting in reading.Waiting) complete(waiting);
        }

        private static bool MayTryAgain() =>
            DescriptorInterop.LastError is DescriptorInterop.TryAgain or DescriptorInterop.Interrupted;

        // Writing

        public void WriteText(string text)
        {
            if (_failure is not null) throw _failure;

            var own = new OwnText { Source = _connection.NewId(), Text = text, Bytes = Encoding.UTF8.GetBytes(text) };
            _sources.Add(own.Source);
            _connection.Request(_manager, ManagerNewSource, WaylandConnection.Word(own.Source));
            foreach (var type in TextTypes.Append(own.Mark))
                _connection.Request(own.Source, SourceOffer, WaylandConnection.Text(type));
            _connection.Request(_device, DeviceSetSelection, WaylandConnection.Word(own.Source));
            // Only now: the clipboard must not be empty in between.
            if (_own is not null) DropOwnText();
            _own = own;

            try
            {
                _connection.RoundTrip();
            }
            catch (Exception ex)
            {
                _failure = ex;
                throw;
            }

            // A read that is still running would bring the text from before.
            if (_own == own) FinishReading(waiting => waiting.TrySetResult(text));
            else if (!own.IsConfirmed) throw new InvalidOperationException("The desktop did not take the text.");
        }

        private void StartSending(uint source, string type)
        {
            int pipe = _connection.TakeDescriptor();
            if (_own is { } own && own.Source == source && TextTypes.Contains(type)
                && DescriptorInterop.TryStopBlocking(pipe))
                _sendings.Add(new Sending { Pipe = pipe, Data = own.Bytes });
            else
                DescriptorInterop.Close(pipe);
        }

        private void ContinueSending() => _sendings.RemoveAll(sending =>
        {
            if (!HasEnded(sending)) return false;
            DescriptorInterop.Close(sending.Pipe);
            return true;
        });

        private bool HasEnded(Sending sending)
        {
            while (sending.Sent < sending.Data.Length)
            {
                int count = DescriptorInterop.Write(sending.Pipe, sending.Data.AsSpan(sending.Sent));
                if (count < 0)
                {
                    if (!MayTryAgain()) return true; // the other program has quit
                    if (Environment.TickCount64 <= sending.Deadline) return false;
                    _clipboard.Log.Warning("clipboard: another program stopped reading a text");
                    return true;
                }
                sending.Sent += count;
                sending.Deadline = Environment.TickCount64 + SendStepTimeoutMs;
            }
            return true;
        }
    }
}
