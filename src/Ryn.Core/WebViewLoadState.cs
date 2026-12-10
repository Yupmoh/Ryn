namespace Ryn.Core;

/// <summary>The main-frame load transition reported by <see cref="WebViewLoadStateChangedContext"/>.</summary>
public enum WebViewLoadState
{
    /// <summary>The engine started loading a main-frame document.</summary>
    Started,

    /// <summary>The engine finished loading the main-frame document.</summary>
    Finished,
}
