# TD-08 · Release 0.8.0: Backup, News and Live QR

**Status:** Implemented (2026-12-28, C-012). Covered by unit and multi-phone tests; the screens have not been run on a phone by the developer.

## Where the code is
| File | Purpose |
|---|---|
| `Core.Sync/OwnerBackup.cs` | Makes, opens and restores the backup |
| `Core.Security/BackupKey.cs` | Password → key (PBKDF2-SHA256, 600,000 rounds, random salt) |
| `Core.Sync/SyncNews.cs`, `SyncReport.News` | What a sync brought that is worth a notification |
| App `Services/BackupFlow.cs`, `Views/PasswordPage.cs` | Backup and restore dialogs |
| App `Services/NewsNotifier.cs` | Android notifications |
| `Device.Files` | Save to Downloads; Android's file chooser, opened in Downloads |
| `Device.Vision/QrCameraView.cs`, App `Views/ScanPage.cs` | Live QR scanning |

## Backup (D24)
- **Contents:** the export file's text (D18), the owner phone's signing key, the linked channels with their keys, and the ntfy topic. The signing key is what a worker's phone recognises the owner by, so it has to come along. PINs are left out; the owner chooses a new one after restoring.
- **File:** JSON with format, salt and rounds in plain text, and one AES-256-GCM box around the compressed contents. It is opened again before it counts as made.
- **Restore** goes through the same checks, summary, confirmation and safety copy as an import, then:
  1. On another phone (different signing key), the backup's key and channels replace those here. Each channel's message number jumps ahead (100,000, and at least the time in seconds), because a worker's phone ignores numbers it has seen and the old phone may have sent more after the backup.
  2. On the same phone, today's links stay: they are newer than the backup's.
  3. Every linked phone gets a fresh snapshot, and is asked for its own entries of the last 60 days.
- **What can't come back:** what the owner typed after the backup. The workers' phones follow the owner's data (D10), so it disappears there too. The app says so after restoring.
- **Two phones with the same backup** would both act as the owner. The app says to stop using the old one; it isn't prevented.

## News (D25)
- `SyncEngine` collects news while applying records and returns it in the report **after** the commit. `SyncScheduler` shows it only when the app isn't on screen.
- **Owner:** a worker's count that is new or different, for today or yesterday, with the day's total over all looms. Entries that merely arrive again are not news. Silent while the ntfy option is on.
- **Owner, Saturday from 18:00:** weekly wages, once per week (same rule as TD-05).
- **Worker:** a week marked paid; a day the owner entered or corrected. Nothing for the first data after linking. After a long absence only payments of the last week.
- On a locked screen only "There is news in Handloom Factory" is shown.

## Live QR
The camera's preview pictures go straight to ML Kit, one at a time, in memory. The photo path (`QrReader`) was removed; pasting the code stays as the alternative.
