namespace BackDesk.Runtime;

internal enum LoginSource { Default, Saved, Entered }

internal static class LoginCoordinator
{
    internal static async Task<LoginSource> ConnectAsync(
        Func<LoginCredentials?, CancellationToken, Task> connect,
        Func<LoginCredentials?> readSaved,
        LoginCredentials? entered,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (entered is not null)
        {
            await connect(entered, cancel);
            return LoginSource.Entered;
        }
        try
        {
            await connect(null, cancel);
            return LoginSource.Default;
        }
        catch (DesktopException error) when (error.Code == "sign_in_required")
        {
            cancel.ThrowIfCancellationRequested();
            using var saved = readSaved();
            if (saved is null) throw;
            await connect(saved, cancel);
            return LoginSource.Saved;
        }
    }

    internal static bool NeedsSignIn(string code, string? stage, bool loggedIn) => !loggedIn &&
        (code is "sign_in_required" or "saved_credentials_unavailable"
         || code == "startup_timeout" && stage == "rdp_login");
}
