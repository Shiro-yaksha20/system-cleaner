using System;

namespace SystemCleaner.Core.Modules;

public sealed class DirectoryCleanupRule
{
    public DirectoryCleanupRule(string displayName, Func<string?> pathResolver, bool requiresElevation = false, TimeSpan? minimumAge = null)
    {
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        PathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        RequiresElevation = requiresElevation;
        MinimumAge = minimumAge;
    }

    public string DisplayName { get; }

    public Func<string?> PathResolver { get; }

    public bool RequiresElevation { get; }

    /// <summary>Younger files stay, because a running program may still need them.</summary>
    public TimeSpan? MinimumAge { get; }
}
