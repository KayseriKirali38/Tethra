using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tethra.Protocol;

namespace Tethra.App;

/// <summary>Pairing prompt and the settings dialog.</summary>
public sealed partial class MainWindow
{
    private ContentDialog? _openDialog;
    private Task? _openDialogClosed;

    /// <summary>WinUI allows one ContentDialog at a time: close whatever is open first.</summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_openDialog != null)
        {
            _openDialog.Hide();
            if (_openDialogClosed != null) await _openDialogClosed;
        }
        dialog.XamlRoot = Content.XamlRoot;
        dialog.RequestedTheme = ((FrameworkElement)Content).ActualTheme;
        var show = dialog.ShowAsync().AsTask();
        _openDialog = dialog;
        _openDialogClosed = show;
        try { return await show; }
        finally
        {
            if (_openDialog == dialog) { _openDialog = null; _openDialogClosed = null; }
        }
    }

    // ---- Pairing ----

    /// <summary>Called from the connect loop. Shows the code; true only if the user clicks Allow.</summary>
    private Task<bool> ConfirmPairingAsync(Hello phone, int code, CancellationToken ct)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.TryEnqueue(async () =>
        {
            try
            {
                var digits = code.ToString("D6", CultureInfo.InvariantCulture);
                var body = new StackPanel { Spacing = 12 };
                body.Children.Add(new TextBlock { Text = _strings.GetString("PairBody"), TextWrapping = TextWrapping.Wrap });
                body.Children.Add(new TextBlock
                {
                    Text = digits[..3] + " " + digits[3..],
                    FontSize = 44,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
                });
                var dialog = new ContentDialog
                {
                    Title = string.Format(CultureInfo.CurrentCulture, _strings.GetString("PairTitle"), phone.DeviceName),
                    Content = body,
                    PrimaryButtonText = _strings.GetString("PairAllow"),
                    CloseButtonText = _strings.GetString("PairDecline"),
                    DefaultButton = ContentDialogButton.Close, // Enter must not accept by accident
                };
                using var reg = ct.Register(() => _ui.TryEnqueue(dialog.Hide));
                Activate(); // bring the window forward: the user is looking at the phone
                var r = await ShowDialogAsync(dialog);
                result.TrySetResult(r == ContentDialogResult.Primary && !ct.IsCancellationRequested);
            }
            catch (Exception ex)
            {
                Media.Log.Write("Pairing dialog failed", ex);
                result.TrySetResult(false);
            }
        });
        return result.Task;
    }

    // ---- Settings ----

    private static readonly (string Tag, string? Name)[] Languages =
    [
        ("", null),             // Windows default (localized label)
        ("en-US", "English"),   // language names are shown in their own language
        ("tr-TR", "Türkçe"),
    ];

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var root = new StackPanel { Spacing = 8, MinWidth = 380 };

        // Language
        root.Children.Add(Header("SettingsLanguage"));
        var language = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (tag, name) in Languages) language.Items.Add(name ?? _strings.GetString("SettingsLanguageSystem"));
        language.SelectedIndex = Math.Max(0, Array.FindIndex(Languages, l => l.Tag == _settings.Language));
        var restartNote = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        restartNote.Children.Add(new TextBlock
        {
            Text = _strings.GetString("SettingsLanguageRestart"),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        });
        var restart = new Button { Content = _strings.GetString("SettingsRestartNow") };
        restart.Click += (_, _) => Restart();
        restartNote.Children.Add(restart);
        var startLanguage = _settings.Language;
        language.SelectionChanged += (_, _) =>
        {
            _settings.Language = Languages[Math.Max(0, language.SelectedIndex)].Tag;
            _settings.Save();
            restartNote.Visibility = _settings.Language == startLanguage ? Visibility.Collapsed : Visibility.Visible;
        };
        root.Children.Add(language);
        root.Children.Add(restartNote);

        // Connection
        root.Children.Add(Header("SettingsConnection"));
        var connection = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        connection.Items.Add(_strings.GetString("ConnectionAuto"));
        connection.Items.Add(_strings.GetString("ConnectionCable"));
        connection.Items.Add(_strings.GetString("ConnectionBluetooth"));
        connection.SelectedIndex = (int)_settings.Connection;
        connection.SelectionChanged += (_, _) =>
        {
            _settings.Connection = (ConnectionMode)Math.Max(0, connection.SelectedIndex);
            _settings.Save();
        };
        root.Children.Add(connection);

        // Paired phones
        root.Children.Add(Header("SettingsPaired"));
        var paired = new StackPanel { Spacing = 4 };
        FillPaired(paired);
        root.Children.Add(paired);

        var dialog = new ContentDialog
        {
            Title = _strings.GetString("SettingsTitle"),
            Content = new ScrollViewer { Content = root, MaxHeight = 520 },
            CloseButtonText = _strings.GetString("Close"),
        };
        await ShowDialogAsync(dialog);
    }

    private TextBlock Header(string key) => new()
    {
        Text = _strings.GetString(key),
        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        Margin = new Thickness(0, 12, 0, 0),
    };

    private void FillPaired(StackPanel list)
    {
        list.Children.Clear();
        var devices = _settings.PairedSnapshot();
        if (devices.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = _strings.GetString("SettingsPairedEmpty"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            return;
        }
        foreach (var d in devices)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = d.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, _strings.GetString("LastSeen"),
                    d.LastSeenUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            var forget = new Button { Content = _strings.GetString("Forget"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(forget, 1);
            forget.Click += (_, _) =>
            {
                _settings.Forget(d.Id);
                FillPaired(list);
            };
            row.Children.Add(text);
            row.Children.Add(forget);
            list.Children.Add(row);
        }
    }

    private void Restart()
    {
        var args = Environment.GetCommandLineArgs().Skip(1);
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false });
        Close();
    }
}
