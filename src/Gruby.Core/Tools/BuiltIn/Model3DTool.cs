using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>
/// 3D modeling through Sculta (github.com/wrong-nebula/sculta, GPL-3.0), a headless modeling engine with a compact pipe
/// language. Sculta always runs as a separate program (its native binary, or the pinned npm package through npx), so none of
/// its code is part of Gruby. Exports .glb/.stl/.obj/.3mf/.step, and .blend through a local Blender; renders a preview Gruby sees.
/// </summary>
public static class Model3DTool
{
    /// <summary>Pinned so an update can't change behaviour (or sneak in) without a Gruby release.</summary>
    public const string NpmPackage = "sculta-3d@0.4.7";
    internal static readonly string[] Formats = { "glb", "stl", "obj", "3mf", "step", "blend" };
    private static readonly string[] Views = { "quad", "iso", "front", "back", "left", "right", "top" };

    public sealed class Deps
    {
        public required Func<string> OutputDir { get; init; }
        /// <summary>Command line that runs Sculta (null = not installed). Default: <see cref="FindSculta"/>.</summary>
        public Func<IReadOnlyList<string>?> Sculta { get; init; } = FindSculta;
        public Func<string?> Blender { get; init; } = FindBlender;
        /// <summary>Starts a program (tests replace it). Default: Process.Start.</summary>
        public Action<ProcessStartInfo> Launch { get; init; } = psi => Process.Start(psi)?.Dispose();
    }

    public static ToolDefinition Create(Deps d) => new()
    {
        Name = "model_3d",
        Description =
            "Make 3D models and open them in Blender. You write a Sculta-Pipe script (a short declarative modeling language: Z-up, " +
            "metres, e.g. `mug = cyl(0.04, 0.1) | shell(0.004) | add(torus(0.03, 0.006, axis=y), at=(0.045,0,0.05))`). " +
            "action=spec: the language reference (call it once before your first build). action=build: run the script, export the " +
            "files (glb default; stl for 3D printing, obj, 3mf, step for CAD, blend needs Blender installed) and get a rendered preview " +
            "you can see: check it and fix the script until it looks right. action=open: open a built file in Blender (or the default " +
            "3D viewer). Files go to the Workspace\\3D folder.",
        Parameters = Schema.Object()
            .Str("action", "spec | build | open", required: true, enumValues: new[] { "spec", "build", "open" })
            .Str("script", "build: the Sculta-Pipe script. Every named part is exported together.")
            .Str("name", "build: file name without extension (letters, digits, - and _), e.g. \"coffee_mug\".")
            .Str("formats", "build: comma list of glb, stl, obj, 3mf, step, blend. Default glb.")
            .Str("view", "build: preview angle: quad (4 views, default), iso, front, back, left, right, top.", enumValues: Views)
            .Str("unit", "build: model unit m (default), cm, mm, in.", enumValues: new[] { "m", "cm", "mm", "in" })
            .Str("topic", "spec: optional detail topic: deform, curves, uv, remesh, scene.")
            .Str("file", "open: a file name from a build (or a full path inside the 3D folder).")
            .Build(),
        Timeout = TimeSpan.FromMinutes(4), // the first npx run downloads the package
        Handler = (a, ctx) => a.Str("action") switch
        {
            "spec" => SpecAsync(d, a.StrOrNull("topic"), ctx),
            "build" => BuildAsync(d, a, ctx),
            "open" => OpenAsync(d, a.StrOrNull("file"), ctx),
            _ => Task.FromResult(ToolResult.Fail("action must be spec, build or open.")),
        },
    };

    private static async Task<ToolResult> SpecAsync(Deps d, string? topic, ToolContext ctx)
    {
        if (await Prepare(d, ctx) is { } problem) return problem;
        var args = new List<string> { "spec" };
        if (!string.IsNullOrWhiteSpace(topic))
        {
            if (!Regex.IsMatch(topic, "^[a-z]{2,16}$")) return ToolResult.Fail("Unknown topic.");
            args.Add("--topic"); args.Add(topic);
        }
        var r = await RunAsync(d.Sculta()!, args, null, d.OutputDir(), null, ctx.CancellationToken).ConfigureAwait(false);
        return r.Exit == 0
            ? ToolResult.Success(new JsonObject { ["spec"] = Clip(r.Out, 6000) })
            : ToolResult.Fail("Sculta couldn't print its reference: " + Clip(r.Err + r.Out, 600));
    }

