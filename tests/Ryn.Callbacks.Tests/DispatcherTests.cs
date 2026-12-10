using FluentAssertions;
using Ryn.Core;
using Xunit;

namespace Ryn.Callbacks.Tests;

public sealed class DispatcherTests
{
    private static readonly WebViewNavigatingContext NavigatingContext = new(
        new Uri("https://example.test/next"),
        IsNewWindow: false,
        IsRedirect: false,
        IsUserInitiated: true);

    private static readonly WebViewNavigatedContext NavigatedContext = new(
        new Uri("https://example.test/next"));

    private static readonly WebViewDomReadyContext DomReadyContext = new(Window: null);

    private static readonly WebViewLoadStateChangedContext LoadContext = new(
        State: WebViewLoadState.Started,
        Url: new Uri("https://example.test/next"),
        Window: null);

    private static readonly WebViewPermissionRequestedContext PermissionContext = new(
        Permission: WebViewPermissionKind.Geolocation,
        Origin: new Uri("https://example.test"),
        Window: null);

    private static readonly IServiceProvider EmptyServices = new EmptyServiceProvider();

    [Fact]
    public void DispatchWebViewNavigating_NoRouters_AllowsNavigation()
    {
        var dispatcher = CreateDispatcher();

        var decision = dispatcher.DispatchWebViewNavigating(NavigatingContext);

        decision.Should().Be(NavigationDecision.Allow);
    }

    [Fact]
    public void DispatchWebViewNavigating_InvokesRoutersInRegistrationOrder()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(navigating: _ => { calls.Add("first"); return NavigationDecision.Allow; }),
            new RecordingRouter(navigating: _ => { calls.Add("second"); return NavigationDecision.Allow; }),
            new RecordingRouter(navigating: _ => { calls.Add("third"); return NavigationDecision.Allow; }));

        var decision = dispatcher.DispatchWebViewNavigating(NavigatingContext);

        decision.Should().Be(NavigationDecision.Allow);
        calls.Should().Equal("first", "second", "third");
    }

    [Fact]
    public void DispatchWebViewNavigating_BlockShortCircuitsRemainingRouters()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(navigating: _ => { calls.Add("first"); return NavigationDecision.Allow; }),
            new RecordingRouter(navigating: _ => { calls.Add("blocker"); return NavigationDecision.Block; }),
            new RecordingRouter(navigating: _ => { calls.Add("unreachable"); return NavigationDecision.Allow; }));

        var decision = dispatcher.DispatchWebViewNavigating(NavigatingContext);

        decision.Should().Be(NavigationDecision.Block);
        calls.Should().Equal("first", "blocker");
    }

    [Fact]
    public void DispatchWebViewNavigated_InvokesEveryRouterInRegistrationOrder()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(navigated: _ => calls.Add("first")),
            new RecordingRouter(navigated: _ => calls.Add("second")),
            new RecordingRouter(navigated: _ => calls.Add("third")));

        dispatcher.DispatchWebViewNavigated(NavigatedContext);

        calls.Should().Equal("first", "second", "third");
    }

    private static RynCallbackDispatcher CreateDispatcher(params IRynCallbackRouter[] routers)
    {
        return new RynCallbackDispatcher(routers, EmptyServices);
    }

    [Fact]
    public void DispatchWebViewDomReady_InvokesEveryRouterInRegistrationOrder()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(domReady: _ => calls.Add("first")),
            new RecordingRouter(domReady: _ => calls.Add("second")));

        dispatcher.DispatchWebViewDomReady(DomReadyContext);

        calls.Should().Equal("first", "second");
    }

    [Fact]
    public void DispatchWebViewLoadStateChanged_InvokesEveryRouterInRegistrationOrder()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(load: _ => calls.Add("first")),
            new RecordingRouter(load: _ => calls.Add("second")));

        dispatcher.DispatchWebViewLoadStateChanged(LoadContext);

        calls.Should().Equal("first", "second");
    }

    [Fact]
    public void DispatchWebViewPermissionRequested_NoGroupDecidesPermissions_Denies()
    {
        var dispatcher = CreateDispatcher(new RecordingRouter(navigated: _ => { }));

        var decision = dispatcher.DispatchWebViewPermissionRequested(PermissionContext);

        decision.Should().Be(WebViewPermissionDecision.Deny);
    }

    [Fact]
    public void DispatchWebViewPermissionRequested_GroupsWithoutPermissionCallbackAbstain()
    {
        var dispatcher = CreateDispatcher(
            new RecordingRouter(navigated: _ => { }),
            new RecordingRouter(permission: _ => WebViewPermissionDecision.Grant),
            new RecordingRouter(domReady: _ => { }));

        var decision = dispatcher.DispatchWebViewPermissionRequested(PermissionContext);

        decision.Should().Be(WebViewPermissionDecision.Grant);
    }

    [Fact]
    public void DispatchWebViewPermissionRequested_DenyShortCircuitsRemainingRouters()
    {
        var calls = new List<string>();
        var dispatcher = CreateDispatcher(
            new RecordingRouter(permission: _ => { calls.Add("first"); return WebViewPermissionDecision.Grant; }),
            new RecordingRouter(permission: _ => { calls.Add("deny"); return WebViewPermissionDecision.Deny; }),
            new RecordingRouter(permission: _ => { calls.Add("unreachable"); return WebViewPermissionDecision.Grant; }));

        var decision = dispatcher.DispatchWebViewPermissionRequested(PermissionContext);

        decision.Should().Be(WebViewPermissionDecision.Deny);
        calls.Should().Equal("first", "deny");
    }

    [Fact]
    public void DispatchWebViewPermissionRequested_AllGrant_Grants()
    {
        var dispatcher = CreateDispatcher(
            new RecordingRouter(permission: _ => WebViewPermissionDecision.Grant),
            new RecordingRouter(permission: _ => WebViewPermissionDecision.Grant));

        var decision = dispatcher.DispatchWebViewPermissionRequested(PermissionContext);

        decision.Should().Be(WebViewPermissionDecision.Grant);
    }

    private sealed class RecordingRouter(
        Func<WebViewNavigatingContext, NavigationDecision>? navigating = null,
        Action<WebViewNavigatedContext>? navigated = null,
        Action<WebViewDomReadyContext>? domReady = null,
        Action<WebViewLoadStateChangedContext>? load = null,
        Func<WebViewPermissionRequestedContext, WebViewPermissionDecision>? permission = null) : IRynCallbackRouter
    {
        public NavigationDecision OnWebViewNavigating(
            WebViewNavigatingContext context,
            IServiceProvider _) => navigating?.Invoke(context) ?? NavigationDecision.Allow;

        public void OnWebViewNavigated(
            WebViewNavigatedContext context,
            IServiceProvider _) => navigated?.Invoke(context);

        public void OnWebViewDomReady(
            WebViewDomReadyContext context,
            IServiceProvider _) => domReady?.Invoke(context);

        public void OnWebViewLoadStateChanged(
            WebViewLoadStateChangedContext context,
            IServiceProvider _) => load?.Invoke(context);

        public bool HandlesWebViewPermissionRequested => permission is not null;

        public WebViewPermissionDecision OnWebViewPermissionRequested(
            WebViewPermissionRequestedContext context,
            IServiceProvider _) =>
            permission?.Invoke(context)
            ?? throw new InvalidOperationException("A group without a permission callback must not be asked.");
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type _) => null;
    }
}
