using Android.Content;
using Android.Provider;
using AndroidApp = Android.App.Application;

namespace HandloomFactory.Device.Files;

/// <summary>Saves a file into the phone's Downloads folder, where the user (and Restore) can find it.</summary>
public static class Downloads
{
    /// <returns>A user-visible location description, e.g. "Downloads/handloom.hfbackup".</returns>
    public static async Task<string> SaveAsync(byte[] content, string fileName, string mimeType, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream(content);
        return await SaveAsync(stream, fileName, mimeType, cancellationToken);
    }

    public static async Task<string> SaveAsync(Stream content, string fileName, string mimeType, CancellationToken cancellationToken = default)
    {
        var safeName = string.Concat(fileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var resolver = AndroidApp.Context.ContentResolver!;
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, safeName);
            values.Put(MediaStore.IMediaColumns.MimeType, mimeType);
            values.Put(MediaStore.IMediaColumns.RelativePath, Android.OS.Environment.DirectoryDownloads);
            var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values) ?? throw new IOException("Could not create the file in Downloads.");
            await using var output = resolver.OpenOutputStream(uri) ?? throw new IOException("Could not write to Downloads.");
            await content.CopyToAsync(output, cancellationToken);
            return $"Downloads/{safeName}";
        }

        // Android 8–9: the public Downloads folder (needs the storage permission, asked by the app before calling).
#pragma warning disable CA1422 // obsolete on newer Android, the only way on 8–9
        var folder = Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)!.AbsolutePath;
#pragma warning restore CA1422
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, safeName);
        await using var file = File.Create(path);
        await content.CopyToAsync(file, cancellationToken);
        return $"Downloads/{safeName}";
    }
}
