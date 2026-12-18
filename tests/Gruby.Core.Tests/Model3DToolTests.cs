using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Gruby.Core.Tools;
using Gruby.Core.Tools.BuiltIn;
using Xunit;

namespace Gruby.Core.Tests;

public class Model3DToolTests
{
    private static ToolContext Ctx() => new()
    {
        Caller = ToolCaller.Live, CancellationToken = CancellationToken.None,
        Permissions = new Gruby.Core.Security.PermissionEngine(() => new Gruby.Core.Config.GrubySettings(), new Gruby.Core.Security.DenyAllConfirmationBroker()),
    };

    [Fact]
    public void Names_and_formats_are_sanitized()
    {
        Assert.Equal("coffee_mug", Model3DTool.SafeName("coffee mug"));
        Assert.Equal("evil", Model3DTool.SafeName("../../evil"));
        Assert.StartsWith("model_", Model3DTool.SafeName("///"));
        Assert.Equal(new[] { "glb", "stl", "step" }, Model3DTool.ParseFormats(".GLB, stl stp, glb", out var bad));
        Assert.Null(bad);
        Model3DTool.ParseFormats("glb,exe", out bad);
        Assert.Equal("exe", bad);
        Assert.Equal(new[] { "glb" }, Model3DTool.ParseFormats(null, out _));
    }

    [Fact]
    public void Blender_import_script_quotes_the_path_safely()
    {
        var s = Model3DTool.BlenderImport("glb", "C:\\Users\\me\\Gruby\\3D\\a\"b.glb")!;
        Assert.Contains("import_scene.gltf(filepath=\"C:\\\\Users\\\\me\\\\Gruby\\\\3D\\\\a\\u0022b.glb\")", s);
        Assert.Null(Model3DTool.BlenderImport("exe", "x.exe"));
        Assert.Equal("", Model3DTool.BlenderImport("blend", "x.blend"));
    }

    /// <summary>A stand-in engine: writes every --out / --render file and echoes the script, like Sculta does.</summary>
    private static string FakeEngine(string dir, int exit = 0)
    {
        var path = Path.Combine(dir, "fake-sculta.sh");
        File.WriteAllText(path, "#!/bin/sh\nscript=$(cat)\nwhile [ $# -gt 0 ]; do case \"$1\" in --out|--render) printf x > \"$2\"; shift;; esac; shift; done\n" +
                                $"echo \"OK parts=1 script=$script\"\nexit {exit}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public void Build_exports_files_and_returns_the_preview_image()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("gruby-3d-").FullName;
        try
        {
            var engine = FakeEngine(dir);
            var tool = Model3DTool.Create(new Model3DTool.Deps { OutputDir = () => Path.Combine(dir, "3D"), Sculta = () => new[] { engine }, Blender = () => null });
            var r = tool.Handler(new JsonObject { ["action"] = "build", ["script"] = "cube = box(1,1,1)", ["name"] = "cube", ["formats"] = "glb,stl,blend" }, Ctx()).GetAwaiter().GetResult();
            Assert.True(r.Ok, r.Error);
            Assert.Single(r.Images);
            Assert.Equal(new[] { "cube.glb", "cube.stl" }, r.Data!["files"]!.AsArray().Select(x => x!.GetValue<string>()));
            Assert.Contains("box(1,1,1)", r.Data["engine_output"]!.GetValue<string>());
            Assert.NotNull(r.Data["blend"]); // no Blender: said plainly, not faked

            var failing = Model3DTool.Create(new Model3DTool.Deps { OutputDir = () => Path.Combine(dir, "3D"), Sculta = () => new[] { FakeEngine(dir, exit: 3) }, Blender = () => null });
            var f = failing.Handler(new JsonObject { ["action"] = "build", ["script"] = "x = box(1,1,1) | cut(box(1,1,1))", ["name"] = "x" }, Ctx()).GetAwaiter().GetResult();
            Assert.False(f.Ok);
            Assert.Contains("Strict", f.Data!["hint"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Missing_engine_and_files_outside_the_folder_are_refused()
    {
        var dir = Directory.CreateTempSubdirectory("gruby-3d-").FullName;
        try
        {
            var launched = new List<ProcessStartInfo>();
            var tool = Model3DTool.Create(new Model3DTool.Deps { OutputDir = () => dir, Sculta = () => null, Blender = () => null, Launch = launched.Add });
            var r = tool.Handler(new JsonObject { ["action"] = "build", ["script"] = "a = box(1,1,1)" }, Ctx()).GetAwaiter().GetResult();
            Assert.False(r.Ok);
            Assert.Contains("Node.js", r.Error);
            var o = tool.Handler(new JsonObject { ["action"] = "open", ["file"] = "../../etc/passwd" }, Ctx()).GetAwaiter().GetResult();
            Assert.False(o.Ok);
            Assert.Empty(launched);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Runs the real engine through npx; opt-in (needs network the first time): GRUBY_SCULTA_IT=1.</summary>
    [Fact]
    public void Real_sculta_builds_a_model_when_enabled()
    {
        if (Environment.GetEnvironmentVariable("GRUBY_SCULTA_IT") != "1" || Model3DTool.FindSculta() is null) return;
        var dir = Directory.CreateTempSubdirectory("gruby-3d-").FullName;
        try
        {
            var tool = Model3DTool.Create(new Model3DTool.Deps { OutputDir = () => dir, Blender = () => null });
            var r = tool.Handler(new JsonObject
            {
                ["action"] = "build", ["name"] = "mug", ["formats"] = "glb,stl",
                ["script"] = "mug = cyl(0.04, 0.1, z0=0) | shell(0.004)\nhandle = torus(0.03, 0.006, rot=(90,0,0), at=(0.045,0,0.05))",
            }, Ctx()).GetAwaiter().GetResult();
            Assert.True(r.Ok, r.Error + " " + r.Data?.ToJsonString());
            Assert.True(new FileInfo(Path.Combine(dir, "mug.glb")).Length > 500);
            Assert.True(new FileInfo(Path.Combine(dir, "mug.stl")).Length > 500);
            Assert.Equal(0x89, r.Images.Single().Data[0]); // PNG
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
