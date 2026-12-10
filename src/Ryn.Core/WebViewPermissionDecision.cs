namespace Ryn.Core;

/// <summary>The synchronous decision for a webview permission request.</summary>
public enum WebViewPermissionDecision
{
    /// <summary>Refuses the request; the page sees the engine's permission-denied error.</summary>
    Deny,

    /// <summary>Grants the request.</summary>
    Grant,
}
