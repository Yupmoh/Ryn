using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ryn.Core;
using Xunit;

namespace Ryn.Callbacks.Tests;

public sealed class GeneratedRouterTests
{
    [Fact]
    public void GeneratedRouter_RegistersAndDispatchesStaticAndInstanceCallbacks()
    {
        GeneratedCallbackHandlers.LastNavigatingContext = null;
        using var services = new ServiceCollection()
            .AddRynCallbacks()
            .AddGeneratedCallbackHandlers()
            .BuildServiceProvider();
        var dispatcher = services.GetRequiredService<RynCallbackDispatcher>();
        var navigating = new WebViewNavigatingContext(
            new Uri("https://example.test/blocked"),
            IsNewWindow: true,
            IsRedirect: false,
            IsUserInitiated: true);
        var navigated = new WebViewNavigatedContext(new Uri("https://example.test/landed"));

        var decision = dispatcher.DispatchWebViewNavigating(navigating);
        dispatcher.DispatchWebViewNavigated(navigated);

        decision.Should().Be(NavigationDecision.Block);
        GeneratedCallbackHandlers.LastNavigatingContext.Should().Be(navigating);
        var handler = services.GetRequiredService<GeneratedCallbackHandlers>();
        handler.NavigatedCalls.Should().Be(1);
        handler.LastNavigatedContext.Should().Be(navigated);
    }

    [Fact]
    public void GeneratedRouter_DispatchesLifecycleAndPermissionCallbacks()
    {
        GeneratedCallbackHandlers.LastDomReadyContext = null;
        GeneratedCallbackHandlers.LastLoadContext = null;
        GeneratedCallbackHandlers.LastPermissionContext = null;
        using var services = new ServiceCollection()
            .AddRynCallbacks()
            .AddGeneratedCallbackHandlers()
            .BuildServiceProvider();
        var dispatcher = services.GetRequiredService<RynCallbackDispatcher>();
        var domReady = new WebViewDomReadyContext(Window: null);
        var load = new WebViewLoadStateChangedContext(WebViewLoadState.Started, new Uri("ryn://app/index.html"), Window: null);
        var permission = new WebViewPermissionRequestedContext(
            WebViewPermissionKind.AudioCapture | WebViewPermissionKind.VideoCapture,
            new Uri("https://example.test"),
            Window: null);

        dispatcher.DispatchWebViewDomReady(domReady);
        dispatcher.DispatchWebViewLoadStateChanged(load);
        var decision = dispatcher.DispatchWebViewPermissionRequested(permission);

        decision.Should().Be(WebViewPermissionDecision.Deny);
        GeneratedCallbackHandlers.LastDomReadyContext.Should().Be(domReady);
        GeneratedCallbackHandlers.LastLoadContext.Should().Be(load);
        GeneratedCallbackHandlers.LastPermissionContext.Should().Be(permission);
    }

    [Fact]
    public void AddRynCallbacks_RegistersDispatcherHandlerDelegates()
    {
        using var services = new ServiceCollection()
            .AddRynCallbacks()
            .AddGeneratedCallbackHandlers()
            .BuildServiceProvider();

        var domReady = services.GetRequiredService<WebViewDomReadyHandler>();
        var load = services.GetRequiredService<WebViewLoadStateChangedHandler>();
        var permission = services.GetRequiredService<WebViewPermissionRequestedHandler>();

        var context = new WebViewDomReadyContext(Window: null);
        domReady(context);
        GeneratedCallbackHandlers.LastDomReadyContext.Should().Be(context);

        var loadContext = new WebViewLoadStateChangedContext(WebViewLoadState.Finished, new Uri("ryn://app/"), Window: null);
        load(loadContext);
        GeneratedCallbackHandlers.LastLoadContext.Should().Be(loadContext);

        var permissionContext = new WebViewPermissionRequestedContext(
            WebViewPermissionKind.Geolocation,
            new Uri("https://example.test"),
            Window: null);
        permission(permissionContext).Should().Be(WebViewPermissionDecision.Deny);
    }

