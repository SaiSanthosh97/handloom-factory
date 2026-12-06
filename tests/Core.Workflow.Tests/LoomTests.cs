using System.Text.Json;
using System.Text.Json.Nodes;
using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Reports;
using HandloomFactory.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace HandloomFactory.Core.Workflow.Tests;

/// <summary>Looms (0.7.0, D22): a rate per worker and loom, a count per worker, loom and day.</summary>
public class LoomTests
{
    private static readonly DateOnly Nov1 = new(2026, 11, 1);

    /// <summary>A factory with Loom 1 and Loom 2; Ramesh weaves on both (₹500 and ₹700), Suma on Loom 1 only (₹400).</summary>
    private static async Task<(Phone Phone, Loom Loom2, Employee Ramesh, Employee Suma)> TwoLoomsAsync()
    {
        var phone = new Phone();
        await phone.SetUpAsync();
        var looms = new LoomService(phone.Context);
        var loom2 = (await looms.AddAsync("Loom 2")).Value!;
        var ramesh = (await phone.Employees.CreateAsync("Ramesh", null, new Dictionary<string, Money>
        {
            [Loom.DefaultId] = Money.FromRupees(500),
            [loom2.Id] = Money.FromRupees(700),
        }, Nov1)).Value!;
        var suma = await phone.AddAsync("Suma", 400);
        return (phone, loom2, ramesh, suma);
    }

    [Fact]
    public async Task Owner_adds_renames_and_disables_looms()
    {
        using var phone = new Phone();
        await phone.SetUpAsync();
        var looms = new LoomService(phone.Context);

        var first = Assert.Single((await looms.ListAsync()).Value!); // every factory starts with Loom 1
        Assert.Equal((Loom.DefaultId, Loom.DefaultName, true), (first.Id, first.Name, first.IsActive));
        Assert.Equal("Loom 2", await looms.SuggestNameAsync());

        var silk = (await looms.AddAsync("  Silk loom ")).Value!;
        Assert.Equal(("Silk loom", 2), (silk.Name, silk.Order));
        Assert.Equal(ErrorCode.LoomNameTaken, (await looms.AddAsync("silk LOOM")).Error?.Code);
        Assert.Equal(ErrorCode.NameRequired, (await looms.AddAsync(" ")).Error?.Code);
        Assert.True((await looms.RenameAsync(silk.Id, "Loom 2")).Ok);
        Assert.Equal(ErrorCode.LoomNameTaken, (await looms.RenameAsync(Loom.DefaultId, "loom 2")).Error?.Code);

        Assert.True((await looms.SetActiveAsync(Loom.DefaultId, false)).Ok);
        Assert.Equal(ErrorCode.LastActiveLoom, (await looms.SetActiveAsync(silk.Id, false)).Error?.Code); // one must stay
        Assert.Equal(["Loom 1", "Loom 2"], (await looms.ListAsync()).Value!.Select(l => l.Name));
        Assert.Contains(await phone.Store.GetAuditAsync(10), a => a.Action == AuditActions.LoomAdded);

        // A disabled loom can't be given to a new worker.
        Assert.Equal(ErrorCode.NotFound, (await phone.Employees.CreateAsync("Ramesh", null, Money.FromRupees(500), Nov1)).Error?.Code);
    }

    [Fact]
    public async Task Only_the_owner_manages_looms()
    {
        using var phone = new Phone();
        await phone.SetUpAsync();
        var ramesh = await phone.AddAsync("Ramesh", 500);
        phone.Session.SignIn(ramesh);
        var looms = new LoomService(phone.Context);
        Assert.Equal(ErrorCode.NotAllowed, (await looms.AddAsync("Loom 2")).Error?.Code);
        Assert.Equal(ErrorCode.NotAllowed, (await looms.ListAsync()).Error?.Code);
    }

