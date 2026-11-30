namespace Communication.Shared.Channels;

/// <summary>
/// Base type for per-send options: queue priority and category for the shared pipeline, plus the
/// marker base per-stack options extend (e.g. <c>RudpSendOptions</c>). Passing <c>null</c> instead of
/// an instance allocates nothing.
/// </summary>
/// <remarks>
/// Both values are <c>init</c>-only. Stacks expose shared per-method instances (RUDP's
/// <c>RudpSendOptions.ReliableOrdered</c>), and a settable property would let one caller retune a process-wide
/// singleton for every session — the values are fixed when the options object is built instead (COM-ARCH-015).
/// </remarks>
public class SendOptions
{
    /// <summary>
    /// Queue priority, <c>0</c> (lowest) to <c>MessageQueueOptions.PriorityLevels - 1</c> (highest).
    /// Higher levels are served first within each rotation of the queue and messages of the same level keep
    /// FIFO order — no level starves, so a low value delays a message instead of dropping it. The value is
    /// validated against <c>MessageQueueOptions.PriorityLevels</c> — which defaults to <c>1</c>, so
    /// priorities only become available after the pipeline opts in.
    /// </summary>
    public int Priority { get; init; }

    /// <summary>
    /// Category tag matched against <c>MessageQueueOptions.CategoryByteBudgets</c>. <c>null</c> (default)
    /// means uncategorized: no category budget applies and no per-category byte accounting is kept.
    /// Ignored when the options declare no category budgets.
    /// </summary>
    public string? Category { get; init; }
}
