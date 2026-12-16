using System.Diagnostics;
using Gruby.Core.Diagnostics;
using Microsoft.Win32;

namespace Gruby.App;

/// <summary>
/// Gruby.exe is its own installer: run from anywhere (e.g. Downloads), it copies itself to
/// %LOCALAPPDATA%\Programs\Gruby, adds Start Menu + "Apps &amp; features" entries (per-user, no admin), and starts
/// the installed copy. "Gruby.exe --uninstall" removes it again (your memories/settings stay unless you delete them).
/// </summary>
internal static class SelfInstaller
{
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Gruby");
    public static string InstalledExe => Path.Combine(InstallDir, "Gruby.exe");
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Gruby";

    /// <summary>Returns true when this process should exit (it handed over to the installed copy).</summary>
    public static bool InstallIfNeeded(string[] args)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(Path.GetFullPath(exe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase)) return false;
        if (args.Contains("--portable", StringComparer.OrdinalIgnoreCase)) return false;
        try
        {
            Directory.CreateDirectory(InstallDir);
            // Stop an older running copy so the file can be replaced.
            foreach (var p in Process.GetProcessesByName("Gruby").Where(p => p.Id != Environment.ProcessId))
                try { if (string.Equals(p.MainModule?.FileName, InstalledExe, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); } } catch { }
            File.Copy(exe, InstalledExe, overwrite: true);
            Gruby.Windows.Shell.StartMenuShortcut.Ensure(InstalledExe);
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Gruby");
                k.SetValue("Publisher", "Exp_studio");
                k.SetValue("DisplayVersion", typeof(SelfInstaller).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
                k.SetValue("DisplayIcon", InstalledExe);
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
                k.SetValue("NoModify", 1); k.SetValue("NoRepair", 1);
            }
            Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("install", "Self-install failed, running from here: " + ex.Message);
            return false;
        }
    }

    public static void Uninstall()
    {
        var ok = System.Windows.MessageBox.Show("Uninstall Gruby?\n\nYour memories and settings in %LOCALAPPDATA%\\Gruby and %APPDATA%\\Gruby are kept (delete those folders to remove them too).",
            "Gruby", System.Windows.MessageBoxButton.OKCancel) == System.Windows.MessageBoxResult.OK;
        if (!ok) return;
        foreach (var p in Process.GetProcessesByName("Gruby").Where(p => p.Id != Environment.ProcessId)) try { p.Kill(); } catch { }
        try { Gruby.Windows.Hotkeys.AutoStart.Set(false, InstalledExe); } catch { }
        try { File.Delete(Gruby.Windows.Shell.StartMenuShortcut.PathFor()); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        // The running exe can't delete itself: let cmd do it after we exit.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{InstallDir}\"")
            { CreateNoWindow = true, UseShellExecute = false });
    }
}
