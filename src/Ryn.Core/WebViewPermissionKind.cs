namespace Ryn.Core;

/// <summary>
/// Capabilities a page is asking the native engine to grant, as a flags set. The bit values mirror
/// <c>saucer_permission_type</c>, so the native mask casts directly. What surfaces depends on the engine: macOS
/// WKWebView reports only camera and microphone capture (both bits in one request for a combined
/// <c>getUserMedia</c> call); WebKitGTK reports media and screen capture, geolocation, notifications, clipboard
/// read, pointer lock and device info (combined capture again in one request); WebView2 reports camera and
/// microphone as separate requests, plus geolocation, notifications, clipboard read and local fonts.
/// </summary>
[Flags]
public enum WebViewPermissionKind
{
    /// <summary>The engine did not classify the request (for example a WebKitGTK storage-access request).</summary>
    None = 0,

    /// <summary>Audio capture, e.g. <c>navigator.mediaDevices.getUserMedia({ audio: … })</c>.</summary>
    AudioCapture = 1 << 0,

    /// <summary>Video capture, e.g. <c>navigator.mediaDevices.getUserMedia({ video: … })</c>.</summary>
    VideoCapture = 1 << 1,

    /// <summary>Desktop/display capture (screen sharing).</summary>
    ScreenCapture = 1 << 2,

    /// <summary>Pointer lock (mouse lock).</summary>
    MouseLock = 1 << 3,

    /// <summary>Device information: media device labels on WebKitGTK, local fonts on WebView2.</summary>
    DeviceInfo = 1 << 4,

    /// <summary>Geolocation.</summary>
    Geolocation = 1 << 5,

    /// <summary>Clipboard read access.</summary>
    Clipboard = 1 << 6,

    /// <summary>Desktop notifications.</summary>
    Notifications = 1 << 7,
}
