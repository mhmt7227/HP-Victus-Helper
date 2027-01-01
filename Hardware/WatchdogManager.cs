using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace VHelper.Hardware;

/// <summary>
/// Manages an independent headless external watchdog child process ("V-Helper.exe --watchdog &lt;pid&gt; &lt;profile&gt;").
/// If V-Helper is force-killed via Task Manager or suffers a native crash while manual fan mode is active,
/// the watchdog detects parent process exit immediately and restores BIOS Auto fan control via HP WMI.
/// </summary>
public sealed class WatchdogManager : IDisposable
{
    private readonly object _lock = new();
    private Process? _watchdogProcess;
    private EventWaitHandle? _cancelEvent;
    private string? _cancelEventName;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _watchdogProcess != null && !_watchdogProcess.HasExited;
            }
        }
    }

    public void StartForManualMode(ThermalProfile activeProfile)
    {
        lock (_lock)
        {
            if (_watchdogProcess != null && !_watchdogProcess.HasExited)
                return;

            try
            {
                int myPid = Environment.ProcessId;
                _cancelEventName = $"Global\\VHelper_Watchdog_Cancel_{myPid}_{Guid.NewGuid():N}";
                _cancelEvent?.Dispose();
                _cancelEvent = new EventWaitHandle(false, EventResetMode.ManualReset, _cancelEventName);

                string exePath = Environment.ProcessPath
                    ?? Process.GetCurrentProcess().MainModule?.FileName
                    ?? throw new InvalidOperationException("Cannot locate V-Helper executable path.");

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--watchdog {myPid} {(byte)activeProfile} \"{_cancelEventName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                _watchdogProcess = Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogWatchdog($"Failed to start watchdog process: {ex.Message}");
            }
        }
    }

    public void StopGracefully()
    {
        lock (_lock)
        {
            try
            {
                _cancelEvent?.Set();
                if (_watchdogProcess != null && !_watchdogProcess.HasExited)
                {
                    if (!_watchdogProcess.WaitForExit(1500))
                    {
                        try { _watchdogProcess.Kill(); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                _watchdogProcess?.Dispose();
                _watchdogProcess = null;
                _cancelEvent?.Dispose();
                _cancelEvent = null;
                _cancelEventName = null;
            }
        }
    }

    public void Dispose() => StopGracefully();

    /// <summary>
    /// Entry point executed when V-Helper.exe is started with "--watchdog &lt;parentPid&gt; &lt;profileByte&gt; &lt;cancelEventName&gt;".
    /// Runs completely headless with minimal memory footprint.
    /// </summary>
    public static int RunWatchdogMain(string[] args)
    {
        if (args.Length < 4 || !int.TryParse(args[1], out int parentPid) || !byte.TryParse(args[2], out byte profileByte))
            return 1;

        string cancelEventName = args[3];
        ThermalProfile profile = Enum.IsDefined(typeof(ThermalProfile), profileByte)
            ? (ThermalProfile)profileByte
            : ThermalProfile.Balanced;

        EventWaitHandle? cancelEvent = null;
        Process? parentProc = null;

        try
        {
            cancelEvent = EventWaitHandle.OpenExisting(cancelEventName);
            parentProc = Process.GetProcessById(parentPid);

            // Poll lightly on WaitOne(250ms) so either graceful cancel OR abrupt parent death wakes us up fast
            while (true)
            {
                if (cancelEvent.WaitOne(250))
                {
                    // Parent cleanly returned to Auto mode and asked watchdog to exit
                    return 0;
                }

                if (parentProc.HasExited)
                {
                    // Parent died unexpectedly (e.g. Task Manager End Task or native crash) while in manual fan mode!
                    LogWatchdog($"Parent PID {parentPid} exited unexpectedly while manual fan mode was active! Restoring BIOS Auto fan control...");
                    var wmi = new HpWmiClient();
                    bool ok = wmi.RestoreAutoFans(profile);
                    LogWatchdog($"Emergency Auto fan restore result: {ok} (Profile={profile})");
                    return 0;
                }
            }
        }
        catch (ArgumentException)
        {
            // Parent process already exited before we attached -> restore Auto immediately!
            LogWatchdog($"Parent PID {parentPid} already exited before watchdog attach! Restoring BIOS Auto fan control...");
            var wmi = new HpWmiClient();
            bool ok = wmi.RestoreAutoFans(profile);
            LogWatchdog($"Emergency Auto fan restore result: {ok}");
            return 0;
        }
        catch (Exception ex)
        {
            LogWatchdog($"Watchdog error: {ex.Message}. Attempting safety Auto fan restore.");
            try
            {
                new HpWmiClient().RestoreAutoFans(profile);
            }
            catch { }
            return 1;
        }
        finally
        {
            parentProc?.Dispose();
            cancelEvent?.Dispose();
        }
    }

    private static void LogWatchdog(string message)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "V-Helper");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "watchdog.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }
}
