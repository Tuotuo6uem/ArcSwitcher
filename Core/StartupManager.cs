using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace ArcSwitcher.Core;

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "ArcSwitcher";
    private const string TaskName = "ArcSwitcher";

    public static bool IsAutoStartEnabled()
    {
        return IsScheduledTaskRegistered() || IsLegacyRunKeyEnabled();
    }

    /// <summary>
    /// Upgrades an existing HKCU\...\Run entry (from v0.1.0/v0.1.1) to a Windows Scheduled Task,
    /// and if a Scheduled Task already exists, ensures its executable path matches the running exe
    /// (in case the user moved or upgraded ArcSwitcher.exe).
    /// </summary>
    public static void SyncStartupRegistrationIfEnabled()
    {
        if (IsLegacyRunKeyEnabled())
        {
            if (TryCreateScheduledTask(highestPrivilege: true) ||
                TryCreateScheduledTask(highestPrivilege: false))
            {
                DeleteLegacyRunKey();
            }
            return;
        }

        if (IsScheduledTaskRegistered() && !DoesScheduledTaskMatchCurrentExe())
        {
            _ = TryCreateScheduledTask(highestPrivilege: true) ||
                TryCreateScheduledTask(highestPrivilege: false);
        }
    }

    private static bool DoesScheduledTaskMatchCurrentExe()
    {
        try
        {
            string currentExe = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(currentExe)) return true;

            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\" /XML")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return true;
            string xmlOut = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            if (proc.ExitCode != 0) return true;

            string escapedExe = SecurityElement.Escape(currentExe) ?? currentExe;
            return xmlOut.Contains($"<Command>{escapedExe}</Command>", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        if (enable)
        {
            if (TryCreateScheduledTask(highestPrivilege: true) ||
                TryCreateScheduledTask(highestPrivilege: false))
            {
                DeleteLegacyRunKey();
                return;
            }

            // Fallback to HKCU Run key only if Task Scheduler creation was declined or unavailable.
            SetLegacyRunKey();
        }
        else
        {
            DeleteScheduledTask();
            DeleteLegacyRunKey();
        }
    }

    public static string GetCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            File.Exists(processPath) &&
            !string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "ArcSwitcher.exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        return processPath ?? string.Empty;
    }

    private static bool IsScheduledTaskRegistered()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateScheduledTask(bool highestPrivilege)
    {
        string exePath = GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        string userId = WindowsIdentity.GetCurrent().Name;
        string runLevel = highestPrivilege ? "HighestAvailable" : "LeastPrivilege";

        string xml = BuildTaskXml(userId, exePath, workDir, runLevel);
        string tempXmlPath = Path.Combine(Path.GetTempPath(), $"ArcSwitcher_Task_{Guid.NewGuid():N}.xml");

        try
        {
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);

            bool isCurrentlyAdmin = IsCurrentProcessElevated();
            bool needsElevationPrompt = highestPrivilege && !isCurrentlyAdmin;

            var psi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\" /F")
            {
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = !needsElevationPrompt,
                UseShellExecute = needsElevationPrompt
            };

            if (needsElevationPrompt)
            {
                psi.Verb = "runas";
            }

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(15000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath)) File.Delete(tempXmlPath);
            }
            catch
            {
                // Ignore temp file cleanup failure.
            }
        }
    }

    private static void DeleteScheduledTask()
    {
        if (!IsScheduledTaskRegistered()) return;

        try
        {
            bool isAdmin = IsCurrentProcessElevated();
            var psi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F")
            {
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            };

            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);

            if (proc != null && proc.ExitCode != 0 && !isAdmin)
            {
                var elevatedPsi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F")
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using var elevatedProc = Process.Start(elevatedPsi);
                elevatedProc?.WaitForExit(10000);
            }
        }
        catch
        {
            // Ignore task deletion failures.
        }
    }

    private static string BuildTaskXml(string userId, string exePath, string workDir, string runLevel)
    {
        string escUser = SecurityElement.Escape(userId) ?? userId;
        string escExe = SecurityElement.Escape(exePath) ?? exePath;
        string escDir = SecurityElement.Escape(workDir) ?? workDir;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>ArcSwitcher - Windows Arc Wheel Alt+Tab Task Switcher</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escUser}</UserId>
                  <Delay>PT3S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>{runLevel}</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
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
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escExe}</Command>
                  <Arguments>--silent</Arguments>
                  <WorkingDirectory>{escDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLegacyRunKeyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void SetLegacyRunKey()
    {
        try
        {
            string exePath = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)) return;

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.SetValue(AppValueName, $"\"{exePath}\" --silent");
        }
        catch
        {
            // Ignore registry permission errors.
        }
    }

    private static void DeleteLegacyRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore registry permission errors.
        }
    }
}
