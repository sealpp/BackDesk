namespace BackDesk.Runtime;

internal sealed record InputProfileIdentity(uint Type, ushort LanguageId, Guid ClassId, Guid ProfileId, long KeyboardLayout);
internal sealed record InputMethodPreparation(string Outcome, string? Reason = null,
    InputProfileIdentity? Original = null, InputProfileIdentity? Selected = null);
internal sealed record InputProfile(InputProfileIdentity Identity, bool Enabled, bool IsSystem, int Preference = 0);

internal interface IInputProfiles : IDisposable
{
    InputProfileIdentity? Active();
    IReadOnlyList<InputProfile> Enumerate();
    bool IsInitialized(InputProfileIdentity? active, IReadOnlyList<InputProfile> available);
    bool Activate(InputProfileIdentity profile);
    Task<bool> ConfirmAsync(InputProfileIdentity profile, CancellationToken cancel);
}

internal static class InputMethodPolicy
{
    internal static IReadOnlyList<InputProfile> Candidates(InputProfileIdentity original, IReadOnlyList<InputProfile> profiles) =>
        profiles.Where(p => p.Enabled && p.IsSystem && p.Identity.LanguageId == original.LanguageId)
            .OrderByDescending(p => p.Identity == original)
            .ThenByDescending(p => original.Type == 2 && p.Identity.KeyboardLayout == original.KeyboardLayout)
            .ThenBy(p => p.Preference)
            .ThenBy(p => p.Identity.ClassId)
            .ThenBy(p => p.Identity.ProfileId)
            .ThenBy(p => p.Identity.KeyboardLayout)
            .DistinctBy(p => p.Identity).ToArray();

    internal static async Task<InputMethodPreparation> PrepareAsync(IInputProfiles profiles, CancellationToken cancel)
    {
        InputProfileIdentity? original;
        IReadOnlyList<InputProfile> candidates;
        try
        {
            cancel.ThrowIfCancellationRequested();
            var available = profiles.Enumerate();
            original = profiles.Active();
            if (original is null || !profiles.IsInitialized(original, available))
                return new("kept_original", "input_not_initialized", original, original);
            candidates = Candidates(original, available);
            if (candidates.Any(p => p.Identity == original))
                return await profiles.ConfirmAsync(original, cancel)
                    ? new("already_system", null, original, original)
                    : new("kept_original", "confirmation_failed", original, original);
            if (candidates.Count == 0) return new("kept_original", "no_compatible_system_profile", original, original);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            Log.Error("input profile discovery", error);
            return new("kept_original", "discovery_failed");
        }

        string reason = "activation_failed";
        bool attempted = false;
        try
        {
            // A bounded attempt avoids cycling through every installed profile.
            foreach (var target in candidates.Take(2))
            {
                cancel.ThrowIfCancellationRequested();
                attempted = true;
                bool activated = profiles.Activate(target.Identity);
                reason = activated ? "confirmation_failed" : "activation_failed";
                if (activated && profiles.Active() == target.Identity
                    && await profiles.ConfirmAsync(target.Identity, cancel))
                    return new("switched", null, original, target.Identity);
                // Restore before trying another candidate; an unsuccessful API
                // call may still have changed part of the desktop's state.
                if (!await RestoreAsync(profiles, original))
                    return new("restoration_unconfirmed", reason, original);
            }
            return new("restored_original", reason, original, original);
        }
        catch (Exception error)
        {
            Log.Error("input profile selection", error);
            if (!attempted)
            {
                cancel.ThrowIfCancellationRequested();
                return new("kept_original", "activation_failed", original, original);
            }
            bool restored = await RestoreAsync(profiles, original);
            return new(restored ? "restored_original" : "restoration_unconfirmed",
                error is OperationCanceledException ? "selection_timeout" : "activation_failed", original,
                restored ? original : null);
        }
    }

    private static async Task<bool> RestoreAsync(IInputProfiles profiles, InputProfileIdentity original)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (profiles.Active() != original && !profiles.Activate(original)) return false;
            return profiles.Active() == original && await profiles.ConfirmAsync(original, deadline.Token);
        }
        catch (Exception error) { Log.Error("input profile restoration", error); return false; }
    }
}
