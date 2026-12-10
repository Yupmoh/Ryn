using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Ryn.Plugins.Http;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>
/// http plugin acceptance over a real loopback server (HttpListener on a dedicated thread): SSRF
/// blocks on the resolved IP (including a host <em>name</em> that resolves to 127.0.0.1), redirect
/// escape (every hop re-checked), size limits, timeouts, the default-http-deny rule, and the
/// forbidden-header/cookie rules.
/// </summary>
public sealed class HttpFetchTests
{
    #region Test server

    internal sealed class TestServer : IDisposable
    {
        private readonly HttpListener _listener = new();

        /// <summary>The last request the server saw (written by the dedicated listener thread).</summary>
        public volatile CapturedRequest? LastRequest;

        /// <summary>Target for the <c>/redirect-to</c> route, set per test before fetching.</summary>
        public volatile string RedirectTarget = "/hello";

        /// <summary>Status code the <c>/redirect-to</c> route answers with (302 unless a test changes it).</summary>
        public volatile int RedirectStatus = 302;

        public readonly string UrlBase;

        internal sealed record CapturedRequest(
            string? Method, string? ContentType, string? Body, bool HadCookieHeader, bool HadAuthorization,
            string? UserAgent, string? ContentLanguage);

        // xunit runs test classes in parallel, and the managed HttpListener registers prefixes in a
        // process-global endpoint table — so port allocation must be serialized and unique for every
        // concurrently-live server.
        private static readonly object PortGate = new();
        private static int _nextPort = 46000;

        public TestServer()
        {
            lock (PortGate)
            {
                var port = Interlocked.Increment(ref _nextPort);
                UrlBase = $"http://127.0.0.1:{port}/";
                _listener.Prefixes.Add(UrlBase);
                _listener.Start();
            }
            new Thread(AcceptLoop) { IsBackground = true, Name = "ryn-http-test-server" }.Start();
        }


        // Blocking accept loop on the dedicated thread (GetContext unblocks when the listener stops).
        private void AcceptLoop()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return; // listener stopped
                }

