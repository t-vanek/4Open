using Avalonia.Controls;
using Avalonia.Interactivity;

namespace FourOpen.Admin.Desktop;

public partial class ConnectionView : UserControl
{
    public ConnectionView() => InitializeComponent();

    private async void Export(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConnectionPanel panel || panel.Export() is not { } json ||
            TopLevel.GetTopLevel(this) is not { } window) return;
        try
        {
            using var file = await window.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Export diagnostiky spojení", DefaultExtension = "json",
                SuggestedFileName = $"4OpenAdmin-{DateTime.Now:yyyyMMdd-HHmmss}.json"
            });
            if (file == null || DataContext != panel) return;
            await using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(json);
            }
            panel.ExportResult = "Diagnostika uložena";
        }
        catch (Exception) { panel.ExportResult = "Export se nezdařil"; }
    }
}
