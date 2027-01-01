using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace VHelper.Services;

/// <summary>
/// Manages elevated Windows logon autostart using Task Scheduler XML with RunLevel=HighestAvailable.
/// Unlike HKCU\...\Run (which silently fails for requireAdministrator apps), Task Scheduler starts V-Helper
/// elevated without UAC prompts, works on battery power, never stops when unplugging AC, and has no 72h limit.
/// </summary>
public sealed class StartupService
{
    public const string TaskName = "V-Helper_AutoStart";

    public bool IsEnabled()
    {
        try
        {
            var (exitCode, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildTaskXml(string exePath, string userId)
    {
        string escapedExe = SecurityElement.Escape(exePath);
        string escapedUser = SecurityElement.Escape(userId);

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts V-Helper (HP Victus Control Center) elevated at user logon.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escapedUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escapedUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public bool SetEnabled(bool enable)
    {
        try
        {
            if (enable)
            {
                string exePath = Environment.ProcessPath
                    ?? Process.GetCurrentProcess().MainModule?.FileName
                    ?? throw new InvalidOperationException("Executable path unavailable");

                string userId = WindowsIdentity.GetCurrent().Name;
                string xml = BuildTaskXml(exePath, userId);

                string tempXmlPath = Path.Combine(Path.GetTempPath(), $"vhelper_task_{Guid.NewGuid():N}.xml");
                try
                {
                    File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
                    var (code, _) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\" /F");
                    return code == 0;
                }
                finally
                {
                    try { if (File.Exists(tempXmlPath)) File.Delete(tempXmlPath); } catch { }
                }
            }
            else
            {
                RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "");
        string output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(3000);
        return (proc.ExitCode, output);
    }
}
