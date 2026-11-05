using System.Text.Json;
using BackDesk.Interop;
using BackDesk.Runtime;

internal static class InputMethodChecks
{
    private static readonly InputProfileIdentity ThirdParty = Ime(0x0804, Guid.NewGuid());
    private static readonly InputProfileIdentity SystemIme = Ime(0x0804, Guid.NewGuid());
    private static InputProfileIdentity Ime(ushort language, Guid clsid) => new(1, language, clsid, Guid.NewGuid(), 0);
    private static InputProfileIdentity Keyboard(ushort language, long layout) => new(2, language, Guid.Empty, Guid.Empty, layout);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    internal static Task Sessions()
    {
        foreach (var (child, parent, current, console) in new (uint, int, int, uint)[]
        {
            (0, 14, 0, 14), (uint.MaxValue, 14, 38, 14), (14, 38, 14, 14),
            (38, 38, 38, 14), (38, 0, 38, 14), (38, 14, 14, 14), (38, 14, 38, 38)
        })
        {
            bool refused = false;
            try { ChildInputPreparation.ValidateWorker(child, parent, current, console); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused, "Input preparation accepted the parent, console or a mismatched session.");
        }
        ChildInputPreparation.ValidateWorker(38, 14, 38, 14);
        Require(SystemInputProfiles.SessionActivation == 0x20000000,
            "Input activation includes flags outside the current desktop's scope.");
        var bootstrap = Keyboard(0x0804, 0x08040804);
        InputProfile[] loading = [new(bootstrap, true, true), new(SystemIme, false, true)];
        Require(!SystemInputProfiles.IsRuntimeInitialized(bootstrap, loading, true),
            "A provisional keyboard layout was accepted before the configured text services loaded.");
        Require(SystemInputProfiles.IsRuntimeInitialized(bootstrap, loading, false),
            "A keyboard-only language was made dependent on an IME.");
        Require(SystemInputProfiles.IsRuntimeInitialized(SystemIme, [new(SystemIme, true, true)], true),
            "A loaded system IME was rejected.");
        string tip = $"0804:{{{SystemIme.ClassId}}}{{{SystemIme.ProfileId}}}";
        Require(SystemInputProfiles.IsTextServiceSetting(tip, 0x0804)
            && !SystemInputProfiles.IsTextServiceSetting(tip, 0x0411)
            && !SystemInputProfiles.IsTextServiceSetting("0409:00000409", 0x0409)
            && !SystemInputProfiles.IsTextServiceSetting("CachedLanguageName", 0x0804),
            "The read-only loading hint confused language settings, keyboard layouts or text services.");
        return Task.CompletedTask;
    }

    internal static async Task Languages()
    {
        foreach (ushort language in new ushort[] { 0x0804, 0x0404, 0x0411, 0x0412, 0x040c, 0x0407 })
        {
            var original = Ime(language, Guid.NewGuid());
            var target = language is 0x040c or 0x0407 ? Keyboard(language, language | ((long)language << 16)) : Ime(language, Guid.NewGuid());
            var disabled = Ime(language, Guid.NewGuid());
            var foreign = Ime(0x0409, Guid.NewGuid());
            using var profiles = new Fake(original,
            [new(original, true, false), new(disabled, false, true, -2), new(foreign, true, true, -1), new(target, true, true)]);
            var result = await InputMethodPolicy.PrepareAsync(profiles, default);
            Require(result.Outcome == "switched" && result.Selected == target && profiles.Activations.SequenceEqual([target]),
                "The policy failed to choose an enabled system profile in the same language.");
            Require(profiles.Confirmations == 1, "The switch was not independently confirmed.");
        }
        var variant = Keyboard(0x040c, 0xf002040c);
        using var native = new Fake(variant, [new(variant, true, true), new(Keyboard(0x040c, 0x040c040c), true, true, -1)]);
        var kept = await InputMethodPolicy.PrepareAsync(native, default);
        Require(kept.Outcome == "already_system" && native.Activations.Count == 0 && native.Current == variant,
            "The user's existing system keyboard variant was replaced.");
        native.Confirm = _ => false;
        var unconfirmed = await InputMethodPolicy.PrepareAsync(native, default);
        Require(unconfirmed.Outcome == "kept_original" && unconfirmed.Reason == "confirmation_failed"
            && native.Activations.Count == 0, "An unconfirmed native profile was reported as verified or changed.");
    }

