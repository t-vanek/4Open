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
            var workspace = new Workspace { Endpoint = endpoint, EnvironmentName = model.EnvironmentName };
            await workspace.Attach(session);
            if (!login.IsVisible || !workspace.SignedIn) throw new InvalidOperationException();
            var main = new MainWindow(workspace);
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
