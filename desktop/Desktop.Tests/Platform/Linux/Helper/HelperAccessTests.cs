using System.Diagnostics;
using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>Whom the helper answers, tried with real processes.</summary>
public sealed class HelperAccessTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly FakePictureSource _source = new();
    private readonly List<Process> _processes = [];
    private readonly string _installed;
    private readonly string _socket;
    private RunningHelper? _helper;
    private long _activeUser = Environment.IsPrivilegedProcess ? 0 : -1;

    public HelperAccessTests()
    {
        _socket = Path.Combine(_directory, "helper.sock");
        _installed = Path.Combine(_directory, "installed");
    }

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
        }
        _helper?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private void Start()
    {
        Install(_installed);
        if (_activeUser < 0) _activeUser = OwnUser();
        _helper = new RunningHelper(_socket, new CallerCheck(_installed, () => (uint)Volatile.Read(ref _activeUser)).Check, _source);
    }

    private static uint OwnUser() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith("Uid:")).Split('\t')[1]);

    /// <summary>Copies the calling program; every copy is another file with the same content.</summary>
    private static string Install(string path)
    {
        string folder = Path.GetDirectoryName(path)!;
        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "Desktop.Tests.Caller.*")
            .Append(Path.Combine(AppContext.BaseDirectory, "HelperProtocol.dll")))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Desktop.Tests.Caller"), path);
        return path;
    }

    private Process Run(string program, params string[] arguments)
    {
        var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        _processes.Add(process);
        return process;
    }

    private static string? Ask(Process process, RequestKind kind = RequestKind.Picture)
    {
        process.StandardInput.WriteLine(kind);
        return process.StandardOutput.ReadLine();
    }

    [LinuxFact]
    public void The_installed_app_gets_the_buffers()
    {
        Start();
        var app = Run(_installed, _socket);

        Ask(app, RequestKind.Check).Should().Be("Ok 0");
        _source.Open.Should().Be(0, "a check leaves the graphics card alone");
        Ask(app).Should().Be("Ok 1");
        _source.Open.Should().Be(1);

        app.StandardInput.Close();
        app.WaitForExit();
        SpinWait.SpinUntil(() => _source.Open == 0, 5000).Should().BeTrue("the card is open only while an app is connected");
    }

    [LinuxFact]
    public void Another_program_of_the_same_user_is_refused()
    {
        Start();
        var other = Run(Install(Path.Combine(_directory, "other")), _socket);

        Ask(other).Should().Be("OtherProgram 0");
        Ask(other).Should().Be("closed");
        _source.Reads.Should().Be(0);
    }

    [MountNamespaceFact]
    public void Another_program_mounted_over_the_path_of_the_app_is_refused()
    {
        Start();
        string other = Install(Path.Combine(_directory, "other"));
        var disguised = Run("unshare", "-m", "sh", "-c",
            """mount --bind "$1" "$2" && exec "$2" "$3" """, "sh", other, _installed, _socket);

        Ask(disguised).Should().Be("OtherProgram 0");
        File.ReadAllText($"/proc/{disguised.Id}/comm").Trim().Should().Be("installed", "that is what it looks like");
        _source.Reads.Should().Be(0);
    }

    [LinuxFact]
    public void Another_user_is_refused_on_an_open_connection_too()
    {
        Start();
        var app = Run(_installed, _socket);
        Ask(app).Should().Be("Ok 1");
        long own = _activeUser;

        Volatile.Write(ref _activeUser, own + 1);
        Ask(app).Should().Be("OtherUser 0");
        _source.Open.Should().Be(0);

        Volatile.Write(ref _activeUser, own);
        Ask(app).Should().Be("Ok 1");
    }

    [LinuxFact]
    public void Other_programs_cannot_take_all_connections()
    {
        Start();
        var silent = Enumerable.Range(0, 20).Select(_ =>
        {
            // This process is not the installed app either.
            return HelperSocket.Connect(_socket);
        }).ToList();

        Ask(Run(_installed, _socket)).Should().Be("Ok 1");
        silent.ForEach(s => s.Dispose());
    }

    [LinuxFact]
    public void A_connection_opened_by_another_program_is_not_served_when_the_app_writes_on_it()
    {
        int checks = 0;
        // The first check is of the opener; whoever sends on the connection afterwards is the app.
        using var helper = new RunningHelper(
            _socket, _ => Interlocked.Increment(ref checks) == 1 ? ReplyStatus.OtherProgram : ReplyStatus.Ok, _source);
        using var socket = HelperSocket.Connect(_socket);
        socket.Send(Messages.Request(RequestKind.Picture), [], TimeSpan.FromSeconds(1));

        var buffer = new byte[Messages.MaxSize];
        var received = socket.Receive(buffer, TimeSpan.FromSeconds(1));

        received.Descriptors.Should().BeEmpty();
        Messages.ReadReply(buffer.AsSpan(0, received.Length), []).Status.Should().Be(ReplyStatus.OtherProgram);
        socket.Receive(buffer, TimeSpan.FromSeconds(1)).IsClosed.Should().BeTrue();
        _source.Reads.Should().Be(0);
    }

    [LinuxFact]
    public void An_app_of_another_version_is_told_so()
    {
        using var helper = new RunningHelper(_socket, _ => ReplyStatus.Ok, _source);
        using var socket = HelperSocket.Connect(_socket);
        socket.Send([99, 0, 2, 0], [], TimeSpan.FromSeconds(1));

        var buffer = new byte[64];
        var received = socket.Receive(buffer, TimeSpan.FromSeconds(1));

        Messages.ReadReply(buffer.AsSpan(0, received.Length), received.Descriptors).Status.Should().Be(ReplyStatus.OtherVersion);
    }

    [LinuxFact]
    public void The_log_does_not_repeat_itself()
    {
        Start();
        for (int i = 0; i < 3; i++) Ask(Run(Install(Path.Combine(_directory, "other" + i)), _socket));

        _helper!.Log.Where(l => l.Contains("refused")).Should().ContainSingle();
    }
}
