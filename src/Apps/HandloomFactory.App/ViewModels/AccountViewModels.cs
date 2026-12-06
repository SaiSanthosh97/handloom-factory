using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandloomFactory.App.Resources.Strings;
using HandloomFactory.App.Services;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.App.ViewModels;

/// <summary>Decides where the app starts: "can't open data", first-launch setup, or the PIN login.</summary>
/// <remarks>The use cases are resolved only after the database is open (or started fresh), because they keep its store.</remarks>
public sealed class StartViewModel(AppHost host, IServiceProvider services, Dialogs dialogs)
{
    public async Task RouteAsync()
    {
        if (!host.Open())
        {
            if (!await dialogs.ConfirmAsync(AppResources.Start_DbErrorTitle, AppResources.Start_DbErrorText, AppResources.Start_StartFresh) || !host.StartFresh())
            {
                Application.Current?.Quit();
                return;
            }
        }

        await GoToEntryScreenAsync(services.GetRequiredService<AccountService>());
    }

    /// <summary>Setup (new phone), choose a PIN (data imported for an owner without a PIN here), or login.</summary>
    public static async Task GoToEntryScreenAsync(AccountService accounts)
    {
        if (!await accounts.IsSetUpAsync())
        {
            // A worker's phone that scanned the QR but hasn't been confirmed yet goes back to waiting.
            var sync = IPlatformApplication.Current?.Services.GetService<Core.Sync.SyncEngine>();
            var joining = sync is not null && await sync.WorkerStateAsync() == Core.Sync.ChannelState.Joining;
            await Nav.GoAsync(joining ? "//join" : "//setup");
        }
        else if (await accounts.PersonNeedingPinAsync() is not null)
        {
            await Nav.GoAsync("//newpin");
        }
        else
        {
            await Nav.LoginAsync();
        }
    }
}

/// <summary>After importing data on a new phone: the owner chooses a PIN for this phone (PINs are never exported).</summary>
public sealed partial class NewPinViewModel(AccountService accounts, Dialogs dialogs) : ObservableObject
{
    [ObservableProperty]
    public partial string Intro { get; set; } = "";

    [ObservableProperty]
    public partial string Pin { get; set; } = "";

    [ObservableProperty]
    public partial string ConfirmPin { get; set; } = "";

    public async Task LoadAsync() =>
        Intro = Show.Format(AppResources.NewPin_Intro, (await accounts.PersonNeedingPinAsync())?.FullName ?? "");

    [RelayCommand]
    private async Task SaveAsync()
    {
        var result = await accounts.SetFirstPinAsync(Pin, ConfirmPin);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        await Nav.HomeAsync();
    }
}

/// <summary>First launch on the owner's phone: factory name, owner name, PIN twice, or restore from an export file.</summary>
public sealed partial class SetupViewModel(AccountService accounts, DataService data, Dialogs dialogs) : ObservableObject
{
    /// <summary>A worker's own phone: link it to the owner's phone with the QR code (TD-03).</summary>
    [RelayCommand]
    private Task JoinAsWorkerAsync() => Nav.GoAsync("//join");

    /// <summary>New phone, existing factory: import an export file instead of starting empty (D18).</summary>
    [RelayCommand]
    private async Task RestoreAsync()
    {
        var text = await DataFiles.PickAsync();
        if (text is null)
        {
            return;
        }

        var preview = data.Preview(text);
        if (!preview.Ok)
        {
            await dialogs.ErrorAsync(preview.Error);
            return;
        }

        var p = preview.Value!;
        var range = p.FirstDay is { } first && p.LastDay is { } last ? Show.Format(AppResources.Settings_ImportRange, Show.DayWithYear(first), Show.DayWithYear(last)) : "";
        var summary = Show.Format(AppResources.Settings_ImportSummary, p.FactoryName, p.ExportedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture), p.Workers, p.Entries, p.Payments, range);
        if (!await dialogs.ConfirmAsync(AppResources.Settings_ImportTitle, summary, AppResources.Settings_ImportReplace))
        {
            return;
        }

        var imported = await data.ImportAsync(p.Data);
        if (!imported.Ok)
        {
            await dialogs.ErrorAsync(imported.Error);
            return;
        }

