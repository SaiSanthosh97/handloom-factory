# TD-07 · Release 0.7.0: Looms and Refresh

**Status:** Implemented (2026-12-06, C-011). These changes come from the owner's second round of testing.

## Summary
| Feature | Where | Decision |
|---|---|---|
| Looms: add any number, rename, stop using | Settings → Looms | D22 |
| A rate per saree per worker **and loom**, with history | Workers → worker page | D22 (extends D6) |
| A count per loom on day entry and on the worker's phone | Day entry tab, worker home | D22 |
| Sarees per loom in reports and CSV | Reports | D22 |
| Screens reload after a sync that brought data; Refresh button and pull-down | Home, day entry, Reports, worker home | D23 |

## Where the code is
| File | Purpose |
|---|---|
| `Core.Factory/Model.cs` | `Loom` (`DefaultId = "loom-1"`, "Loom 1"); `RateChange.LoomId` and `ProductionEntry.LoomId` (last, optional, default Loom 1); `IdFor(employee, loom, day)`; audit actions `LoomAdded`, `LoomUpdated` |
| `Core.Factory/Wages.cs` | `RateBook` keyed by (employee, loom): `RateOn`, `CurrentRate`, `LoomsOf`, `HasRateOn`, `RatesIn`; `WageCalculator.EarningsFor` uses the entry's loom |
| `Core.Workflow/LoomService.cs` | List, suggest name, add, rename, enable/disable |
| `Core.Workflow/ProductionService.cs` | `EntryKey(EmployeeId, LoomId)`, `DaySheetCell`, `DaySheetRow.Looms`; `SaveDayAsync(date, EntryKey → count?)`; `SaveOwnTodayAsync(loom → count)`; `Cells(...)` decides which boxes a worker gets |
| `Core.Workflow/EmployeeService.cs` | `CreateAsync(…, loom → rate, from)`; `ChangeRateAsync(employee, loom, rate, from)`; list/detail with rates per loom |
| `Core.Workflow/WorkflowContext.cs` | `LoomsAsync()`: all looms, always including Loom 1 once a factory exists |
| `Core.Workflow/DataExchange.cs` | Export format 2 with `looms`; format 1 files are read as Loom 1 |
| `Core.Reports` | `LoomTotal`, `LoomRate`; `ReportRow.Looms`, `PeriodReport.Looms`, `EmployeeSummary.CurrentRates`; CSV column per loom |
| `Core.Sync` | Record type `loom`; looms go to every linked phone and in every snapshot; worker entries matched by loom |
| `Storage.Sqlite` | Migration 5; `loom` table; `loom_id` read and written |
| App `Services/SyncScheduler.cs` | `RefreshAsync()` and the `Synced` event used by screens |
| App screens | Looms card (Settings), per-loom boxes (day entry, worker home), rate per loom (worker page), per-loom line (reports), Refresh buttons |

## How it works

### Looms (D22)
- **A factory list, a worker's rates.** A loom is only a name and a place in the list. What it pays is a `RateChange` for one worker on one loom, with the same effective-from history as before. Giving a worker a rate on Loom 2 is how they start weaving on it ("Change rate" with a loom choice).
  - "One rate per loom for everyone" was offered and rejected by the owner: rates were already per worker (D6).
- **Which boxes appear** (`ProductionService.Cells`): every loom that is in use **and** where the worker has a rate on that day, plus any loom that already has a count that day (so a count on a loom that is no longer used can still be corrected). A worker with no rate on the day gets no box ("No rate on this day").
- **Never deleted.** "Stop using" hides a loom from new rates and new days. One loom must stay in use (`LastActiveLoom`). Names are unique, ignoring case.
- **Pay** = Σ over entries (count × the worker's rate for that entry's loom on that day). The payment rules (TD-02) are unchanged: they sum entries.
- **Limits** are per entry: at most 50 sarees per loom per day.
- **Owner who weaves** (D20): the first rate asked in Settings goes to the first loom in use; other looms are set on the owner's worker page like for anyone.

### One entry per worker, loom and day
- The id is `hash("entry", employee, loom, day)`. **For Loom 1 it stays `hash("entry", employee, day)`**, the 0.6.0 formula; rates likewise. So:
  - migrated entries keep their ids (payments, audit and worker phones still point at them);
  - an entry from a worker's phone on 0.6.0 (no `loomId`) is the same record as the owner's Loom 1 entry.
- `LoomId` is the **last, optional** parameter of `RateChange` and `ProductionEntry`, defaulting to `loom-1`. JSON without `loomId` (old phones, old files) therefore reads as Loom 1; a test checks this.

### Owner's day screen
One card per worker with a box per loom (the loom name is shown only when more than one loom appears that day). Save sends only changed boxes as `EntryKey → count`; an emptied box deletes that loom's entry. All boxes are checked before anything is saved; an error names the worker.

