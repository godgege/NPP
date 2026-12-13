using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NPP.ViewModels;

namespace NPP.Views;

public sealed partial class SettingsPage : Page
{
    private const double TwoColumnBreakpoint = 780;
    private const double CompactPaddingBreakpoint = 520;

    private bool? _isTwoColumnLayout;
    private bool? _usesCompactPadding;

    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyAdaptiveLayout(ActualWidth);
        await ViewModel.RefreshStartupAsync();
    }

    private async void RunAtStartup_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || !ViewModel.CanChangeStartup || toggle.IsOn == ViewModel.RunAtStartup)
            return;
        await ViewModel.RefreshStartupAsync(toggle.IsOn);
        toggle.IsOn = ViewModel.RunAtStartup;
    }

    private void SettingsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyAdaptiveLayout(e.NewSize.Width);
    }

    private void ApplyAdaptiveLayout(double width)
    {
        var twoColumns = width >= TwoColumnBreakpoint;
        var compactPadding = width < CompactPaddingBreakpoint;

        if (_usesCompactPadding != compactPadding)
        {
            _usesCompactPadding = compactPadding;
            SettingsRoot.Padding = compactPadding
                ? new Thickness(14, 12, 14, 16)
                : new Thickness(22, 14, 22, 18);
        }

        if (_isTwoColumnLayout == twoColumns)
            return;

        _isTwoColumnLayout = twoColumns;
        SettingsLayout.ColumnSpacing = twoColumns ? 12 : 0;
        SettingsLayout.RowSpacing = twoColumns ? 0 : 12;
        SettingsLayout.ColumnDefinitions[1].Width = twoColumns
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);

        Grid.SetRow(SecondaryColumn, twoColumns ? 0 : 1);
        Grid.SetColumn(SecondaryColumn, twoColumns ? 1 : 0);
    }
}
