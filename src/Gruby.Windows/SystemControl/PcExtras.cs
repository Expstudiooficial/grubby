using System.Diagnostics;
using System.Runtime.InteropServices;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using Microsoft.Win32;

namespace Gruby.Windows.SystemControl;

/// <summary>Windows implementation of the pc_info / pc_control extras (Win32, registry, WMI via PowerShell, netsh).</summary>
public sealed class PcExtras : IPcExtras
{
    public int? GetBrightness()
    {
        var o = Run("powershell.exe", "-NoProfile -NonInteractive -Command \"(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness -ErrorAction Stop | Select-Object -First 1).CurrentBrightness\"");
        return int.TryParse(o?.Trim(), out var v) ? v : null;
    }

    public bool SetBrightness(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var o = Run("powershell.exe", "-NoProfile -NonInteractive -Command \"$m = Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods -ErrorAction Stop; " +
                                      $"Invoke-CimMethod -InputObject $m -MethodName WmiSetBrightness -Arguments @{{Timeout=1;Brightness={percent}}} -ErrorAction Stop | Out-Null; 'ok'\"");
        return o?.Trim() == "ok";
    }

    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public bool? GetDarkMode()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Personalize);
        return k?.GetValue("AppsUseLightTheme") is int v ? v == 0 : null;
    }

    public bool SetDarkMode(bool dark)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Personalize);
            k.SetValue("AppsUseLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
            k.SetValue("SystemUsesLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
            SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 1000, out _);
            return true;
        }
        catch (Exception ex) { Log.Warn("pc", "Theme change failed: " + ex.Message); return false; }
    }

    public (int percent, bool charging, int? minutesLeft)? Battery()
    {
        if (!GetSystemPowerStatus(out var s) || s.BatteryFlag == 128 || s.BatteryLifePercent == 255) return null;
        return (s.BatteryLifePercent, s.ACLineStatus == 1, s.BatteryLifeTime is > 0 and < 0x7FFFFFFF ? s.BatteryLifeTime / 60 : null);
    }

    public (long used, long total)? Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return null;
        return ((long)(m.ullTotalPhys - m.ullAvailPhys), (long)m.ullTotalPhys);
    }

    public bool MonitorOff() => PostMessage(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(2));

    public bool SetWallpaper(string imagePath) => SystemParametersInfo(0x0014, 0, imagePath, 0x01 | 0x02);

    public bool EmptyRecycleBin() => SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4) == 0;

    public IReadOnlyList<string> WifiNetworks()
    {
        var o = Run("netsh.exe", "wlan show networks mode=bssid");
        if (o is null) return Array.Empty<string>();
        var list = new List<string>();
        string? ssid = null;
        foreach (var raw in o.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
                ssid = line[(line.IndexOf(':') + 1)..].Trim();
            else if (ssid is not null && line.StartsWith("Signal", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
            {
                list.Add($"{(ssid.Length == 0 ? "(hidden)" : ssid)} ({line[(line.IndexOf(':') + 1)..].Trim()})");
                ssid = null;
            }
        }
        return list.Distinct().Take(25).ToList();
    }

    public IReadOnlyList<string> RecentFiles(int max)
    {
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            return new DirectoryInfo(dir).GetFiles("*.lnk")
                .OrderByDescending(f => f.LastWriteTime)
                .Take(max)
                .Select(f => $"{Path.GetFileNameWithoutExtension(f.Name)} ({f.LastWriteTime:d MMM HH:mm})")
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private static string? Run(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(8000)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (Exception ex) { Log.Warn("pc", $"{exe} failed: {ex.Message}"); return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    public (byte r, byte g, byte b)? PixelAt(int x, int y)
    {
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            uint c = GetPixel(dc, x, y);
            if (c == 0xFFFFFFFF) return null; // CLR_INVALID
            return ((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), (byte)((c >> 16) & 0xFF));
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr hdc, int x, int y);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SystemParametersInfo(uint action, uint param, string vparam, uint winIni);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? root, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr w, string l, uint flags, uint timeout, out IntPtr result);
}
