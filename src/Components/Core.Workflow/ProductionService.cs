using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Reports;

namespace HandloomFactory.Core.Workflow;

/// <summary>One worker on one loom: the key of a day's count (D22: one entry per worker, loom and day).</summary>
public readonly record struct EntryKey(string EmployeeId, string LoomId);

/// <summary>One loom's box on the "sarees for a day" screen.</summary>
public sealed record DaySheetCell(Loom Loom, int? SareeCount, Money? Rate, EnteredBy? EnteredBy);

/// <summary>One worker on the "sarees for a day" screen, with a box per loom they weave on.</summary>
/// <param name="Looms">Active looms the worker has a rate for that day, plus any loom already entered that day. Empty
/// when the worker has no rate on that day (they can't be entered).</param>
/// <param name="WeekPaid">The week is already marked paid for this worker: a change becomes an adjustment on the next payment (D11).</param>
public sealed record DaySheetRow(Employee Employee, IReadOnlyList<DaySheetCell> Looms, bool WeekPaid = false)
{
    /// <summary>The worker's sarees that day over all looms, or null when nothing is entered.</summary>
    public int? SareeCount => Looms.Any(c => c.SareeCount is not null) ? Looms.Sum(c => c.SareeCount ?? 0) : null;
}

public sealed record DaySheet(DateOnly Date, DateOnly Today, int MaxPerDay, IReadOnlyList<DaySheetRow> Rows)
{
    public bool IsToday => Date == Today;

    public int Total => Rows.Sum(r => r.SareeCount ?? 0);
}