    [Fact]
    public async Task A_worker_on_two_looms_is_paid_each_looms_rate()
    {
        var (phone, loom2, ramesh, suma) = await TwoLoomsAsync();
        using var _ = phone;

        var sheet = (await phone.Production.GetDayAsync(Phone.Today)).Value!;
        Assert.Equal(["Loom 1", "Loom 2"], sheet.Rows.Single(r => r.Employee.Id == ramesh.Id).Looms.Select(c => c.Loom.Name));
        Assert.Equal(["Loom 1"], sheet.Rows.Single(r => r.Employee.Id == suma.Id).Looms.Select(c => c.Loom.Name));

        var saved = await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?>
        {
            [new(ramesh.Id, Loom.DefaultId)] = 2,
            [new(ramesh.Id, loom2.Id)] = 3,
            [new(suma.Id, Loom.DefaultId)] = 1,
        });
        Assert.Equal(3, saved.Value);

        sheet = (await phone.Production.GetDayAsync(Phone.Today)).Value!;
        Assert.Equal(5, sheet.Rows.Single(r => r.Employee.Id == ramesh.Id).SareeCount);
        Assert.Equal(6, sheet.Total);

        // 2 × ₹500 + 3 × ₹700 = ₹3,100
        var week = (await phone.Payments.WeekAsync(Phone.Today)).Value!;
        Assert.Equal(Money.FromRupees(3100), week.Rows.Single(r => r.Employee.Id == ramesh.Id).Payment.Total);
        var dashboard = (await phone.Reports.DashboardAsync()).Value!;
        Assert.Equal((6, 0), (dashboard.TodaySarees, dashboard.NotEnteredToday.Count));
        Assert.Equal(Money.FromRupees(3100 + 400), dashboard.WeekWages);

        var report = (await phone.Reports.WeeklyAsync(Phone.Today)).Value!;
        var row = report.Rows.Single(r => r.EmployeeId == ramesh.Id);
        Assert.Equal(5, row.DailyCounts[1]); // Monday, both looms
        Assert.True(row.RateVaries);
        Assert.Equal([("Loom 1", 2, Money.FromRupees(1000)), ("Loom 2", 3, Money.FromRupees(2100))], row.Looms.Select(t => (t.Loom.Name, t.Sarees, t.Earnings)));
        Assert.Equal(["Loom 1", "Loom 2"], report.Looms.Select(l => l.Name));

        var csv = System.Text.Encoding.UTF8.GetString(ReportCsv.Write("Week", report));
        Assert.Contains("Loom 1 sarees,Loom 2 sarees,Sarees", csv, StringComparison.Ordinal);
        Assert.Contains("E001,Ramesh,,5,,,,,,2,3,5,varies,3100", csv, StringComparison.Ordinal);

