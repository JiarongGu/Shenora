using System.Security.Cryptography;
using Shenora.Chromium.Host;
using Shenora.Engine.Update;

namespace Shenora.Tests.Linux;

/// <summary>
/// The staged update where a file needs permission to run and case counts in its name (<see cref="UpdateStage"/>, both halves in .NET).
/// The native launcher's half is the conformance harness's, over stages this same code writes.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class LinuxUpdateTests
{
    [Fact]
    public async Task An_updated_program_can_still_be_run_and_a_dropped_file_with_capitals_is_gone()
    {
        var root = Directory.CreateTempSubdirectory("shenora-update-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            Write(app, ("MyApp", "#!/bin/sh\necho v1\n"), ("MyApp.App.dll", "v1"), ("Old.Library.dll", "dropped"));
            File.SetUnixFileMode(Path.Combine(app, "MyApp"), (UnixFileMode)0b111_101_101);
            var installed = Manifest("1", app);
            File.WriteAllText(Path.Combine(app, "manifest.json"), installed.ToJson());

            // No permission on any of the release's files, as on a build machine that runs Windows.
            var release = Directory.CreateDirectory(Path.Combine(root, "release")).FullName;
            Write(release, ("MyApp", "#!/bin/sh\necho v2\n"), ("engine/MyApp-helper", "#!/bin/sh\necho helper\n"), ("MyApp.App.dll", "v2"));

            var stage = new UpdateStage(new UpdateStageOptions { Root = Path.Combine(root, ".update") });
            Assert.True((await stage.FetchAsync(new Folder(release, Manifest("2", release)), installed)).Pending);
            var outcome = await stage.ApplyAsync(app);

            Assert.True(outcome.Applied, outcome.Failure);
            Assert.Equal("v2", Run(Path.Combine(app, "MyApp")));
            Assert.Equal("helper", Run(Path.Combine(app, "engine", "MyApp-helper")));
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(app, "MyApp.App.dll")) & UnixFileMode.UserExecute);
            Assert.Equal(["Old.Library.dll"], outcome.Removed);
            Assert.False(File.Exists(Path.Combine(app, "Old.Library.dll")), "the dropped file is still installed");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_helper_that_lost_its_permission_to_an_older_update_gets_it_back_and_one_that_is_not_there_is_no_error()
    {
        var root = Directory.CreateTempSubdirectory("shenora-helper-").FullName;
        try
        {
            var helper = Path.Combine(root, "MyApp-helper");
            LinuxPlatform.KeepExecutable(helper);
            Write(root, ("MyApp-helper", "#!/bin/sh\necho helper\n"));
            LinuxPlatform.KeepExecutable(helper);
            Assert.Equal("helper", Run(helper));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Write(string folder, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    private static UpdateManifest Manifest(string version, string folder) => new()
    {
        Version = version,
        Files = [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(file => new ManifestFile
        {
            Path = Path.GetRelativePath(folder, file), Size = new FileInfo(file).Length, Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))),
        })],
    };

    private static string Run(string program)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program) { RedirectStandardOutput = true })!;
        var said = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return said;
    }

    // Streams, as a download: they carry no permissions.
    private sealed class Folder(string folder, UpdateManifest manifest) : IUpdateSource
    {
        public Task<UpdateManifest> GetManifestAsync(CancellationToken cancellationToken = default) => Task.FromResult(manifest);

        public Task<Stream> OpenAsync(ManifestFile file, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(File.OpenRead(Path.Combine(folder, file.Path)));
    }
}
