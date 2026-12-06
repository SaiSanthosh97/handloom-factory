using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandloomFactory.App.Resources.Strings;
using HandloomFactory.App.Services;
using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Sync;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.App.ViewModels;

public sealed record WorkerListItem(string Id, string Name, string Detail, bool IsActive);

/// <summary>The Workers tab: active workers first, then disabled ones; each with their rate on every loom.</summary>
public sealed partial class WorkersViewModel(EmployeeService employees) : ObservableObject
{
    public ObservableCollection<WorkerListItem> Workers { get; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public async Task LoadAsync()
    {
        var result = await employees.ListAsync();
        var items = result.Value ?? [];
        var severalLooms = items.SelectMany(i => i.Rates).Select(r => r.Loom.Id).Distinct().Count() > 1;
        Workers.Clear();
        foreach (var item in items)
        {
            var e = item.Employee;
            var rate = item.Rates.Count == 0 ? AppResources.Entry_NoRate
                : severalLooms ? string.Join(" · ", item.Rates.Select(r => Show.LoomRate(r.Loom.Name, r.Rate)))
                : Show.PerSaree(item.Rates[0].Rate);
            Workers.Add(new WorkerListItem(e.Id, e.IsOwner ? Show.Format(AppResources.Workers_OwnerName, e.FullName) : e.FullName, e.IsActive ? $"{e.Code} · {rate}" : $"{e.Code} · {AppResources.Workers_Disabled}", e.IsActive));
        }

        IsEmpty = Workers.Count == 0;
    }

    [RelayCommand]
    private Task AddAsync() => Nav.GoAsync("workerdetail");

    [RelayCommand]
    private Task OpenAsync(WorkerListItem item) => Nav.GoAsync($"workerdetail?id={Uri.EscapeDataString(item.Id)}");
}

/// <summary>A loom's rate box when adding a worker (D22): empty = the worker doesn't weave on it.</summary>
public sealed partial class LoomRateInput(Loom loom) : ObservableObject
{
    public Loom Loom { get; } = loom;

    [ObservableProperty]
    public partial string Text { get; set; } = "";
}

/// <summary>Add a worker, or view/edit one: name, phone, rates per loom (with history), this week/month, disable/enable.</summary>
public sealed partial class WorkerViewModel(EmployeeService employees, LoomService looms, ReportService reports, PaymentService payments, SyncEngine sync, Dialogs dialogs) : ObservableObject, IQueryAttributable
{
    private string? _id;

    public ObservableCollection<string> RateHistory { get; } = [];

    /// <summary>New worker: a rate box per active loom.</summary>
    public ObservableCollection<LoomRateInput> NewRates { get; } = [];

    /// <summary>"Change rate": the active looms to choose from.</summary>
    public ObservableCollection<Loom> Looms { get; } = [];

    [ObservableProperty]
    public partial Loom? RateLoom { get; set; }

    /// <summary>More than one active loom: show the loom choice and loom names.</summary>
    [ObservableProperty]
    public partial bool HasSeveralLooms { get; set; }

    /// <summary>The current rate per loom (shown above the history).</summary>
    [ObservableProperty]
    public partial string RatesText { get; set; } = "";

    private IReadOnlyList<Core.Reports.LoomRate> _currentRates = [];

    partial void OnRateLoomChanged(Loom? value) =>
        NewRateText = _currentRates.FirstOrDefault(r => r.Loom.Id == value?.Id)?.Rate.ToPlainString() ?? "";

    /// <summary>The last 12 pay weeks, newest first: sarees, earnings and whether paid.</summary>
    public ObservableCollection<string> History { get; } = [];

    [ObservableProperty]
    public partial bool IsNew { get; set; } = true;

    [ObservableProperty]
    public partial string PhoneText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsPhoneLinked { get; set; }

    /// <summary>Show the QR code that links (or re-links) this worker's own phone.</summary>
    [RelayCommand]
    private async Task LinkPhoneAsync()
    {
        if (IsPhoneLinked && !await dialogs.ConfirmAsync(AppResources.Worker_RelinkTitle, AppResources.Worker_RelinkText, AppResources.Worker_LinkPhone))
        {
            return;
        }

        await Nav.GoAsync($"linkphone?id={Uri.EscapeDataString(_id!)}");
    }

