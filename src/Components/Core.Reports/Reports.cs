using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;

namespace HandloomFactory.Core.Reports;

/// <summary>The owner's dashboard (§ Dashboard Requirements).</summary>
public sealed record AdminDashboard(
    DateOnly Today,
    DateRange Week,
    DateRange Month,
    int ActiveEmployees,
    int TodaySarees,
    IReadOnlyList<string> NotEnteredToday,
    int WeekSarees,
    Money WeekWages,
    int MonthSarees,
    Money MonthWages);

/// <summary>Sarees and earnings on one loom (D22).</summary>
public sealed record LoomTotal(Loom Loom, int Sarees, Money Earnings);

/// <summary>A loom's rate for one employee.</summary>
public sealed record LoomRate(Loom Loom, Money Rate);

/// <summary>One employee's row in a period report.</summary>
/// <param name="DailyCounts">Per day, all looms together.</param>
/// <param name="Looms">Per loom the employee wove on in the period, in loom order.</param>
public sealed record ReportRow(
    string EmployeeId,
    string Code,
    string Name,
    bool IsActive,
    IReadOnlyList<int?> DailyCounts,
    int Sarees,
    Money? Rate,
    bool RateVaries,
    Money Earnings,
    IReadOnlyList<LoomTotal> Looms);

/// <summary>A weekly (Sunday–Saturday), monthly or yearly report.</summary>
/// <param name="Looms">The looms that have sarees in the period, in loom order.</param>
public sealed record PeriodReport(DateRange Period, IReadOnlyList<DateOnly> Days, IReadOnlyList<ReportRow> Rows, int TotalSarees, Money TotalEarnings, IReadOnlyList<Loom> Looms);

/// <summary>One employee's own figures (worker dashboard and the owner's employee screen).</summary>
/// <param name="TodaySarees">All looms together; null when nothing is entered today.</param>
/// <param name="CurrentRates">The rate today (or the first one, if it starts later) for every loom the employee has a rate for, in loom order.</param>
public sealed record EmployeeSummary(
    DateOnly Today,
    int? TodaySarees,
    DateRange Week,
    EarningsSummary ThisWeek,
    DateRange Month,
    EarningsSummary ThisMonth,
    IReadOnlyList<LoomRate> CurrentRates);

/// <summary>
/// Report building: pure functions over employees, rate history and entries, so the owner's phone and a worker's
/// phone always compute the same numbers from the same data.
/// </summary>
public static class ReportBuilder
{
    /// <param name="entries">Entries for at least the current month and pay week (more is fine).</param>
    public static AdminDashboard Dashboard(DateOnly today, IReadOnlyList<Employee> employees, RateBook rates, IReadOnlyList<ProductionEntry> entries)
    {
        var week = Periods.PayWeek(today);
        var month = Periods.Month(today);
        var active = employees.Where(e => e.IsWorker && e.IsActive).OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase).ToList();
        var todays = entries.Where(e => e.Date == today).ToLookup(e => e.EmployeeId);
        var weekSummary = WageCalculator.Summarize(entries, rates, week).Values;
        var monthSummary = WageCalculator.Summarize(entries, rates, month).Values;

        return new AdminDashboard(
            today,
            week,
            month,
            active.Count,
            todays.Sum(g => g.Sum(e => e.SareeCount)),
            active.Where(e => !todays.Contains(e.Id)).Select(e => e.FullName).ToList(),
            weekSummary.Sum(s => s.Sarees),
            weekSummary.Aggregate(Money.Zero, (sum, s) => sum + s.Earnings),
            monthSummary.Sum(s => s.Sarees),
            monthSummary.Aggregate(Money.Zero, (sum, s) => sum + s.Earnings));
    }

    /// <summary>
    /// Report for any period. Rows: every active worker, plus disabled workers who have entries in the period.
    /// <see cref="ReportRow.DailyCounts"/> has one item per day only for periods of up to 7 days (weekly report).
    /// </summary>
    /// <param name="looms">All looms, in order.</param>
    public static PeriodReport Period(DateRange period, IReadOnlyList<Employee> employees, IReadOnlyList<Loom> looms, RateBook rates, IReadOnlyList<ProductionEntry> entries)
    {
        var inPeriod = entries.Where(e => period.Contains(e.Date)).ToList();
        var summaries = WageCalculator.Summarize(inPeriod, rates, period);
        var days = period.DayCount <= 7 ? period.Days().ToList() : [];
        var byEmployeeDay = inPeriod.GroupBy(e => (e.EmployeeId, e.Date)).ToDictionary(g => g.Key, g => g.Sum(e => e.SareeCount));
        var usedLooms = looms.Where(l => inPeriod.Any(e => e.LoomId == l.Id)).ToList();

        var rows = employees
            .Where(e => e.IsWorker && (e.IsActive || summaries.ContainsKey(e.Id)))
            .OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase)
            .Select(e =>
            {
                var summary = summaries.TryGetValue(e.Id, out var s) ? s : new EarningsSummary(e.Id, 0, Money.Zero, rates.RatesIn(e.Id, period));
                var daily = days.Select(d => byEmployeeDay.TryGetValue((e.Id, d), out var count) ? count : (int?)null).ToList();
                var own = inPeriod.Where(x => x.EmployeeId == e.Id).ToList();
                var perLoom = usedLooms
                    .Select(l => own.Where(x => x.LoomId == l.Id).ToList() is { Count: > 0 } onLoom
                        ? new LoomTotal(l, onLoom.Sum(x => x.SareeCount), onLoom.Aggregate(Money.Zero, (sum, x) => sum + WageCalculator.EarningsFor(x, rates)))
                        : null)
                    .OfType<LoomTotal>()
                    .ToList();
                return new ReportRow(e.Id, e.Code, e.FullName, e.IsActive, daily, summary.Sarees, summary.SingleRate, summary.RateVaries, summary.Earnings, perLoom);
            })
            .ToList();

        return new PeriodReport(period, days, rows, rows.Sum(r => r.Sarees), rows.Aggregate(Money.Zero, (sum, r) => sum + r.Earnings), usedLooms);
    }

    /// <param name="looms">All looms, in order.</param>
    public static EmployeeSummary ForEmployee(string employeeId, DateOnly today, IReadOnlyList<Loom> looms, RateBook rates, IReadOnlyList<ProductionEntry> entries)
    {
        var own = entries.Where(e => e.EmployeeId == employeeId).ToList();
        var week = Periods.PayWeek(today);
        var month = Periods.Month(today);
        var todays = own.Where(e => e.Date == today).ToList();
        return new EmployeeSummary(
            today,
            todays.Count > 0 ? todays.Sum(e => e.SareeCount) : null,
            week,
            WageCalculator.SummarizeOne(employeeId, own, rates, week),
            month,
            WageCalculator.SummarizeOne(employeeId, own, rates, month),
            looms.Select(l => rates.CurrentRate(employeeId, l.Id, today) is { } rate ? new LoomRate(l, rate) : null).OfType<LoomRate>().ToList());
    }
}
