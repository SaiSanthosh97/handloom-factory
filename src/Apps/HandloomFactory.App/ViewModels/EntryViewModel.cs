using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandloomFactory.App.Resources.Strings;
using HandloomFactory.App.Services;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.App.ViewModels;

/// <summary>One loom's number box in a worker's card on the day screen (D22).</summary>
public sealed partial class EntryCell : ObservableObject
{
    private readonly Action _changed;

    public EntryCell(DaySheetCell cell, bool showLoom, Action changed)
    {
        _changed = changed;
        LoomId = cell.Loom.Id;
        Saved = cell.SareeCount;
        Text = cell.SareeCount?.ToString(CultureInfo.InvariantCulture) ?? "";
        var rate = cell.Rate is { } r ? Show.PerSaree(r) : AppResources.Entry_NoRate;
        var label = showLoom ? $"{cell.Loom.Name} · {rate}" : rate;
        Note = cell.EnteredBy == EnteredBy.Employee ? $"{label} · {AppResources.Entry_ByWorker}" : label;
    }

    public string LoomId { get; }

    public int? Saved { get; }

    /// <summary>"Loom 2 · ₹700 per saree · entered by worker" (the loom name only when the factory has several looms).</summary>
    public string Note { get; }

    [ObservableProperty]
    public partial string Text { get; set; }

    partial void OnTextChanged(string value) => _changed();

    /// <summary>The typed number; null for an empty box. False when the text isn't a whole number.</summary>
    public bool TryRead(out int? count)
    {
        count = null;
        var text = Text.Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            count = n;
            return true;
        }

        return false;
    }

    public bool IsDirty => !TryRead(out var count) || count != Saved;
}

/// <summary>One worker's card on the day screen: name, notes and a box per loom.</summary>
public sealed class EntryRow
{
    public EntryRow(DaySheetRow row, bool showLooms, Action changed)
    {
        Employee = row.Employee;
        Cells = row.Looms.Select(c => new EntryCell(c, showLooms, changed)).ToList();
        Note = Cells.Count == 0 ? AppResources.Entry_NoRate : row.WeekPaid ? AppResources.Entry_WeekPaid : "";
    }

    public Employee Employee { get; }

    public IReadOnlyList<EntryCell> Cells { get; }

    public string Name => Employee.IsActive ? Employee.FullName : $"{Employee.FullName} {AppResources.Entry_Disabled}";

    /// <summary>"No rate on this day", or that the week is already paid.</summary>
    public string Note { get; }

    public bool HasNote => Note.Length > 0;
}

/// <summary>
/// The owner enters a whole day at once: every active worker with a number box (D9: any day up to today).
/// Defaults to today; arrows move a day back or forward.
/// </summary>
public sealed partial class EntryViewModel : ObservableObject
{
    private readonly ProductionService _production;
    private readonly Dialogs _dialogs;
    private readonly SyncScheduler _scheduler;

    public EntryViewModel(ProductionService production, Dialogs dialogs, SyncScheduler scheduler)
    {
        _production = production;
        _dialogs = dialogs;
        _scheduler = scheduler;

        // A worker's phone sent numbers: show them, unless the owner is typing (their numbers are kept).
        scheduler.Synced += report =>
        {
            if (report.Received > 0 && _loaded != default && !IsDirty && !IsBusy)
            {
                _ = LoadAsync();
            }
        };
    }

    public ObservableCollection<EntryRow> Rows { get; } = [];

    [ObservableProperty]
    public partial DateTime? Date { get; set; }

    [ObservableProperty]
    public partial DateTime MaxDate { get; set; } = DateTime.Today;

    [ObservableProperty]
    public partial string DateTitle { get; set; } = "";

    [ObservableProperty]
    public partial bool CanGoNext { get; set; }

