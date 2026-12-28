using HandloomFactory.App.Resources.Strings;
using HandloomFactory.Core.Security;

namespace HandloomFactory.App.Views;

/// <summary>Asks for the backup password: typed twice when choosing one, once when opening a backup.</summary>
public sealed class PasswordPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _done = new();
    private readonly bool _choose;
    private readonly Entry _first;
    private readonly Entry _second;
    private readonly Label _problem;

    private PasswordPage(bool choose)
    {
        _choose = choose;
        _first = new Entry { IsPassword = true, Placeholder = AppResources.Password_Hint, MaxLength = 128, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        _second = new Entry { IsPassword = true, Placeholder = AppResources.Password_Again, MaxLength = 128, IsVisible = choose, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        _problem = new Label { TextColor = (Color)Application.Current!.Resources["Danger"], IsVisible = false };
        var show = new CheckBox { VerticalOptions = LayoutOptions.Center };
        show.CheckedChanged += (_, e) => _first.IsPassword = _second.IsPassword = !e.Value;
        var accept = new Button { Text = AppResources.Password_Continue };
        accept.Clicked += async (_, _) => await AcceptAsync();
        var cancel = new Button { Text = AppResources.Common_Cancel, Style = (Style)Application.Current.Resources["OutlineButton"] };
        cancel.Clicked += async (_, _) => await CloseAsync(null);
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(24, 48),
                Spacing = 14,
                Children =
                {
                    new Label { Text = choose ? AppResources.Password_ChooseTitle : AppResources.Password_EnterTitle, FontSize = 26, FontFamily = "OpenSansSemibold" },
                    new Label { Text = choose ? AppResources.Password_ChooseText : AppResources.Password_EnterText },
                    _first,
                    _second,
                    new HorizontalStackLayout { Children = { show, new Label { Text = AppResources.Password_Show, VerticalOptions = LayoutOptions.Center } } },
                    _problem,
                    accept,
                    cancel,
                },
            },
        };
    }

    /// <returns>The password, or null when cancelled.</returns>
    public static async Task<string?> AskAsync(bool choose)
    {
        var page = new PasswordPage(choose);
        await Shell.Current.Navigation.PushModalAsync(page);
        return await page._done.Task;
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CloseAsync(null);
        return true;
    }

    private async Task AcceptAsync()
    {
        var password = _first.Text ?? "";
        var problem = password.Length == 0 || (_choose && password.Length < BackupKey.MinPasswordLength)
            ? string.Format(AppResources.Password_TooShort, BackupKey.MinPasswordLength)
            : _choose && password != _second.Text ? AppResources.Password_Different : null;
        if (problem is not null)
        {
            _problem.Text = problem;
            _problem.IsVisible = true;
            return;
        }

        await CloseAsync(password);
    }

    private async Task CloseAsync(string? result)
    {
        if (_done.Task.IsCompleted)
        {
            return;
        }

        await Shell.Current.Navigation.PopModalAsync();
        _done.TrySetResult(result);
    }
}
