// Tries the desktop environment's own screen sharing: one portal session, one PipeWire stream,
// pointer moves and a stored permission. Run without arguments for the list of commands.
using System.Diagnostics;
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string folder = Path.Combine(AppContext.BaseDirectory, "out");
Directory.CreateDirectory(folder);
if (!OperatingSystem.IsLinux()) return 1;
File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
string tokenFile = Path.Combine(folder, "permission"), logFile = Path.Combine(folder, "log.txt");

switch (args.FirstOrDefault())
{
    case "check": await Check(); return 0;
    case "local": await Local(uint.Parse(args[1])); return 0;
    case "tour": await Tour(); return 0;
    case "hold": await Hold(); return 0;
    default:
        Console.WriteLine("check        everything that opens no dialog\nlocal NODE   read a video node of the user's own PipeWire\ntour         the guided trial; opens the permission dialog");
        return 1;
}

void Log(string text)
{
    string line = $"{DateTime.Now:HH:mm:ss.fff} {text}";
    Console.WriteLine(line);
    File.AppendAllText(logFile, line + "\n");
}

async Task Check()
{
    Log($"PipeWire library {PictureStream.Version()}");
    using var portal = new Portal();
    Log($"Portal: {await portal.ConnectAsync()}");
    Log($"RemoteDesktop {await portal.VersionAsync("RemoteDesktop")}, devices {await portal.VersionAsync("RemoteDesktop", "AvailableDeviceTypes")}; "
        + $"ScreenCast {await portal.VersionAsync("ScreenCast")}, cursor modes {await portal.VersionAsync("ScreenCast", "AvailableCursorModes")}");
    var clock = Stopwatch.StartNew();
    await portal.PrepareAsync(null);
    Log($"Session prepared in {clock.ElapsedMilliseconds} ms, no dialog");
    await portal.CloseAsync();
    Log($"Session closed. {Machine.State()}");
}

async Task Local(uint node)
{
    using var stream = new PictureStream(null, node);
    for (int i = 0; i < 5; i++)
    {
        await Task.Delay(1000);
        Log(Describe(stream));
    }
    Log(stream.Measurements());
    SavePicture(stream, "local.png");
}

