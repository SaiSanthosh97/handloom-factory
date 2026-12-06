using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.Tests;

/// <summary>
/// Shorthands for the many tests about one loom (everything before looms existed is "Loom 1", D22): they call the
/// per-loom use cases with <see cref="Loom.DefaultId"/>.
/// </summary>
public static class FirstLoom
{
    public const string Id = Loom.DefaultId;

    public static Task<Result<int>> SaveDayAsync(this ProductionService production, DateOnly date, Dictionary<string, int?> counts) =>
        production.SaveDayAsync(date, counts.ToDictionary(c => new EntryKey(c.Key, Id), c => c.Value));

    public static Task<Result<IReadOnlyList<ProductionEntry>>> SaveOwnTodayAsync(this ProductionService production, int count) =>
        production.SaveOwnTodayAsync(new Dictionary<string, int> { [Id] = count });

    public static Task<Result<Employee>> CreateAsync(this EmployeeService employees, string name, string? phone, Money rate, DateOnly from) =>
        employees.CreateAsync(name, phone, new Dictionary<string, Money> { [Id] = rate }, from);

    public static Task<Result> ChangeRateAsync(this EmployeeService employees, string employeeId, Money rate, DateOnly from) =>
        employees.ChangeRateAsync(employeeId, Id, rate, from);

    public static Money? RateOn(this RateBook rates, string employeeId, DateOnly day) => rates.RateOn(employeeId, Id, day);

    /// <summary>The first loom's current rate (or null).</summary>
    public static Money? CurrentRate(this IReadOnlyList<Core.Reports.LoomRate> rates) => rates.FirstOrDefault(r => r.Loom.Id == Id)?.Rate;
}
