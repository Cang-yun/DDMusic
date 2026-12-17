using System.Diagnostics;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

// One outstanding request per pipe. An interrupted exchange must discard the process:
// a late reply can never be consumed by a different caller.
internal static class ScriptWorkers
{
    private static readonly SemaphoreSlim Slots = new(3);
    private static readonly SemaphoreSlim BackgroundSlot = new(1);
    private static readonly List<Worker> Idle = [];
    private static volatile bool _background;
    private static bool _stopping;

    internal static void SetBackground(bool background, bool stopping = false)
    {
        lock (Idle)
        {
            _background = background;
            _stopping |= stopping;
            if (!background && !stopping) return;
            foreach (var worker in Idle) worker.Dispose();
            Idle.Clear();
        }
    }

    internal static async Task<string> SendAsync(string request, CancellationToken ct, string? executable)
    {
        await Slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-evaluate the mode after queuing: the window may now be minimized.
            bool limited = _background;
            if (limited) await BackgroundSlot.WaitAsync(ct).ConfigureAwait(false);
            try { return await ExchangeAsync(request, executable, ct).ConfigureAwait(false); }
            finally { if (limited) BackgroundSlot.Release(); }
        }
        finally { Slots.Release(); }
    }

    private static async Task<string> ExchangeAsync(string request, string? executable, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        Worker? worker = null;
        bool complete = false;
        try
        {
            lock (Idle)
            {
                if (_stopping) throw new OperationCanceledException(ct);
                worker = Idle.LastOrDefault(w => w.Executable == executable);
                if (worker != null)
                {
                    Idle.Remove(worker);
                    worker.Disarm();
                    if (worker.Process.HasExited) { worker.Dispose(); worker = null; }
                }
            }
            ct.ThrowIfCancellationRequested();
            worker ??= new Worker(executable);
            var process = worker.Process;
            await process.StandardInput.WriteLineAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);
            string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
            if (line == null) throw new InvalidOperationException("插件进程没有返回有效结果");
            complete = true;
            return line;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("插件执行超时");
        }
        finally
        {
            if (worker != null)
            {
                lock (Idle)
                {
                    if (!complete || _stopping || ++worker.Uses >= 100 || Idle.Count >= (_background ? 1 : 3))
                        worker.Dispose();
                    else
                    {
                        worker.Arm(_background ? 1 : Idle.Count == 0 ? 12 : 3);
                        Idle.Add(worker);
                    }
                }
            }
        }
    }

    private sealed class Worker : IDisposable
    {
        internal readonly string? Executable;
        internal readonly Process Process;
        internal int Uses;
        private Timer? _expiry;

        internal Worker(string? executable)
        {
            Executable = executable;
            string exe = executable ?? Environment.ProcessPath ?? throw new InvalidOperationException("无法启动插件进程");
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            if (executable == null && Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            start.ArgumentList.Add(ScriptHost.Argument);
            Process = Process.Start(start) ?? throw new InvalidOperationException("无法启动插件进程");
        }

        internal void Arm(int seconds)
        {
            Timer? lease = null;
            _expiry = lease = new Timer(_ =>
            {
                lock (Idle)
                {
                    if (_expiry == lease && Idle.Remove(this)) Dispose();
                }
            }, null, seconds * 1000, Timeout.Infinite);
        }

        internal void Disarm() { _expiry?.Dispose(); _expiry = null; }

        public void Dispose()
        {
            Disarm();
            // The JS host cannot spawn children. Avoid enumerating the system process
            // tree on the UI thread when minimizing or cancelling a losing lookup.
            try { if (!Process.HasExited) Process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            Process.Dispose();
        }
    }
}
