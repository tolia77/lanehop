// Spike: can we see and control a Wayland login screen with nobody signed in?
//
//   selftest   no root needed; checks the GPU read-back path with a known picture
//   greeter    needs root; waits for the login screen, then saves four pictures to ./out:
//              before, pointer moved, "lanehop" typed, typed text erased
//   desktop    needs root; hands-free on a Wayland desktop: types into a blank Kate window, times
//              120 captures, locks the session and repeats, unlocks it, then blanks the monitor
//
// It acts only while the expected screen is in front, and never presses Enter.

using System.Diagnostics;

string mode = args.FirstOrDefault() ?? "";
if (mode == "selftest")
{
    var gpu = new GpuReader(ScreenReader.Open().RenderNode);
    bool ok = gpu.SelfTest();
    Console.WriteLine(ok ? "PASS: tiled buffer read back correctly" : "FAIL: wrong colours");
    return ok ? 0 : 1;
}
if (mode is not ("greeter" or "desktop"))
{
    Console.WriteLine("usage: SpikeWaylandGreeter selftest | greeter | desktop");
    return 2;
}
if (Native.geteuid() != 0)
{
    Console.WriteLine($"{mode} mode needs root (run with sudo)");
    return 2;
}

string dir = Path.Combine(AppContext.BaseDirectory, "out");
Directory.CreateDirectory(dir);
Own(dir);

if (mode == "greeter")
{
    if (!WaitFor(AtLoginScreen, "Log out of the desktop now, then leave the mouse and keyboard alone.")) return 1;
    Thread.Sleep(5000);
}
else
{
    if (!WaitFor(() => OnWaylandDesktop(locked: false), "Looking for an unlocked Wayland desktop.")) return 1;
    Console.WriteLine("Hands off the laptop until this says done.");
    AsUser("systemd-run", "--user", "--collect", "--quiet", "--unit=lanehop-kate", "kate", "-n", Path.Combine(dir, "blank.txt"));
    Thread.Sleep(6000);
}

var screen = ScreenReader.Open();
var reader = new GpuReader(screen.RenderNode);
using var input = new FakeInput();
Thread.Sleep(2000); // let the compositor notice the new devices

if (mode == "greeter")
{
    if (!Exercise("", AtLoginScreen)) return 1;
}
else
{
    string session = Loginctl("show-seat", "seat0", "-p", "ActiveSession", "--value");
    bool locked = false, blanked = false;
    try
    {
        bool desktop = Exercise("desktop-", () => OnWaylandDesktop(locked: false));
        AsUser("systemctl", "--user", "stop", "lanehop-kate");
        if (!desktop) return 1;
        MeasureSpeed();

        locked = true;
        Loginctl("lock-session", session);
        if (!WaitFor(() => OnWaylandDesktop(locked: true), "Locking the session.")) return 1;
        Thread.Sleep(4000);
        if (!Exercise("lock-", () => OnWaylandDesktop(locked: true))) return 1;
        Loginctl("unlock-session", session);
        locked = false;
        Thread.Sleep(3000);

        blanked = true;
        AsUser("kscreen-doctor", "--dpms", "off");
        Thread.Sleep(4000);
        try { Shot("blanked"); }
        catch (Exception e) { Console.WriteLine($"blanked monitor: no picture ({e.Message})"); }
        input.MoveTo(0.6, 0.6);
        Thread.Sleep(3000);
        try { Shot("after-pointer-wake"); }
        catch (Exception e) { Console.WriteLine($"pointer did not wake it: {e.Message}"); }
    }
    finally
    {
        AsUser("systemctl", "--user", "stop", "lanehop-kate");
        if (blanked) AsUser("kscreen-doctor", "--dpms", "on");
        if (locked) Loginctl("unlock-session", session);
    }
}
Console.WriteLine($"done, pictures are in {dir}. The laptop is yours again.");
return 0;

