using System.Diagnostics;
using System.Security.Cryptography;
using Shenora.Engine.Update;

namespace Shenora.Tests.Io;

/// <summary>
/// <c>ShenoraRelease</c>, the target <c>Shenora.Launcher</c> puts into an app's build, through the REAL targets file and a real
/// <c>dotnet build</c> of a small app: what it lays out is what <see cref="UpdateManifest"/> reads, and it deletes nothing that is not its own.
/// </summary>
public sealed class ShenoraReleaseTests : IDisposable
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";
    private readonly string _root = Directory.CreateTempSubdirectory("shenora-release-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_release_is_the_launcher_under_the_apps_name_the_publish_and_a_manifest_of_every_file()
    {
        // A target after Publish is where an app signs its files: what it leaves is what the manifest has to speak of.
        Project("""
            <ItemGroup><Content Include="content/**" CopyToPublishDirectory="Always" LinkBase="content" /></ItemGroup>
            <Target Name="Sign" AfterTargets="Publish"><WriteLinesToFile File="$(PublishDir)signed.txt" Lines="signed" /></Target>
            """);
        Write("content/it's a café, 中文.txt", "one");
        Write("content/dropped later.txt", "two");
        Release("1.0.0");

        var release = Path.Combine(_root, "bin", "shenora-release", Rid());
        Assert.Equal("the launcher", File.ReadAllText(Path.Combine(release, "Notes" + Exe)));
        Assert.Equal(["Notes" + Exe], Directory.GetFiles(release).Select(Path.GetFileName));

        var first = Manifest(release);
        Assert.Equal("1.0.0", first.Version);
        Assert.Contains(first.Files, file => file.Path == "content/it's a café, 中文.txt");
        Assert.Contains(first.Files, file => file.Path == "signed.txt");
        Assert.Contains(first.Files, file => file.Path == "Notes" + Exe);
        AssertSpeaksOf(first, Path.Combine(release, "app"));

        // The next release: what the app no longer has is not in it, though the last one was made in the same folder.
        File.Delete(Path.Combine(_root, "content", "dropped later.txt"));
        // Made with the file a .NET 11 SDK leaves beside a Debug build: the build's, and nothing a user gets.
        Release("1.1.0", more: ["-p:ShenoraReleaseConfiguration=Debug", "-p:GenerateRuntimeConfigDevFile=true"]);
        Assert.True(File.Exists(Path.Combine(_root, "bin", "Debug", "net10.0", "Notes.runtimeconfig.dev.json")));
        var second = Manifest(release);
        Assert.Equal("1.1.0", second.Version);
        Assert.DoesNotContain(second.Files, file => file.Path.EndsWith(".runtimeconfig.dev.json"));
        AssertSpeaksOf(second, Path.Combine(release, "app"));
        var diff = ManifestDiff.Compute(first, second);
        Assert.Equal(["content/dropped later.txt"], diff.Removed);
        Assert.Empty(diff.Added);
    }

    [Fact]
    public void Into_a_folder_of_the_apps_choosing_only_an_app_folder_it_made_is_replaced()
    {
        Project("");
        // As a web app has one: a folder called app, with the manifest.json of a progressive web app.
        Write("dist/app/manifest.json", """{ "name": "somebody's page" }""");
        Write("dist/app/index.html", "somebody's page");
        Assert.Contains("is there already, with no manifest of a release in it", Release("1.0.0", expectSuccess: false, "-p:ShenoraReleaseDir=dist"));
        Assert.Equal("somebody's page", File.ReadAllText(Path.Combine(_root, "dist", "app", "index.html")));

        Directory.Delete(Path.Combine(_root, "dist", "app"), recursive: true);
        Write("dist/read me.txt", "the installer's");
        Release("1.0.0", expectSuccess: true, "-p:ShenoraReleaseDir=dist");
        Write("dist/app/left over.txt", "");
        Release("1.1.0", expectSuccess: true, "-p:ShenoraReleaseDir=dist");
        Assert.Equal("1.1.0", Manifest(Path.Combine(_root, "dist")).Version);
        Assert.False(File.Exists(Path.Combine(_root, "dist", "app", "left over.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "dist", "read me.txt")));
    }

    [Fact]
    public void What_could_not_be_started_or_updated_is_refused_by_name()
    {
        Project("""<ItemGroup><Content Include="manifest.json" CopyToPublishDirectory="Always" Condition="Exists('manifest.json')" /></ItemGroup>""");
        Assert.Contains("which the launcher would start. Set ShenoraReleaseApp", Release("1.0.0", expectSuccess: false, "-p:ShenoraReleaseApp=Other"));
        Write("manifest.json", "{}");
        Assert.Contains("publishes a manifest.json of its own", Release("1.0.0", expectSuccess: false));
        Assert.Contains("There is no launcher at", Release("1.0.0", expectSuccess: false, "-p:ShenoraReleaseLauncher=nowhere.exe"));
        // The stock launchers are for two RIDs: said before anything is published.
        Assert.Contains("has no launcher for osx-arm64", Release("1.0.0", expectSuccess: false, "-p:ShenoraReleaseLauncher=", "-p:RuntimeIdentifier=osx-arm64", "-p:UseAppHost=false"));
    }

    private void Project(string more)
    {
        Write("launcher.bin", "the launcher");
        Write("Program.cs", "System.Console.WriteLine();");
        Write("Notes.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ShenoraReleaseLauncher>$(MSBuildProjectDirectory)/launcher.bin</ShenoraReleaseLauncher>
              </PropertyGroup>
              {more}
              <Import Project="{TargetsFile()}" />
            </Project>
            """);
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static UpdateManifest Manifest(string release) => UpdateManifest.Parse(File.ReadAllText(Path.Combine(release, "app", "manifest.json")));

    /// <summary>Every file but the manifest itself, each with its size and its hash, and none that is not there.</summary>
    private static void AssertSpeaksOf(UpdateManifest manifest, string folder)
    {
        var there = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'))
            .Where(file => file != "manifest.json").Order(StringComparer.Ordinal);
        Assert.Equal(there, manifest.Files.Select(file => file.Path));
        Assert.All(manifest.Files, file =>
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, file.Path));
            Assert.Equal(bytes.Length, file.Size);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Sha256);
        });
    }

    private static string Rid() => (OperatingSystem.IsWindows() ? "win-" : "linux-") + System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    private string Release(string version, bool expectSuccess = true, params string[] more)
    {
        // Run from the test's own folder, not the app's: `dotnet` looks for global.json from where it runs, and outside the repository finds
        // the newest SDK of the machine.
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in (string[])["build", Path.Combine(_root, "Notes.csproj"), "-t:ShenoraRelease", $"-p:Version={version}", "-nologo", "-v:minimal", .. more]) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(3)), "the release was not made in 3 minutes");
        Assert.True((process.ExitCode == 0) == expectSuccess, $"the release exited {process.ExitCode}: {stdout.Result}{stderr.Result}");
        return stdout.Result + stderr.Result;
    }

    private static string TargetsFile()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Shenora.slnx"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new InvalidOperationException("Shenora.slnx not found above the test assembly."), "src", "Shenora.Launcher", "build", "Shenora.Launcher.targets");
    }
}
