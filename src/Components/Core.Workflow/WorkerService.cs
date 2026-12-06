using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Reports;

namespace HandloomFactory.Core.Workflow;

/// <summary>The worker's own dashboard (§ Dashboard Requirements, Employee).</summary>
/// <param name="TodayLooms">A box per loom the worker weaves on today (D22); a loom the owner already set today is
/// locked for the worker (<see cref="DaySheetCell.EnteredBy"/> is Admin, D10).</param>
/// <param name="Weeks">Recent pay weeks, newest first, with payment status.</param>
public sealed record WorkerDashboard(Employee Worker, string FactoryName, EmployeeSummary Summary, IReadOnlyList<DaySheetCell> TodayLooms, int MaxPerDay, IReadOnlyList<WeekPayment> Weeks)
{
    /// <summary>The owner set every loom for today: nothing left for the worker to change.</summary>
    public bool TodayLocked => TodayLooms.Count > 0 && TodayLooms.All(c => c.EnteredBy == EnteredBy.Admin);
}

/// <summary>What a worker sees on their own phone: only their own data (D5).</summary>
public sealed class WorkerService(WorkflowContext context, PaymentService payments)
{
    public async Task<Result<WorkerDashboard>> DashboardAsync(CancellationToken cancellationToken = default)
    {
        if (context.Session.User is not { IsWorker: true } worker)
        {
            return Result.Fail<WorkerDashboard>(ErrorCode.NotAllowed);
        }

        var factory = await context.FactoryAsync(cancellationToken);
        var today = (await context.TimeAsync(cancellationToken)).Today;
        var entries = await context.Store.GetEntriesAsync(EmployeeService.Span(today), worker.Id, cancellationToken);
        var looms = await context.LoomsAsync(cancellationToken);
        var rates = new RateBook(await context.Store.GetRateChangesAsync(cancellationToken));
        var summary = ReportBuilder.ForEmployee(worker.Id, today, looms, rates, entries);
        var todayLooms = ProductionService.Cells(worker.Id, today, looms, rates, entries);
        var weeks = (await payments.HistoryAsync(worker.Id, 12, cancellationToken)).Value ?? [];
        return Result.Success(new WorkerDashboard(worker, factory?.Name ?? "", summary, todayLooms, factory?.MaxSareesPerDay ?? FactoryInfo.DefaultMaxSareesPerDay, weeks));
    }
}
