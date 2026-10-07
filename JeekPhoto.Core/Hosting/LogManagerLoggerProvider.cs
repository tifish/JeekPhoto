using JeekTools;
using Microsoft.Extensions.Logging;

namespace JeekPhoto.Core.Hosting;

/// <summary>Routes ASP.NET Core logging into the app's rolling log file.</summary>
internal sealed class LogManagerLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => LogManager.CreateLogger(categoryName);

    public void Dispose()
    {
    }
}
