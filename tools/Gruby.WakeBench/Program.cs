using Gruby.Core.Audio;

// Wake-word benchmark: trains on train*.pcm (16 kHz s16le) and streams every other clip through the detector
// in 20 ms frames with background noise, exactly like the microphone path. Usage: dotnet run -- <dir> [sensitivity]
var dir = args[0];
double sens = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0.6;
var rnd = new Random(1);
byte[] Noise(int ms, double amp) { var b = new byte[ms * 32]; for (int i = 0; i < b.Length; i += 2) { short s = (short)(rnd.NextDouble() * 2 - 1) * 0 == 0 ? (short)((rnd.NextDouble() * 2 - 1) * amp) : (short)0; b[i] = (byte)s; b[i + 1] = (byte)(s >> 8); } return b; }
byte[] Gain(byte[] pcm, double g) { var o = new byte[pcm.Length]; for (int i = 0; i + 1 < pcm.Length; i += 2) { int s = (int)((short)(pcm[i] | pcm[i + 1] << 8) * g); s = Math.Clamp(s, -32768, 32767); o[i] = (byte)s; o[i + 1] = (byte)(s >> 8); } return o; }
byte[] Mix(byte[] pcm, double noiseAmp) { var o = (byte[])pcm.Clone(); for (int i = 0; i + 1 < o.Length; i += 2) { int s = (short)(o[i] | o[i + 1] << 8) + (int)((rnd.NextDouble() * 2 - 1) * noiseAmp); s = Math.Clamp(s, -32768, 32767); o[i] = (byte)s; o[i + 1] = (byte)(s >> 8); } return o; }

var work = Path.Combine(Path.GetTempPath(), "wakebench");
var det = new TemplateWakeWordDetector(work) { Sensitivity = sens };
var train = Directory.GetFiles(dir, "train*.pcm").OrderBy(f => f).Select(f => Mix(File.ReadAllBytes(f), 150)).ToList();
Console.WriteLine(det.Train(train).message + $"  threshold={det.Threshold:0.00}");
det.Start();

int fires = 0;
det.WakeWordDetected += _ => fires++;
var sw = System.Diagnostics.Stopwatch.StartNew(); long fed = 0;
int Run(byte[] clip)
{
    fires = 0;
    var stream = Noise(1000, 150).Concat(Mix(clip, 150)).Concat(Noise(1200, 150)).ToArray();
    for (int i = 0; i + 640 <= stream.Length; i += 640) det.Feed(stream[i..(i + 640)]);
    fed += stream.Length / 2;
    Thread.Sleep(0);
    return fires;
}
int tp = 0, pn = 0, fp = 0, nn = 0;
foreach (var f in Directory.GetFiles(dir, "*.pcm").Where(f => !Path.GetFileName(f).StartsWith("train")).OrderBy(f => f))
{
    var name = Path.GetFileNameWithoutExtension(f);
    var clip = File.ReadAllBytes(f);
    foreach (var (label, g) in new[] { ("", 1.0), ("(quiet x0.35)", 0.35) })
    {
        // wait out cooldown between clips
        typeof(TemplateWakeWordDetector).GetField("_cooldownUntil", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(det, DateTime.MinValue);
        int n = Run(Gain(clip, g));
        bool positive = name.StartsWith("pos");
        if (positive) { pn++; if (n > 0) tp++; } else { nn++; if (n > 0) fp++; }
        Console.WriteLine($"{(positive ? (n > 0 ? "hit " : "MISS") : (n > 0 ? "FALSE" : "ok  "))} {name} {label} fires={n}");
    }
}
Console.WriteLine($"\nRecall {tp}/{pn}   False alarms {fp}/{nn}   CPU {sw.Elapsed.TotalMilliseconds / (fed / 16000.0) / 10:0.00}% of one core (real-time ratio)");
