using System.IO;
using System.Runtime.InteropServices;

namespace LiquidTimer.Desktop.Services;

/// <summary>Loops the bundled alarm.wav through winmm PlaySound while an alarm is active.</summary>
public sealed class AlarmPlayer
{
    private const uint SndAsync = 0x0001;
    private const uint SndLoop = 0x0008;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;

    public bool IsPlaying { get; private set; }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string? pszSound, IntPtr hmod, uint fdwSound);

    public void Start(bool soundEnabled)
    {
        Stop();
        if (!soundEnabled)
        {
            return;
        }
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "alarm.wav");
        if (!File.Exists(path))
        {
            return;
        }
        PlaySound(path, IntPtr.Zero, SndFilename | SndAsync | SndLoop | SndNoDefault);
        IsPlaying = true;
    }

    public void Stop()
    {
        if (!IsPlaying)
        {
            return;
        }
        PlaySound(null, IntPtr.Zero, 0);
        IsPlaying = false;
    }
}
