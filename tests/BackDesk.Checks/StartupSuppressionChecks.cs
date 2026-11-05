using System.Reflection;
using System.Text.Json;
using BackDesk.Runtime;
using BackDesk.UI;
using Microsoft.Win32;

internal static class StartupSuppressionChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static Task SessionBoundaries()
    {
        foreach (uint target in new uint[] { 0, uint.MaxValue, 14, 15 })
        {
            using var fixture = new RegistryFixture();
            using var scope = fixture.Scope(() => target, console: 15);
            scope.Observe();
            Require(scope.Finished && fixture.OpenCount == 0 && fixture.Empty,
                "An invalid, parent, or console target reached the registry.");
        }
        using (var fixture = new RegistryFixture())
        {
            using var pending = fixture.Scope(() => null);
            pending.Observe();
            Require(!pending.Finished && fixture.OpenCount == 0 && fixture.Empty,
                "An absent or reserved child wrote startup flags.");
            pending.StopWatching();
            pending.Observe();
            Require(pending.Finished && fixture.OpenCount == 0, "Cancelled observation resumed registry writes.");
        }
        using (var fixture = new RegistryFixture())
        {
            int calls = 0;
            using var changing = fixture.Scope(() => ++calls == 1 ? 42u : 43u);
            changing.Observe();
            Require(changing.Finished && fixture.OpenCount == 0 && fixture.Empty,
                "A changed child identity reached the registry.");
        }
        using (var fixture = new RegistryFixture())
        {
            using var differentAccount = fixture.Scope(() => 42u, sameAccount: _ => false);
            differentAccount.Observe();
            Require(differentAccount.Finished && fixture.OpenCount == 0 && fixture.Empty,
                "A different account wrote startup flags into the parent's hive.");
        }
        Require(ExplorerStartupSuppression.Begin(42) is null, "A warm reconnect armed startup suppression.");
        return Task.CompletedTask;
    }

    internal static Task ScopedCreationAndCleanup()
    {
        using var fixture = new RegistryFixture();
        using (var parent = fixture.Root.CreateSubKey(@"14\StartupHasBeenRun")) parent.SetValue("preserve", "host");
        using (var run = fixture.Root.CreateSubKey("Run")) run.SetValue("app", "original");
        using var scope = fixture.Scope(() => 42u);
        scope.Observe();
        Require(scope.Finished && scope.SessionId == 42 && scope.CreatedMarkerCount == 2,
            "The owned child did not receive exactly two markers.");
        foreach (string name in new[] { "StartupHasBeenRun", "RunStuffHasBeenRun" })
        {
            using var key = fixture.Root.OpenSubKey(@"42\" + name);
            Require(key is not null && key.ValueCount == 0 && key.SubKeyCount == 0,
                "A startup marker contains persistent settings or unrelated state.");
        }
        scope.Observe();
        Require(fixture.OpenCount == 1, "Prepared startup flags were polled or recreated again.");
        scope.Dispose();
        scope.Dispose();
        using var child = fixture.Root.OpenSubKey("42");
        using var parentAfter = fixture.Root.OpenSubKey(@"14\StartupHasBeenRun");
        using var runAfter = fixture.Root.OpenSubKey("Run");
        Require(child is null && (string?)parentAfter?.GetValue("preserve") == "host"
            && (string?)runAfter?.GetValue("app") == "original",
            "Cleanup left its own flags or changed parent/startup configuration.");
        return Task.CompletedTask;
    }

    internal static Task ExistingAndModifiedState()
    {
        foreach (string existingMarker in new[] { "StartupHasBeenRun", "RunStuffHasBeenRun" })
        {
            using var fixture = new RegistryFixture();
            using (var existing = fixture.Root.CreateSubKey(@"42\" + existingMarker))
                existing.SetValue("original", 7);
            using var scope = fixture.Scope(() => 42u);
            scope.Observe();
            scope.Dispose();
            using var session = fixture.Root.OpenSubKey("42");
            using var marker = session?.OpenSubKey(existingMarker);
            Require(scope.Finished && scope.CreatedMarkerCount == 0 && session?.SubKeyCount == 1
                && marker?.GetValue("original") is 7,
                "Existing Windows startup state was rewritten or deleted.");
        }
        using (var fixture = new RegistryFixture())
        {
            using var scope = fixture.Scope(() => 42u);
            scope.Observe();
            using (var modified = fixture.Root.OpenSubKey(@"42\StartupHasBeenRun", writable: true))
                modified!.SetValue("other-owner", "preserve");
            scope.Dispose();
            using var preserved = fixture.Root.OpenSubKey(@"42\StartupHasBeenRun");
            using var removed = fixture.Root.OpenSubKey(@"42\RunStuffHasBeenRun");
            Require((string?)preserved?.GetValue("other-owner") == "preserve" && removed is null,
                "Cleanup deleted state added by another component.");
        }
        return Task.CompletedTask;
    }

    internal static Task ReplacedSessionPath()
    {
        using var fixture = new RegistryFixture();
        using var scope = fixture.Scope(() => 42u);
        scope.Observe();
        fixture.Root.DeleteSubKeyTree("42");
        using (var replacement = fixture.Root.CreateSubKey(@"42\StartupHasBeenRun", writable: true, RegistryOptions.Volatile))
            replacement.SetValue("owner", "replacement-session");
        scope.Dispose();
        using var preserved = fixture.Root.OpenSubKey(@"42\StartupHasBeenRun");
        Require((string?)preserved?.GetValue("owner") == "replacement-session",
            "Cleanup followed a reused session path and deleted its replacement.");
        return Task.CompletedTask;
    }

    internal static Task FailureAndRetry()
    {
        using (var fixture = new RegistryFixture())
        {
            int probes = 0;
            using var scope = fixture.Scope(() =>
            {
                if (++probes == 1) throw new System.ComponentModel.Win32Exception(5);
                return 42u;
            });
            scope.Observe();
            Require(!scope.Finished && fixture.OpenCount == 0 && fixture.Empty,
                "An early denied session query wrote flags or abandoned startup observation.");
            scope.Observe();
            Require(scope.CreatedMarkerCount == 2, "Startup observation did not recover after the session became queryable.");
        }
        using (var fixture = new RegistryFixture())
        {
            int accounts = 0;
            using var scope = fixture.Scope(() => 42u, sameAccount: _ =>
            {
                if (++accounts == 1) throw new DesktopException("account_verification_failed", "Not yet logged on.");
                return true;
            });
            scope.Observe();
            Require(!scope.Finished && fixture.OpenCount == 0, "Pending account verification wrote registry state.");
            scope.Observe();
            Require(scope.CreatedMarkerCount == 2, "A verified account could not resume early startup preparation.");
        }
        foreach (Func<RegistryKey?> open in new Func<RegistryKey?>[]
        {
            () => null,
            () => throw new UnauthorizedAccessException("synthetic denied registry")
        })
        {
            using var scope = new ExplorerStartupSuppression(14, () => 42u, () => 14u, _ => true, open);
            scope.Observe();
            Require(scope.Finished && scope.CreatedMarkerCount == 0, "Unavailable suppression prevented graceful login fallback.");
        }
        var defaults = JsonSerializer.Deserialize<DesktopSettings>("{}", Paths.Json)!;
        var disabled = JsonSerializer.Deserialize<DesktopSettings>("{\"skipStartupApps\":false}", Paths.Json)!;
        Require(defaults.SkipStartupApps && !(disabled with { Audio = true }).SkipStartupApps,
            "Startup suppression has no persistent opt-out or settings edits re-enable it.");
        return Task.CompletedTask;
    }

    internal static void HostDisposal()
    {
        using var fixture = new RegistryFixture();
        using var scope = fixture.Scope(() => 42u);
        scope.Observe();
        uint? childBefore = Native.ChildId();
        using (var host = new DesktopHost(false))
            typeof(DesktopHost).GetField("_startupSuppression", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, scope);
        Require(fixture.Empty && Native.ChildId() == childBefore,
            "Host disposal retained startup overrides or changed the real desktop.");
    }

    private sealed class RegistryFixture : IDisposable
    {
        private readonly string _path = @"Software\BackDesk\Checks\startup-" + Guid.NewGuid().ToString("N");
        internal RegistryKey Root { get; }
        internal int OpenCount { get; private set; }
        internal bool Empty => Root.SubKeyCount == 0 && Root.ValueCount == 0;
        internal RegistryFixture() => Root = Registry.CurrentUser.CreateSubKey(_path);
        internal ExplorerStartupSuppression Scope(Func<uint?> child, uint console = 14, Func<uint, bool>? sameAccount = null) =>
            new(14, child, () => console, sameAccount ?? (_ => true), () =>
            {
                OpenCount++;
                return Registry.CurrentUser.OpenSubKey(_path, writable: true);
            });
        public void Dispose()
        {
            Root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
        }
    }
}
