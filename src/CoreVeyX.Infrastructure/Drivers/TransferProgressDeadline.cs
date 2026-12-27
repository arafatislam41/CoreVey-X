namespace CoreVeyX.Infrastructure.Drivers;

internal sealed class TransferProgressDeadline(TimeSpan timeout)
{
    private long _highWater;
    private TimeSpan _last, _waiting;
    private bool _paused;

    internal bool Expired(long bytes, bool paused, TimeSpan elapsed, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_paused && elapsed > _last) _waiting += elapsed - _last;
        _last = elapsed;
        _paused = paused;
        if (bytes > _highWater)
        {
            _highWater = bytes;
            _waiting = TimeSpan.Zero;
        }
        return !paused && _waiting >= timeout;
    }
}