bool WaitFor(Func<bool> ready, string instruction)
{
    Console.WriteLine($"{instruction} Waiting up to 10 minutes...");
    var wait = Stopwatch.StartNew();
    while (!ready())
    {
        if (wait.Elapsed.TotalMinutes > 10)
        {
            Console.WriteLine("gave up waiting");
            return false;
        }
        Thread.Sleep(1000);
    }
    Console.WriteLine("ready");
    return true;
}

bool Exercise(string prefix, Func<bool> stillThere)
{
    if (!Check()) return false;
    Shot(prefix + "1-before");
    input.MoveTo(0.5, 0.5);
    Thread.Sleep(300);
    Report("pointer at the centre");
    input.MoveTo(0.25, 0.25);
    Thread.Sleep(700);
    Shot(prefix + "2-pointer-quarter");
    if (!Check()) return false;
    input.TypeLanehop();
    Thread.Sleep(500);
    Shot(prefix + "3-typed");
    if (!Check()) return false;
    input.Erase();
    Thread.Sleep(500);
    Shot(prefix + "4-erased");
    return true;

    bool Check()
    {
        if (stillThere()) return true;
        Console.WriteLine("stopped: the expected screen is no longer in front");
        return false;
    }
}

void MeasureSpeed()
{
    var times = new List<double>();
    for (int i = 0; i < 120; i++)
    {
        var sw = Stopwatch.StartNew();
        Grab();
        times.Add(sw.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    Console.WriteLine($"120 captures: median {times[60]:F1} ms, slowest {times[^1]:F1} ms");
}

(DmaFrame Frame, byte[] Pixels) Grab()
{
    var frame = screen.Export(screen.Planes().First(p => p.Type == "primary").FbId);
    try { return (frame, reader.Read(frame)); }
    finally { foreach (int fd in frame.Fds) Native.close(fd); }
}

void Shot(string name)
{
    var sw = Stopwatch.StartNew();
    var (frame, pixels) = Grab();
    double ms = sw.Elapsed.TotalMilliseconds;
    string path = Path.Combine(dir, name + ".png");
    Png.Save(path, pixels, frame.Width, frame.Height);
    Own(path);
    Console.WriteLine($"{name}: {frame.Width}x{frame.Height} modifier 0x{frame.Modifier:X} {frame.Fds.Length} plane(s), {ms:F1} ms");
    Report(name);
}

void Report(string label)
{
    foreach (var p in screen.Planes()) Console.WriteLine($"  {label}: {p.Type} plane at {p.X},{p.Y}");
}

static bool AtLoginScreen() => Active("Class") == "greeter";

static bool OnWaylandDesktop(bool locked) =>
    Active("Class") == "user" && Active("Type") == "wayland" && Active("LockedHint") == (locked ? "yes" : "no");

static string Active(string property)
{
    string id = Loginctl("show-seat", "seat0", "-p", "ActiveSession", "--value");
    return id == "" ? "" : Loginctl("show-session", id, "-p", property, "--value");
}

static string Loginctl(params string[] arguments)
{
    using var p = Process.Start(new ProcessStartInfo("loginctl", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    string text = p.StandardOutput.ReadToEnd().Trim();
    p.WaitForExit();
    return text;
}

// Runs a command as the person who called sudo, inside their desktop session.
static void AsUser(params string[] command)
{
    string user = Environment.GetEnvironmentVariable("SUDO_USER")!;
    string runtime = "/run/user/" + Environment.GetEnvironmentVariable("SUDO_UID");
    string wayland = Path.GetFileName(Directory.GetFiles(runtime, "wayland-*").First(f => !f.EndsWith(".lock")));
    using var p = Process.Start("runuser", ["-u", user, "--", "env", $"XDG_RUNTIME_DIR={runtime}",
        $"DBUS_SESSION_BUS_ADDRESS=unix:path={runtime}/bus", $"WAYLAND_DISPLAY={wayland}", "QT_QPA_PLATFORM=wayland", .. command]);
    p.WaitForExit();
}

static void Own(string path)
{
    if (uint.TryParse(Environment.GetEnvironmentVariable("SUDO_UID"), out uint uid) &&
        uint.TryParse(Environment.GetEnvironmentVariable("SUDO_GID"), out uint gid))
        Native.chown(path, uid, gid);
}