/// <summary>Production entries (§ Saree Entry Rules): the admin enters any day; a worker enters only today. One count per loom.</summary>
public sealed class ProductionService(WorkflowContext context)
{
    /// <summary>All active workers (and disabled ones who have an entry that day) with that day's counts per loom.</summary>
    public async Task<Result<DaySheet>> GetDayAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<DaySheet>(ErrorCode.NotAllowed);
        }

        var factory = await context.FactoryAsync(cancellationToken);
        var today = (await context.TimeAsync(cancellationToken)).Today;
        var looms = await context.LoomsAsync(cancellationToken);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        var entries = (await context.Store.GetEntriesAsync(new DateRange(date, date), null, cancellationToken)).ToLookup(e => e.EmployeeId);
        var weekStart = Periods.PayWeek(date).Start;
        var paid = (await context.Store.GetPaymentsAsync(null, cancellationToken)).Where(p => p.WeekStart == weekStart).Select(p => p.EmployeeId).ToHashSet();
        var rows = (await context.Store.GetEmployeesAsync(cancellationToken))
            .Where(e => e.IsWorker && (e.IsActive || entries.Contains(e.Id)))
            .OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new DaySheetRow(e, Cells(e.Id, date, looms, rates, entries[e.Id].ToList()), paid.Contains(e.Id)))
            .ToList();
        return Result.Success(new DaySheet(date, today, factory?.MaxSareesPerDay ?? FactoryInfo.DefaultMaxSareesPerDay, rows));
    }

    /// <summary>
    /// Admin saves a day for several workers and looms at once. A null count removes that entry.
    /// All counts are checked first; nothing is saved if any is wrong (the error names the employee).
    /// </summary>
    /// <returns>The number of entries that changed.</returns>
    public async Task<Result<int>> SaveDayAsync(DateOnly date, IReadOnlyDictionary<EntryKey, int?> counts, CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<int>(ErrorCode.NotAllowed);
        }

        var factory = await context.FactoryAsync(cancellationToken);
        var maxPerDay = factory?.MaxSareesPerDay ?? FactoryInfo.DefaultMaxSareesPerDay;
        var today = (await context.TimeAsync(cancellationToken)).Today;
        var employees = (await context.Store.GetEmployeesAsync(cancellationToken)).Where(e => e.IsWorker).ToDictionary(e => e.Id);
        var looms = (await context.LoomsAsync(cancellationToken)).ToDictionary(l => l.Id);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        var existing = (await context.Store.GetEntriesAsync(new DateRange(date, date), null, cancellationToken)).ToDictionary(e => new EntryKey(e.EmployeeId, e.LoomId));

        var now = context.Now;
        var changes = new ChangeSet();
        foreach (var (key, count) in counts)
        {
            if (!employees.TryGetValue(key.EmployeeId, out var employee) || !looms.TryGetValue(key.LoomId, out var loom))
            {
                return Result.Fail<int>(ErrorCode.NotFound, key.EmployeeId);
            }

            existing.TryGetValue(key, out var old);
            if (count is null)
            {
                if (old is not null)
                {
                    changes.DeletedEntries.Add(old);
                    changes.Audit.Add(context.Audit(AuditActions.EntryDeleted, "Entry", old.Id, Describe(employee, loom, old.Date, old.SareeCount), null));
                }

                continue;
            }

            if (old?.SareeCount == count && old.EnteredBy == EnteredBy.Admin)
            {
                continue;
            }

            var rule = EntryRules.Check(Role.Admin, date, count.Value, today, maxPerDay, rates.RateOn(key.EmployeeId, key.LoomId, date));
            if (rule != ErrorCode.None)
            {
                return Result.Fail<int>(rule, employee.FullName);
            }

            if (old?.SareeCount == count)
            {
                continue; // same number the worker typed: leave it as theirs
            }

            var entry = new ProductionEntry(ProductionEntry.IdFor(key.EmployeeId, key.LoomId, date), key.EmployeeId, date, count.Value, EnteredBy.Admin, old?.CreatedAt ?? now, now, key.LoomId);
            changes.Entries.Add(entry);
            changes.Audit.Add(context.Audit(AuditActions.EntrySaved, "Entry", entry.Id, old is null ? null : Describe(employee, loom, date, old.SareeCount), Describe(employee, loom, date, count.Value)));
        }

        if (changes.Entries.Count + changes.DeletedEntries.Count > 0)
        {
            await context.Store.CommitAsync(changes, cancellationToken);
        }

        return Result.Success(changes.Entries.Count + changes.DeletedEntries.Count);
    }

    /// <summary>
    /// A worker saves (or changes) their own counts for today, per loom (loom id → count). Refused when the admin
    /// already set a different value for that loom today (D10). Nothing is saved if any count is wrong.
    /// </summary>
    /// <returns>The entries that changed.</returns>
    public async Task<Result<IReadOnlyList<ProductionEntry>>> SaveOwnTodayAsync(IReadOnlyDictionary<string, int> counts, CancellationToken cancellationToken = default)
    {
        if (context.Session.User is not { IsWorker: true } worker)
        {
            return Result.Fail<IReadOnlyList<ProductionEntry>>(ErrorCode.NotAllowed);
        }

        var factory = await context.FactoryAsync(cancellationToken);
        var maxPerDay = factory?.MaxSareesPerDay ?? FactoryInfo.DefaultMaxSareesPerDay;
        var today = (await context.TimeAsync(cancellationToken)).Today;
        var looms = (await context.LoomsAsync(cancellationToken)).ToDictionary(l => l.Id);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        var existing = (await context.Store.GetEntriesAsync(new DateRange(today, today), worker.Id, cancellationToken)).ToDictionary(e => e.LoomId);

        var now = context.Now;
        var changes = new ChangeSet();
        foreach (var (loomId, count) in counts)
        {
            if (!looms.TryGetValue(loomId, out var loom))
            {
                return Result.Fail<IReadOnlyList<ProductionEntry>>(ErrorCode.NotFound);
            }

            var rule = EntryRules.Check(Role.Employee, today, count, today, maxPerDay, rates.RateOn(worker.Id, loomId, today));
            if (rule != ErrorCode.None)
            {
                return Result.Fail<IReadOnlyList<ProductionEntry>>(rule, loom.Name);
            }

            existing.TryGetValue(loomId, out var old);
            if (old?.SareeCount == count)
            {
                continue;
            }

            if (old?.EnteredBy == EnteredBy.Admin)
            {
                return Result.Fail<IReadOnlyList<ProductionEntry>>(ErrorCode.NotAllowed, loom.Name);
            }

            var entry = new ProductionEntry(ProductionEntry.IdFor(worker.Id, loomId, today), worker.Id, today, count, EnteredBy.Employee, old?.CreatedAt ?? now, now, loomId);
            changes.Entries.Add(entry);
            changes.Audit.Add(context.Audit(AuditActions.EntrySaved, "Entry", entry.Id, old is null ? null : Describe(worker, loom, today, old.SareeCount), Describe(worker, loom, today, count)));
        }

        if (changes.Entries.Count > 0)
        {
            await context.Store.CommitAsync(changes, cancellationToken);
        }

        return Result.Success<IReadOnlyList<ProductionEntry>>(changes.Entries);
    }

    /// <summary>
    /// The loom boxes for one worker on one day, in loom order: every active loom with a rate that day, and every loom
    /// that already has an entry (so a disabled loom's count can still be corrected or removed).
    /// </summary>
    internal static IReadOnlyList<DaySheetCell> Cells(string employeeId, DateOnly date, IReadOnlyList<Loom> looms, RateBook rates, IReadOnlyList<ProductionEntry> entries)
    {
        var byLoom = entries.Where(e => e.EmployeeId == employeeId && e.Date == date).ToDictionary(e => e.LoomId);
        return looms
            .Select(l => (Loom: l, Rate: rates.RateOn(employeeId, l.Id, date), Entry: byLoom.GetValueOrDefault(l.Id)))
            .Where(x => x.Entry is not null || (x.Loom.IsActive && x.Rate is not null))
            .Select(x => new DaySheetCell(x.Loom, x.Entry?.SareeCount, x.Rate, x.Entry?.EnteredBy))
            .ToList();
    }

    private static string Describe(Employee employee, Loom loom, DateOnly date, int count) => $"{employee.FullName} {date:yyyy-MM-dd} {loom.Name}: {count}";
}