    [ObservableProperty]
    public partial string TotalText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasRows { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    private DateOnly _loaded;
    private DateOnly _today;
    private bool _loading;

    public bool IsDirty => Rows.Any(r => r.Cells.Any(c => c.IsDirty));

    /// <summary>Opens today (or reloads the current day when coming back to the tab).</summary>
    public async Task LoadAsync(DateOnly? day = null)
    {
        _loading = true;
        try
        {
            var target = day ?? (_loaded == default ? (DateOnly?)null : _loaded);
            var result = await _production.GetDayAsync(target ?? DateOnly.FromDateTime(DateTime.Today));
            if (!result.Ok)
            {
                return;
            }

            var sheet = result.Value!;
            if (target is null && sheet.Date != sheet.Today)
            {
                result = await _production.GetDayAsync(sheet.Today); // the factory's "today", not the phone's
                sheet = result.Value!;
            }

            _today = sheet.Today;
            _loaded = sheet.Date;
            MaxDate = sheet.Today.ToDateTime(TimeOnly.MinValue);
            Date = sheet.Date.ToDateTime(TimeOnly.MinValue);
            DateTitle = sheet.IsToday ? $"{AppResources.Entry_Today} · {Show.DayWithYear(sheet.Date)}" : Show.DayWithYear(sheet.Date);
            CanGoNext = sheet.Date < sheet.Today;
            Rows.Clear();
            var showLooms = sheet.Rows.SelectMany(r => r.Looms).Select(c => c.Loom.Id).Distinct().Count() > 1;
            foreach (var row in sheet.Rows)
            {
                Rows.Add(new EntryRow(row, showLooms, UpdateTotal));
            }

            HasRows = Rows.Count > 0;
            UpdateTotal();
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnDateChanged(DateTime? value)
    {
        if (!_loading && value is { } picked && DateOnly.FromDateTime(picked) != _loaded)
        {
            _ = MoveToAsync(DateOnly.FromDateTime(picked));
        }
    }

    [RelayCommand]
    private Task PreviousAsync() => MoveToAsync(_loaded.AddDays(-1));

    [RelayCommand]
    private Task NextAsync() => _loaded < _today ? MoveToAsync(_loaded.AddDays(1)) : Task.CompletedTask;

    [RelayCommand]
    private Task TodayAsync() => MoveToAsync(_today);

    /// <summary>Asks before throwing away typed numbers.</summary>
    public async Task<bool> ConfirmLeaveAsync() =>
        !IsDirty || await _dialogs.ConfirmAsync(AppResources.Entry_DiscardTitle, AppResources.Entry_DiscardText, AppResources.Entry_Discard);

    private async Task MoveToAsync(DateOnly day)
    {
        if (!await ConfirmLeaveAsync())
        {
            _loading = true;
            Date = _loaded.ToDateTime(TimeOnly.MinValue);
            _loading = false;
            return;
        }

        await LoadAsync(day);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var counts = new Dictionary<EntryKey, int?>();
        foreach (var row in Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (!cell.TryRead(out var count))
                {
                    await _dialogs.AlertAsync(AppResources.Common_Check, Show.Format(AppResources.Entry_NotANumber, row.Employee.FullName));
                    return;
                }

                if (count != cell.Saved)
                {
                    counts[new EntryKey(row.Employee.Id, cell.LoomId)] = count;
                }
            }
        }

        if (counts.Count == 0)
        {
            Dialogs.Toast(AppResources.Entry_NothingChanged);
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _production.SaveDayAsync(_loaded, counts);
            if (!result.Ok)
            {
                await _dialogs.ErrorAsync(result.Error);
                return;
            }

            Dialogs.Toast(AppResources.Entry_Saved);
            await LoadAsync(_loaded);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Fetch numbers from workers' phones now, then reload the day (typed numbers are asked about first).</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!await ConfirmLeaveAsync())
        {
            return;
        }

        await _scheduler.RefreshAsync();
        await LoadAsync();
    }

    private void UpdateTotal() =>
        TotalText = Show.Format(AppResources.Entry_Total, Rows.Sum(r => r.Cells.Sum(c => c.TryRead(out var n) ? n ?? 0 : 0)));
}