        // A null count removes only that loom's entry.
        await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?> { [new(ramesh.Id, loom2.Id)] = null });
        Assert.Equal(2, (await phone.Production.GetDayAsync(Phone.Today)).Value!.Rows.Single(r => r.Employee.Id == ramesh.Id).SareeCount);
    }

    [Fact]
    public async Task Each_loom_needs_its_own_rate_and_rates_change_per_loom()
    {
        var (phone, loom2, ramesh, suma) = await TwoLoomsAsync();
        using var _ = phone;

        // Suma has no rate on Loom 2: she can't be entered there until the owner sets one.
        var noRate = await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?> { [new(suma.Id, loom2.Id)] = 1 });
        Assert.Equal(ErrorCode.NoRateOnDate, noRate.Error?.Code);
        Assert.True((await phone.Employees.ChangeRateAsync(suma.Id, loom2.Id, Money.FromRupees(650), Phone.Today)).Ok);
        Assert.True((await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?> { [new(suma.Id, loom2.Id)] = 1 })).Ok);

        // A new rate on Loom 2 leaves Loom 1 alone.
        Assert.True((await phone.Employees.ChangeRateAsync(ramesh.Id, loom2.Id, Money.FromRupees(750), Phone.Today)).Ok);
        var detail = (await phone.Employees.GetAsync(ramesh.Id)).Value!;
        Assert.Equal([("Loom 1", Money.FromRupees(500)), ("Loom 2", Money.FromRupees(750))], detail.Summary.CurrentRates.Select(r => (r.Loom.Name, r.Rate)));
        Assert.Equal(3, detail.RateHistory.Count);
        Assert.Equal(Money.FromRupees(750), detail.RateHistory[0].Rate); // newest first

        var list = (await phone.Employees.ListAsync()).Value!;
        Assert.Equal(2, list.Single(i => i.Employee.Id == ramesh.Id).Rates.Count);

        // New workers need at least one loom rate, on active looms only.
        Assert.Equal(ErrorCode.NoLoomRate, (await phone.Employees.CreateAsync("Ravi", null, new Dictionary<string, Money>(), Nov1)).Error?.Code);
        await new LoomService(phone.Context).SetActiveAsync(loom2.Id, false);
        Assert.Equal(ErrorCode.NotFound, (await phone.Employees.CreateAsync("Ravi", null, new Dictionary<string, Money> { [loom2.Id] = Money.FromRupees(1) }, Nov1)).Error?.Code);
        Assert.Equal(ErrorCode.NotFound, (await phone.Employees.ChangeRateAsync(ramesh.Id, loom2.Id, Money.FromRupees(800), Phone.Today)).Error?.Code);

        // A disabled loom is no longer offered for new days, but a day that has a count on it still shows it.
        var today = (await phone.Production.GetDayAsync(Phone.Today)).Value!.Rows.Single(r => r.Employee.Id == suma.Id);
        Assert.Equal(["Loom 1", "Loom 2"], today.Looms.Select(c => c.Loom.Name));
        var yesterday = (await phone.Production.GetDayAsync(Phone.Today.AddDays(-1))).Value!.Rows.Single(r => r.Employee.Id == suma.Id);
        Assert.Equal(["Loom 1"], yesterday.Looms.Select(c => c.Loom.Name));
    }

    [Fact]
    public async Task A_worker_enters_today_per_loom_and_the_owner_locks_only_the_loom_they_set()
    {
        var (phone, loom2, ramesh, _) = await TwoLoomsAsync();
        using var __ = phone;
        var worker = new WorkerService(phone.Context, phone.Payments);
        phone.Session.SignIn(ramesh);

        var dashboard = (await worker.DashboardAsync()).Value!;
        Assert.Equal(["Loom 1", "Loom 2"], dashboard.TodayLooms.Select(c => c.Loom.Name));
        Assert.Null(dashboard.Summary.TodaySarees);

        var saved = await phone.Production.SaveOwnTodayAsync(new Dictionary<string, int> { [Loom.DefaultId] = 2, [loom2.Id] = 3 });
        Assert.Equal(2, saved.Value!.Count);
        Assert.Equal(5, (await worker.DashboardAsync()).Value!.Summary.TodaySarees);
        Assert.Empty((await phone.Production.SaveOwnTodayAsync(new Dictionary<string, int> { [Loom.DefaultId] = 2 })).Value!); // unchanged

        // The owner corrects Loom 2 only.
        phone.Session.SignIn(phone.Owner);
        await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?> { [new(ramesh.Id, loom2.Id)] = 4 });
        phone.Session.SignIn(ramesh);

        dashboard = (await worker.DashboardAsync()).Value!;
        Assert.False(dashboard.TodayLocked);
        Assert.Equal([EnteredBy.Employee, EnteredBy.Admin], dashboard.TodayLooms.Select(c => c.EnteredBy));
        Assert.Equal(ErrorCode.NotAllowed, (await phone.Production.SaveOwnTodayAsync(new Dictionary<string, int> { [loom2.Id] = 5 })).Error?.Code);
        Assert.True((await phone.Production.SaveOwnTodayAsync(new Dictionary<string, int> { [Loom.DefaultId] = 1, [loom2.Id] = 4 })).Ok);
        Assert.Equal(5, (await worker.DashboardAsync()).Value!.Summary.TodaySarees);

        // Checks are per loom: a typo on one loom saves nothing.
        var typo = await phone.Production.SaveOwnTodayAsync(new Dictionary<string, int> { [Loom.DefaultId] = 2, [loom2.Id] = 4, ["no-such-loom"] = 1 });
        Assert.Equal(ErrorCode.NotFound, typo.Error?.Code);
        Assert.Equal(5, (await worker.DashboardAsync()).Value!.Summary.TodaySarees);
    }

    [Fact]
    public async Task Looms_and_per_loom_entries_survive_export_and_import()
    {
        var (phone, loom2, ramesh, _) = await TwoLoomsAsync();
        using var _ = phone;
        await phone.Production.SaveDayAsync(Phone.Today, new Dictionary<EntryKey, int?> { [new(ramesh.Id, Loom.DefaultId)] = 2, [new(ramesh.Id, loom2.Id)] = 3 });
        var file = (await phone.Data.ExportAsync("0.7.0")).Value!;

        using var other = new Phone();
        var preview = other.Data.Preview(file);
        Assert.True(preview.Ok, preview.Error?.ToString());
        Assert.True((await other.Data.ImportAsync(preview.Value!.Data)).Ok);

        Assert.Equal(["Loom 1", "Loom 2"], (await other.Store.GetLoomsAsync()).Select(l => l.Name));
        Assert.Equal(2, (await other.Store.GetEntriesAsync(new DateRange(Phone.Today, Phone.Today))).Count);
        Assert.Equal(2, (await other.Store.GetRateChangesAsync()).Count(r => r.EmployeeId == ramesh.Id));
    }

    [Fact]
    public async Task An_export_from_before_looms_imports_as_loom_1()
    {
        using var phone = new Phone();
        await phone.SetUpAsync();
        var ramesh = await phone.AddAsync("Ramesh", 500);
        await phone.EnterAsync(ramesh, Phone.Today, 3);
        var json = JsonNode.Parse((await phone.Data.ExportAsync("0.6.0")).Value!)!.AsObject();
        json.Remove("looms");
        json["formatVersion"] = 1;
        foreach (var section in new[] { "rates", "entries" })
        {
            foreach (var record in json[section]!.AsArray())
            {
                record!.AsObject().Remove("loomId");
            }
        }

        var preview = phone.Data.Preview(json.ToJsonString());
        Assert.True(preview.Ok, preview.Error?.ToString());
        var data = preview.Value!.Data;
        Assert.Equal([Loom.DefaultId], data.Looms!.Select(l => l.Id));
        Assert.Equal(Loom.DefaultId, Assert.Single(data.Entries).LoomId);
        Assert.Equal(ProductionEntry.IdFor(ramesh.Id, Loom.DefaultId, Phone.Today), data.Entries[0].Id);
    }

    [Fact]
    public void A_record_from_a_phone_before_looms_is_on_loom_1()
    {
        var t = DateTimeOffset.UnixEpoch;
        var old = JsonSerializer.Serialize(new ProductionEntry("x", "e", Phone.Today, 3, EnteredBy.Employee, t, t), FactoryJson.Compact).Replace(",\"loomId\":\"loom-1\"", "", StringComparison.Ordinal);
        Assert.DoesNotContain("loom", old, StringComparison.Ordinal);
        Assert.Equal(Loom.DefaultId, JsonSerializer.Deserialize<ProductionEntry>(old, FactoryJson.Compact)!.LoomId);
        Assert.Equal(Loom.DefaultId, JsonSerializer.Deserialize<RateChange>("{\"id\":\"r\",\"employeeId\":\"e\",\"rate\":50000,\"effectiveFrom\":\"2026-11-01\",\"createdAt\":\"2026-11-01T00:00:00Z\"}", FactoryJson.Compact)!.LoomId);
    }

    [Fact]
    public void Loom_1_keeps_the_ids_from_before_looms_existed()
    {
        // Same formula as 0.6.0, so a migrated entry, an old phone's entry and a new one are the same record.
        Assert.Equal(Ids.For("entry", "e", "2026-11-23"), ProductionEntry.IdFor("e", Loom.DefaultId, Phone.Today));
        Assert.Equal(Ids.For("rate", "e", "2026-11-01"), RateChange.IdFor("e", Loom.DefaultId, Nov1));
        Assert.NotEqual(ProductionEntry.IdFor("e", Loom.DefaultId, Phone.Today), ProductionEntry.IdFor("e", "loom-x", Phone.Today));
    }

    [Fact]
    public async Task A_database_from_0_6_0_is_upgraded_with_everything_on_loom_1()
    {
        var folder = Path.Combine(Path.GetTempPath(), "hf-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "old.db");
        var key = new byte[32];
        Random.Shared.NextBytes(key);
        try
        {
            CreateVersion4Database(path, key);
            using (var db = FactoryDatabase.Open(path, key))
            {
                var store = new SqliteFactoryStore(db);
                var loom = Assert.Single(await store.GetLoomsAsync());
                Assert.Equal((Loom.DefaultId, Loom.DefaultName, true), (loom.Id, loom.Name, loom.IsActive));
                var entry = Assert.Single(await store.GetEntriesAsync(new DateRange(DateOnly.MinValue, DateOnly.MaxValue)));
                Assert.Equal(("old-entry", Loom.DefaultId, 3), (entry.Id, entry.LoomId, entry.SareeCount));
                Assert.Equal(Loom.DefaultId, Assert.Single(await store.GetRateChangesAsync()).LoomId);

                // A second loom's count for the same worker and day now fits.
                var t = DateTimeOffset.UtcNow;
                var changes = new ChangeSet();
                changes.Entries.Add(new ProductionEntry("new-entry", "w", Phone.Today, 2, EnteredBy.Admin, t, t, "loom-2"));
                await store.CommitAsync(changes);
                Assert.Equal(2, (await store.GetEntriesAsync(new DateRange(Phone.Today, Phone.Today))).Count);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The tables migration 5 changes, as 0.6.0 (schema version 4) left them, with one rate and one entry.</summary>
    private static void CreateVersion4Database(string path, byte[] key)
    {
        SQLitePCL.Batteries_V2.Init();
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        using var command = c.CreateCommand();
        command.CommandText = $"""
            PRAGMA hexkey = '{Convert.ToHexString(key)}';
            CREATE TABLE factory (id TEXT PRIMARY KEY, name TEXT NOT NULL, owner_name TEXT NOT NULL, time_zone TEXT NOT NULL, max_per_day INTEGER NOT NULL, created_at TEXT NOT NULL);
            CREATE TABLE employee (id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, full_name TEXT NOT NULL, phone TEXT, role INTEGER NOT NULL, is_active INTEGER NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, weaves INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE rate_change (id TEXT PRIMARY KEY, employee_id TEXT NOT NULL REFERENCES employee(id), rate_paise INTEGER NOT NULL, effective_from TEXT NOT NULL, created_at TEXT NOT NULL);
            CREATE INDEX ix_rate_change_employee ON rate_change (employee_id, effective_from);
            CREATE TABLE production_entry (id TEXT PRIMARY KEY, employee_id TEXT NOT NULL REFERENCES employee(id), entry_date TEXT NOT NULL, saree_count INTEGER NOT NULL, entered_by INTEGER NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, UNIQUE (employee_id, entry_date));
            CREATE INDEX ix_production_entry_date ON production_entry (entry_date);
            INSERT INTO factory VALUES ('f', 'Old Factory', 'Santhosh', 'Asia/Kolkata', 50, '2026-11-01T00:00:00.000Z');
            INSERT INTO employee VALUES ('w', 'E001', 'Ramesh', NULL, 0, 1, '2026-11-01T00:00:00.000Z', '2026-11-01T00:00:00.000Z', 0);
            INSERT INTO rate_change VALUES ('old-rate', 'w', 50000, '2026-11-01', '2026-11-01T00:00:00.000Z');
            INSERT INTO production_entry VALUES ('old-entry', 'w', '2026-11-23', 3, 1, '2026-11-23T05:00:00.000Z', '2026-11-23T05:00:00.000Z');
            PRAGMA user_version = 4;
            """;
        command.ExecuteNonQuery();
    }
}
