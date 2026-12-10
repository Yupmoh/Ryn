# HTTP plugin (`Ryn.Plugins.Http`)

Lets your pages call remote APIs from JavaScript without CORS friction — through the host process,
under an explicit, deny-by-default URL scope policy you control. Pure C#, NativeAOT-safe.

```bash
dotnet add package Ryn.Plugins.Http
```

```csharp
services.AddRynHttp(http =>
{
    http.AllowedScopes.Add("https://api.example.com/**"); // or declare the scopes in ryn.json only
    // http.AllowedSchemes      -> ["https"] by default; add "http" to reach plain-HTTP servers
    // http.AllowPrivateNetworks -> false: loopback/RFC1918/link-local (resolved IP) is blocked
    // http.MaxRedirects        -> 10, re-validated per hop
    // http.Timeout             -> 30 s for the whole fetch
    // http.MaxRequestBytes     -> 10 MiB
    // http.MaxResponseBytes    -> 10 MiB
});
```

In `ryn.json` (denied unless the `fetch` command is granted *and* a scope matches):

```json
{
  "capabilities": {
    "http": {
      "allow": ["fetch"],
      "urlScope": ["https://api.example.com/**", "https://*.example.com:8443/*"]
    }
  }
}
```

## URL scopes

Scopes are full-URL globs matched against the normalized request URL:

- scheme and host lowercase, default ports stripped (`https://x:443/...` matches a scope written as
  `https://x/**`), and an empty path becomes `/`;
- the path is the *effective* path: dot segments are resolved and percent-encoded separators
  (`%2F`, `%5C`) are decoded first, because many servers and reverse proxies decode them before
  routing — `/v1/a%2F..%2F..%2Fadmin` is judged as `/admin`, not as something under `/v1/`;
- the query string is not part of the match — it never changes which host or resource is
  contacted — so `https://api.example.com/v1/users` also allows `...?page=2`.

Glob semantics are the framework's: `*` matches within one segment (no `/`), `**` across segments,
and the match is case-insensitive. Host wildcards work because the host contains no separator —
`https://*.example.com/**` covers every subdomain but not `example.com.evil.io`. Ports must be
written literally in the pattern (or covered by a host-side `*`). URLs that embed credentials
(`https://user:pass@host/`) are rejected outright, as in the browser's `fetch()`; send an
`Authorization` header instead.

Deny-by-default rules:

- With no scopes configured (neither C# nor `ryn.json`), every fetch is rejected.
- `ryn.json` alone is enough: its `urlScope` entries are used when the C# options set none.
- When both declare scopes, `ryn.json` is the ceiling: a fetch must match a C# scope *and* a
  `ryn.json` scope.
- An empty `"urlScope": []` in `ryn.json` is an explicit deny-all that overrides the C# scopes.
- Each redirect hop is re-checked against the scheme allowlist and the scopes before it is followed.

## SSRF protection

Private, loopback, and link-local destinations are blocked by default — checked on the **resolved
IP address**, not just the host name, and enforced inside the connection callback so every redirect
hop is covered. The connection is opened to the exact address that was checked, so DNS cannot
answer differently between the check and the connect. Blocked:

- a literal `http://127.0.0.1/...`, including alternate spellings (`2130706433`, `0x7f000001`,
  `127.1`), `0.0.0.0` and `[::]`;
- a host *name* whose DNS resolves to `127.0.0.1` (DNS-rebinding shape);
- RFC1918 ranges, link-local, carrier-grade NAT, multicast/reserved ranges, and their IPv6
  equivalents (`::1`, `fe80::/10`, `fc00::/7`).

IPv6 forms that embed an IPv4 destination — IPv4-mapped (`::ffff:a.b.c.d`), NAT64 (`64:ff9b::/96`)
and 6to4 (`2002::/16`) — are judged by that IPv4 address, so `[::ffff:127.0.0.1]` is blocked while
the NAT64 answers an IPv6-only network synthesizes for public IPv4 hosts still work. Forms whose
destination cannot be read off the address (IPv4-compatible `::a.b.c.d`, local-use NAT64, Teredo)
are blocked.

Any single private DNS answer blocks the host (rebinding vectors return mixed answers); otherwise
the answers are tried in resolver order. Set `AllowPrivateNetworks = true` only for apps that
deliberately talk to local services.

`http.fetch` always connects directly. System and environment proxies (`HTTPS_PROXY`, the macOS
or Windows proxy settings) are **not** used: a proxy resolves and connects to the destination
itself, which would put it beyond the resolved-IP check.

## Requests

```javascript
const res = await window.__ryn.invoke('http.fetch', {
  url: 'https://api.example.com/v1/users',
  method: 'POST',            // default GET; GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS
  headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer …' },
  bodyText: JSON.stringify({ name: 'Ada' }),   // or bodyBase64 for binary bodies (not both)
  responseType: 'text',      // 'text' (default) or 'base64'
});
// res = { status, statusText, url, headers: [{ name, value }], body: { text } }
// Non-2xx statuses are returned as results, not thrown — matching fetch semantics.
```

Header rules mirror the browser's: names must be valid HTTP tokens, values may not contain line
breaks or NUL, and the page may never set `Host`, `Content-Length`, `Connection`,
`Transfer-Encoding`, `Cookie`, `Origin`, `Referer`, `Sec-*`, `Proxy-*`, and the rest of the
forbidden-header list — such requests are rejected up front. `Content-*` headers travel with the
body (and are dropped when there is none). There is **no cookie jar**: cookies are disabled at the
handler level, `Set-Cookie` responses are ignored (and stripped from the result), so nothing the
webview or a previous fetch saw is ever replayed.

Redirects are followed manually and match `fetch()`: 301/302 turn a POST into a GET, 303 turns
anything but GET/HEAD into a GET (the body and its `Content-*` headers are dropped), 307/308 keep
the method and body, `Authorization` is dropped on cross-origin hops, and `MaxRedirects` stops
redirect loops.

## Limits

- `Timeout` bounds the whole fetch — connecting, every redirect hop, and reading the full response
  body — and surfaces as a timeout error. A server that sends headers and then trickles the body
  cannot hold a fetch open past it.
- `MaxRequestBytes` caps the outgoing body before anything is sent.
- `MaxResponseBytes` caps the buffered response body (checked against a declared Content-Length and
  enforced again while streaming, so a lying header cannot help).
- Plain `http://` is only reachable when you add `"http"` to `AllowedSchemes` — `https` alone is
  the default.

## Notes

- Requests carry `User-Agent: Ryn.Http/1.0` unless the page sets its own `User-Agent` header. It is
  a fixed product token: many public APIs (GitHub's included) reject requests that have none, and a
  constant value reveals neither the app nor the framework version. Set the header per request to
  identify your app.
- The page's `invoke` promise is also bounded by `RynOptions.IpcCommandTimeout` (default 30 s, the
  same as `HttpOptions.Timeout`, so with the defaults the page sees the generic IPC timeout first).
  Set `HttpOptions.Timeout` below it to get the fetch's own timeout error in the page.
- Windows is covered by CI compilation only (no Windows machine is used during development); the
  Linux path builds against the same managed `SocketsHttpHandler` stack.
