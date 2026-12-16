using System.Runtime.InteropServices;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using NAudio.CoreAudioApi;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.SystemControl;

public sealed class WindowsSystemControl : ISystemControl
{
    private static MMDevice? Endpoint()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch (Exception ex)
        {
            Log.Warn("system", "No default audio endpoint: " + ex.Message);
            return null;
        }
    }

    public int? GetVolume()
    {
        using var d = Endpoint();
        return d is null ? null : (int)Math.Round(d.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
    }

    public bool SetVolume(int percent)
    {
        using var d = Endpoint();
        if (d is null) return false;
        d.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        if (percent > 0 && d.AudioEndpointVolume.Mute) d.AudioEndpointVolume.Mute = false;
        return true;
    }

    public bool? GetMuted()
    {
        using var d = Endpoint();
        return d?.AudioEndpointVolume.Mute;
    }

    public bool SetMuted(bool muted)
    {
        using var d = Endpoint();
        if (d is null) return false;
        d.AudioEndpointVolume.Mute = muted;
        return true;
    }

    public bool MediaKey(string action)
    {
        ushort vk = action switch { "next" => 0xB0, "previous" => 0xB1, "stop" => 0xB2, _ => 0xB3 };
        var inputs = new[]
        {
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_EXTENDEDKEY } } },
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP } } },
        };
        return SendInput(2, inputs, Marshal.SizeOf<INPUT>()) == 2;
    }
}