    internal static async Task Fallbacks()
    {
        using var absent = new Fake(ThirdParty,
        [new(ThirdParty, true, false), new(SystemIme, false, true), new(Ime(0x0411, Guid.NewGuid()), true, true)]);
        var none = await InputMethodPolicy.PrepareAsync(absent, default);
        Require(none.Outcome == "kept_original" && absent.Activations.Count == 0 && none.Original == ThirdParty,
            "Missing or disabled native profiles did not preserve the original selection.");
        using var unreadable = new Fake(null, []);
        Require((await InputMethodPolicy.PrepareAsync(unreadable, default)).Outcome == "kept_original", "An unknown original profile triggered a switch.");
        using var failedDiscovery = new Fake(ThirdParty, []) { ThrowDiscovery = true };
        Require((await InputMethodPolicy.PrepareAsync(failedDiscovery, default)).Outcome == "kept_original"
            && failedDiscovery.Activations.Count == 0, "Discovery failure changed the profile.");
        using var noInit = new Fake(ThirdParty, [new(SystemIme, true, true)]);
        Require((await InputMethodPolicy.PrepareAsync(noInit, default)).Reason == "input_not_initialized"
            && noInit.Activations.Count == 0, "An uninitialized original was used as a restoration target.");
        var provisional = Keyboard(0x0804, 0x08040804);
        using var loading = new Fake(provisional, [new(provisional, true, true)]) { Initialized = false };
        var pending = await InputMethodPolicy.PrepareAsync(loading, default);
        Require(pending.Outcome == "kept_original" && pending.Reason == "input_not_initialized"
            && loading.Activations.Count == 0 && loading.Confirmations == 0,
            "An enabled provisional layout was falsely reported as already_system.");
    }

    internal static async Task Rollback()
    {
        foreach (bool throwActivation in new[] { false, true })
        {
            using var profiles = Standard();
            profiles.Confirm = p => p == ThirdParty;
            profiles.ThrowActivation = throwActivation;
            var result = await InputMethodPolicy.PrepareAsync(profiles, default);
            Require(result.Outcome == "restored_original" && profiles.Current == ThirdParty
                && profiles.Activations.SequenceEqual([SystemIme, ThirdParty]),
                "A partial or unconfirmed activation did not restore the original.");
        }
        using var refused = Standard();
        refused.RefuseActivation = true;
        var refusal = await InputMethodPolicy.PrepareAsync(refused, default);
        Require(refusal.Outcome == "restored_original" && refused.Current == ThirdParty,
            "A refused switch was reported as successful.");
        using var failedRollback = Standard();
        failedRollback.Confirm = _ => false;
        Require((await InputMethodPolicy.PrepareAsync(failedRollback, default)).Outcome == "restoration_unconfirmed",
            "A failed restoration was reported as keeping the original.");
    }

    internal static async Task LimitsAndState()
    {
        var targets = Enumerable.Range(0, 6).Select(_ => Ime(0x0804, Guid.NewGuid())).ToArray();
        using var bounded = new Fake(ThirdParty, [new(ThirdParty, true, false), .. targets.Select(p => new InputProfile(p, true, true))]);
        bounded.Confirm = p => p == ThirdParty;
        await InputMethodPolicy.PrepareAsync(bounded, default);
        Require(bounded.Activations.Count(p => p != ThirdParty) == 2 && bounded.Current == ThirdParty,
            "Input preparation cycled through all installed profiles.");
        using var cancelled = Standard();
        cancelled.Confirm = p => p == ThirdParty;
        cancelled.CancelConfirmation = true;
        var restored = await InputMethodPolicy.PrepareAsync(cancelled, default);
        Require(restored.Outcome == "restored_original" && restored.Reason == "selection_timeout" && cancelled.Current == ThirdParty,
            "Cancellation after activation skipped restoration.");
        var preparation = new InputMethodPreparation("kept_original", "no_compatible_system_profile", ThirdParty, ThirdParty);
        var environment = new EnvironmentRecord(38, "test-generation", preparation);
        Require(JsonSerializer.Deserialize<EnvironmentRecord>(JsonSerializer.Serialize(environment, Paths.Json), Paths.Json) == environment,
            "The input preparation result was lost across environment reuse.");
        var state = new DesktopState { Phase = "ready", InputMethod = preparation };
        Require(state.Ready && JsonSerializer.Serialize(state, Paths.Json).Contains("kept_original", StringComparison.Ordinal),
            "An allowed fallback blocked readiness or was hidden from MCP status.");
    }

    private static Fake Standard() => new(ThirdParty, [new(ThirdParty, true, false), new(SystemIme, true, true)]);
    private sealed class Fake(InputProfileIdentity? original, IReadOnlyList<InputProfile> available) : IInputProfiles
    {
        internal InputProfileIdentity? Current = original;
        private readonly InputProfileIdentity? _original = original;
        internal readonly List<InputProfileIdentity> Activations = [];
        internal int Confirmations;
        internal bool ThrowDiscovery, ThrowActivation, RefuseActivation, CancelConfirmation;
        internal bool Initialized = true;
        internal Func<InputProfileIdentity, bool> Confirm = _ => true;
        public InputProfileIdentity? Active() => Current;
        public IReadOnlyList<InputProfile> Enumerate() => ThrowDiscovery ? throw new IOException("synthetic discovery failure") : available;
        public bool IsInitialized(InputProfileIdentity? active, IReadOnlyList<InputProfile> available) =>
            Initialized && available.Any(p => p.Enabled && p.Identity == active);
        public bool Activate(InputProfileIdentity profile)
        {
            Activations.Add(profile);
            if (RefuseActivation && profile != _original) return false;
            Current = profile;
            if (ThrowActivation && profile != _original) throw new IOException("synthetic partial activation");
            return true;
        }
        public Task<bool> ConfirmAsync(InputProfileIdentity profile, CancellationToken cancel)
        {
            Confirmations++;
            if (CancelConfirmation && profile != _original) throw new OperationCanceledException();
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(Confirm(profile));
        }
        public void Dispose() { }
    }
}