### Worker's phone
`WorkerDashboard.TodayLooms` gives the boxes. A loom the owner already set today is locked for the worker (D10) and says "set by the owner"; the worker's other looms stay editable. `TodayLocked` means every box is locked. On Save, an empty box that had a number before is sent as 0 (a worker can't delete entries; the owner can). Typed numbers survive the automatic reload.

### Sync
- **Looms reach every linked phone** (outbox, like the factory record) and are in every snapshot, so a worker's phone can name its boxes. Rates and entries stay on the worker's own channel (D5).
- **Owner receiving a worker's entry:** the loom must exist; the existing record is found by the loom-aware id; admin values for that loom and day still win.
- **Worker receiving:** `loom` records are stored; entries are compared with the local record of the same id.
- **Notice:** "Ramesh submitted N sarees today" gives the day's total over all looms.
- **A worker phone linked to an owner on 0.6.0** gets no loom records; `LoomsAsync` then supplies Loom 1, so the box still shows.
- **Mixed versions:** a worker phone still on 0.6.0 cannot store two entries for one day (its database allows one per worker and day), so its sync stops once the owner records two looms for it on one day. It resumes after the update (the update banner and notification ask for it). All phones should be on 0.7.0.

### Database migration 5
1. `CREATE TABLE loom`, and insert "Loom 1" if a factory exists (a new phone gets it at setup or from the owner's snapshot).
2. `rate_change` gets `loom_id` (default `loom-1`); its index now includes the loom.
3. `production_entry` is rebuilt (SQLite cannot change a UNIQUE rule in place) with `loom_id` and `UNIQUE(employee_id, loom_id, entry_date)`; rows are copied as Loom 1 with their ids.

Start over and import clear the `loom` table too.

### Export and import
Format 2 adds `looms` and allows several entries per worker and day (one per loom). Format 1 files (0.6.0 and older) are read with `looms = [Loom 1]`. Validation: unique loom ids, every rate and entry on a known loom, one entry per worker, loom and day. Apps older than 0.7.0 refuse format 2 files ("update the app first"), which is right because they could not store them.

### Reports
- Week view: the daily numbers are the sum over looms. When more than one loom has sarees in the period, each card shows "Loom 1: 2 · Loom 2: 3".
- "Rate" shows "varies" when the rates differ, which includes a worker with different rates on two looms.
- CSV: a "<loom> sarees" column per loom (only when more than one loom was used), with totals.

### Refresh (D23)
- **The problem:** the owner's dashboard loaded its numbers only when its tab appeared. Sync did run every minute while the app was open, but nothing told the screen, so a worker's numbers showed only after logging out and in (which reopens the tab).
- **Fix:** `SyncScheduler.Synced` (raised on the main thread after every run) is now handled by the owner's dashboard, day entry (only when nothing is being typed, so typed numbers are never lost) and reports (worker home already did this). They reload when `Received > 0`.
- **Refresh button** (title bar; pull-down on both home screens): `SyncScheduler.RefreshAsync` syncs at once and shows "Up to date", "N new message(s) received" or "No internet", then the screen reloads. The owner's dashboard shows "Last checked for new numbers: HH:mm".
- **Timing** (unchanged, documented in the requirements): a worker's Save is sent about 3 s later; the owner's open app checks every minute; the background job runs about every 15 minutes. The 1-minute interval was kept because ntfy.sh limits requests per phone, and the owner's phone asks once per linked worker.

## Tests
- **`LoomTests` (Core.Workflow.Tests, 10):** adding, renaming and disabling looms (unique names, one stays in use, owner only); pay per loom (2 × ₹500 + 3 × ₹700 = ₹3,100) in day sheet, payments, dashboard, weekly report and CSV; rates per loom and their history; new workers need a rate on a loom in use; disabled looms in day sheets; the worker's per-loom entry with an owner lock on one loom only; export → import with looms; a format 1 file imports as Loom 1; JSON without `loomId` is Loom 1; Loom 1 keeps the 0.6.0 ids; **a 0.6.0 database (schema 4) upgrades** with everything on Loom 1 and then accepts a second loom's count for the same day.
- **`LoomSyncTests` (Core.Sync.Tests):** a loom added after linking reaches all phones, but rates stay private; a worker's two counts reach the owner and are paid at each loom's rate; the notice gives the total; an owner correction locks only that loom on the worker's phone.
- **Existing tests** use the "first loom" helpers in `tests/Shared/FirstLoom.cs` (linked into the Workflow and Sync test projects), so they test exactly the 0.6.0 behaviour on Loom 1.
- **Not covered by unit tests:** the screens and the Refresh button. The owner tests them on the phone.