/// <summary>Dashboard and reports (admin).</summary>
public sealed class ReportService(WorkflowContext context)
{
    public async Task<Result<AdminDashboard>> DashboardAsync(CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<AdminDashboard>(ErrorCode.NotAllowed);
        }

        var today = (await context.TimeAsync(cancellationToken)).Today;
        var entries = await context.Store.GetEntriesAsync(EmployeeService.Span(today), null, cancellationToken);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        return Result.Success(ReportBuilder.Dashboard(today, await context.Store.GetEmployeesAsync(cancellationToken), rates, entries));
    }

    /// <summary>The Sunday–Saturday week that contains <paramref name="anyDayInWeek"/>.</summary>
    public Task<Result<PeriodReport>> WeeklyAsync(DateOnly anyDayInWeek, CancellationToken cancellationToken = default) =>
        PeriodAsync(Periods.PayWeek(anyDayInWeek), cancellationToken);

    public Task<Result<PeriodReport>> MonthlyAsync(DateOnly anyDayInMonth, CancellationToken cancellationToken = default) =>
        PeriodAsync(Periods.Month(anyDayInMonth), cancellationToken);

    public Task<Result<PeriodReport>> YearlyAsync(int year, CancellationToken cancellationToken = default) =>
        PeriodAsync(Periods.Year(year), cancellationToken);

    public async Task<DateOnly> TodayAsync(CancellationToken cancellationToken = default) => (await context.TimeAsync(cancellationToken)).Today;

    private async Task<Result<PeriodReport>> PeriodAsync(DateRange period, CancellationToken cancellationToken)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<PeriodReport>(ErrorCode.NotAllowed);
        }

        var entries = await context.Store.GetEntriesAsync(period, null, cancellationToken);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        return Result.Success(ReportBuilder.Period(period, await context.Store.GetEmployeesAsync(cancellationToken), await context.LoomsAsync(cancellationToken), rates, entries));
    }
}
