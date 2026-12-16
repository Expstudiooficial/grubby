namespace Gruby.Core.Audio;

/// <summary>Tiny synthesized UI sounds (24 kHz PCM16 for the speaker). No asset files.</summary>
public static class Earcons
{
    /// <summary>A soft rising two-note "bloop": played the moment Gruby hears his name, before Gemini connects.</summary>
    public static byte[] Wake(double volume = 0.16) => Notes(volume, (660, 0.075), (990, 0.11));

    private static byte[] Notes(double volume, params (double hz, double seconds)[] notes)
    {
        const int rate = 24000;
        var samples = new List<short>();
        foreach (var (hz, sec) in notes)
        {
            int n = (int)(rate * sec);
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / rate;
                double env = Math.Min(1, i / (rate * 0.006)) * Math.Exp(-3.2 * i / n); // quick attack, gentle decay
                double v = volume * env * (Math.Sin(2 * Math.PI * hz * t) + 0.25 * Math.Sin(4 * Math.PI * hz * t));
                samples.Add((short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue));
            }
        }
        var pcm = new byte[samples.Count * 2];
        for (int i = 0; i < samples.Count; i++) { pcm[i * 2] = (byte)samples[i]; pcm[i * 2 + 1] = (byte)(samples[i] >> 8); }
        return pcm;
    }
}
