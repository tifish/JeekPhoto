using System.Reflection;

namespace JeekPhoto.Core;

public static class AppVersion
{
    /// <summary>The git commit count the app was built from (stored as the assembly's major version).</summary>
    public static string Current { get; } =
        (Assembly.GetEntryAssembly()?.GetName().Version?.Major ?? 0).ToString();
}
