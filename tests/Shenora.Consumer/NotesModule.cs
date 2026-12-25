using System.Net;
using System.Net.Sockets;
using System.Text;
using Shenora;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Sessions;

namespace Notes;

public sealed record Note(int Id, string Title);

/// <summary>Where the profiles of the app's sessions go: the Chromium shell keeps them in one place only, so each host says.</summary>
public sealed record SessionProfiles(string Directory);

public sealed class NotesModule(ISessionHost sessions, SessionProfiles profiles, CommandLine line, Installation installation, IEventBus events)
    : ModuleBase(events: events)
{
    private readonly List<Note> _notes = [];

    public override string ModuleName => "NOTES";

    protected override async Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken)
    {
        switch (request.Type)
        {
            case "GET_ALL":
                return _notes.ToArray();

            case "ADD":
                return Add(context, PayloadHelper.GetRequiredValue<string>(request.Payload, "title"));

            // Slow enough for the page to replace its bridge meanwhile.
            case "IMPORT":
                await Task.Delay(500, cancellationToken);
                return Add(context, PayloadHelper.GetRequiredValue<string>(request.Payload, "title"));

            case "SIGN_IN":
                return new { Result = await SignInAsync(cancellationToken) };

            // How much of the app the page is to use.
            case "HOW":
                return new { Quick = line.Has("--quick") };

            // What the page found, for whoever started the app.
            case "REPORT":
                Console.WriteLine($"CONSUMER: {request.Payload}");
                return null;

            // The page has done its part: an update, a restart, the end, or nothing it has to do with.
            case "NEXT":
                return new { Next = await Driven.PageIsDoneAsync(line) ? "staying" : await installation.NextAsync(cancellationToken) };

            default:
                throw UnknownType(request);
        }
    }

    private Note Add(IModuleContext context, string title)
    {
        if (title.Length == 0) throw new ShenoraException("NOTE_EMPTY", "field", "title");
        var note = new Note(_notes.Count + 1, title);
        _notes.Add(note);
        context.Publish("ADDED", note);
        return note;
    }

    private async Task<string> SignInAsync(CancellationToken cancellationToken)
    {
        var session = new InteractiveSession(new InteractiveSessionOptions
        {
            Host = sessions,
            Browser = new SessionBrowserOptions { ProfileDirectory = InteractiveSession.ComposeProfileDirectory(profiles.Directory, "sign-in") },
            Title = "Sign in",
            RevealImmediately = false,
        });
        using var site = new TcpListener(IPAddress.Loopback, 0);
        site.Start();
        _ = ServeAsync(site);
        var result = await session.RunAsync(async (controller, token) =>
        {
            await controller.NavigateAsync($"http://127.0.0.1:{((IPEndPoint)site.LocalEndpoint).Port}/", token);
            return "signed in";
        }, cancellationToken);
        result.ThrowIfFailed();
        return result.Blob!;
    }

    /// <summary>The site to sign in to: one page, for every request, until the listener is disposed.</summary>
    private static async Task ServeAsync(TcpListener site)
    {
        try
        {
            // Not one after another: a browser opens a spare connection that asks for nothing while the session lasts, and where
            // that one was accepted first, the page waited behind it for the whole time limit.
            while (true) _ = AnswerAsync(await site.AcceptTcpClientAsync());
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // The session is over.
        }
    }

    private static async Task AnswerAsync(TcpClient client)
    {
        const string page = "<!doctype html><title>Sign in</title><p>welcome</p>";
        var answer = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {page.Length}\r\nConnection: close\r\n\r\n{page}");
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                if (await stream.ReadAsync(new byte[8192]) > 0) await stream.WriteAsync(answer);
            }
            catch (IOException)
            {
                // The browser let the connection go.
            }
        }
    }
}
