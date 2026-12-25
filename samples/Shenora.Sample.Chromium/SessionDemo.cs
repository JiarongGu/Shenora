using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shenora.Chromium;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Sessions;
using Shenora.Sample.Logic;

namespace Shenora.Sample.Chromium;

/// <summary>
/// The browsers that are not the app's window (D91), over the same portable modules as the Windows sample: a co-browse pane
/// (<see cref="StreamModule"/>) and an off-screen render (<see cref="RenderProbe"/>). What only this shell can say is here:
/// the profiles, each ONE folder directly inside the shell's data folder, and what they may show. A session browser is
/// served nothing of the app's own in this shell, so they show a page on loopback, as a server-backed app's would be.
/// </summary>
internal sealed class SessionDemo : IDisposable
{
    private readonly RenderSessionPool _pool;
    private readonly PageServer _page = PageServer.Start();

    /// <summary>The co-browse pane's streams.</summary>
    public StreamModule Streams { get; }

    /// <summary>The profile the pane's browsers open.</summary>
    public string StreamProfile { get; }

    /// <summary>Map the demo's routes. Before the window opens, so the page's first request finds them.</summary>
    public SessionDemo(ShenoraApplication app, string module)
    {
        var host = app.Services.GetRequiredService<ChromiumSessionHost>();
        var dispatcher = app.Services.GetRequiredService<IMessageDispatcher>();
        // The page names the address, so the host decides: only the demo's own.
        Task<bool> MayNavigate(Uri uri, CancellationToken _) => Task.FromResult(uri.GetLeftPart(UriPartial.Authority) + "/" == _page.Origin);

        StreamProfile = InteractiveSession.ComposeProfileDirectory(host.ProfilesDirectory, "stream");
        Streams = new StreamModule(host, new SessionBrowserOptions { ProfileDirectory = StreamProfile, KeepAliveInBackground = true, Log = AppCallback.Logger(Console.WriteLine) },
            MayNavigate, app.Services.GetRequiredService<IEventBus>(), AppCallback.Logger(Console.WriteLine));
        dispatcher.MapModule(Streams);

        _pool = new RenderSessionPool(new RenderSessionPoolOptions
        {
            Host = host,
            Browser = new SessionBrowserOptions
            {
                ProfileDirectory = InteractiveSession.ComposeProfileDirectory(host.ProfilesDirectory, "render"),
                KeepAliveInBackground = true,
                Log = AppCallback.Logger(Console.WriteLine),
            },
            Capacity = 2,
            NavigationGuard = MayNavigate,
        });
        dispatcher.MapRenderProbe(_pool);
        dispatcher.MapModule(module, routes => routes.RouteAsync("SESSION_PAGE", (_, _) => Task.FromResult<object?>(new { Url = _page.Origin })));
    }

    public void Dispose()
    {
        Streams.PageGone();
        _pool.Dispose();
        _page.Dispose();
    }

    /// <summary>One page on localhost that keeps changing, so a stream of it has frames, and counts the clicks it is sent.</summary>
    private sealed class PageServer : IDisposable
    {
        private readonly HttpListener _listener = new();

        public string Origin { get; private init; } = "";

        public static PageServer Start()
        {
            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            var port = ((IPEndPoint)free.LocalEndpoint).Port;
            free.Stop();
            var server = new PageServer { Origin = $"http://localhost:{port}/" };
            server._listener.Prefixes.Add(server.Origin);
            server._listener.Start();
            _ = Task.Run(server.ServeAsync);
            return server;
        }

        private async Task ServeAsync()
        {
            var body = Encoding.UTF8.GetBytes("""
                <!doctype html><html><head><meta charset="utf-8"><title>Session demo</title></head>
                <body style="margin:2rem;background:#20303c;color:#e8e8e8;font:20px system-ui,sans-serif">
                <p id="now"></p><button id="b" style="font:inherit">clicked 0 times</button>
                <script>
                  let n = 0;
                  b.onclick = () => { b.textContent = `clicked ${++n} times`; };
                  setInterval(() => { now.textContent = new Date().toLocaleTimeString(); }, 500);
                </script></body></html>
                """);
            while (_listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                catch (HttpListenerException) when (_listener.IsListening) { /* that client went away */ }
                catch { return; }
            }
        }

        public void Dispose() => _listener.Close();
    }
}
