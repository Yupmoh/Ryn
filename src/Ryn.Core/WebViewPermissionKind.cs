namespace Ryn.Core;

/// <summary>
/// Capabilities a page is asking the native engine to grant, as a flags set (a getUserMedia call for
/// camera and microphone arrives as both bits in one request). The bit values mirror
/// <c>saucer_permission_type</c>, so the native mask casts directly; which capabilities actually
/// surface varies by engine (macOS WKWebView reports media capture; WebKitGTK also reports
/// geolocation, notifications, and more; WebView2 covers a similar set).
/// </summary>
[Flags]
public enum WebViewPermissionKind
{
    /// <summary>The engine did not classify the request (no capability bits set).</summary>
    None = 0,

    /// <summary>Audio capture, e.g. <c>navigator.mediaDevices.getUserMedia({ audio: … })</c>.</summary>
    AudioCapture = 1 << 0,

    /// <summary>Video capture, e.g. <c>navigator.mediaDevices.getUserMedia({ video: … })</c>.</summary>
    VideoCapture = 1 << 1,

    /// <summary>Desktop/display capture (screen sharing).</summary>
    ScreenCapture = 1 << 2,

    /// <summary>Pointer lock (mouse lock).</summary>
    MouseLock = 1 << 3,

    /// <summary>Device information (e.g. local fonts on WebView2).</summary>
    DeviceInfo = 1 << 4,

    /// <summary>Geolocation.</summary>
    Geolocation = 1 << 5,

    /// <summary>Clipboard read access.</summary>
    Clipboard = 1 << 6,

    /// <summary>Desktop notifications.</summary>
    Notifications = 1 << 7,
}