    [RelayCommand]
    private async Task UnlinkPhoneAsync()
    {
        if (!await dialogs.ConfirmAsync(AppResources.Worker_UnlinkTitle, Show.Format(AppResources.Worker_UnlinkText, Name), AppResources.Worker_Unlink))
        {
            return;
        }

        await sync.UnlinkAsync(_id!);
        await LoadAsync();
    }

    [ObservableProperty]
    public partial string Title { get; set; } = AppResources.Worker_NewTitle;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Phone { get; set; } = "";

    [ObservableProperty]
    public partial DateTime? RateFrom { get; set; }

    [ObservableProperty]
    public partial string CodeText { get; set; } = "";

    [ObservableProperty]
    public partial string TodayText { get; set; } = "";

    [ObservableProperty]
    public partial string WeekText { get; set; } = "";

    [ObservableProperty]
    public partial string MonthText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsActive { get; set; } = true;

    /// <summary>The owner, who also weaves (0.6.0): no phone link and no disable.</summary>
    [ObservableProperty]
    public partial bool IsOwnerRecord { get; set; }

    [ObservableProperty]
    public partial string NewRateText { get; set; } = "";

    [ObservableProperty]
    public partial DateTime? NewRateFrom { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query) =>
        _id = query.TryGetValue("id", out var id) ? Uri.UnescapeDataString(id.ToString() ?? "") : null;

    public async Task LoadAsync()
    {
        var today = await reports.TodayAsync();
        var active = ((await looms.ListAsync()).Value ?? []).Where(l => l.IsActive).ToList();
        HasSeveralLooms = active.Count > 1;
        if (_id is null)
        {
            IsNew = true;
            Title = AppResources.Worker_NewTitle;
            RateFrom = Periods.PayWeek(today).Start.ToDateTime(TimeOnly.MinValue); // so this week's days can be entered
            if (NewRates.Count == 0)
            {
                foreach (var loom in active)
                {
                    NewRates.Add(new LoomRateInput(loom));
                }
            }

            return;
        }

        var result = await employees.GetAsync(_id);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            await Nav.BackAsync();
            return;
        }

        var d = result.Value!;
        IsNew = false;
        Title = d.Employee.FullName;
        Name = d.Employee.FullName;
        Phone = d.Employee.PhoneNumber ?? "";
        IsActive = d.Employee.IsActive;
        IsOwnerRecord = d.Employee.IsOwner;
        CodeText = Show.Format(AppResources.Worker_Code, d.Employee.Code);
        TodayText = Show.Format(AppResources.Worker_Today, d.Summary.TodaySarees is { } t ? Show.Sarees(t) : AppResources.Worker_NotEntered);
        WeekText = Show.Format(AppResources.Worker_ThisWeek, d.Summary.ThisWeek.Sarees, d.Summary.ThisWeek.Earnings);
        MonthText = Show.Format(AppResources.Worker_ThisMonth, d.Summary.ThisMonth.Sarees, d.Summary.ThisMonth.Earnings);
        _currentRates = d.Summary.CurrentRates;
        RatesText = d.Summary.CurrentRates.Count == 0 ? AppResources.Entry_NoRate
            : string.Join("\n", d.Summary.CurrentRates.Select(r => HasSeveralLooms || d.Summary.CurrentRates.Count > 1 ? Show.LoomRate(r.Loom.Name, r.Rate) : Show.PerSaree(r.Rate)));
        Looms.Clear();
        foreach (var loom in active)
        {
            Looms.Add(loom);
        }

