using HandloomFactory.App.Resources.Strings;
using HandloomFactory.App.Views;
using HandloomFactory.Core.Sync;
using HandloomFactory.Core.Workflow;
using HandloomFactory.Device.Files;

namespace HandloomFactory.App.Services;

/// <summary>The owner's password-protected backup (TD-08): making it, and restoring it or a plain export file.</summary>
public sealed class BackupFlow(OwnerBackup backups, DataService data, SyncEngine sync, SyncScheduler scheduler, Dialogs dialogs)
{
    private const string FileType = "application/octet-stream";
    private const int LargestFile = 50 * 1024 * 1024;

    private static string AppVersion => AppInfo.Current.VersionString;

    /// <param name="share">Send it to another app instead of saving it in Downloads.</param>
    public async Task BackUpAsync(bool share)
    {
        if (!share && !OperatingSystem.IsAndroidVersionAtLeast(29) && await Permissions.RequestAsync<Permissions.StorageWrite>() != PermissionStatus.Granted)
        {
            return;
        }

        if (await PasswordPage.AskAsync(choose: true) is not { } password)
        {
            return;
        }

        try
        {
            var result = await Task.Run(() => backups.CreateAsync(AppVersion, password));
            if (!result.Ok)
            {
                await dialogs.ErrorAsync(result.Error);
                return;
            }

            var name = $"handloom-{DateTime.Now.ToString("yyyy-MM-dd-HHmm", System.Globalization.CultureInfo.InvariantCulture)}.hfbackup";
            var content = System.Text.Encoding.UTF8.GetBytes(result.Value!);
            if (share)
            {
                await ShareFiles.ShareAsync(content, name, FileType, AppResources.Backup_Title);
            }
            else
            {
                var where = await Downloads.SaveAsync(content, name, FileType);
                await dialogs.AlertAsync(AppResources.Backup_Title, Show.Format(AppResources.Backup_Saved, where));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await dialogs.AlertAsync(AppResources.Backup_Title, AppResources.Backup_Failed);
        }
    }

    /// <summary>Asks for the file (and password), shows what is in it, and replaces everything on this phone after a yes.</summary>
    /// <returns>True when this phone's data was replaced: everyone is logged out.</returns>
    public async Task<bool> RestoreAsync()
    {
        if (!await dialogs.ConfirmAsync(AppResources.Backup_Restore, AppResources.Restore_Where, AppResources.Restore_Choose)
            || Platform.CurrentActivity is not { } activity || await ReadAsync(activity) is not { } text)
        {
            return false;
        }

        OwnerBackupContent? backup = null;
        if (OwnerBackup.IsBackup(text))
        {
            if (await PasswordPage.AskAsync(choose: false) is not { } password)
            {
                return false;
            }

            try
            {
                backup = await Task.Run(() => OwnerBackup.Open(text, password));
            }
            catch (WrongBackupPasswordException)
            {
                await dialogs.AlertAsync(AppResources.Backup_Restore, AppResources.Restore_WrongPassword);
                return false;
            }
            catch (InvalidDataException)
            {
                await dialogs.ErrorAsync(new Core.Common.Error(Core.Common.ErrorCode.ImportInvalid));
                return false;
            }
        }

        var preview = data.Preview(backup?.Data ?? text);
        if (!preview.Ok)
        {
            await dialogs.ErrorAsync(preview.Error);
            return false;
        }

        var p = preview.Value!;
        var range = p.FirstDay is { } first && p.LastDay is { } last ? Show.Format(AppResources.Settings_ImportRange, Show.DayWithYear(first), Show.DayWithYear(last)) : "";
        var summary = Show.Format(AppResources.Settings_ImportSummary, p.FactoryName, p.ExportedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture), p.Workers, p.Entries, p.Payments, range);
        if (!await dialogs.ConfirmAsync(AppResources.Settings_ImportTitle, summary, AppResources.Settings_ImportReplace))
        {
            return false;
        }

        var current = await data.ExportAsync(AppVersion, audit: false);
        if (current.Ok)
        {
            await DataFiles.SaveSafetyCopyAsync(current.Value!);
        }

        var result = backup is null ? await data.ImportAsync(p.Data) : await backups.RestoreAsync(backup, p);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return false;
        }

        if (backup is null)
        {
            await sync.ResendAllAsync(); // linked workers' phones get the imported numbers
        }
        else
        {
            await dialogs.AlertAsync(AppResources.Backup_Restore, AppResources.Restore_Done);
        }

        scheduler.SyncSoon(TimeSpan.Zero);
        return true;
    }

    /// <returns>The chosen file's text ("" when far too big: refused as invalid), or null when cancelled.</returns>
    private static async Task<string?> ReadAsync(Android.App.Activity activity)
    {
        await using var stream = await DownloadsPicker.PickAsync(activity);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > LargestFile)
            {
                return "";
            }
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer);
        return await reader.ReadToEndAsync();
    }
}
