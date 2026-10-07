using System.Reflection;

namespace JeekPhoto.Core;

public static class AppVersion
{
    public static string Current { get; } =
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0";
}