async Task<(Portal Portal, PictureStream Stream, Allowed Allowed)?> Open()
{
    var clock = Stopwatch.StartNew();
    var portal = new Portal();
    await portal.ConnectAsync();
    string? token = File.Exists(tokenFile) ? File.ReadAllText(tokenFile) : null;
    await portal.PrepareAsync(token);
    var allowed = await portal.StartAsync();
    if (allowed == null)
    {
        Log("Refused.");
        portal.Dispose();
        return null;
    }
    if (allowed.Token != null)
    {
        using var file = new FileStream(tokenFile, new FileStreamOptions
        { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        file.Write(System.Text.Encoding.UTF8.GetBytes(allowed.Token));
    }
    long started = clock.ElapsedMilliseconds;
    var stream = new PictureStream(await portal.OpenPipeWireAsync(), allowed.Node);
    while (stream.Pictures == 0 && clock.ElapsedMilliseconds < started + 5000) await Task.Delay(5);
    Log($"Stored permission sent: {token != null}, new one received: {allowed.Token != null}, changed: {allowed.Token != token}; "
        + $"devices {allowed.Devices} (1 keyboard, 2 pointer); logical size {allowed.Width}x{allowed.Height}; "
        + $"allowed after {started} ms, first picture {clock.ElapsedMilliseconds - started} ms later");
    Log(Describe(stream));
    return (portal, stream, allowed);
}

string Describe(PictureStream s) =>
    $"stream {s.State}{(s.Error is { } e ? $" ({e})" : "")}, {s.Width}x{s.Height} format {s.Format} memory {s.DataType}, pictures {s.Pictures}, without picture {s.Empty}";

void SavePicture(PictureStream stream, string name)
{
    byte[] pixels = stream.Copy();
    if (pixels.Length == 0 || pixels.Length != stream.Width * stream.Height * 4)
    {
        Log($"{name}: nothing to save");
        return;
    }
    long sum = 0;
    for (int i = 0; i < pixels.Length; i += 4)
    {
        (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        pixels[i + 3] = 255;
        sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
    }
    Png.Save(Path.Combine(folder, name), pixels, stream.Width, stream.Height);
    Log($"{name}: average brightness {sum / (pixels.Length / 4 * 3)} of 255");
}

char Ask(string text)
{
    Console.WriteLine($"\n>>> {text}");
    while (Console.KeyAvailable) Console.ReadKey(true);
    return Console.ReadKey(true).KeyChar;
}

// Whether the pointer really moves: the cursor is part of the picture.
async Task<bool> PointerWorks(Portal portal, PictureStream stream, Allowed allowed)
{
    try
    {
        await portal.MoveAsync(allowed.Node, allowed.Width * 0.75, allowed.Height * 0.75);
        await Task.Delay(400);
        byte[] before = stream.Copy();
        await portal.MoveAsync(allowed.Node, allowed.Width * 0.25, allowed.Height * 0.25);
        await Task.Delay(400);
        byte[] after = stream.Copy();
        int changed = 0;
        for (int y = stream.Height / 4 - 10; y < stream.Height / 4 + 30; y++)
            for (int x = stream.Width / 4 - 10; x < stream.Width / 4 + 30; x++)
            {
                int at = (y * stream.Width + x) * 4;
                if (before.Length == after.Length && before[at] != after[at]) changed++;
            }
        Log($"Pointer moved to a quarter: {changed} of 1600 pixels changed there");
        return changed > 20;
    }
    catch (Exception ex)
    {
        Log($"Pointer refused: {ex.GetType().Name}: {ex.Message}");
        return false;
    }
}

// Writes one line a second while a step runs. Small pointer moves make the desktop draw something.
async Task Watch(Portal portal, PictureStream stream, bool move, CancellationToken stop)
{
    for (int second = 1; !stop.IsCancellationRequested; second++)
    {
        int before = stream.Pictures;
        string input = "";
        for (int i = 0; i < 4 && !stop.IsCancellationRequested; i++)
        {
            if (move)
                try { await portal.NudgeAsync(i % 2 == 0 ? 2 : -2); }
                catch (Exception ex) { input = $", pointer refused ({ex.GetType().Name})"; }
            await Task.Delay(250, CancellationToken.None);
        }
        Log($"  {second,3} s: {stream.Pictures - before} pictures, {stream.State}{(portal.Closed ? ", session closed" : "")}{input}; {Machine.State()}");
        if (move && second % 5 == 0) SavePicture(stream, $"step-{DateTime.Now:HHmmss}.png");
    }
}

async Task WatchUntilKey(Portal portal, PictureStream stream, string text)
{
    using var stop = new CancellationTokenSource();
    var watch = Watch(portal, stream, move: true, stop.Token);
    char key = await Task.Run(() => Ask(text));
    stop.Cancel();
    await watch;
    if (key is 's' or 'S') Log("Skipped.");
    Log(Describe(stream));
}

async Task Tour()
{
    Log("=== Tour ===");
    if (File.Exists(tokenFile)) File.Delete(tokenFile);
    Console.WriteLine("\nThe permission dialog opens now. Choose the screen, leave remote control and \"restore\" allowed, and accept it.\n");
    if (await Open() is not var (portal, stream, allowed)) return;
    Log($"Dialog shown: {Ask("Did a dialog appear? Press y or n.")}");

    Log("--- 1. Speed (15 s, do not touch the mouse) ---");
    await PointerWorks(portal, stream, allowed);
    SavePicture(stream, "desktop.png");
    stream.Measurements();
    var kwin = Machine.CpuOf("kwin_wayland");
    var own = Process.GetCurrentProcess().TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < 15)
    {
        double angle = clock.Elapsed.TotalSeconds * 3;
        await portal.MoveAsync(allowed.Node, allowed.Width * (0.5 + 0.3 * Math.Cos(angle)), allowed.Height * (0.5 + 0.3 * Math.Sin(angle)));
        await Task.Delay(4);
    }
    double seconds = clock.Elapsed.TotalSeconds;
    Log(stream.Measurements() + $"; {seconds:0.0} s");
    Log($"CPU: this program {(Process.GetCurrentProcess().TotalProcessorTime - own).TotalSeconds / seconds:P0}, desktop {(Machine.CpuOf("kwin_wayland") - kwin).TotalSeconds / seconds:P0} of one core");

    Log("--- 2. Again with the stored permission ---");
    stream.Dispose();
    await portal.CloseAsync();
    portal.Dispose();
    await Task.Delay(1000);
    if (await Open() is not var (portal2, stream2, allowed2)) return;
    Log($"Pointer with the stored permission works: {await PointerWorks(portal2, stream2, allowed2)}");
    Log($"Dialog shown: {Ask("Did a dialog appear this time? Press y or n.")}");

    Log("--- 3. Locked screen ---");
    await WatchUntilKey(portal2, stream2,
        "Lock the screen (Meta+L), wait 10 seconds, unlock it, then press a key here.");

    Log("--- 4. Blanked screen ---");
    Ask("The screen goes dark for about 15 seconds. Press a key, then do not touch anything.");
    Machine.Run("kscreen-doctor", "--dpms", "off");
    using (var stop = new CancellationTokenSource(8000)) await Watch(portal2, stream2, move: false, stop.Token);
    Log("Now moving the pointer through sharing");
    using (var stop = new CancellationTokenSource(4000)) await Watch(portal2, stream2, move: true, stop.Token);
    Machine.Run("kscreen-doctor", "--dpms", "on");
    using (var stop = new CancellationTokenSource(4000)) await Watch(portal2, stream2, move: true, stop.Token);

    Log("--- 5. Another user in front ---");
    await WatchUntilKey(portal2, stream2,
        "Choose \"Switch User\" in the start menu, wait 10 seconds at the login screen, log in as yourself again, then press a key here. Press s to skip.");
    stream2.Dispose();
    await portal2.CloseAsync();
    portal2.Dispose();

    Log("--- 6. Killed with Shift held ---");
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["hold"]) { RedirectStandardOutput = true })!;
    string? line;
    while ((line = await child.StandardOutput.ReadLineAsync()) != null && !line.Contains("held")) { }
    if (line == null)
    {
        Log("The second program could not hold Shift.");
        return;
    }
    Log($"While held, a letter is a capital: {char.IsUpper(Ask("Press the letter a once (not Shift)."))}");
    child.Kill();
    child.WaitForExit();
    await Task.Delay(1500);
    bool stuck = char.IsUpper(Ask("Press the letter a once more."));
    Log($"1.5 s after the kill, a letter is still a capital: {stuck}");
    if (stuck) Ask("Press and release the left Shift key, then press any key.");
    Log("=== Done, thank you ===");
}

async Task Hold()
{
    if (await Open() is not var (portal, _, _)) return;
    await portal.KeyAsync(42, true);
    Console.WriteLine("held");
    await Task.Delay(TimeSpan.FromMinutes(2));
    await portal.KeyAsync(42, false);
    await portal.CloseAsync();
}
