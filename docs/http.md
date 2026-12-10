# HTTP plugin (`Ryn.Plugins.Http`)

Lets your pages call remote APIs from JavaScript without CORS friction — through the host process,
under an explicit, deny-by-default URL scope policy you control. Pure C#, NativeAOT-safe.

```bash
dotnet add package Ryn.Plugins.Http
```

```csharp
services.AddRynHttp(http =>
{
    http.AllowedScopes.Add("https://api.example.com/**"); // deny-by-default: nothing is reachable without scopes
    // http.AllowedSchemes      -> ["https"] by default; add "http" to reach plain-HTTP servers
    // http.AllowPrivateNetworks -> false: loopback/RFC1918/link-local (resolved IP) is blocked
    // http.MaxRedirects        -> 10, re-validated per hop
    // http.Timeout             -> 30 s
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

Scopes are full-URL globs matched against the normalized request URL: lowercase-insensitive scheme
and host, default ports stripped (`https://x:443/...` matches a scope written as `https://x/**`),
an explicit path always present (an empty path becomes `/`), and the query string included. Glob
semantics are the framework's: `*` matches within one segment (no `/`), `**` across segments, and
the match is case-insensitive. Host wildcards work because the host contains no separator —
`https://*.example.com/**` covers every subdomain but not `example.com.evil.io`. Ports must be
written literally in the pattern (or covered by a host-side `*`).

Deny-by-default rules:

- With no scopes configured (neither C# nor `ryn.json`), every fetch is rejected.
- An empty `"urlScope": []` in `ryn.json` is an explicit deny-all that overrides the C# scopes.
- When `ryn.json` declares urlScopes, they act as an additional ceiling: a fetch must match the
  C# scopes *and* the `ryn.json` scopes.
- Each redirect hop is re-checked against the scheme allowlist and the scopes before it is followed.

## SSRF protection

Private, loopback, and link-local destinations are blocked by default — checked on the **resolved
IP address**, not just the host name, and enforced inside the connection callback so every redirect
hop is covered:

- a literal `http://127.0.0.1/...`,
- a host *name* whose DNS resolves to `127.0.0.1` (DNS-rebinding shape),
- RFC1918 ranges, link-local, carrier-grade NAT, multicast/reserved ranges, and their IPv6
  equivalents (`::1`, `fe80::/10`, `fc00::/7`, IPv4-mapped and NAT64 forms).

Any single private answer from DNS blocks the host (rebinding vectors return mixed answers). Set
`AllowPrivateNetworks = true` only for apps that deliberately talk to local services.

## Requests

```javascript
const res = await window.__ryn.invoke('http.fetch', {
  url: 'https://api.example.com/v1/users',
  method: 'POST',            // default GET; GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS
  headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer …' },
  bodyText: JSON.stringify({ name: 'Ada' }),   // or bodyBase64 for binary bodies
  responseType: 'text',      // 'text' (default) or 'base64'
});
// res = { status, statusText, url, headers: [{ name, value }], body: { text } }
// Non-2xx statuses are returned as results, not thrown — matching fetch semantics.
```

Header rules mirror the browser's forbidden-header list: the page may never set `Host`,
`Content-Length`, `Connection`, `Cookie`, `Origin`, `Referer`, `Sec-*`, `Proxy-*`, and friends —
such requests are rejected up front. There is **no cookie jar**: cookies are disabled at the
handler level, `Set-Cookie` responses are ignored (and stripped from the result), so nothing the
webview or a previous fetch saw is ever replayed.

Redirects are followed manually: classic 301/302/303 collapse the method to GET, 307/308 keep it,
`Authorization` is dropped on cross-origin hops, and a small `MaxRedirects` cap stops redirect
loops.

## Limits

- `Timeout` bounds the whole round trip (including redirects); a slow server surfaces as a timeout
  error.
- `MaxRequestBytes` caps the outgoing body before anything is sent.
- `MaxResponseBytes` caps the buffered response body (checked against a declared Content-Length and
  enforced again while streaming, so a lying header cannot help).
- Plain `http://` is only reachable when you add `"http"` to `AllowedSchemes` — `https` alone is
  the default.

## Notes

- Requests run with a `User-Agent` of `Ryn.Http/1.0` by default; override per request via headers.
- The IPC command timeout (`RynOptions.IpcCommandTimeout`, default 30 s) also applies to `http.fetch`
  from the page; keep `HttpOptions.Timeout` comfortably below it for predictable page errors.
- Windows is covered by CI compilation only (no Windows machine is used during development); the
  Linux path builds against the same managed `SocketsHttpHandler` stack.