    private static async Task<ToolResult> BuildAsync(Deps d, JsonObject a, ToolContext ctx)
    {
        var script = a.StrOrNull("script");
        if (string.IsNullOrWhiteSpace(script)) return ToolResult.Fail("build needs a script.");
        if (script.Length > 60_000) return ToolResult.Fail("The script is too long (60,000 characters max).");
        var name = SafeName(a.StrOrNull("name"));
        var formats = ParseFormats(a.StrOrNull("formats"), out var bad);
        if (bad is not null) return ToolResult.Fail($"Unknown format “{bad}”. Use: {string.Join(", ", Formats)}.");
        var view = a.StrOrNull("view") is { } v && Views.Contains(v) ? v : "quad";
        var unit = a.StrOrNull("unit") is { } u && u is "m" or "cm" or "mm" or "in" ? u : "m";

        string? blender = null;
        if (formats.Contains("blend"))
        {
            blender = d.Blender();
            if (blender is null)
            {
                formats.Remove("blend");
                if (formats.Count == 0) formats.Add("glb");
            }
        }
        if (await Prepare(d, ctx) is { } problem) return problem;

        var dir = d.OutputDir();
        Directory.CreateDirectory(dir);
        var outputs = formats.Select(f => Path.Combine(dir, $"{name}.{f}")).ToList();
        var preview = Path.Combine(dir, $"{name}.preview.png");
        foreach (var f in outputs.Append(preview)) TryDelete(f); // a stale file must never look like a fresh result

        var args = new List<string> { "eval", "--scene", "--unit", unit, "--view", view, "--size", "640", "--render", preview };
        foreach (var o in outputs) { args.Add("--out"); args.Add(o); }
        args.Add("-");
        var env = blender is null ? null : new Dictionary<string, string> { ["BLENDER_BIN"] = blender };
        ctx.Progress?.Invoke("Building the 3D model…");
        var r = await RunAsync(d.Sculta()!, args, script, dir, env, ctx.CancellationToken).ConfigureAwait(false);

        var made = outputs.Where(File.Exists).Select(Path.GetFileName).ToList();
        var result = new JsonObject
        {
            ["engine_output"] = Clip(r.Out.Trim(), 3000),
            ["files"] = new JsonArray(made.Select(f => (JsonNode)f!).ToArray()),
            ["folder"] = dir,
        };
        if (r.Exit != 0)
        {
            result["error"] = Clip((r.Err + "\n" + r.Out).Trim(), 2000);
            result["hint"] = r.Exit == 3
                ? "Strict check failed: the shape isn't a clean closed solid (a boolean cut grazes a face, or parts only touch). Make cutters overlap fully and parts overlap a bit, then build again."
                : "Fix the script (action=spec shows the language) and build again.";
            return ToolResult.Fail($"Sculta reported a problem (exit {r.Exit}).", result);
        }
        if (made.Count < outputs.Count)
            result["missing"] = new JsonArray(outputs.Select(Path.GetFileName).Except(made).Select(f => (JsonNode)f!).ToArray());
        if (blender is null && a.StrOrNull("formats")?.Contains("blend") == true)
            result["blend"] = "Blender isn't installed, so no .blend file. The .glb opens in Blender, 3D Viewer and most 3D apps.";
        result["check"] = "Look at the preview: does it match what the user asked for (shape, proportions, details)? If not, fix the script and build again before saying it's done.";
        return File.Exists(preview)
            ? ToolResult.Success(result, new ImageData("image/png", await File.ReadAllBytesAsync(preview, ctx.CancellationToken).ConfigureAwait(false)))
            : ToolResult.Success(result);
    }

    private static async Task<ToolResult> OpenAsync(Deps d, string? file, ToolContext ctx)
    {
        if (string.IsNullOrWhiteSpace(file)) return ToolResult.Fail("open needs a file from a build.");
        var dir = Path.GetFullPath(d.OutputDir());
        var path = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(dir, file));
        if (!path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return ToolResult.Fail("Only files in the 3D folder can be opened here; use app(open) for anything else.");
        if (!File.Exists(path)) return ToolResult.Fail($"{Path.GetFileName(path)} doesn't exist. Build it first.");
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var blender = d.Blender();

        if (await ctx.RequireAsync("model_3d", RiskLevel.Low, $"Open {Path.GetFileName(path)} in {(blender is null ? "the default 3D app" : "Blender")}", "model_3d:open") is { } denied)
            return denied;

        ProcessStartInfo psi;
        if (blender is not null && BlenderImport(ext, path) is { } script)
        {
            psi = new ProcessStartInfo(blender) { UseShellExecute = false };
            if (ext != "blend") { psi.ArgumentList.Add("--python-expr"); psi.ArgumentList.Add(script); }
            else psi.ArgumentList.Add(path);
        }
        else psi = new ProcessStartInfo(path) { UseShellExecute = true };
        try { d.Launch(psi); }
        catch (Exception ex) { return ToolResult.Fail($"Couldn't open it: {ex.Message}"); }
        return ToolResult.Success(new JsonObject
        {
            ["opened"] = Path.GetFileName(path),
            ["with"] = blender is null ? "default app" : "Blender",
            ["note"] = "Blender takes a few seconds to start. Look at the screen to confirm it opened before saying so; once it's open you can drive it with look + mouse(mark=N) + keyboard shortcuts.",
        });
    }

