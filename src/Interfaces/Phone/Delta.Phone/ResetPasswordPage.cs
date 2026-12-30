using Delta.Phone.Sealing;

namespace Delta.Phone;

/// <summary>
/// Settings → Reset your password: a new password for the person's account on Delta's website, when they've forgotten it.
/// The phone's screen lock is asked for first, so someone handed an unlocked phone can't take the account.
/// </summary>
public sealed class ResetPasswordPage : ContentPage
{
    private const int MinLength = 8;  // Accounts.MinPasswordLength, which has the last word

    private readonly Entry _password = new() { IsPassword = true, Placeholder = "New password", MaxLength = 200, ReturnType = ReturnType.Next };
    private readonly Entry _again = new() { IsPassword = true, Placeholder = "New password again", MaxLength = 200, ReturnType = ReturnType.Done };
    private readonly DeltaButton _reset = new("Reset password", primary: true);
    private readonly Label _status = DeltaTheme.Secondary("", 14);

    public ResetPasswordPage()
    {
        Title = "Reset your password";
        this.Styled();
        _password.Completed += (_, _) => _again.Focus();
        _reset.Clicked += async (_, _) => await ResetAsync();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 12, 16, 24),
                Spacing = 12,
                Children =
                {
                    DeltaTheme.Secondary("This sets a new password for Delta's website. Every browser is signed out and needs the new one. This phone and your other devices stay paired.", 14),
                    DeltaTheme.Field(_password),
                    DeltaTheme.Field(_again),
                    DeltaTheme.Secondary($"{MinLength} or more characters.", 13),
                    _reset,
                    _status,
                },
            },
        };
    }

    private async Task ResetAsync()
    {
        var password = _password.Text ?? "";
        if (password.Length < MinLength || password != _again.Text)
        {
            _status.Text = password.Length < MinLength ? $"Use a password of at least {MinLength} characters." : "The passwords don't match.";
            return;
        }
        _reset.IsEnabled = false;
        _status.Text = "";
        try
        {
#if ANDROID
            if (!await ScreenLock.ConfirmAsync("Reset your password", "Confirm it's you."))
            {
                _status.Text = "Nothing was changed.";
                return;
            }
#endif
            _status.Text = "Changing it…";
            var username = await Sealed.ResetPasswordAsync(password);
            _password.Text = _again.Text = "";
            _status.Text = $"Done. Sign in on Delta's website as {username} with the new password.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't reset it: {ex.Message}";
        }
        finally
        {
            _reset.IsEnabled = true;
        }
    }
}