                try
                {
                    Handle(context);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A failing handler must not kill the listener loop.
                }
            }
        }

        private void Handle(HttpListenerContext context)
        {
            var path = context.Request.Url!.AbsolutePath;
            if (path == "/slow-body")
            {
                // Headers and half the body right away, then a stall: only a deadline that covers the
                // body read (not just the response headers) can cut this off.
                context.Response.StatusCode = 200;
                context.Response.ContentLength64 = 10;
                context.Response.OutputStream.Write("hello"u8);
                context.Response.OutputStream.Flush();
                Thread.Sleep(3000);
                context.Response.OutputStream.Write("world"u8);
                context.Response.OutputStream.Close();
                return;
            }

            string? body = null;
            if (context.Request.HasEntityBody)
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                body = reader.ReadToEnd();
            }

            LastRequest = new CapturedRequest(
                context.Request.HttpMethod,
                context.Request.ContentType,
                body,
                context.Request.Headers["Cookie"] is not null,
                context.Request.Headers["Authorization"] is not null,
                context.Request.Headers["User-Agent"],
                context.Request.Headers["Content-Language"]);

            var (status, contentType, text, extraHeaders) = path switch
            {
                "/hello" => (200, "text/plain", "hello", null),
                "/echo" => (200, "application/octet-stream", body ?? "", null),
                "/cookie" => (200, "text/plain", "yum", new Dictionary<string, string> { ["Set-Cookie"] = "secret=value; HttpOnly" }),
                "/redirect-to" => Redirect(RedirectStatus, RedirectTarget.StartsWith("http", StringComparison.Ordinal) ? RedirectTarget : UrlBase + RedirectTarget.TrimStart('/')),
                "/redirect-loop" => Redirect(302, UrlBase + "redirect-loop"),
                "/slow" => Slow(),
                "/slow-redirect" => SlowRedirect(),
                _ => (404, "text/plain", "not found", null),
            };

            context.Response.StatusCode = status;
            context.Response.ContentType = contentType;
            if (extraHeaders is not null)
            {
                foreach (var (name, value) in extraHeaders)
                    context.Response.Headers[name] = value;
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.OutputStream.Close();
        }

        private static (int, string, string, Dictionary<string, string>?) Redirect(int status, string location) =>
            (status, "text/plain", "redirecting", new Dictionary<string, string> { ["Location"] = location });

        private static (int, string, string, Dictionary<string, string>?) Slow()
        {
            Thread.Sleep(3000);
            return (200, "text/plain", "late", null);
        }

        // Each hop is individually quick, but the chain as a whole is not.
        private (int, string, string, Dictionary<string, string>?) SlowRedirect()
        {
            Thread.Sleep(200);
            return Redirect(302, UrlBase + "slow-redirect");
        }

        public void Dispose()
        {
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Stopped listeners and concurrent global prefix teardown can throw; a test server
                // must not fail its test on the way out.
            }
        }
    }

    private static HttpOptions Options(TestServer server) => new()
    {
        AllowedSchemes = ["https", "http"],
        AllowedScopes =
        {
            $"{server.UrlBase}hello", $"{server.UrlBase}echo", $"{server.UrlBase}cookie", $"{server.UrlBase}redirect-to/**",
            $"{server.UrlBase}redirect-loop", $"{server.UrlBase}slow", $"{server.UrlBase}slow-body", $"{server.UrlBase}slow-redirect",
        },
        AllowPrivateNetworks = true,
    };

    #endregion

    internal static JsonElement Fetch(HttpFetchService service, string url, string? method = null,
        Dictionary<string, string>? headers = null, string? bodyText = null, string? responseType = null)
    {
        var request = new FetchRequest(url, method, headers, bodyText, null, responseType);
        return service.FetchAsync(request).AsTask().GetAwaiter().GetResult();
    }

    [Fact]
    public void Fetch_ReturnsStatusHeadersAndBody()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var result = Fetch(service, server.UrlBase + "hello");

        result.GetProperty("status").GetInt32().Should().Be(200);
        result.GetProperty("url").GetString().Should().Be(server.UrlBase + "hello");
        var headers = result.GetProperty("headers").EnumerateArray()
            .ToDictionary(h => h.GetProperty("name").GetString()!, h => h.GetProperty("value").GetString());
        headers.Keys.Should().Contain(k => k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase));
        result.GetProperty("body").GetProperty("text").GetString().Should().Be("hello");
    }

    [Fact]
    public void Fetch_PostsTextBodyWithContentType()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var result = Fetch(service, server.UrlBase + "echo", "POST",
            new Dictionary<string, string> { ["Content-Type"] = "text/plain" }, "payload-42");

        result.GetProperty("status").GetInt32().Should().Be(200);
        server.LastRequest.Should().NotBeNull();
        server.LastRequest!.Method.Should().Be("POST");
        server.LastRequest.Body.Should().Be("payload-42");
        server.LastRequest.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public void Fetch_ReturnsBase64BodyWhenRequested()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var result = Fetch(service, server.UrlBase + "hello", responseType: "base64");

        Convert.FromBase64String(result.GetProperty("body").GetProperty("base64").GetString()!)
            .Should().Equal(Encoding.UTF8.GetBytes("hello"));
    }

    [Fact]
    public void NonSuccessStatus_IsReturnedNotThrown()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.AllowedScopes.Add($"{server.UrlBase}missing");
        using var service = new HttpFetchService(options);

        var result = Fetch(service, server.UrlBase + "missing");
        result.GetProperty("status").GetInt32().Should().Be(404);
    }

    [Fact]
    public void DenyByDefault_WithoutScopes_NothingIsFetchable()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(new HttpOptions { AllowedSchemes = ["http"], AllowPrivateNetworks = true });

        var act = () => Fetch(service, server.UrlBase + "hello");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*deny-by-default*");
    }

    [Fact]
    public void OutOfScopeUrl_IsRejectedBeforeAnyConnection()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => Fetch(service, server.UrlBase + "outside/steal");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*not within any configured URL scope*");
        server.LastRequest.Should().BeNull(); // never reached the server
    }

    [Fact]
    public void Ssrf_LoopbackAddressLiteral_IsBlockedByDefault()
    {
        using var server = new TestServer();
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { "http://**" },
            AllowPrivateNetworks = false, // the default
        };
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, server.UrlBase + "hello");
        act.Should().Throw<HttpRequestException>().WithMessage("*SSRF*");
        server.LastRequest.Should().BeNull();
    }

    [Fact]
    public void Ssrf_PrivateNameResolvingToLoopback_IsBlockedOnTheResolvedIp()
    {
        // A "public-looking" host name that the resolver maps to 127.0.0.1 — the classic rebinding
        // setup. The guard must reject it because of the resolved IP, not the host name.
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { "http://api.rebind.example/**" },
            AllowPrivateNetworks = false,
        };
        options.AddressResolver = (host, _) => ValueTask.FromResult(new[] { IPAddress.Parse("127.0.0.1") });
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, "http://api.rebind.example/hello");
        act.Should().Throw<HttpRequestException>().WithMessage("*127.0.0.1*SSRF*");
    }

    [Fact]
    public void Ssrf_RealLocalhostName_IsBlockedByDefault()
    {
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { "http://localhost/**" },
            AllowPrivateNetworks = false,
        };
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, "http://localhost/hello");
        act.Should().Throw<HttpRequestException>().WithMessage("*SSRF*");
    }

    [Fact]
    public void Ssrf_PrivateNetworksAllowed_ReachLoopbackServer()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));
        Fetch(service, server.UrlBase + "hello").GetProperty("status").GetInt32().Should().Be(200);
    }

    [Fact]
    public void Redirect_EscapeToOutOfScopePath_IsBlocked()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        server.RedirectTarget = "/outside/steal";
        var act = () => Fetch(service, server.UrlBase + "redirect-to");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*scope*");
        // The redirect hop was blocked; only the original /redirect-to request arrived.
        server.LastRequest!.Body.Should().BeNull();
    }

    [Fact]
    public void Redirect_EscapeToDifferentHost_IsBlocked()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        server.RedirectTarget = "https://evil.example.com/steal";
        var act = () => Fetch(service, server.UrlBase + "redirect-to");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*scope*");
    }

    [Fact]
    public void Redirect_WithinScope_IsFollowedToTheTarget()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var result = Fetch(service, server.UrlBase + "redirect-to");
        result.GetProperty("status").GetInt32().Should().Be(200);
        result.GetProperty("url").GetString().Should().Be(server.UrlBase + "hello");
        result.GetProperty("body").GetProperty("text").GetString().Should().Be("hello");
    }

    [Fact]
    public void Redirect_Loop_ExceedsTheRedirectLimit()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.MaxRedirects = 3;
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, server.UrlBase + "redirect-loop");
        act.Should().Throw<HttpRequestException>().WithMessage("*Redirect limit*");
    }

    [Fact]
    public void ResponseOverSizeLimit_IsRejected()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.MaxResponseBytes = 2;
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, server.UrlBase + "hello");
        act.Should().Throw<HttpRequestException>().WithMessage("*MaxResponseBytes*");
    }

    [Fact]
    public void RequestOverSizeLimit_IsRejectedBeforeSending()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.MaxRequestBytes = 2;
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, server.UrlBase + "echo", "POST", null, "too-long-body");
        act.Should().Throw<ArgumentException>().WithMessage("*MaxRequestBytes*");
        server.LastRequest.Should().BeNull();
    }

    [Fact]
    public void SlowServer_TripsTheTimeout()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.Timeout = TimeSpan.FromMilliseconds(300);
        using var service = new HttpFetchService(options);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var act = () => Fetch(service, server.UrlBase + "slow");
        act.Should().Throw<TimeoutException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("Host", "evil.example.com")]
    [InlineData("Cookie", "session=stolen")]
    [InlineData("Connection", "close")]
    [InlineData("Content-Length", "999")]
    [InlineData("Origin", "https://evil.example.com")]
    [InlineData("Sec-Fetch-Site", "same-origin")]
    [InlineData("Proxy-Authorization", "Basic x")]
    [InlineData("Transfer-Encoding", "chunked")]
    public void ForbiddenHeaders_AreRejected(string header, string value)
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => Fetch(service, server.UrlBase + "hello",
            headers: new Dictionary<string, string> { [header] = value });
        act.Should().Throw<ArgumentException>().WithMessage("*forbidden header*");
    }

    [Fact]
    public void NoCookieJar_SetCookieIsNotReplayedOnSubsequentFetches()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var first = Fetch(service, server.UrlBase + "cookie");
        first.GetProperty("body").GetProperty("text").GetString().Should().Be("yum");

        // The response never carries Set-Cookie back to the page, and the next request carries no cookie.
        first.GetProperty("headers").EnumerateArray()
            .Should().NotContain(h => h.GetProperty("name").GetString()!.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase));

        Fetch(service, server.UrlBase + "cookie");
        server.LastRequest!.HadCookieHeader.Should().BeFalse();
    }

    [Fact]
    public void Authorization_IsKeptWithinAnOrigin_AndDroppedAcrossOrigins()
    {
        using var first = new TestServer();
        using var second = new TestServer();
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { $"{first.UrlBase}**", $"{second.UrlBase}**" },
            AllowPrivateNetworks = true,
        };
        using var service = new HttpFetchService(options);
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret" };

        // Same-origin redirect: the credential survives the hop.
        first.RedirectTarget = "/hello";
        Fetch(service, first.UrlBase + "redirect-to", "GET", headers);
        first.LastRequest!.HadAuthorization.Should().BeTrue(); // /redirect-to carried it
        second.LastRequest.Should().BeNull();

        // Cross-origin redirect: the credential is dropped before the second server is contacted.
        first.RedirectTarget = second.UrlBase + "hello";
        Fetch(service, first.UrlBase + "redirect-to", "GET", headers);
        second.LastRequest!.HadAuthorization.Should().BeFalse();
    }

    [Theory]
    [InlineData("2130706433")]          // decimal 127.0.0.1
    [InlineData("0x7f000001")]          // hex
    [InlineData("017700000001")]        // octal
    [InlineData("127.1")]               // short form
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]  // IPv4-mapped
    [InlineData("[64:ff9b::7f00:1]")]   // NAT64 form of 127.0.0.1
    public void Ssrf_AlternateLoopbackLiteralForms_AreBlocked(string host)
    {
        var options = new HttpOptions { AllowedSchemes = ["http"], AllowedScopes = { "http://**" } };
        using var service = new HttpFetchService(options);

        var act = () => Fetch(service, $"http://{host}:9/hello");
        act.Should().Throw<HttpRequestException>().WithMessage("*SSRF*");
    }

    [Fact]
    public void Ssrf_UnreachableFirstAnswer_FallsBackToTheNextCheckedAddress()
    {
        using var server = new RawHttpServer("hello");
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { $"http://dual-stack.test:{server.Port}/**" },
            AllowPrivateNetworks = true,
            // The listener is IPv4-only, so the IPv6 answer is refused and the IPv4 one must be tried.
            AddressResolver = (_, _) => ValueTask.FromResult(new[] { IPAddress.IPv6Loopback, IPAddress.Loopback }),
        };
        using var service = new HttpFetchService(options);

        Fetch(service, $"http://dual-stack.test:{server.Port}/hello").GetProperty("body").GetProperty("text").GetString()
            .Should().Be("hello");
    }

    [Fact]
    public void Timeout_CoversASlowResponseBody()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.Timeout = TimeSpan.FromMilliseconds(500);
        using var service = new HttpFetchService(options);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var act = () => Fetch(service, server.UrlBase + "slow-body");
        act.Should().Throw<TimeoutException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void Timeout_CoversTheWholeRedirectChain()
    {
        using var server = new TestServer();
        var options = Options(server);
        options.Timeout = TimeSpan.FromMilliseconds(700);
        options.MaxRedirects = 20;
        using var service = new HttpFetchService(options);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var act = () => Fetch(service, server.UrlBase + "slow-redirect");
        act.Should().Throw<TimeoutException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
    }

    [Theory]
    [InlineData(302, "POST", "GET", false)]
    [InlineData(301, "POST", "GET", false)]
    [InlineData(302, "PUT", "PUT", true)]
    [InlineData(303, "PUT", "GET", false)]
    [InlineData(303, "DELETE", "GET", false)]
    [InlineData(307, "POST", "POST", true)]
    [InlineData(308, "PATCH", "PATCH", true)]
    public void Redirect_RewritesTheMethodLikeFetch(int status, string method, string expectedMethod, bool bodyKept)
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));
        server.RedirectStatus = status;
        server.RedirectTarget = "/echo";

        var result = Fetch(service, server.UrlBase + "redirect-to", method,
            new Dictionary<string, string> { ["Content-Type"] = "text/plain" }, "payload");

        result.GetProperty("status").GetInt32().Should().Be(200);
        server.LastRequest!.Method.Should().Be(expectedMethod);
        if (bodyKept)
        {
            server.LastRequest.Body.Should().Be("payload");
            server.LastRequest.ContentType.Should().Be("text/plain");
        }
        else
        {
            server.LastRequest.Body.Should().BeNull();
            server.LastRequest.ContentType.Should().BeNull();
        }
    }

    [Fact]
    public void Redirect_ToAUrlWithCredentials_IsRejected()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));
        server.RedirectTarget = server.UrlBase.Replace("http://", "http://user:pw@", StringComparison.Ordinal) + "hello";

        var act = () => Fetch(service, server.UrlBase + "redirect-to");
        act.Should().Throw<ArgumentException>().WithMessage("*credentials*");
    }

    [Theory]
    [InlineData("X Bad")]
    [InlineData("Bad:Name")]
    [InlineData("Héader")]
    [InlineData("")]
    public void InvalidHeaderNames_AreRejected(string name)
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => Fetch(service, server.UrlBase + "hello", headers: new Dictionary<string, string> { [name] = "v" });
        act.Should().Throw<ArgumentException>().WithMessage("*not a valid HTTP header name*");
        server.LastRequest.Should().BeNull();
    }

    [Theory]
    [InlineData("a\r\nX-Injected: 1")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    public void HeaderValuesWithLineBreaks_AreRejected(string value)
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => Fetch(service, server.UrlBase + "hello", headers: new Dictionary<string, string> { ["X-Test"] = value });
        act.Should().Throw<ArgumentException>().WithMessage("*line break*");
        server.LastRequest.Should().BeNull();
    }

    [Fact]
    public void ContentHeaders_RideOnTheRequestBody()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        Fetch(service, server.UrlBase + "echo", "POST",
            new Dictionary<string, string> { ["Content-Type"] = "text/plain", ["Content-Language"] = "fr" }, "bonjour");

        server.LastRequest!.ContentLanguage.Should().Be("fr");
        server.LastRequest.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public void UserAgent_DefaultsToTheRynProductToken_AndThePageCanOverrideIt()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        Fetch(service, server.UrlBase + "hello");
        server.LastRequest!.UserAgent.Should().Be("Ryn.Http/1.0");

        Fetch(service, server.UrlBase + "hello", headers: new Dictionary<string, string> { ["User-Agent"] = "MyApp/2.0" });
        server.LastRequest!.UserAgent.Should().Be("MyApp/2.0");
    }

    [Fact]
    public void BodyTextAndBodyBase64Together_AreRejected()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => service.FetchAsync(new FetchRequest(server.UrlBase + "echo", "POST", null, "text", "Ymlu"))
            .AsTask().GetAwaiter().GetResult();
        act.Should().Throw<ArgumentException>().WithMessage("*not both*");
        server.LastRequest.Should().BeNull();
    }

    [Fact]
    public void UnknownResponseType_IsRejected()
    {
        using var server = new TestServer();
        using var service = new HttpFetchService(Options(server));

        var act = () => Fetch(service, server.UrlBase + "hello", responseType: "blob");
        act.Should().Throw<ArgumentException>().WithMessage("*responseType*");
    }

    [Fact]
    public void Head_IsNotHeldToTheResponseSizeLimit()
    {
        // A HEAD's Content-Length describes the resource, not a body that is sent.
        using var server = new RawHttpServer("hello");
        var options = new HttpOptions
        {
            AllowedSchemes = ["http"],
            AllowedScopes = { $"http://127.0.0.1:{server.Port}/**" },
            AllowPrivateNetworks = true,
            MaxResponseBytes = 2,
        };
        using var service = new HttpFetchService(options);

        var result = Fetch(service, $"http://127.0.0.1:{server.Port}/big-file", "HEAD");

        result.GetProperty("status").GetInt32().Should().Be(200);
        result.GetProperty("body").GetProperty("text").GetString().Should().BeEmpty();
    }
}

