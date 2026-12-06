using HandloomFactory.Core.Common;

namespace HandloomFactory.Core.Factory;

/// <summary>
/// Every employee's rate history per loom, answering "what did one saree on this loom pay on this day?" (D6, D22). A
/// rate change applies from its date on; earlier days keep the earlier rate, so changing a rate never changes past
/// earnings.
/// </summary>
public sealed class RateBook
{
    private readonly Dictionary<(string Employee, string Loom), RateChange[]> _byEmployeeLoom;
    private readonly Dictionary<string, RateChange[]> _byEmployee;

    public RateBook(IEnumerable<RateChange> changes)
    {
        var all = changes.ToList();
        _byEmployeeLoom = all
            .GroupBy(c => (c.EmployeeId, c.LoomId))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.EffectiveFrom).ToArray());
        _byEmployee = all
            .GroupBy(c => c.EmployeeId)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.LoomId == Loom.DefaultId ? 0 : 1).ThenBy(c => c.LoomId).ThenBy(c => c.EffectiveFrom).ToArray());
    }

    /// <returns>The rate in effect on the day for that loom, or null when the employee had no rate for it yet.</returns>
    public Money? RateOn(string employeeId, string loomId, DateOnly day)
    {
        if (!_byEmployeeLoom.TryGetValue((employeeId, loomId), out var changes))
        {
            return null;
        }

        Money? rate = null;
        foreach (var change in changes)
        {
            if (change.EffectiveFrom > day)
            {
                break;
            }

            rate = change.Rate;
        }

        return rate;
    }

    /// <summary>The loom's rate today or the first one set (when it only starts in the future).</summary>
    public Money? CurrentRate(string employeeId, string loomId, DateOnly today) =>
        RateOn(employeeId, loomId, today) ?? (_byEmployeeLoom.TryGetValue((employeeId, loomId), out var c) && c.Length > 0 ? c[0].Rate : null);

    /// <summary>The looms the employee has (or will have) a rate for: the first loom first (screens sort by <see cref="Loom.Order"/>).</summary>
    public IReadOnlyList<string> LoomsOf(string employeeId) =>
        History(employeeId).Select(c => c.LoomId).Distinct().ToList();

    /// <summary>Whether any loom pays the employee on the day (i.e. they can be entered for it).</summary>
    public bool HasRateOn(string employeeId, DateOnly day) => LoomsOf(employeeId).Any(l => RateOn(employeeId, l, day) is not null);

    /// <summary>Every rate change of the employee, all looms (first loom first, then by loom and date).</summary>
    public IReadOnlyList<RateChange> History(string employeeId) =>
        _byEmployee.TryGetValue(employeeId, out var changes) ? changes : [];

    /// <summary>The distinct rates that applied on the days in the range, over all looms (for a report's "Rate" column).</summary>
    public IReadOnlyList<Money> RatesIn(string employeeId, DateRange range)
    {
        var rates = new List<Money>();
        foreach (var loom in LoomsOf(employeeId))
        {
            if (RateOn(employeeId, loom, range.Start) is { } first && !rates.Contains(first))
            {
                rates.Add(first);
            }

            foreach (var change in _byEmployeeLoom[(employeeId, loom)])
            {
                if (change.EffectiveFrom > range.Start && change.EffectiveFrom <= range.End && !rates.Contains(change.Rate))
                {
                    rates.Add(change.Rate);
                }
            }
        }

        return rates;
    }
}

/// <summary>Sarees and earnings for one employee over a period.</summary>
public sealed record EarningsSummary(string EmployeeId, int Sarees, Money Earnings, IReadOnlyList<Money> Rates)
{
    /// <summary>The single rate for the period, or null when it changed during the period ("varies") or none applied.</summary>
    public Money? SingleRate => Rates.Count == 1 ? Rates[0] : null;

    public bool RateVaries => Rates.Count > 1;
}

/// <summary>
/// The wage rule: earnings for a day = Σ over looms (sarees on that loom × the employee's rate for that loom on that
/// day). Everything is computed, never typed (no manual calculations).
/// </summary>
public static class WageCalculator
{
    public static Money EarningsFor(ProductionEntry entry, RateBook rates) =>
        (rates.RateOn(entry.EmployeeId, entry.LoomId, entry.Date) ?? Money.Zero) * entry.SareeCount;

    /// <summary>One summary per employee that has entries in the range.</summary>
    public static IReadOnlyDictionary<string, EarningsSummary> Summarize(IEnumerable<ProductionEntry> entries, RateBook rates, DateRange range)
    {
        var result = new Dictionary<string, EarningsSummary>();
        foreach (var group in entries.Where(e => range.Contains(e.Date)).GroupBy(e => e.EmployeeId))
        {
            var sarees = 0;
            var earnings = Money.Zero;
            foreach (var entry in group)
            {
                sarees += entry.SareeCount;
                earnings += EarningsFor(entry, rates);
            }

            result[group.Key] = new EarningsSummary(group.Key, sarees, earnings, rates.RatesIn(group.Key, range));
        }

        return result;
    }

    public static EarningsSummary SummarizeOne(string employeeId, IEnumerable<ProductionEntry> entries, RateBook rates, DateRange range) =>
        Summarize(entries.Where(e => e.EmployeeId == employeeId), rates, range).TryGetValue(employeeId, out var summary)
            ? summary
            : new EarningsSummary(employeeId, 0, Money.Zero, rates.RatesIn(employeeId, range));
}

/// <summary>Who may enter which day (§ Saree Entry Rules). Checked for each loom's count separately.</summary>
public static class EntryRules
{
    /// <param name="rateOnDate">The employee's rate for the loom being entered, on that date.</param>
    /// <returns><see cref="ErrorCode.None"/> when allowed.</returns>
    public static ErrorCode Check(Role actor, DateOnly date, int count, DateOnly today, int maxPerDay, Money? rateOnDate)
    {
        if (date > today)
        {
            return ErrorCode.FutureDate;
        }

        if (actor == Role.Employee && date != today)
        {
            return ErrorCode.NotAllowed; // D9: only the admin adds or changes past days
        }

        if (count < 0 || count > maxPerDay)
        {
            return ErrorCode.CountOutOfRange;
        }

        return rateOnDate is null ? ErrorCode.NoRateOnDate : ErrorCode.None;
    }
}
