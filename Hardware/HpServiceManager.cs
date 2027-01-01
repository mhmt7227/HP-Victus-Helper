using System.Diagnostics;
using System.ServiceProcess;

namespace VHelper.Hardware;

public sealed class HpServiceManager
{
    public static readonly string[] ManagedHpServices =
    [
        "HPOmenCap",
        "HPAppHelperCap",
        "HPDiagsCap",
        "HPNetworkCap",
        "HPSysInfoCap",
        "HpTouchpointAnalyticsService"
    ];

    public (int Running, int Total) GetCounts()
    {
        int running = 0;
        int total = 0;

        foreach (var name in ManagedHpServices)
        {
            try
            {
                using var sc = new ServiceController(name);
                var status = sc.Status;
                total++;
                if (status == ServiceControllerStatus.Running || status == ServiceControllerStatus.StartPending)
                    running++;
            }
            catch { }
        }

        return (running, total);
    }

    /// <summary>
    /// Stops all running HP/OMEN background services and sets them to Manual startup.
    /// NEVER uninstalls or deletes any service; fully reversible via StartAll().
    /// </summary>
    public int StopAll()
    {
        int affected = 0;
        foreach (var name in ManagedHpServices)
        {
            try
            {
                using var sc = new ServiceController(name);
                _ = sc.Status; // throws if service does not exist
                RunSc($"config \"{name}\" start= demand");

                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                {
                    sc.Stop();
                    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5)); } catch { }
                }
                affected++;
            }
            catch { }
        }
        return affected;
    }

    /// <summary>
    /// Restores HP/OMEN services to Automatic startup and starts them.
    /// </summary>
    public int StartAll()
    {
        int affected = 0;
        foreach (var name in ManagedHpServices)
        {
            try
            {
                using var sc = new ServiceController(name);
                _ = sc.Status;
                RunSc($"config \"{name}\" start= auto");

                if (sc.Status == ServiceControllerStatus.Stopped || sc.Status == ServiceControllerStatus.Paused)
                {
                    sc.Start();
                    try { sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5)); } catch { }
                }
                affected++;
            }
            catch { }
        }
        return affected;
    }

    private static void RunSc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
        }
        catch { }
    }
}
