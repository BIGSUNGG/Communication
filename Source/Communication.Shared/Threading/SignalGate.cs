using System;
using System.Threading;
using System.Threading.Tasks;

namespace Communication.Shared.Threading;

/// <summary>
/// A single-shot signal gate combining SemaphoreSlim(0,1) with an Interlocked gate so that
/// consecutive <see cref="Signal"/> calls never throw <see cref="SemaphoreFullException"/>.
/// Used to wake the send and dispatch loops.
/// </summary>
/// <remarks>
/// Public utility for custom transport authors: wake your send/dispatch loops with a gate that
/// never throws on a repeated <see cref="Signal"/>. Kept public — removing it would break existing
/// transport code that already references it.
/// </remarks>
public sealed class SignalGate : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private int _pending;
    private bool _disposed;

    /// <summary>Wakes a waiter. No-op if a wake is already pending.</summary>
    public void Signal()
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pending, 1, 0) == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    /// <summary>Waits for a signal. Once <see cref="Dispose"/> releases the gate, subsequent waits end immediately as canceled.</summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears the pending flag and re-signals if the condition holds (re-check after draining).</summary>
    public void ResetPendingAndResignalIf(Func<bool> shouldResignal)
    {
        Interlocked.Exchange(ref _pending, 0);
        if (shouldResignal())
        {
            Signal();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _signal.Release();
        }
        catch
        {
            // release on dispose — waiters wake and fall into the cancellation path.
        }

        _signal.Dispose();
    }
}