    /// <summary>Python Blender runs to bring a mesh into a clean scene (the default cube goes).</summary>
    internal static string? BlenderImport(string ext, string path)
    {
        var p = JsonSerializer.Serialize(path); // a JSON string is a valid Python string literal
        var op = ext switch
        {
            "glb" or "gltf" => $"bpy.ops.import_scene.gltf(filepath={p})",
            "obj" => $"bpy.ops.wm.obj_import(filepath={p})",
            "stl" => $"bpy.ops.wm.stl_import(filepath={p})",
            "blend" => "",
            _ => null,
        };
        if (op is null) return null;
        if (op.Length == 0) return "";
        return "import bpy\nbpy.ops.object.select_all(action='SELECT')\nbpy.ops.object.delete()\n" + op + "\nbpy.ops.view3d.view_all() if bpy.context.area and bpy.context.area.type == 'VIEW_3D' else None";
    }

    /// <summary>Asks once before the first run (it may download the engine from npm), and says what to install when it's missing.</summary>
    private static async Task<ToolResult?> Prepare(Deps d, ToolContext ctx)
    {
        var cmd = d.Sculta();
        if (cmd is null)
            return ToolResult.Fail("The 3D engine isn't available: install Node.js (nodejs.org, free) so Gruby can run Sculta, or put Sculta's own sculta.exe on the PATH. Tell the user that in one sentence.");
        var viaNpm = cmd.Any(c => c.Contains("sculta-3d", StringComparison.Ordinal));
        return await ctx.RequireAsync("model_3d", RiskLevel.Low,
            viaNpm ? $"Run the open-source Sculta 3D engine ({NpmPackage} from npm; downloaded once)" : "Run the Sculta 3D engine", "model_3d:run").ConfigureAwait(false);
    }

    internal static string SafeName(string? name)
    {
        var s = Regex.Replace(name ?? "", "[^A-Za-z0-9_-]+", "_").Trim('_');
        if (s.Length > 48) s = s[..48];
        return s.Length == 0 ? "model_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") : s;
    }

    internal static List<string> ParseFormats(string? list, out string? bad)
    {
        bad = null;
        var result = new List<string>();
        foreach (var raw in (list ?? "glb").Split(',', ';', ' ').Select(x => x.Trim().TrimStart('.').ToLowerInvariant()).Where(x => x.Length > 0))
        {
            var f = raw == "gltf" ? "glb" : raw == "stp" ? "step" : raw;
            if (!Formats.Contains(f)) { bad = raw; return result; }
            if (!result.Contains(f)) result.Add(f);
        }
        if (result.Count == 0) result.Add("glb");
        return result;
    }

    internal sealed record RunResult(int Exit, string Out, string Err);

    internal static async Task<RunResult> RunAsync(IReadOnlyList<string> cmd, IEnumerable<string> args, string? stdin, string workDir,
        IDictionary<string, string>? env, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var psi = new ProcessStartInfo(cmd[0])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var c in cmd.Skip(1)) psi.ArgumentList.Add(c);
        foreach (var x in args) psi.ArgumentList.Add(x);
        psi.Environment["npm_config_update_notifier"] = "false";
        psi.Environment["NO_COLOR"] = "1";
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception ex) { return new RunResult(-1, "", "Couldn't start the 3D engine: " + ex.Message); }
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        try
        {
            if (stdin is not null) await p.StandardInput.WriteAsync(stdin.AsMemory(), ct).ConfigureAwait(false);
            p.StandardInput.Close();
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return new RunResult(p.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    /// <summary>Sculta's own binary on the PATH, else the pinned npm package through npx (needs Node.js).</summary>
    public static IReadOnlyList<string>? FindSculta()
    {
        bool win = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (OnPath(win ? "sculta.exe" : "sculta") is { } native) return new[] { native };
        if (win)
        {
            // npx is a .cmd script on Windows: run it through cmd with every argument passed separately.
            if (OnPath("npx.cmd") is not null && Environment.GetEnvironmentVariable("ComSpec") is { } comspec)
                return new[] { comspec, "/d", "/c", "npx.cmd", "--yes", NpmPackage };
            return null;
        }
        return OnPath("npx") is { } npx ? new[] { npx, "--yes", NpmPackage } : null;
    }

    /// <summary>BLENDER_BIN, blender on the PATH, or the usual install folders (Blender Foundation, Steam).</summary>
    public static string? FindBlender()
    {
        if (Environment.GetEnvironmentVariable("BLENDER_BIN") is { Length: > 0 } env && File.Exists(env)) return env;
        bool win = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (OnPath(win ? "blender.exe" : "blender") is { } onPath) return onPath;
        if (!win) return null;
        var candidates = new List<string>();
        foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(x => x.Length > 0))
        {
            var foundation = Path.Combine(pf, "Blender Foundation");
            if (Directory.Exists(foundation))
                candidates.AddRange(Directory.GetDirectories(foundation).OrderByDescending(VersionOf).Select(x => Path.Combine(x, "blender.exe")));
            candidates.Add(Path.Combine(pf, "Steam", "steamapps", "common", "Blender", "blender.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static Version VersionOf(string dir) =>
        Regex.Match(Path.GetFileName(dir), @"\d+(\.\d+)+") is { Success: true } m && Version.TryParse(m.Value, out var v) ? v : new Version(0, 0);

    private static string? OnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            try
            {
                var full = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(full)) return full;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException ex) { Log.Warn("model_3d", $"Couldn't remove old {Path.GetFileName(path)}: {ex.Message}"); }
    }
}