// xunit only discovers collection definitions on public types, hence the CA1515 suppression.
#pragma warning disable CA1515
[CollectionDefinition(nameof(ProcessWideProxyState), DisableParallelization = true)]
public sealed class ProcessWideProxyState;
#pragma warning restore CA1515

/// <summary>
/// Proxy bypass: a proxy resolves and connects to the destination itself, so the resolved-IP SSRF guard
/// would only see the proxy's address. http.fetch must therefore never use the process-wide default
/// proxy. Runs alone because it swaps the process-global <see cref="HttpClient.DefaultProxy"/>.
/// </summary>
[Collection(nameof(ProcessWideProxyState))]
public sealed class HttpProxyTests
{
    [Fact]
    public void DefaultProxy_IsNeverUsed_SoTheGuardSeesTheRealDestination()
    {
        using var target = new RawHttpServer("direct");
        using var proxy = new RawHttpServer("via proxy");
        var previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy(new Uri($"http://127.0.0.1:{proxy.Port}/"));
        try
        {
            var options = new HttpOptions
            {
                AllowedSchemes = ["http"],
                AllowedScopes = { $"http://direct.test:{target.Port}/**" },
                AllowPrivateNetworks = true,
                AddressResolver = (_, _) => ValueTask.FromResult(new[] { IPAddress.Loopback }),
            };
            using var service = new HttpFetchService(options);

            var result = HttpFetchTests.Fetch(service, $"http://direct.test:{target.Port}/hello");

            result.GetProperty("body").GetProperty("text").GetString().Should().Be("direct");
            proxy.Requests.Should().Be(0);
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }
}

/// <summary>
/// Minimal HTTP/1.1 responder on an ephemeral IPv4 loopback port that answers every request with a
/// fixed 200 body, whatever its Host header — for tests that reach the server through a host name.
/// </summary>
internal sealed class RawHttpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _response;
    private int _requests;

    public RawHttpServer(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        _response = [.. Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), .. bytes];
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(AcceptLoop) { IsBackground = true, Name = "ryn-raw-http-test-server" }.Start();
    }

    public int Port { get; }

    /// <summary>Requests answered so far.</summary>
    public int Requests => Volatile.Read(ref _requests);

    private void AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return; // listener stopped
            }

            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    int read;
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)
                           && (read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    Interlocked.Increment(ref _requests);
                    stream.Write(_response);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A failing connection must not kill the accept loop.
            }
        }
    }

    public void Dispose() => _listener.Dispose();
}
