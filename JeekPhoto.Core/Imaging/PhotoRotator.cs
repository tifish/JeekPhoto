using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Rotates photos at a phone's request: the file losslessly and with its times kept (see
/// <see cref="LosslessRotation"/>), then the index and the generated images. The file time stays,
/// so the rotation is counted in edit_count, which is part of the item's version: its URLs change
/// and phones fetch the new images instead of their cached ones.
/// </summary>
public sealed class PhotoRotator(PhotoLibrary library, ImageService images)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoRotator));

    /// <summary>Turns an item <paramref name="clockwiseDegrees"/> (a multiple of 90); returns it as it is now, or null when there is no such item.</summary>
    /// <exception cref="NotSupportedException">Not a photo, or a format that cannot be rotated losslessly.</exception>
    /// <exception cref="IOException">The file changed since it was indexed, or could not be written.</exception>
    public async Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees, CancellationToken cancellationToken = default)
    {
        if (clockwiseDegrees % 90 != 0)
            throw new ArgumentOutOfRangeException(nameof(clockwiseDegrees), "Rotation must be a multiple of 90 degrees.");
        var turns = (clockwiseDegrees / 90 % 4 + 4) % 4;

        await library.AcquireWriteLockAsync(cancellationToken);
        var updated = false;
        try
        {
            if (library.GetMediaRecord(id) is not { Width: > 0 } media)
                return null;
            if (turns == 0)
                return library.GetMediaItems([id]).FirstOrDefault();
            if (media.Kind != (int)MediaKind.Photo || !LosslessRotation.Supports(media.MediaFormat))
                throw new NotSupportedException($"{media.MediaFormat} files cannot be rotated losslessly.");

            // The index has to describe the file being turned: its size and orientation are updated from it.
            var path = library.ToFullPath(media.RelPath);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != media.Size || file.LastWriteTimeUtc.Ticks != media.Mtime)
                throw new IOException("The file changed since it was indexed.");

            var orientation = await Task.Run(() => LosslessRotation.RotateFile(path, media.MediaFormat, turns * 90), cancellationToken);
            if (media.Companion is { } companion)
                await Task.Run(() => RotateCompanion(Path.Combine(Path.GetDirectoryName(path)!, companion), turns * 90), cancellationToken);

            var swap = turns % 2 == 1;
            using (var connection = library.Database.Open())
            {
                connection.Execute("""
                    UPDATE media SET orientation = @orientation, width = @width, height = @height, size = @size,
                                     edit_count = edit_count + 1, thumb_stamp = 0, thumb_error = NULL
                    WHERE id = @id
                    """,
                    new
                    {
                        id,
                        orientation,
                        width = swap ? media.Height : media.Width,
                        height = swap ? media.Width : media.Height,
                        size = new FileInfo(path).Length,
                    });
            }

            images.ForgetConvertedOriginal(id);
            Log.ZLogInformation($"Rotated {media.RelPath} by {turns * 90} degrees to orientation {orientation}");
            await images.RerenderAsync(id);
            updated = true;
            return library.GetMediaItems([id]).FirstOrDefault();
        }
        finally
        {
            library.ReleaseWriteLock();
            if (updated)
                library.NotifyChanged();
        }
    }

    /// <summary>The RAW file paired with a JPEG is turned with it, when it can be.</summary>
    private static void RotateCompanion(string path, int clockwiseDegrees)
    {
        try
        {
            if (File.Exists(path))
                LosslessRotation.RotateFile(path, MediaFormat.Raw, clockwiseDegrees);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.ZLogWarning($"Could not rotate the companion {path}: {ex.Message}");
        }
    }
}
