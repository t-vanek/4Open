using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FourOpen.Admin.Desktop;

public sealed partial class NotificationCenterViewModel : ObservableObject
{
    internal NotificationCenter Center { get; } = new();
    private readonly Func<NotificationEntry, bool> _navigate;

    internal NotificationCenterViewModel(Func<NotificationEntry, bool> navigate)
    {
        _navigate = navigate;
        Center.Changed += Refresh;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayedItems))] private bool isOpen;
    [ObservableProperty] private bool showingConnection;
    [ObservableProperty] private string notice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayedItems))] private NotificationEntry[] items = [];
    public NotificationEntry[] DisplayedItems => IsOpen ? Items : [];
    [ObservableProperty] private int total, active;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Badge)), NotifyPropertyChangedFor(nameof(Label))]
    private int unread;
    public string Badge => Unread > 99 ? "99+" : Unread.ToString();
    public string Label => $"Upozornění, počet nepřečtených {Unread}";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AllTab)), NotifyPropertyChangedFor(nameof(UnreadTab)),
        NotifyPropertyChangedFor(nameof(ActiveTab)), NotifyPropertyChangedFor(nameof(EmptyText))]
    private string tab = "all";
    public bool AllTab => Tab == "all";
    public bool UnreadTab => Tab == "unread";
    public bool ActiveTab => Tab == "active";
    public string EmptyText => UnreadTab ? "Vše je přečtené." : ActiveTab ? "Žádné aktivní problémy." : "Zatím žádná upozornění.";

    internal void Reset()
    {
        IsOpen = false;
        Tab = "all";
        Center.Clear();
    }

    partial void OnIsOpenChanged(bool value) => ClearDetail();

    private void ClearDetail()
    {
        Notice = "";
        ShowingConnection = false;
    }
    partial void OnTabChanged(string value)
    {
        ClearDetail();
        Refresh();
    }

    private void Refresh()
    {
        Total = Center.Entries.Count;
        Active = Center.Entries.Count(x => x.Active);
        Unread = Center.Entries.Count(x => x.Unread);
        Items = Center.Entries.Where(x => AllTab || (UnreadTab ? x.Unread : x.Active)).ToArray();
    }

    [RelayCommand] private void Switch(string tab) => Tab = tab;
    [RelayCommand] private void ReadAll() => Center.Read();
    [RelayCommand] private void Close() => IsOpen = false;
    [RelayCommand]
    private void Open(NotificationEntry item)
    {
        if (!IsOpen || !Center.Entries.Contains(item)) return;
        ClearDetail();
        if (!_navigate(item))
        {
            Notice = "Detail už není dostupný.";
            return;
        }
        Center.Acknowledge(item);
        if (item.Kind != NotificationKind.Connection) IsOpen = false;
    }
}
