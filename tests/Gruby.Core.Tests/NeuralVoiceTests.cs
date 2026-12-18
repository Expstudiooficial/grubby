using System;
using System.Formats.Tar;
using System.IO;
using Gruby.Voice;
using ICSharpCode.SharpZipLib.BZip2;
using Xunit;

namespace Gruby.Core.Tests;

public class NeuralVoiceTests
{
    [Theory]
    [InlineData("Ahoj, teraz to otvorím.", true)]
    [InlineData("Jasné, ideme na to", true)]
    [InlineData("Okay, opening Spotify now.", false)]
    [InlineData("Gruby here!", false)]
    public void Picks_the_slovak_voice_for_slovak_text(string text, bool slovak) =>
        Assert.Equal(slovak, SherpaNeuralVoice.LooksSlovak(text));

    [Fact]
    public void Resample_keeps_duration_and_shape()
    {
        var x = new float[22050];
        for (int i = 0; i < x.Length; i++) x[i] = MathF.Sin(i * 0.01f);
        var y = SherpaNeuralVoice.Resample(x, 22050, 24000);
        Assert.Equal(24000, y.Length);
        Assert.InRange(y[12000], MathF.Sin(11025 * 0.01f) - 0.01f, MathF.Sin(11025 * 0.01f) + 0.01f);
        Assert.Same(x, SherpaNeuralVoice.Resample(x, 24000, 24000));
    }

    private static string MakeArchive(string dir, string entryName)
    {
        var path = Path.Combine(dir, "pack.tar.bz2");
        using var file = File.Create(path);
        using var bz = new BZip2OutputStream(file);
        using (var tar = new TarWriter(bz, TarEntryFormat.Pax, leaveOpen: true))
        {
            var e = new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(new byte[] { 1, 2, 3 }) };
            tar.WriteEntry(e);
        }
        return path;
    }

    [Fact]
    public void Unpack_extracts_files_and_refuses_paths_outside_the_folder()
    {
        var dir = Directory.CreateTempSubdirectory("gruby-voice-").FullName;
        try
        {
            var into = Path.Combine(dir, "out");
            Directory.CreateDirectory(into);
            SherpaNeuralVoice.Unpack(MakeArchive(dir, "voice/model.onnx"), into);
            Assert.Equal(3, new FileInfo(Path.Combine(into, "voice", "model.onnx")).Length);

            File.Delete(Path.Combine(dir, "pack.tar.bz2"));
            Assert.Throws<InvalidDataException>(() => SherpaNeuralVoice.Unpack(MakeArchive(dir, "../evil.txt"), into));
            Assert.False(File.Exists(Path.Combine(dir, "evil.txt")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Missing_voice_returns_null_without_downloading_when_auto_install_is_off()
    {
        var dir = Directory.CreateTempSubdirectory("gruby-voice-").FullName;
        try
        {
            using var v = new SherpaNeuralVoice(dir, new System.Net.Http.HttpClient(), () => 18, () => 1f, autoInstall: () => false);
            Assert.False(v.IsReady);
            Assert.Null(v.SpeakAsync("Hello there.", default).GetAwaiter().GetResult());
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
