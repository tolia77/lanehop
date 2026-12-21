using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ReControl.Desktop.Platform.Linux.Audio;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

/// <summary>What a scripted fake child does when started.</summary>
internal abstract record FakeScript
{
    /// <summary><see cref="IProcessLauncher.Start"/> throws this.</summary>
    public sealed record Throw(Exception Exception) : FakeScript;

    /// <summary>Writes stdout, then exits with <paramref name="Code"/> and stderr.</summary>
    public sealed record ExitWith(int Code, string Stdout = "", params string[] Stderr) : FakeScript;

    /// <summary>Never writes, never exits until killed.</summary>
    public sealed record Hang : FakeScript;

    /// <summary>Stays alive; the test drives stdout. Optional bytes are written immediately.</summary>
    public sealed record Stream(byte[]? Initial = null) : FakeScript;
}

/// <summary>
/// Scripted <see cref="IProcessLauncher"/>. Scripts are keyed by tool file name
/// (<c>parec</c>, <c>pw-record</c>) or <c>pactl info</c> / <c>pactl subscribe</c>; each start
/// dequeues the next script, and the last one repeats.
/// </summary>
internal sealed class FakeProcessLauncher : IProcessLauncher
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<FakeScript>> _scripts = new();
    private readonly List<FakeStart> _starts = new();

    public FakeProcessLauncher Script(string key, params FakeScript[] scripts)
    {
        lock (_sync)
        {
            if (!_scripts.TryGetValue(key, out var q)) _scripts[key] = q = new Queue<FakeScript>();
            foreach (var s in scripts) q.Enqueue(s);
        }
        return this;
    }

    public IReadOnlyList<FakeStart> Starts
    {
        get { lock (_sync) return _starts.ToList(); }
    }

    public IReadOnlyList<FakeChildProcess> Processes(string key) =>
        Starts.Where(s => s.Key == key && s.Process != null).Select(s => s.Process!).ToList();

    public FakeChildProcess? Last(string key) => Processes(key).LastOrDefault();

    public int Count(string key) => Starts.Count(s => s.Key == key);

    public IReadOnlyList<FakeChildProcess> LiveProcesses =>
        Starts.Where(s => s.Process is { HasExited: false }).Select(s => s.Process!).ToList();

    public IChildProcess Start(string fileName, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> extraEnv)
    {
        var key = KeyFor(fileName, args);
        FakeScript script;
        lock (_sync)
        {
            if (!_scripts.TryGetValue(key, out var q) || q.Count == 0)
                throw new InvalidOperationException($"No fake script for '{key}'");
            script = q.Count > 1 ? q.Dequeue() : q.Peek();
        }

        if (script is FakeScript.Throw t)
        {
            lock (_sync) _starts.Add(new FakeStart(key, fileName, args.ToArray(), new Dictionary<string, string>(extraEnv), null));
            throw t.Exception;
        }

        var process = new FakeChildProcess(key);
        lock (_sync) _starts.Add(new FakeStart(key, fileName, args.ToArray(), new Dictionary<string, string>(extraEnv), process));
        process.Run(script);
        return process;
    }

    private static string KeyFor(string fileName, IReadOnlyList<string> args)
    {
        var name = Path.GetFileName(fileName);
        return name == "pactl" && args.Count > 0 ? $"pactl {args[0]}" : name;
    }
}

internal sealed record FakeStart(string Key, string File, string[] Args, Dictionary<string, string> Env, FakeChildProcess? Process);

internal sealed class FakeChildProcess : IChildProcess
{
    private readonly BlockingPipeStream _stdout = new();
    private readonly ManualResetEventSlim _exited = new();
    private readonly object _sync = new();
    private string[] _stderr = Array.Empty<string>();
    private int? _exitCode;
    private int _killCount;

    public FakeChildProcess(string key) => Key = key;

    public string Key { get; }

    public int KillCount => Volatile.Read(ref _killCount);

    public Stream Stdout => _stdout;

    public IReadOnlyList<string> StderrTail
    {
        get { lock (_sync) return _stderr; }
    }

    public bool HasExited => _exited.IsSet;

    public int? ExitCode
    {
        get { lock (_sync) return _exitCode; }
    }

    public event Action? Exited;

    internal void Run(FakeScript script)
    {
        switch (script)
        {
            case FakeScript.ExitWith e:
                if (e.Stdout.Length > 0) _stdout.Write(Encoding.UTF8.GetBytes(e.Stdout));
                Exit(e.Code, e.Stderr);
                break;
            case FakeScript.Stream s when s.Initial != null:
                _stdout.Write(s.Initial);
                break;
        }
    }

    public void WriteStdout(byte[] data) => _stdout.Write(data);

    public void WriteLine(string line) => _stdout.Write(Encoding.UTF8.GetBytes(line + "\n"));

    /// <summary>Simulates the process exiting on its own.</summary>
    public void Exit(int code, params string[] stderr)
    {
        lock (_sync)
        {
            if (_exited.IsSet) return;
            _stderr = stderr.TakeLast(4).ToArray();
            _exitCode = code;
            _exited.Set();
        }
        _stdout.Complete();
        Task.Run(() => Exited?.Invoke());
    }

    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

    public void Kill()
    {
        Interlocked.Increment(ref _killCount);
        Exit(-9);
    }

    public void Dispose() => Kill();
}

/// <summary>A blocking in-memory pipe: reads wait for data, return 0 after <see cref="Complete"/>.</summary>
internal sealed class BlockingPipeStream : Stream
{
    private readonly BlockingCollection<byte[]> _chunks = new();
    private byte[]? _current;
    private int _offset;

    public void Write(byte[] data)
    {
        if (!_chunks.IsAddingCompleted)
        {
            try { _chunks.Add(data.ToArray()); } catch (InvalidOperationException) { /* completed concurrently */ }
        }
    }

    public void Complete() => _chunks.CompleteAdding();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_current == null || _offset >= _current.Length)
        {
            if (!_chunks.TryTake(out _current, Timeout.Infinite)) return 0;
            _offset = 0;
        }
        int n = Math.Min(count, _current.Length - _offset);
        Array.Copy(_current, _offset, buffer, offset, n);
        _offset += n;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
