namespace JeekPhoto.Core.Imaging;

internal static class BackgroundWork
{
    public static async Task WaitAsync(Func<bool> paused, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (paused())
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
    }

    // For synchronous directory enumeration and CPU clustering; never called on the UI thread.
    public static void Wait(Func<bool> paused, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (paused())
        {
            cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
