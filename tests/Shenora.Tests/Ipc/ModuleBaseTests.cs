using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shenora.Tests.TestSupport;
using Shenora.Core.Ipc;

namespace Shenora.Tests.Ipc;

public class ModuleBaseTests
{
    private sealed class EchoFacade() : ModuleBase
    {
        public override string ModuleName => "ECHO";

        protected override Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken) => request.Type switch
        {
            "PING" => Task.FromResult<object?>("pong"),
            "NONE" => Task.FromResult<object?>(null),
            "FAIL" => throw new ShenoraException("ECHO_FAILED", "reason", "test"),
            "BOOM" => throw new InvalidOperationException("secret detail"),
            _ => throw new ShenoraException(IpcErrorCodes.NoHandler),
        };
    }

    // An async route, where `return Done();` makes the task itself the answer, and one that forgets an await.
    private sealed class AsyncFacade() : ModuleBase
    {
        public override string ModuleName => "ASYNC";

        protected override async Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return request.Type == "DONE" ? Done() : Task.Delay(1, cancellationToken);
        }
    }

    [Fact]
    public async Task An_async_routes_Done_answers_nothing()
    {
        var response = await new AsyncFacade().HandleMessageAsync(IpcRequests.Create("ASYNC", "DONE"));

        Assert.True(response.Success);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task A_route_answering_with_a_task_it_never_awaited_is_an_error_not_the_tasks_fields()
    {
        var response = await new AsyncFacade().HandleMessageAsync(IpcRequests.Create("ASYNC", "FORGOT"));

        Assert.False(response.Success);
        Assert.Equal(IpcErrorCodes.UnknownError, response.Error!.Code);
    }

    private static IpcRequest Request(string type) => IpcRequests.Create("ECHO", type);

    [Fact]
    public async Task Wraps_route_result_in_a_success_response()
    {
        var response = await new EchoFacade().HandleMessageAsync(Request("PING"));

        Assert.True(response.Success);
        Assert.Equal("pong", response.Data);
    }

    [Fact]
    public async Task Null_route_result_is_a_success_without_data()
    {
        var response = await new EchoFacade().HandleMessageAsync(Request("NONE"));

        Assert.True(response.Success);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task Operation_exceptions_become_structured_errors()
    {
        var request = Request("FAIL");
        var response = await new EchoFacade().HandleMessageAsync(request);

        Assert.False(response.Success);
        Assert.Equal(request.Id, response.Id);
        Assert.Equal("ECHO_FAILED", response.Error!.Code);
        Assert.Equal("test", response.Error.Parameters!["reason"]);
    }

    [Fact]
    public async Task Unknown_exceptions_become_unknown_error_without_leaking_details()
    {
        var response = await new EchoFacade().HandleMessageAsync(Request("BOOM"));

        Assert.False(response.Success);
        Assert.Equal(IpcErrorCodes.UnknownError, response.Error!.Code);
        Assert.Equal(nameof(InvalidOperationException), response.Error.Parameters!["exceptionType"]);
        Assert.DoesNotContain("secret detail", IpcJson.Serialize(response));
    }

    [Fact]
    public async Task MapModule_routes_a_facade_by_its_module_name()
    {
        var dispatcher = new MessageDispatcher().MapModule(new EchoFacade());

        var handled = await dispatcher.DispatchAsync(new IpcRequest { Module = "echo", Type = "PING" });
        var other = await dispatcher.DispatchAsync(new IpcRequest { Module = "OTHER", Type = "PING" });

        Assert.True(handled.Success);
        Assert.Equal("pong", handled.Data);
        Assert.Equal(IpcErrorCodes.NoHandler, other.Error!.Code);
    }

    // What a route threw is the host's to know and nobody else's: the page gets a code and a type name. A module that
    // passed no logger, as every one in the documentation, used to keep it from the host as well.

    /// <summary>A module that logs a line of its own and throws, with the logger it is given, if any.</summary>
    private sealed class FailingFacade(ILogger? logger = null) : ModuleBase(logger)
    {
        public override string ModuleName => "FAILING";

        protected override Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken)
        {
            context.Logger.LogInformation("about to fail");
            throw new InvalidOperationException("secret detail");
        }
    }

    /// <summary>Every line logged, with what was thrown.</summary>
    private sealed class HostLog : ILogger<MessageDispatcher>
    {
        public string Text { get; private set; } = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Text += $"{logLevel} {formatter(state, exception)} {exception?.Message}\n";
    }

    private static async Task<string> HostLogOf(FailingFacade module)
    {
        var host = new HostLog();
        var dispatcher = new MessageDispatcher(host).MapModule(module);

        var response = await dispatcher.DispatchAsync(new IpcRequest { Module = "FAILING", Type = "ANY" });

        Assert.Equal(IpcErrorCodes.UnknownError, response.Error!.Code);
        Assert.DoesNotContain("secret detail", IpcJson.Serialize(response));
        return host.Text;
    }

    [Fact]
    public async Task What_a_route_threw_is_in_the_hosts_log_when_its_module_was_given_no_logger()
    {
        var log = await HostLogOf(new FailingFacade());

        Assert.Contains("secret detail", log);
        Assert.Contains("FAILING/ANY", log);
        Assert.Contains("about to fail", log);   // IModuleContext.Logger is the same one
    }

    [Fact]
    public async Task A_module_with_a_logger_of_its_own_keeps_to_it()
    {
        var own = new HostLog();

        var log = await HostLogOf(new FailingFacade(own));

        Assert.Contains("secret detail", own.Text);
        Assert.DoesNotContain("secret detail", log);
        Assert.DoesNotContain("about to fail", log);
    }

    [Fact]
    public async Task A_module_given_the_null_logger_stays_silent()
    {
        Assert.DoesNotContain("secret detail", await HostLogOf(new FailingFacade(NullLogger.Instance)));
    }

    [Fact]
    public async Task An_app_that_registers_logging_hears_what_a_registered_module_threw()
    {
        var host = new HostLog();
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<MessageDispatcher>>(host);
        services.AddSingleton<IIpcModule>(new FailingFacade());
        services.UseMessageDispatcher();
        using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<IMessageDispatcher>().DispatchAsync(new IpcRequest { Module = "FAILING", Type = "ANY" });

        Assert.Contains("secret detail", host.Text);
    }
}
