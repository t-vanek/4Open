using Avalonia.Controls;

namespace FourOpen.Admin.Desktop;

internal sealed class AuthenticationCoordinator(Action<Window> activate, Func<LoginViewModel>? create = null)
{
    internal LoginWindow CreateLogin()
    {
        var model = create?.Invoke() ?? new LoginViewModel();
        var login = new LoginWindow(model);
        model.Connected = async (session, endpoint) =>
        {
            var node = (session as FourOpen.Admin.Client.AdminSessionV2)?.SelectedAgent;
            var label = node == null ? model.EnvironmentName : $"{node.Name} · {model.EnvironmentName}";
            var workspace = new Workspace { Endpoint = endpoint, EnvironmentName = label };
            await workspace.Attach(session);
            if (!login.IsVisible || !workspace.SignedIn) throw new InvalidOperationException();
            var main = new MainWindow(workspace);
            if (node != null) main.Title = $"4OpenAdmin · {label}";
            if (workspace.CanMonitor) workspace.StartHome();
            else if (node != null) workspace.OpenAgentsCommand.Execute(null);
            workspace.SignedOut += () =>
            {
                // A new form reloads the trusted profiles and discards all field history.
                var next = CreateLogin();
                activate(next);
                next.Show();
                main.Close();
            };
            activate(main);
            main.Show();
            login.Close();
        };
        return login;
    }
}
