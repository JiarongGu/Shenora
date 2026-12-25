# A new app, file by file

> **A guide says HOW. The WHY lives in [DECISIONS.md](../DECISIONS.md) and is linked, never restated.**
> The same ground piece by piece, with what each option does: [getting-started.md](../getting-started.md). An app
> that exists already: [ADOPTION.md](../ADOPTION.md).

A whole app: one React page and one .NET assembly of logic, in a Windows window (WebView2), in a window on macOS and
Linux (the kit's Chromium), and on Android and iOS; then its first release, and the update to the second. Every file is
here, and there are no others: write them under a folder of your own, run the commands at the end of each step, and it runs.

`node devtools/dev.mjs consumer new` does exactly that with this page: it takes the files and the commands out of it and
builds them on packages of the working tree. So a snippet here that stops working stops a release.

```
MyApp/
  logic/       the app: modules the page calls. net10.0, and it knows no shell
  page/        what the user sees: React and @shenora/react
  windows/     the shell on Windows: WinForms and WebView2
  chromium/    the shell on macOS and Linux (and on Windows, for an app that ships its own engine)
  phone/       the shell on Android and iOS: MAUI
```

Take the shells you need and leave the others out: none references another. You need the .NET 10 SDK and Node 20 or
later, and for `phone/` what [step 5](#5-on-a-phone) names.

---

## 1. The logic

**`logic/MyApp.Logic.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Shenora" Version="0.25.0" />
  </ItemGroup>
</Project>
```

A module owns a name, and its routes answer by type. What it publishes reaches every page that listens; what it refuses
crosses as a code and its parameters, never as an exception's text.

**`logic/NotesModule.cs`**

```csharp
using Shenora;
using Shenora.Core.Events;
using Shenora.Core.Ipc;

namespace MyApp;

public sealed record Note(int Id, string Title);

public sealed class NotesModule(IEventBus events) : ModuleBase(events: events)
{
    private readonly List<Note> _notes = [];

    public override string ModuleName => "NOTES";

    protected override Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken) =>
        request.Type switch
        {
            "GET_ALL" => Task.FromResult<object?>(_notes.ToArray()),
            "ADD" => Task.FromResult<object?>(Add(context, PayloadHelper.GetRequiredValue<string>(request.Payload, "title"))),
            _ => throw UnknownType(request),
        };

    private Note Add(IModuleContext context, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ShenoraException("NOTE_EMPTY", "field", "title");
        var note = new Note(_notes.Count + 1, title.Trim());
        _notes.Add(note);
        context.Publish("ADDED", note);
        return note;
    }
}
```

---

## 2. The page

One page for every shell. Three things make it so: `base: './'`, since each shell serves it from an address of its own;
the bridge script in `index.html`, which only a phone has and [without which a phone's page is silent](mobile.md); and no
question anywhere about which shell it is.

**`page/package.json`**

```json
{
  "name": "myapp-page",
  "private": true,
  "version": "1.0.0",
  "type": "module",
  "scripts": {
    "dev": "vite --port 3901 --strictPort",
    "build": "tsc --noEmit && vite build"
  },
  "dependencies": {
    "react": "^19.1.0",
    "react-dom": "^19.1.0"
  },
  "devDependencies": {
    "@types/react": "^19.1.8",
    "@types/react-dom": "^19.1.6",
    "typescript": "^5.9.0",
    "vite": "^7.0.0"
  }
}
```

**`page/tsconfig.json`**

```json
{
  "compilerOptions": {
    "target": "ES2022",
    "lib": ["ES2022", "DOM", "DOM.Iterable"],
    "module": "ESNext",
    "moduleResolution": "bundler",
    "jsx": "react-jsx",
    "strict": true,
    "types": ["vite/client"],
    "noEmit": true,
    "isolatedModules": true
  },
  "include": ["src"]
}
```

**`page/vite.config.ts`**

```ts
import { defineConfig } from 'vite';

export default defineConfig({
  base: './',
  esbuild: { jsx: 'automatic' },
});
```

**`page/index.html`**

```html
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
    <title>My App</title>
    <!-- MAUI's bridge. Only a phone serves it; elsewhere it is a 404 that changes nothing. -->
    <script src="_framework/hybridwebview.js" vite-ignore></script>
  </head>
  <body>
    <div id="root"></div>
    <script type="module" src="/src/main.tsx"></script>
  </body>
</html>
```

**`page/src/notes.ts`**

```ts
import { BaseModuleService } from '@shenora/react';

export interface Note { id: number; title: string }

/** The routes of NotesModule, by the names it gives them, each with its payload. */
interface NoteRequests {
  GET_ALL: void;
  ADD: { title: string };
}

class NoteService extends BaseModuleService<NoteRequests> {
  constructor() { super('NOTES'); }
  add(title: string): Promise<Note> { return this.send('ADD', { payload: { title } }); }
}

export const notes = new NoteService();
```

**`page/src/main.tsx`**

```tsx
import { useEffect, useState, type FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import { getBridge, ShenoraError, useShenoraEvent, useShenoraQuery } from '@shenora/react';
import { notes, type Note } from './notes';

function App() {
  const { data, refetch } = useShenoraQuery<Note[]>('NOTES', 'GET_ALL');
  const [title, setTitle] = useState('');
  const [refused, setRefused] = useState('');
  const [shell, setShell] = useState('');
  useShenoraEvent<Note>('NOTES', 'ADDED', () => { void refetch(); });
  // The page is up: the host sends what it has kept for it from here on, and says what it is.
  useEffect(() => { void getBridge().notifyReady().then((info) => setShell(info?.name ?? '')); }, []);

  async function add(event: FormEvent) {
    event.preventDefault();
    try {
      await notes.add(title);
      setTitle('');
      setRefused('');
    } catch (error) {
      setRefused(error instanceof ShenoraError ? error.code : String(error));
    }
  }

  return (
    <main>
      <h1>Notes</h1>
      <form onSubmit={(event) => void add(event)}>
        <input value={title} onChange={(event) => setTitle(event.target.value)} aria-label="Title" />
        <button type="submit">Add</button>
      </form>
      {refused && <p role="alert">{refused}</p>}
      <ul>{data?.map((note) => <li key={note.id}>{note.title}</li>)}</ul>
      <footer>{shell}</footer>
    </main>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
```

```bash
cd page
npm install @shenora/react
npm install -D @shenora/cli
npm run build
```

Build the page before any shell: each takes it from `page/dist` as it is built.

---

## 3. On Windows

**`windows/MyApp.Windows.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWindowsForms>true</UseWindowsForms>
    <AssemblyName>MyApp</AssemblyName>
    <RootNamespace>MyApp</RootNamespace>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Shenora.Windows" Version="0.25.0" />
    <!-- What makes a release of it (step 6). Its own programs go beside the app, not into it. -->
    <PackageReference Include="Shenora.Launcher" Version="0.25.0" ExcludeAssets="native" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="10.0.0" />
    <ProjectReference Include="..\logic\MyApp.Logic.csproj" />
    <!-- The page, inside the app's assembly as MyApp.wwwroot.*. WithCulture: or a name like msg.fr.json leaves it. -->
    <EmbeddedResource Include="..\page\dist\**" Link="wwwroot\%(RecursiveDir)%(Filename)%(Extension)" WithCulture="false" />
  </ItemGroup>
</Project>
```

**`windows/Program.cs`**

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shenora;
using Shenora.Core.Ipc;
using Shenora.Core.WebView;
using Shenora.Windows;

namespace MyApp;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var builder = ShenoraApplication.CreateBuilder(new ShenoraApplicationOptions
        {
            Args = args,
            ApplicationName = "MyApp",
        });

        // Without a logger, a route's exception is told to nobody: the page only ever gets its code.
        builder.Services.AddLogging(logging => logging.AddConsole());
        builder.Services.AddSingleton(sp => new WebViewHostOptions
        {
            Environment = new WebViewEnvironmentOptions
            {
                UserDataFolder = sp.GetRequiredService<ShenoraPaths>().DataArea("webview2"),
            },
            VirtualHost = "myapp.local",
            ResourceProvider = new EmbeddedResourceProvider(new EmbeddedResourceProviderOptions
            {
                Assembly = typeof(Program).Assembly,
                ResourcePrefix = "MyApp.wwwroot",
            }),
            DevUrl = "http://localhost:3901",
        });
        builder.Services.AddIpcModule<NotesModule>();
        builder.Services.AddSingleton<Updates>();    // step 6
        builder.OnStarting(started => _ = Task.Run(started.Services.GetRequiredService<Updates>().FetchAsync));
        builder.Services.AddSingleton<MainForm>();
        builder.UseWindows(new WindowsHostOptions { MainForm = sp => sp.GetRequiredService<MainForm>() });

        using var app = builder.Build();
        app.Run();
    }
}
```

**`windows/MainForm.cs`**

```csharp
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Windows;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace MyApp;

internal sealed class MainForm : Form
{
    private readonly WebViewHost _host;
    private readonly WebViewIpcBridge _bridge;

    public MainForm(WebViewHostOptions options, IMessageDispatcher dispatcher, IEventBus events)
    {
        Text = "My App";
        ClientSize = new Size(900, 640);
        var web = new WebView2Control { Dock = DockStyle.Fill };
        Controls.Add(web);
        _host = new WebViewHost(web, options);
        // Before WebView2 starts: what a module publishes meanwhile is kept for the page from here on.
        _bridge = new WebViewIpcBridge(web, new WebViewIpcBridgeOptions
        {
            Dispatcher = dispatcher,
            EventBus = events,
            Shell = new ShellInfo { Name = "windows", Capabilities = [ShellCapability.FilePicker] },
        });
        Load += (_, _) => OpenPage();
    }

    private async void OpenPage()
    {
        try
        {
            await _host.InitializeAsync();
            _bridge.Attach();    // before Navigate, or the page's first messages are lost
            _host.Navigate();
        }
        catch (OperationCanceledException)
        {
            // The window was closed while WebView2 started: nothing failed.
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _bridge.Dispose();
        base.Dispose(disposing);
    }
}
```

```bash
dotnet run --project windows
```

---

## 4. On macOS and Linux

The kit's own Chromium, which runs on Windows too: an app that ships it needs neither `windows/` nor WebView2. A plain
frame here; a page that draws its own title bar, a splash and the rest are in
[getting-started's 2b](../getting-started.md#2b-a-window-on-macos-or-linux).

**`chromium/MyApp.Chromium.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <!-- The build lays the app out as MyApp, which starts this assembly. -->
    <AssemblyName>MyApp.App</AssemblyName>
    <RootNamespace>MyApp</RootNamespace>
    <!-- The machine that builds it; for another, `dotnet build chromium -r linux-x64`. -->
    <RuntimeIdentifier Condition="'$(RuntimeIdentifier)' == ''">$(NETCoreSdkRuntimeIdentifier)</RuntimeIdentifier>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Shenora.Chromium" Version="0.25.0" />
    <!-- What makes a release of it (step 6). Its own programs go beside the app, not into it. -->
    <PackageReference Include="Shenora.Launcher" Version="0.25.0" ExcludeAssets="native" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="10.0.0" />
    <ProjectReference Include="..\logic\MyApp.Logic.csproj" />
    <EmbeddedResource Include="..\page\dist\**" Link="wwwroot\%(RecursiveDir)%(Filename)%(Extension)" WithCulture="false" />
  </ItemGroup>
</Project>
```

**`chromium/Program.cs`**

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shenora;
using Shenora.Chromium;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Core.WebView;

namespace MyApp;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var builder = ShenoraApplication.CreateBuilder(new ShenoraApplicationOptions
        {
            Args = args,
            ApplicationName = "MyApp",
        });

        builder.UseChromium(new ChromiumHostOptions
        {
            ResourceProvider = new EmbeddedResourceProvider(new EmbeddedResourceProviderOptions
            {
                Assembly = typeof(Program).Assembly,
                ResourcePrefix = "MyApp.wwwroot",
            }),
            DevUrl = "http://localhost:3901",
            Window = new ChromiumWindowOptions
            {
                Title = "My App",
                Width = 900,
                Height = 640,
                Path = "index.html",
                FramelessChrome = false,
            },
            Shell = new ShellInfo { Name = "chromium", Capabilities = [ShellCapability.FilePicker] },
        });
        builder.Services.AddLogging(logging => logging.AddConsole());
        builder.Services.AddIpcModule<NotesModule>();
        builder.Services.AddSingleton<Updates>();    // step 6
        builder.OnStarting(started => _ = Task.Run(started.Services.GetRequiredService<Updates>().FetchAsync));

        using var app = builder.Build();
        app.Run();
    }
}
```

```bash
dotnet build chromium
```

Then start what the build laid out below `chromium/bin/Debug/net10.0/`: `osx-arm64/bundle/MyApp.app`, `linux-x64/MyApp`
or `win-x64\MyApp.exe`. The first build fetches the pinned CEF once per machine.

---

## 5. On a phone

Android builds on Windows, macOS and Linux with the `maui-android` workload, the Android SDK and a JDK 17 or later. An
iOS app needs a Mac with Xcode and the `maui-ios` workload; from Windows its code compiles, and `shenora ios … --host`
runs the rest on that Mac.

**`phone/MyApp.Phone.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net10.0-android;net10.0-ios</TargetFrameworks>
    <SupportedOSPlatformVersion Condition="$(TargetFramework.Contains('android'))">21.0</SupportedOSPlatformVersion>
    <SupportedOSPlatformVersion Condition="$(TargetFramework.Contains('ios'))">15.0</SupportedOSPlatformVersion>
    <!-- Both, or an emulator refuses the app a phone takes: INSTALL_FAILED_NO_MATCHING_ABIS. -->
    <RuntimeIdentifiers Condition="$(TargetFramework.Contains('android'))">android-x64;android-arm64</RuntimeIdentifiers>
    <OutputType>Exe</OutputType>
    <RootNamespace>MyApp</RootNamespace>
    <UseMaui>true</UseMaui>
    <SingleProject>true</SingleProject>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <ApplicationTitle>My App</ApplicationTitle>
    <ApplicationId>com.example.myapp</ApplicationId>
    <ApplicationDisplayVersion>1.0</ApplicationDisplayVersion>
    <ApplicationVersion>1</ApplicationVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Maui.Controls" Version="$(MauiVersion)" />
    <ProjectReference Include="..\logic\MyApp.Logic.csproj" />
    <MauiIcon Include="Resources\AppIcon\appicon.svg" Color="#14161A" />
    <MauiSplashScreen Include="Resources\AppIcon\appicon.svg" Color="#14161A" BaseSize="128,128" />
    <!-- The page: `shenora copy` puts it in Resources/Raw/wwwroot, and MAUI serves it from there. -->
    <MauiAsset Include="Resources\Raw\**" LogicalName="%(RecursiveDir)%(Filename)%(Extension)" />
  </ItemGroup>
  <ItemGroup Condition="$(TargetFramework.Contains('android'))">
    <PackageReference Include="Shenora.Android" Version="0.25.0" />
  </ItemGroup>
  <ItemGroup Condition="$(TargetFramework.Contains('ios'))">
    <PackageReference Include="Shenora.iOS" Version="0.25.0" />
  </ItemGroup>
</Project>
```

**`phone/MauiProgram.cs`**

```csharp
using Shenora;
using Shenora.Core.Ipc;
using Shenora.Mobile;

namespace MyApp;

public static class MauiProgram
{
    /// <summary>For the whole process: Android makes a new window for a changed font size, and this outlives it.</summary>
    public static ShenoraApplication Shenora { get; private set; } = null!;

    public static MauiApp CreateMauiApp()
    {
        var maui = MauiApp.CreateBuilder();
        maui.UseMauiApp<App>();
        var app = maui.Build();

        var builder = ShenoraApplication.CreateBuilder(new ShenoraApplicationOptions
        {
            ApplicationName = "MyApp",
            Paths = new ShenoraPathsOptions { ExplicitRoot = FileSystem.AppDataDirectory },
        });
        // Of this thread: Application.Current does not exist yet.
        var dispatcher = Dispatcher.GetForCurrentThread()!;
#if ANDROID
        builder.UseAndroid(dispatcher, ex => Console.WriteLine(ex));
#elif IOS
        builder.UseIOS(dispatcher, ex => Console.WriteLine(ex));
#endif
        builder.Services.AddIpcModule<NotesModule>();
        Shenora = builder.Build();
        return app;
    }
}
```

**`phone/App.cs`**

```csharp
using Shenora.Mobile;

namespace MyApp;

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage());
        window.Created += (_, _) => MauiProgram.Shenora.Start();
        window.Destroying += (_, _) =>
        {
            // Android ends a window to make it again, for a changed font size or language. The app goes on.
            if (!MobileWindowLifecycle.IsRecreating) MauiProgram.Shenora.Stop();
        };
        return window;
    }
}
```

**`phone/MainPage.cs`**

```csharp
using Shenora;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Mobile;

namespace MyApp;

public sealed class MainPage : ContentPage
{
    private readonly HybridWebView _web = new() { HybridRoot = "wwwroot", DefaultFile = "index.html" };
    private MobileIpcBridge? _bridge;

    public MainPage()
    {
        Content = _web;
        Loaded += (_, _) => OpenBridge();
        Unloaded += (_, _) =>
        {
            _bridge?.Dispose();    // it lets go of the web view too, or a changed font size ends the app
            _bridge = null;
        };
        OpenBridge();
    }

    private void OpenBridge()
    {
        if (_bridge is not null) return;
        var services = MauiProgram.Shenora.Services;
        _bridge = new MobileIpcBridge(_web, new MobileIpcBridgeOptions
        {
            Dispatcher = services.GetRequiredService<IMessageDispatcher>(),
            EventBus = services.GetRequiredService<IEventBus>(),
            Shell = new ShellInfo
            {
                Name = DeviceInfo.Current.Platform.ToString().ToLowerInvariant(),
                Capabilities = [ShellCapability.FilePicker],
            },
            Log = AppCallback.Logger(Console.WriteLine),
        });
        _bridge.Attach();
    }
}
```

**`phone/Resources/AppIcon/appicon.svg`**

```xml
<svg xmlns="http://www.w3.org/2000/svg" width="456" height="456" viewBox="0 0 456 456"><circle cx="228" cy="228" r="96" fill="#7FD1AE" /></svg>
```

**`phone/Platforms/Android/AndroidManifest.xml`**

```xml
<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application android:allowBackup="true" android:icon="@mipmap/appicon" android:supportsRtl="true" />
  <uses-permission android:name="android.permission.INTERNET" />
</manifest>
```

**`phone/Platforms/Android/MainApplication.cs`**

```csharp
using Android.App;
using Android.Runtime;

namespace MyApp;

[Application]
public class MainApplication(IntPtr handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
```

**`phone/Platforms/Android/MainActivity.cs`**

```csharp
using Android.App;
using Android.Content;
using Android.Content.PM;
using Shenora.Android;

namespace MyApp;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    /// <summary>What the kit's file dialogs answer through.</summary>
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        ActivityResultRelay.Deliver(requestCode, (int)resultCode, data);
        base.OnActivityResult(requestCode, resultCode, data);
    }
}
```

**`phone/Platforms/iOS/Program.cs`**

```csharp
using Foundation;
using Shenora.Mobile;
using UIKit;

namespace MyApp;

public static class Program
{
    private static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));
}

[Register(nameof(AppDelegate))]
public class AppDelegate : MauiUIApplicationDelegate
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    /// <summary>What lets the app hold an orientation: iOS asks the app's delegate, which a library cannot be.</summary>
    [Export("application:supportedInterfaceOrientationsForWindow:")]
    public UIInterfaceOrientationMask GetSupportedInterfaceOrientations(UIApplication application, UIWindow? forWindow) =>
        MobileWindowOrientation.SupportedInterfaceOrientations;
}
```

**`phone/Platforms/iOS/Info.plist`**

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>UIDeviceFamily</key>
  <array><integer>1</integer><integer>2</integer></array>
  <key>UIRequiredDeviceCapabilities</key>
  <array><string>arm64</string></array>
  <key>UISupportedInterfaceOrientations</key>
  <array>
    <string>UIInterfaceOrientationPortrait</string>
    <string>UIInterfaceOrientationLandscapeLeft</string>
    <string>UIInterfaceOrientationLandscapeRight</string>
  </array>
  <key>XSAppIconAssets</key>
  <string>Assets.xcassets/appicon.appiconset</string>
</dict>
</plist>
```

The CLI finds the app through one file, from any folder below it:

**`shenora.deploy.json`**

```json
{
  "project": "phone/MyApp.Phone.csproj",
  "iosTfm": "net10.0-ios",
  "androidTfm": "net10.0-android",
  "bundleId": "com.example.myapp",
  "webDir": "page/dist"
}
```

`copy` puts the built page into the app, and is run again after every build of the page:

```bash
cd page
npx shenora copy
npx shenora android build --configuration Debug
```

`npx shenora android deploy` puts it on the phone or emulator that is attached, and `npx shenora ios deploy` on an iPhone;
[Running on a phone](mobile.md) goes on from there. Keep `phone/Resources/Raw/wwwroot`, a build output, out of version
control.

---

## 6. Hand it out, and update it

On Windows and Linux; a phone's app updates through its store, and the kit has no update launcher for macOS. The app fetches
the next release while it runs, and a small native launcher, which starts the app, puts it in place at the next start.

**`logic/Updates.cs`**

```csharp
using Microsoft.Extensions.Logging;
using Shenora;
using Shenora.Engine.Update;

namespace MyApp;

/// <summary>Fetches the release that is served, where it is not the installed one. The launcher puts it in place at the next start.</summary>
public sealed class Updates(ShenoraPaths paths, ILogger<Updates> log)
{
    /// <summary>Where the releases are served, each in a folder named as it was made: win-x64, linux-x64.</summary>
    private const string Feed = "https://example.com/myapp/";

    public async Task FetchAsync()
    {
        var app = Path.Combine(paths.RootDir, "app");
        if (!File.Exists(Path.Combine(app, "manifest.json"))) return;    // a build, and not an installed release
        try
        {
            var stage = new UpdateStage(new UpdateStageOptions { Root = Path.Combine(paths.RootDir, ".update"), Log = log });
            if (stage.GetStatus().Pending) return;    // here already
            using var http = new HttpClient { BaseAddress = new Uri($"{Feed}{(OperatingSystem.IsWindows() ? "win" : "linux")}-x64/app/") };
            // What was lost or damaged since it was installed counts as not installed, and is fetched with the rest.
            await stage.FetchAsync(new Release(http), await stage.VerifyInstalledAsync(app));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "No release was fetched. The next start asks again.");
        }
    }

    private sealed class Release(HttpClient http) : IUpdateSource
    {
        public async Task<UpdateManifest> GetManifestAsync(CancellationToken cancellationToken = default) =>
            UpdateManifest.Parse(await http.GetStringAsync("manifest.json", cancellationToken));

        public Task<Stream> OpenAsync(ManifestFile file, CancellationToken cancellationToken = default) =>
            http.GetStreamAsync(string.Join('/', file.Path.Split('/').Select(Uri.EscapeDataString)), cancellationToken);
    }
}
```

A release is one command, for the shell you hand out on that OS. `--self-contained` gives the app a .NET of its own, so the
machine needs none; without it the launcher asks for .NET 10 where it is missing. A new release is the same command with a
higher version.

```bash
dotnet build windows -t:ShenoraRelease -p:Version=1.0.0
dotnet build chromium -t:ShenoraRelease -p:Version=1.0.0 --self-contained
```

It leaves the release below the project, in `bin/shenora-release/win-x64/` or `bin/shenora-release/linux-x64/`:

```
MyApp.exe            the launcher, under the app's name: what a person starts
app/                 the app, as published
app/manifest.json    every file of it, by its hash
```

- **Hand out the folder**, as an archive or through an installer. Install it where the person may write, such as
  `%LocalAppData%\Programs\MyApp`: updates go into it, and the app's `data/` is beside `app/`, which no update touches.
- **Point the shortcut at the launcher.** The stock one has no icon of yours: give the shortcut the icon of `app/MyApp.exe`, or
  [build a launcher of your own](../design/update.md#the-launchers-startup-screen-d94), with an icon and a startup screen, and name it in `ShenoraReleaseLauncher`.
- **A pin to the taskbar and a file association start `app/MyApp.exe` itself**, and take the update all the same: the app hands such a start to the
  launcher when one waits. An app that is open is left open, and updates at the first start after it has been closed.
- **Serve the folder** as static files at `Feed`, over https: a manifest says what a file must be, and nothing but the address says
  who wrote the manifest. The files go up first and `app/manifest.json` last. A copy that asks meanwhile finds a file that does not
  match, takes nothing, and asks again at its next start.
- **What is served is what installs take**, an older release too, and of it only the files that differ.
- **Sign before the manifest is made**, in a target of your own after `Publish` (on Chromium, after `ShenoraChromiumPublishLayout`):
  a file changed afterwards fails every update.
- **What goes wrong is mended by a later start.** A download that does not match is not used, and fetched again. An update that was cut short, by a
  power cut or a killed launcher, is finished by the launcher, and one that fails leaves the installed version. A file of `app/` that was
  lost or damaged is fetched again, as long as the app still starts.
- **An app that no longer starts is mended by a release:** delete `app/`, and unpack that release, the same or a newer one, over what is left. `data/` stays, and an
  update that waited for the old install is dropped where it does not fit. An installer does the same: have it delete `app/` before it copies.

To restart into an update at once, and what an installer has to know:
[Restarting into an update](file-updates.md#restarting-into-an-update-and-being-closed-by-an-installer).

---

## What next

- **Develop with a live page.** `npm run dev` in `page/`, then start a desktop shell with `DOTNET_ENVIRONMENT=Development`
  in its environment: it loads `DevUrl` in place of the page inside it.
- **More of the kit**, one capability at a time: [the guides](README.md), and [the packages page](../packages.md) for the
  shells' own options.
