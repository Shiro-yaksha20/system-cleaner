using System;

namespace SystemCleaner.Core.Models;

public sealed class CleanupItemResult
{
    public CleanupItemResult(CleanupItem item, bool succeeded, long bytesFreed, IReadOnlyList<string> issues, long bytesRecycled = 0)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        Succeeded = succeeded;
        BytesFreed = bytesFreed;
        BytesRecycled = bytesRecycled;
        Issues = issues ?? throw new ArgumentNullException(nameof(issues));
    }

    public CleanupItem Item { get; }

    public bool Succeeded { get; }

    public long BytesFreed { get; }

    /// <summary>Moved to the Recycle Bin: the space comes back when the bin is emptied.</summary>
    public long BytesRecycled { get; }

    public IReadOnlyList<string> Issues { get; }
}
