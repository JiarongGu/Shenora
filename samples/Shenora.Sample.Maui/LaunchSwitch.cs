namespace Shenora.Sample.Maui;

/// <summary>
/// One launch's choice, given from outside the app.
/// <para>
/// 🔴 <b>TWO TRIGGERS, because one of them only works on one shell.</b> <c>simctl</c> passes an environment variable to the
/// app it launches and <c>adb</c> has no equivalent, so an env-var-only switch is iOS-only. A FILE in the app's cache works
/// on both, and on Android is one <c>run-as</c> away:
/// <code>
/// SIMCTL_CHILD_SHENORA_SAMPLE_PROBES=off xcrun simctl launch booted &lt;bundle&gt;
/// adb shell "run-as &lt;bundle&gt; sh -c 'mkdir -p cache; echo off &gt; cache/probes'"
/// </code>
/// ⚠ Delete the file afterwards, or every later launch is switched too.
/// </para>
/// </summary>
internal static class LaunchSwitch
{
	/// <summary>The file a switch is read from: its name in kebab-case, in the app's cache.</summary>
	public static string FileOf(string name) => Path.Combine(FileSystem.CacheDirectory, name);

	/// <summary>The variable a switch is read from: <c>doc-from-disk</c> is <c>SHENORA_SAMPLE_DOC_FROM_DISK</c>.</summary>
	public static string VariableOf(string name) => "SHENORA_SAMPLE_" + name.ToUpperInvariant().Replace('-', '_');

	/// <summary>What this launch was told, or null when it was told nothing.</summary>
	public static string? Read(string name, Action<string> log)
	{
		var value = Environment.GetEnvironmentVariable(VariableOf(name));
		if (string.IsNullOrWhiteSpace(value))
		{
			try { value = File.Exists(FileOf(name)) ? File.ReadAllText(FileOf(name)) : null; }
			catch (Exception ex) { log($"SWITCH: could not read {FileOf(name)} ({ex.GetType().Name})"); }
		}
		return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
	}
}
