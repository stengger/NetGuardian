using System;

namespace NetGuardian.App.Updates;

internal static class UpdateReleaseNotesPolicy
{
    public static (bool ShouldShow, bool ShouldPersistLastSeen, bool ShouldClearPending, string? NotesBody) Evaluate(
        Version currentVersion, bool showReleaseNotesAfterUpdate, string? lastSeenReleaseNotesVersion, PendingReleaseNotes? pending)
    {
        if (pending is not null && Version.TryParse(pending.Version, out var pendingVersion) && pendingVersion == currentVersion)
            return (showReleaseNotesAfterUpdate, true, true, showReleaseNotesAfterUpdate ? pending.Notes : null);

        if (!Version.TryParse(lastSeenReleaseNotesVersion, out var lastSeen))
            return (false, true, false, null);

        return lastSeen < currentVersion
            ? (showReleaseNotesAfterUpdate, true, false, null)
            : (false, false, false, null);
    }
}
