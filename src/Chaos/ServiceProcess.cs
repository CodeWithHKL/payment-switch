using System.Diagnostics;

namespace Chaos;

/// <summary>A service running in its own process, so it can be killed without warning.</summary>
public sealed class ServiceProcess(string name, string dll, string url, string logPath, params string[] args) : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1) };
    private readonly TextWriter _log = TextWriter.Synchronized(new StreamWriter(logPath) { AutoFlush = true });
    private Process? _process;

    public string Name => name;

    public async Task StartAsync()
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])[Path.Combine(AppContext.BaseDirectory, dll), "--urls", url, "--Logging:LogLevel:Default=Warning", .. args])
            start.ArgumentList.Add(arg);

        _process = Process.Start(start)!;
        _process.OutputDataReceived += Log;
        _process.ErrorDataReceived += Log;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(30); await Task.Delay(50))
        {
            if (_process.HasExited) throw new InvalidOperationException($"{name} exited on startup. See {logPath}");
            try
            {
                using var response = await Http.GetAsync($"{url}/health");
                if (response.IsSuccessStatusCode) return;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                // Not listening yet.
            }
        }
        throw new TimeoutException($"{name} did not start. See {logPath}");
    }

    /// <summary>Ends the process immediately: no shutdown handlers, no flushing.</summary>
    public void Kill()
    {
        if (_process is null) return;
        _process.Kill();
        _process.WaitForExit();
        _process.Dispose();
        _process = null;
    }

    private void Log(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not null) _log.WriteLine(e.Data);
    }

    public void Dispose()
    {
        Kill();
        _log.Dispose();
    }
}