        RateLoom = active.FirstOrDefault(l => _currentRates.Any(r => r.Loom.Id == l.Id)) ?? active.FirstOrDefault();
        NewRateText = _currentRates.FirstOrDefault(r => r.Loom.Id == RateLoom?.Id)?.Rate.ToPlainString() ?? "";
        NewRateFrom = today.ToDateTime(TimeOnly.MinValue);
        RateHistory.Clear();
        var names = d.Looms.ToDictionary(l => l.Id, l => l.Name);
        var showLoom = d.RateHistory.Select(c => c.LoomId).Distinct().Count() > 1 || HasSeveralLooms;
        foreach (var change in d.RateHistory)
        {
            RateHistory.Add(showLoom
                ? Show.Format(AppResources.Worker_RateLoomFromItem, names.GetValueOrDefault(change.LoomId, change.LoomId), change.Rate, Show.DayWithYear(change.EffectiveFrom))
                : Show.Format(AppResources.Worker_RateFromItem, change.Rate, Show.DayWithYear(change.EffectiveFrom)));
        }

        var channel = await sync.ChannelAsync(_id);
        IsPhoneLinked = channel is { IsLinked: true };
        PhoneText = channel switch
        {
            { IsLinked: true, LastSeenAt: { } seen } => Show.Format(AppResources.Worker_PhoneLinkedSeen, seen.ToLocalTime().ToString("d MMM HH:mm", System.Globalization.CultureInfo.CurrentCulture)),
            { IsLinked: true } => AppResources.Worker_PhoneLinked,
            _ => AppResources.Worker_PhoneNotLinked,
        };

        History.Clear();
        foreach (var week in (await payments.HistoryAsync(_id)).Value ?? [])
        {
            var state = week.Status switch
            {
                PaymentStatus.Paid => Show.Format(AppResources.Worker_HistoryPaid, week.Total, Show.Day(week.PaidDate!.Value)),
                PaymentStatus.Pending => Show.Format(AppResources.Worker_HistoryPending, week.Total),
                _ => AppResources.Worker_HistoryNothing,
            };
            var line = week.Status == PaymentStatus.Nothing
                ? Show.Format(AppResources.Worker_HistoryLine, Show.Range(week.Week), state)
                : Show.Format(AppResources.Worker_HistoryLine, Show.Range(week.Week), $"{Show.Sarees(week.Sarees)} · {state}");
            History.Add(line);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (IsNew)
            {
                var rates = new Dictionary<string, Money>();
                foreach (var input in NewRates.Where(i => i.Text.Trim().Length > 0))
                {
                    if (!Money.TryParse(input.Text, out var rate) || rate.Paise <= 0)
                    {
                        await dialogs.ErrorAsync(new Error(ErrorCode.RateInvalid, input.Loom.Name));
                        return;
                    }

                    rates[input.Loom.Id] = rate;
                }

                var created = await employees.CreateAsync(Name, Phone, rates, DateOnly.FromDateTime(RateFrom ?? DateTime.Today));
                if (!created.Ok)
                {
                    await dialogs.ErrorAsync(created.Error);
                    return;
                }
            }
            else
            {
                var updated = await employees.UpdateAsync(_id!, Name, Phone);
                if (!updated.Ok)
                {
                    await dialogs.ErrorAsync(updated.Error);
                    return;
                }
            }

            Dialogs.Toast(AppResources.Worker_Saved);
            await Nav.BackAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ChangeRateAsync()
    {
        if (!Money.TryParse(NewRateText, out var rate) || rate.Paise <= 0)
        {
            await dialogs.ErrorAsync(new Error(ErrorCode.RateInvalid));
            return;
        }

        if (RateLoom is not { } loom)
        {
            return;
        }

        var result = await employees.ChangeRateAsync(_id!, loom.Id, rate, DateOnly.FromDateTime(NewRateFrom ?? DateTime.Today));
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        Dialogs.Toast(AppResources.Worker_RateChanged);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task ToggleActiveAsync()
    {
        if (IsActive && !await dialogs.ConfirmAsync(Show.Format(AppResources.Worker_DisableTitle, Name), Show.Format(AppResources.Worker_DisableText, Name), AppResources.Worker_Disable))
        {
            return;
        }

        var result = await employees.SetActiveAsync(_id!, !IsActive);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        await LoadAsync();
    }
}