        await StartViewModel.GoToEntryScreenAsync(accounts);
    }

    [ObservableProperty]
    public partial string FactoryName { get; set; } = "";

    [ObservableProperty]
    public partial string OwnerName { get; set; } = "";

    [ObservableProperty]
    public partial string Pin { get; set; } = "";

    [ObservableProperty]
    public partial string ConfirmPin { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await accounts.SetUpFactoryAsync(FactoryName, OwnerName, Pin, ConfirmPin, TimeZoneInfo.Local.Id);
            if (!result.Ok)
            {
                await dialogs.ErrorAsync(result.Error);
                return;
            }

            LoginViewModel.RememberLastUser(result.Value!.Id);
            await Nav.HomeAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class PersonItem(Employee employee) : ObservableObject
{
    public Employee Employee { get; } = employee;

    public string Name => Employee.FullName;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>Login (D2): tap your name, type your 4-digit PIN. It logs in as soon as the 4th digit is typed.</summary>
public sealed partial class LoginViewModel(AccountService accounts, Dialogs dialogs) : ObservableObject
{
    /// <summary>
    /// "Forgot PIN?" (0.6.0). Owner's phone: confirm the phone's screen lock, then choose a new PIN. Worker's phone: the
    /// owner re-links it (a new PIN is chosen then).
    /// </summary>
    [RelayCommand]
    private async Task ForgotPinAsync()
    {
        if (await accounts.OwnerAsync() is null)
        {
            await dialogs.AlertAsync(AppResources.Login_ForgotPin, AppResources.Login_ForgotWorker);
            return;
        }

        if (!DeviceLock.IsSet)
        {
            await dialogs.AlertAsync(AppResources.Login_ForgotPin, AppResources.Login_ForgotNoLock);
            return;
        }

        if (!await DeviceLock.ConfirmAsync(AppResources.Login_ForgotPin, AppResources.Login_ForgotUnlock))
        {
            return;
        }

        var pin = await dialogs.PromptAsync(AppResources.Login_ForgotPin, AppResources.Settings_NewPin, Keyboard.Numeric, 4);
        if (pin is null)
        {
            return;
        }

        var again = await dialogs.PromptAsync(AppResources.Login_ForgotPin, AppResources.Settings_ConfirmPin, Keyboard.Numeric, 4);
        if (again is null)
        {
            return;
        }

        var result = await accounts.ResetOwnerPinAsync(pin, again);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        Dialogs.Toast(AppResources.Settings_PinChanged);
        await Nav.HomeAsync();
    }

    public ObservableCollection<PersonItem> People { get; } = [];

    [ObservableProperty]
    public partial PersonItem? Selected { get; set; }

    [ObservableProperty]
    public partial string Pin { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowPeople { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>Raised after a wrong PIN, so the page puts the keyboard back on the PIN box.</summary>
    public event Action? TryAgain;

    public static void RememberLastUser(string employeeId) => Preferences.Default.Set("login.last", employeeId);

    public async Task LoadAsync()
    {
        Pin = "";
        Message = "";
        People.Clear();
        foreach (var person in await accounts.LoginChoicesAsync())
        {
            People.Add(new PersonItem(person));
        }

        var last = Preferences.Default.Get("login.last", "");
        Choose(People.FirstOrDefault(p => p.Employee.Id == last) ?? People.FirstOrDefault());
        ShowPeople = People.Count > 1;
    }

    [RelayCommand]
    private void Choose(PersonItem? person)
    {
        foreach (var p in People)
        {
            p.IsSelected = p == person;
        }

        Selected = person;
        Pin = "";
        Message = "";
    }

    partial void OnPinChanged(string value)
    {
        if (value.Length == Core.Security.Pins.Length)
        {
            // Run after Android has finished handling the 4th key press: clearing the box from inside that key event
            // crashes Android's password field (IndexOutOfBoundsException in setSpan), found in the emulator test.
            Application.Current!.Dispatcher.Dispatch(() => _ = LoginAsync());
        }
    }

    private async Task LoginAsync()
    {
        if (IsBusy || Selected is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var outcome = await accounts.LoginAsync(Selected.Employee.Id, Pin);
            if (outcome.Success)
            {
                RememberLastUser(Selected.Employee.Id);
                Pin = "";
                await Nav.HomeAsync();
                return;
            }

            Pin = "";
            Message = outcome.LockedUntil is { } until
                ? Show.Format(AppResources.Login_Locked, Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds)))
                : outcome.AttemptsLeft > 0 ? Show.Format(AppResources.Login_WrongPin, outcome.AttemptsLeft) : AppResources.Login_WrongPinNoCount;
            TryAgain?.Invoke();
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>A loom in Settings: its name, or "Loom 3 (not in use)".</summary>
public sealed record LoomItem(Core.Factory.Loom Loom)
{
    public string Text => Loom.IsActive ? Loom.Name : $"{Loom.Name} ({AppResources.Loom_Disabled})";
}

/// <summary>Settings: factory, looms, version and updates, change PIN, log out.</summary>
public sealed partial class SettingsViewModel(AppHost host, AccountService accounts, UpdateService updates, Dialogs dialogs, WorkflowContext context, DataService data, LoomService looms) : ObservableObject
{
    /// <summary>Owner: the factory's looms (D22).</summary>
    public System.Collections.ObjectModel.ObservableCollection<LoomItem> Looms { get; } = [];

    [RelayCommand]
    private async Task AddLoomAsync()
    {
        var name = await dialogs.PromptAsync(AppResources.Loom_Add, AppResources.Loom_Name, Keyboard.Text, Core.Factory.Loom.MaxNameLength, await looms.SuggestNameAsync());
        if (name is null)
        {
            return;
        }

        var result = await looms.AddAsync(name);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        Dialogs.Toast(AppResources.Loom_Added);
        await LoadLoomsAsync();
    }

    /// <summary>Tap a loom: rename it, stop using it (history is kept) or use it again.</summary>
    [RelayCommand]
    private async Task OpenLoomAsync(LoomItem item)
    {
        var loom = item.Loom;
        var toggle = loom.IsActive ? AppResources.Loom_Disable : AppResources.Loom_Enable;
        var choice = await dialogs.ChooseAsync(loom.Name, AppResources.Loom_Rename, toggle);
        Core.Common.Result result;
        if (choice == AppResources.Loom_Rename)
        {
            var name = await dialogs.PromptAsync(AppResources.Loom_Rename, AppResources.Loom_Name, Keyboard.Text, Core.Factory.Loom.MaxNameLength, loom.Name);
            if (name is null)
            {
                return;
            }

            result = await looms.RenameAsync(loom.Id, name);
        }
        else if (choice == toggle)
        {
            result = await looms.SetActiveAsync(loom.Id, !loom.IsActive);
        }
        else
        {
            return;
        }

        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
        }

        await LoadLoomsAsync();
    }

    private async Task LoadLoomsAsync()
    {
        Looms.Clear();
        foreach (var loom in IsOwner ? (await looms.ListAsync()).Value ?? [] : [])
        {
            Looms.Add(new LoomItem(loom));
        }
    }

    private static string AppVersion => UpdateService.CurrentVersion.ToString(3);

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool NotificationsOn { get; set; }

    [ObservableProperty]
    public partial string NotifyTopic { get; set; } = "";

    private bool _loadingNotify;

    private Core.Sync.SyncEngine Sync => IPlatformApplication.Current!.Services.GetRequiredService<Core.Sync.SyncEngine>();

    /// <summary>Owner: push notifications through the free ntfy app (TD-05). Plain text, so the owner is told first.</summary>
    partial void OnNotificationsOnChanged(bool value)
    {
        if (!_loadingNotify)
        {
            _ = SetNotificationsAsync(value);
        }
    }

    private async Task SetNotificationsAsync(bool on)
    {
        if (on && !await dialogs.ConfirmAsync(AppResources.Notify_Title, AppResources.Notify_Warning, AppResources.Notify_TurnOn))
        {
            _loadingNotify = true;
            NotificationsOn = false;
            _loadingNotify = false;
            return;
        }

        NotifyTopic = await Sync.SetNotificationsAsync(on) ?? "";
        IPlatformApplication.Current!.Services.GetRequiredService<SyncScheduler>().SyncSoon(TimeSpan.Zero);
        if (on)
        {
            await OpenNtfyAsync();
        }
    }

    /// <summary>Opens the topic: the ntfy app (if installed) offers to subscribe, otherwise the browser shows how.</summary>
    [RelayCommand]
    private async Task OpenNtfyAsync()
    {
        if (NotifyTopic.Length > 0)
        {
            await Launcher.Default.OpenAsync(new Uri($"{Core.Relay.NtfyRelayFactory.DefaultServer}/{NotifyTopic}"));
        }
    }

    [RelayCommand]
    private async Task TestNotificationAsync() =>
        Dialogs.Toast(await Sync.SendTestNotificationAsync(AppResources.Notify_TestMessage) ? AppResources.Notify_TestSent : AppResources.Error_NoInternet);

    /// <summary>The change history (audit log).</summary>
    [RelayCommand]
    private Task OpenHistoryAsync() => Nav.GoAsync("audit");

    /// <summary>Export all data (D18) and share the file.</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await data.ExportAsync(AppVersion);
            if (!result.Ok)
            {
                await dialogs.ErrorAsync(result.Error);
                return;
            }

            await DataFiles.ShareAsync(result.Value!, (await context.TimeAsync()).Today);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Import (D18): pick a file, show what's in it, confirm, save a safety copy, replace everything, log in again.</summary>
    [RelayCommand]
    private async Task ImportAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var text = await DataFiles.PickAsync();
            if (text is null)
            {
                return;
            }

            var preview = data.Preview(text);
            if (!preview.Ok)
            {
                await dialogs.ErrorAsync(preview.Error);
                return;
            }

            var p = preview.Value!;
            var range = p.FirstDay is { } first && p.LastDay is { } last ? Show.Format(AppResources.Settings_ImportRange, Show.DayWithYear(first), Show.DayWithYear(last)) : "";
            var summary = Show.Format(AppResources.Settings_ImportSummary, p.FactoryName, p.ExportedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture), p.Workers, p.Entries, p.Payments, range);
            if (!await dialogs.ConfirmAsync(AppResources.Settings_ImportTitle, summary, AppResources.Settings_ImportReplace))
            {
                return;
            }

            var current = await data.ExportAsync(AppVersion, audit: false);
            if (current.Ok)
            {
                await DataFiles.SaveSafetyCopyAsync(current.Value!);
            }

            var imported = await data.ImportAsync(p.Data);
            if (!imported.Ok)
            {
                await dialogs.ErrorAsync(imported.Error);
                return;
            }

            Dialogs.Toast(AppResources.Settings_Imported);
            await StartViewModel.GoToEntryScreenAsync(accounts);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [ObservableProperty]
    public partial string FactoryText { get; set; } = "";

    [ObservableProperty]
    public partial string UserText { get; set; } = "";

    public string VersionText => Show.Format(AppResources.Settings_Version, UpdateService.CurrentVersion.ToString(3));

    /// <summary>Export, import and factory details are for the owner's phone only.</summary>
    [ObservableProperty]
    public partial bool IsOwner { get; set; }

    /// <summary>Owner: "I also weave sarees" (0.6.0).</summary>
    [ObservableProperty]
    public partial bool OwnerWeaves { get; set; }

    partial void OnOwnerWeavesChanged(bool value)
    {
        if (!_loadingNotify)
        {
            _ = SetOwnerWeavesAsync(value);
        }
    }

    private async Task SetOwnerWeavesAsync(bool on)
    {
        Core.Common.Money? rate = null;
        if (on && !await accounts.OwnerHasRateAsync())
        {
            var text = await dialogs.PromptAsync(AppResources.Settings_Weaves, AppResources.Settings_WeavesRate, Keyboard.Numeric, 9);
            if (text is null || !Core.Common.Money.TryParse(text, out var parsed) || parsed.Paise <= 0)
            {
                if (text is not null)
                {
                    await dialogs.ErrorAsync(new Core.Common.Error(Core.Common.ErrorCode.RateInvalid));
                }

                SetQuietly(() => OwnerWeaves = false);
                return;
            }

            rate = parsed;
        }

        // From the start of this pay week, so this week's days can be entered.
        var from = Core.Common.Periods.PayWeek((await context.TimeAsync()).Today).Start;
        var result = await accounts.SetOwnerWeavesAsync(on, rate, from);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            SetQuietly(() => OwnerWeaves = !on);
            return;
        }

        Dialogs.Toast(on ? AppResources.Settings_WeavesOn : AppResources.Settings_WeavesOff);
    }

    private void SetQuietly(Action change)
    {
        _loadingNotify = true;
        change();
        _loadingNotify = false;
    }

    /// <summary>Owner: change the factory name and their own name.</summary>
    [RelayCommand]
    private async Task EditFactoryAsync()
    {
        if (await context.FactoryAsync() is not { } factory)
        {
            return;
        }

        var name = await dialogs.PromptAsync(AppResources.Settings_EditFactory, AppResources.Setup_FactoryName, Keyboard.Text, 80, factory.Name);
        if (name is null)
        {
            return;
        }

        var owner = await dialogs.PromptAsync(AppResources.Settings_EditFactory, AppResources.Setup_OwnerName, Keyboard.Text, 80, factory.OwnerName);
        if (owner is null)
        {
            return;
        }

        var result = await accounts.UpdateFactoryAsync(name, owner);
        if (!result.Ok)
        {
            await dialogs.ErrorAsync(result.Error);
            return;
        }

        await LoadAsync();
    }

    /// <summary>
    /// Erase everything on this phone and go back to the first screen (set up a factory, "I'm a worker", or restore).
    /// Asks twice and for the PIN; the owner is told to export first.
    /// </summary>
    [RelayCommand]
    private async Task StartOverAsync()
    {
        var text = IsOwner ? AppResources.Settings_StartOverOwnerText : AppResources.Settings_StartOverWorkerText;
        if (!await dialogs.ConfirmAsync(AppResources.Settings_StartOver, text, AppResources.Settings_StartOverConfirm))
        {
            return;
        }

        if (host.Session.User is not { } user
            || await dialogs.PromptAsync(AppResources.Settings_StartOver, AppResources.Settings_StartOverPin, Keyboard.Numeric, 4) is not { } pin)
        {
            return;
        }

        if (!(await accounts.LoginAsync(user.Id, pin)).Success)
        {
            await dialogs.ErrorAsync(new Core.Common.Error(Core.Common.ErrorCode.WrongPin));
            return;
        }

        await StartOver.EraseAsync(host, context);
        await Nav.GoAsync("//setup");
    }

    public async Task LoadAsync()
    {
        context.Reset();
        var factory = await context.FactoryAsync();
        IsOwner = host.Session.IsAdmin;
        _loadingNotify = true;
        NotifyTopic = await Sync.NotifyTopicAsync() ?? "";
        NotificationsOn = NotifyTopic.Length > 0;
        OwnerWeaves = host.Session.User?.Weaves == true;
        _loadingNotify = false;
        FactoryText = factory is null ? "" : IsOwner ? $"{factory.Name} · {factory.OwnerName}" : factory.Name;
        UserText = Show.Format(AppResources.Settings_LoggedInAs, host.Session.User?.FullName ?? "");
        await LoadLoomsAsync();
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        try
        {
            if (await updates.CheckNowAsync() is { } update)
            {
                await updates.OfferAsync(update);
            }
            else
            {
                await dialogs.AlertAsync(AppResources.Update_Title, Show.Format(AppResources.Update_UpToDate, UpdateService.CurrentVersion.ToString(3)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await dialogs.AlertAsync(AppResources.Update_Title, AppResources.Update_CheckFailed);
        }
    }

    [RelayCommand]
    private async Task ChangePinAsync()
    {
        var current = await dialogs.PromptAsync(AppResources.Settings_ChangePin, AppResources.Settings_CurrentPin, Keyboard.Numeric, 4);
        if (current is null)
        {
            return;
        }

        var next = await dialogs.PromptAsync(AppResources.Settings_ChangePin, AppResources.Settings_NewPin, Keyboard.Numeric, 4);
        if (next is null)
        {
            return;
        }

        var again = await dialogs.PromptAsync(AppResources.Settings_ChangePin, AppResources.Settings_ConfirmPin, Keyboard.Numeric, 4);
        if (again is null)
        {
            return;
        }

        var result = await accounts.ChangePinAsync(current, next, again);
        if (result.Ok)
        {
            Dialogs.Toast(AppResources.Settings_PinChanged);
        }
        else
        {
            await dialogs.ErrorAsync(result.Error);
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        accounts.Logout();
        await Nav.LoginAsync();
    }
}
