using Avalonia.Controls;

namespace FourOpen.Admin.Desktop;

public sealed partial class OperationsView : UserControl
{
    public OperationsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 930;
            Classes.Set("compact", compact);
            Grid.SetColumn(DetailPane, compact ? 0 : 1);
            DetailPane.Width = compact ? double.NaN : 390;
        };
    }
}
