using System.Reflection;

namespace OpenRevelare.Gui.Services;

/// <summary>
/// Application identity — the C# counterpart of Python's <c>negative/settings.py::APP_VERSION</c>.
///
/// The fourth component is the macOS fork revision, shared by the DMG and update feed.
/// </summary>
public static class AppInfo
{
    public static string Version =>
        FormatVersion(Assembly.GetExecutingAssembly().GetName().Version);

    internal static string FormatVersion(Version? version) =>
        version?.ToString(version.Revision > 0 ? 4 : 3) ?? "0.0.0";
}