    [Fact]
    public void AddRynCallbacks_WithoutPermissionCallback_LeavesPermissionRequestsToTheEngine()
    {
        using var services = new ServiceCollection()
            .AddRynCallbacks()
            .AddNavigationOnlyCallbacks()
            .BuildServiceProvider();

        services.GetServices<IRynCallbackRouter>().Should().ContainSingle()
            .Which.HandlesWebViewPermissionRequested.Should().BeFalse();
        services.GetService<WebViewPermissionRequestedHandler>().Should().BeNull();
    }

    [Fact]
    public void AddRynCallbacks_GroupWithPermissionCallback_DecidesPermissionRequests()
    {
        using var services = new ServiceCollection()
            .AddRynCallbacks()
            .AddNavigationOnlyCallbacks()
            .AddGeneratedCallbackHandlers()
            .BuildServiceProvider();

        services.GetServices<IRynCallbackRouter>()
            .Select(router => router.HandlesWebViewPermissionRequested)
            .Should().Equal(false, true);
        services.GetService<WebViewPermissionRequestedHandler>().Should().NotBeNull();
    }

    [Fact]
    public void AddRynCallbacks_WithoutAnyCallbackGroup_WarnsThatNoCallbackWillRun()
    {
        using var logs = new RecordingLoggerProvider();
        using var services = new ServiceCollection()
            .AddLogging(builder => builder.AddProvider(logs))
            .AddRynCallbacks()
            .BuildServiceProvider();

        // The application resolves the handler delegates at startup, which is what builds the dispatcher.
        _ = services.GetRequiredService<WebViewNavigatingHandler>();

        logs.Warnings.Should().ContainSingle()
            .Which.Should().Contain("services.Add<ClassName>()");
    }

    [Fact]
    public void AddRynCallbacks_WithRegisteredCallbackGroup_DoesNotWarn()
    {
        using var logs = new RecordingLoggerProvider();
        using var services = new ServiceCollection()
            .AddLogging(builder => builder.AddProvider(logs))
            .AddRynCallbacks()
            .AddGeneratedCallbackHandlers()
            .BuildServiceProvider();

        _ = services.GetRequiredService<WebViewNavigatingHandler>();

        logs.Warnings.Should().BeEmpty();
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Warnings);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    warnings.Add(formatter(state, exception));
            }
        }
    }
}

internal sealed class GeneratedCallbackHandlers
{
    internal static WebViewNavigatingContext? LastNavigatingContext { get; set; }

    internal static WebViewDomReadyContext? LastDomReadyContext { get; set; }

    internal static WebViewLoadStateChangedContext? LastLoadContext { get; set; }

    internal static WebViewPermissionRequestedContext? LastPermissionContext { get; set; }

    internal int NavigatedCalls { get; private set; }

    internal WebViewNavigatedContext? LastNavigatedContext { get; private set; }

    [RynCallback(RynCallbackKind.WebViewNavigating)]
    internal static NavigationDecision OnNavigating(WebViewNavigatingContext context)
    {
        LastNavigatingContext = context;
        return NavigationDecision.Block;
    }

    [RynCallback(RynCallbackKind.WebViewNavigated)]
    internal void OnNavigated(WebViewNavigatedContext context)
    {
        NavigatedCalls++;
        LastNavigatedContext = context;
    }

    [RynCallback(RynCallbackKind.WebViewDomReady)]
    internal static void OnDomReady(WebViewDomReadyContext context) => LastDomReadyContext = context;

    [RynCallback(RynCallbackKind.WebViewLoadStateChanged)]
    internal static void OnLoadStateChanged(WebViewLoadStateChangedContext context) => LastLoadContext = context;

    [RynCallback(RynCallbackKind.WebViewPermissionRequested)]
    internal static WebViewPermissionDecision OnPermissionRequested(WebViewPermissionRequestedContext context)
    {
        LastPermissionContext = context;
        return WebViewPermissionDecision.Deny;
    }
}

internal static class NavigationOnlyCallbacks
{
    [RynCallback(RynCallbackKind.WebViewNavigated)]
    internal static void OnNavigated(WebViewNavigatedContext context)
    {
    }
}
