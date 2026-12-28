using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HandloomFactory.Core.Common;
using HandloomFactory.Core.Security;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.Core.Sync;

/// <summary>What a backup holds: the export file's text, and what keeps the workers' phones linked.</summary>
public sealed record OwnerBackupContent(string Data, byte[] SigningKey, IReadOnlyList<Channel> Channels, string? NotifyTopic);

/// <summary>The password doesn't open the backup.</summary>
public sealed class WrongBackupPasswordException() : Exception("This password doesn't open the backup.");

/// <summary>
/// The owner's password-protected backup (TD-08). Unlike an export (D18: readable, data only) it also holds the
/// owner phone's signing key and the workers' channels, so after a lost phone or a reinstall the workers' phones stay
/// linked. Layout: JSON with format, salt and rounds in plain text, and one AES-256-GCM box: gzip(JSON of
/// <see cref="OwnerBackupContent"/>). The key is PBKDF2-SHA256(password, salt, 600 000 rounds). PINs are never in it.
/// </summary>
public sealed class OwnerBackup(DataService data, ISyncStore store, SyncEngine sync, IClock clock)
{
    public const string FormatName = "handloom-factory-backup";
    public const int FormatVersion = 1;

    /// <summary>
    /// Added to each channel's message number on restore: the old phone may have sent more after the backup, and workers'
    /// phones ignore numbers they have already seen.
    /// </summary>
    public const long SeqSafetyGap = 100_000;

    private const string Label = "backup/owner";

    private sealed record BackupFile(string Format, int Version, byte[] Salt, int Iterations, byte[] Box);

    /// <returns>The file's text, or an error (only the owner may make a backup).</returns>
    public async Task<Result<string>> CreateAsync(string appVersion, string password, int iterations = BackupKey.DefaultIterations, CancellationToken cancellationToken = default)
    {
        if (password.Length < BackupKey.MinPasswordLength)
        {
            throw new ArgumentException("The backup password is too short.", nameof(password));
        }

        var export = await data.ExportAsync(appVersion, cancellationToken: cancellationToken);
        if (!export.Ok)
        {
            return export;
        }

        using var key = await store.GetSigningKeyAsync(cancellationToken);
        var content = new OwnerBackupContent(
            export.Value!,
            key.ExportPrivate(),
            (await store.GetChannelsAsync(cancellationToken)).Where(c => c.IsLinked).ToList(),
            await store.GetSettingAsync(SyncSettings.NotifyTopic, cancellationToken));

        var salt = RandomNumberGenerator.GetBytes(BackupKey.SaltSize);
        var box = AeadBox.Seal(BackupKey.Derive(password, salt, iterations), Gzip(JsonSerializer.SerializeToUtf8Bytes(content, FactoryJson.Compact)), Label);
        var text = JsonSerializer.Serialize(new BackupFile(FormatName, FormatVersion, salt, iterations, box), FactoryJson.Compact);
        return Open(text, password).Data == export.Value ? Result.Success(text) : throw new InvalidDataException("The backup couldn't be read back.");
    }

    /// <summary>True for a backup made here, so "restore" can tell it from a plain export file.</summary>
    public static bool IsBackup(string text) => text.Length < 200_000_000 && text.TrimStart().StartsWith("{\"format\":\"" + FormatName, StringComparison.Ordinal);

    /// <exception cref="WrongBackupPasswordException">The password doesn't open this backup.</exception>
    /// <exception cref="InvalidDataException">Not a backup, made by another version, or damaged.</exception>
    public static OwnerBackupContent Open(string text, string password)
    {
        try
        {
            if (JsonSerializer.Deserialize<BackupFile>(text, FactoryJson.Compact) is not { Format: FormatName, Version: FormatVersion, Iterations: >= 1 and <= 10_000_000 } file)
            {
                throw new InvalidDataException("Not a backup of this version.");
            }

            var json = AeadBox.Open(BackupKey.Derive(password, file.Salt, file.Iterations), file.Box, Label) ?? throw new WrongBackupPasswordException();
            return JsonSerializer.Deserialize<OwnerBackupContent>(Gunzip(json), FactoryJson.Compact) ?? throw new InvalidDataException("Empty backup.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The backup is damaged.", ex);
        }
    }

    /// <summary>
    /// Replaces everything on this phone with the backup, like an import, and takes the workers' phones back over. On the
    /// phone the backup was made on, the links it has now stay (they are newer).
    /// </summary>
    /// <param name="preview">The backup's data, already checked and shown to the owner.</param>
    public async Task<Result> RestoreAsync(OwnerBackupContent content, ImportPreview preview, CancellationToken cancellationToken = default)
    {
        var imported = await data.ImportAsync(preview.Data, cancellationToken);
        if (!imported.Ok)
        {
            return imported;
        }

        using var mine = await store.GetSigningKeyAsync(cancellationToken);
        using var theirs = SigningKey.Import(content.SigningKey);
        if (!mine.PublicKey.AsSpan().SequenceEqual(theirs.PublicKey))
        {
            foreach (var channel in await store.GetChannelsAsync(cancellationToken))
            {
                await store.DeleteChannelAsync(channel.EmployeeId, cancellationToken);
            }

            await store.SetSettingAsync(SyncSettings.SigningKey, Convert.ToBase64String(content.SigningKey), cancellationToken);
            await store.SetSettingAsync(SyncSettings.NotifyTopic, content.NotifyTopic, cancellationToken);
            foreach (var channel in content.Channels)
            {
                await store.SaveChannelAsync(channel with
                {
                    // Also at least the time in seconds, so restoring the same backup twice skips past the first time.
                    NextSeq = Math.Max(channel.NextSeq + SeqSafetyGap, clock.UtcNow.ToUnixTimeSeconds()),
                    LastMessageId = null,
                    LastSyncAt = null, // asks the worker's phone for its entries again
                    LastStateRequestAt = null,
                }, cancellationToken);
            }
        }

        await store.SetRoleAsync(PhoneRole.Owner, cancellationToken);
        await sync.ResendAllAsync(cancellationToken);
        return Result.Success();
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        return output.ToArray();
    }

    private static byte[] Gunzip(byte[] bytes)
    {
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
}
