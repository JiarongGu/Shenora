using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Shenora.Tests.Chromium;

/// <summary>
/// The macOS starter (D103) and the build agree on names no compiler checks: the screen's bundle, its two files and the app's flag. A
/// mismatch is a bundle that starts and shows nothing. Read from the sources, so it runs on any OS; what the starter DOES needs a Mac.
/// </summary>
public class ChromiumMacStarterContractTests
{
    private static string Read(string relative, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "src", relative));

    private static string Starter => Read("Shenora.Chromium/native/starter_mac.mm");
    private static string Targets => Read("Shenora.Chromium/build/Shenora.Chromium.targets");

    [Theory]
    [InlineData("startup-screen.txt")]
    [InlineData("startup-screen.png")]
    public void The_build_writes_the_files_the_screen_reads(string file)
    {
        Assert.Contains($"\"{file}\"", Starter);
        Assert.Contains($"Path.Combine(folder, \"{file}\")", Targets);
    }

    [Fact]
    public void The_build_names_the_screens_bundle_as_the_starter_looks_for_it()
    {
        Assert.Contains("kScreenSuffix[] = \" Startup Screen\"", Starter);
        Assert.Contains("<_ShenoraScreenName>$(_ShenoraAppExe) Startup Screen</_ShenoraScreenName>", Targets);
        Assert.Contains("/../Frameworks/", Starter);
        Assert.Contains("/Frameworks/$(_ShenoraScreenName).app</_ShenoraScreenBundle>", Targets);
    }

    [Fact]
    public void The_starter_passes_the_flag_the_app_reads() =>
        Assert.Contains($"kFlag[] = \"{Shenora.Core.Shell.StartupScreen.Flag}\"", Starter);

    [Fact]
    public void The_bundles_executable_is_the_starter_only_with_a_screen()
    {
        var bundle = XDocument.Parse(Targets).Descendants().Single(e => e.Name.LocalName == "Target" && (string?)e.Attribute("Name") == "_ShenoraChromiumMacBundle");
        var copies = bundle.Elements().Where(e => e.Name.LocalName == "Copy"
            && ((string?)e.Attribute("DestinationFiles") ?? "").Split(';')[0] == "$(_ShenoraContents)/MacOS/$(_ShenoraAppExe)").ToList();

        Assert.Equal(2, copies.Count);
        Assert.Contains(copies, c => (string?)c.Attribute("Condition") == "'$(ShenoraChromiumStartupScreen)' == ''" && !((string)c.Attribute("SourceFiles")!).Contains("Starter"));
        Assert.Contains(copies, c => (string?)c.Attribute("Condition") == "'$(ShenoraChromiumStartupScreen)' != ''" && ((string)c.Attribute("SourceFiles")!).Contains("$(ShenoraChromiumStarter)"));
    }
}
