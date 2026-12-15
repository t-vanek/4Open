using Avalonia.Controls;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServicesView : UserControl
{
    public ServicesView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 930;
            Classes.Set("compact", compact);
            FilterButton.IsVisible = compact;
            Filters.IsVisible = !compact || FilterButton.IsChecked == true;
            Grid.SetRow(Filters, compact ? 1 : 0);
            Grid.SetColumn(Filters, compact ? 0 : 1);
            Grid.SetColumnSpan(Filters, compact ? 3 : 1);
        };
        FilterButton.IsCheckedChanged += (_, _) =>
            Filters.IsVisible = !FilterButton.IsVisible || FilterButton.IsChecked == true;
    }
}
