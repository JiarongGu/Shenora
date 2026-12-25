using System.Text.RegularExpressions;

namespace Shenora.Tests.Api;

/// <summary>
/// The MAUI sample's page imports the shipped client's files as they are, with no bundler. A file it does not carry,
/// or one that imports <c>react</c>, fails only on a device, where the page then has no client at all. It happened:
/// <c>transport.js</c> gained an import the app did not carry, and the page ran a stand-in of its own from then on.
/// </summary>
public class MauiSampleClientTests
{
    private static string RepoRoot()
    {
        var dir = Path.GetDirectoryName(typeof(MauiSampleClientTests).Assembly.Location);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Shenora.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Shenora.slnx not found above the test assembly.");
    }

    private static string Sample(params string[] path) =>
        File.ReadAllText(Path.Combine([RepoRoot(), "samples", "Shenora.Sample.Maui", .. path]));

    /// <summary>Read from the sources, since <c>dist/</c> is a build output that a fresh clone does not have.</summary>
    [Fact]
    public void Everything_the_page_imports_is_in_the_client_and_needs_no_bundler()
    {
        var page = Sample("Resources", "Raw", "wwwroot", "index.html");
        var left = new Queue<string>(Regex.Matches(page, @"import\('\./shenora/([\w.]+)\.js'\)").Select(m => m.Groups[1].Value));
        Assert.Contains("bridge", left);

        var seen = new HashSet<string>();
        var problems = new List<string>();
        while (left.TryDequeue(out var module))
        {
            if (!seen.Add(module)) continue;
            var source = Path.Combine(RepoRoot(), "src", "Shenora.React", "src", module + ".ts");
            if (!File.Exists(source)) { problems.Add($"{module}.js: the client has no such file"); continue; }

            // `import type` is gone from the built file; every other import is a request the page makes.
            foreach (Match import in Regex.Matches(File.ReadAllText(source),
                         @"^(?:import|export)\s(?!type\b)[^;]*?from\s+'([^']+)'", RegexOptions.Multiline))
            {
                var from = import.Groups[1].Value;
                if (Regex.Match(from, @"^\./([\w.]+)\.js$") is { Success: true } relative) left.Enqueue(relative.Groups[1].Value);
                else problems.Add($"{module}.js imports '{from}', which only a bundler resolves");
            }
        }

        Assert.True(problems.Count == 0, "The MAUI sample's page would have no client:\n  " + string.Join("\n  ", problems));
    }

    /// <summary>The whole folder, so an import the client gains is carried without an edit here.</summary>
    [Fact]
    public void The_app_carries_the_whole_built_client()
    {
        Assert.Contains(@"<MauiAsset Include=""..\..\src\Shenora.React\dist\*.js"" LogicalName=""wwwroot/shenora/%(Filename)%(Extension)"" />",
            Sample("Shenora.Sample.Maui.csproj"));
    }
}
