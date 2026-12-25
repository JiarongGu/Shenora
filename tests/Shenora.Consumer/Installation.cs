using Shenora;
using Shenora.Core.Shell;
using Shenora.Engine.Update;

namespace Notes;

/// <summary>
/// The app as it is installed: the kit's update launcher at the root, the app in <c>app\</c>, what it keeps in <c>data\</c>.
/// A new release is staged by <see cref="UpdateStage"/> while the app runs and applied by the launcher on the restart.
/// </summary>
public sealed class Installation(ShenoraPaths paths, CommandLine arguments, IShellLauncher shell)
{
    /// <summary>What comes after this run, once the page is done with it: started here, and the page then closes the app.</summary>
    public async Task<string> NextAsync(CancellationToken cancellationToken)
    {
        if (arguments.Value("--update-from") is { } release)
        {
            var installed = UpdateManifest.Parse(await File.ReadAllTextAsync(Path.Combine(paths.RootDir, "app", "manifest.json"), cancellationToken));
            var stage = new UpdateStage(new UpdateStageOptions { Root = Path.Combine(paths.RootDir, ".update") });
            var status = await stage.FetchAsync(new Release(release), installed, cancellationToken);
            if (!status.Pending) throw new InvalidOperationException("The release was not staged.");
            Restart(Path.Combine(paths.RootDir, OperatingSystem.IsWindows() ? "launcher.exe" : "launcher"), "--restarted --then-restart");
            return "updating";
        }
        if (arguments.Has("--then-restart"))
        {
            // As after a change of a setting that is read at the start. --restarted: the new process waits for this one to end.
            Restart(Environment.ProcessPath!, $"--app-root \"{paths.RootDir}\" --restarted");
            return "restarting";
        }
        return "closing";
    }

    private void Restart(string program, string line) =>
        shell.LaunchProcess(new ProcessLaunchOptions { ExecutablePath = program, Arguments = line });

    /// <summary>A release where a real app has a download: a folder, with its manifest beside the files.</summary>
    private sealed class Release(string folder) : IUpdateSource
    {
        public async Task<UpdateManifest> GetManifestAsync(CancellationToken cancellationToken = default) =>
            UpdateManifest.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "manifest.json"), cancellationToken));

        public Task<Stream> OpenAsync(ManifestFile file, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(File.OpenRead(Path.Combine(folder, file.Path)));
    }
}

/// <summary>The command line, for the services that read it.</summary>
public sealed class CommandLine(IReadOnlyList<string> arguments)
{
    public bool Has(string name) => arguments.Contains(name);

    public string? Value(string name) =>
        arguments.SkipWhile(argument => argument != name).Skip(1).FirstOrDefault();
}
