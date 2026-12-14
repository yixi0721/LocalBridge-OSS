namespace LocalBridge.Windows.Connection;

internal enum CompanionAdvertisementState { Created, Started, Incomplete, Aborted, Stopped }

internal enum CompanionAdvertisementChangeKind { None, Started, StartFailed, Stopped }

internal readonly record struct CompanionAdvertisementChange(
    CompanionAdvertisementChangeKind Kind, CompanionFailureReason? Failure = null);

internal sealed class CompanionAdvertisingLifecycle
{
    public static readonly TimeSpan StartupLimit = TimeSpan.FromMilliseconds(1500);

    private enum Stage { Starting, Active, Ended }
    private readonly object _gate = new();
    private readonly CancellationToken _cancellation;
    private readonly TimeProvider _clock;
    private readonly long _startup;
    private Stage _stage;

    public CompanionAdvertisingLifecycle(CancellationToken cancellation, TimeProvider? clock = null)
    {
        _cancellation = cancellation;
        _clock = clock ?? TimeProvider.System;
        _startup = _clock.GetTimestamp();
    }

    public CompanionAdvertisementChange Observe(CompanionAdvertisementState state, CompanionFailureReason? failure = null)
    {
        lock (_gate)
        {
            if (_stage == Stage.Ended || _cancellation.IsCancellationRequested) return default;
            if (_stage == Stage.Starting && StartupExpired) return Fail(CompanionFailureReason.AdvertisingFailed);
            if (failure is { } reason) return Fail(reason);

            // WinRT can report a successful abort just before the same provider starts advertising.
            if (_stage == Stage.Starting && state == CompanionAdvertisementState.Aborted) return default;
            if (state == CompanionAdvertisementState.Started && _stage == Stage.Starting)
            {
                _stage = Stage.Active;
                return new(CompanionAdvertisementChangeKind.Started);
            }
            if (state == CompanionAdvertisementState.Incomplete) return Fail(CompanionFailureReason.AdvertisementIncomplete);
            if (state is CompanionAdvertisementState.Aborted or CompanionAdvertisementState.Stopped)
                return Fail(_stage == Stage.Active
                    ? CompanionFailureReason.AdvertisingStopped : CompanionFailureReason.AdvertisingFailed);
            return default;
        }
    }

    public CompanionAdvertisementChange ExpireStartup()
    {
        lock (_gate)
            return _stage == Stage.Starting && !_cancellation.IsCancellationRequested && StartupExpired
                ? Fail(CompanionFailureReason.AdvertisingFailed) : default;
    }

    public void End()
    {
        lock (_gate) _stage = Stage.Ended;
    }

    private bool StartupExpired => _clock.GetElapsedTime(_startup) >= StartupLimit;

    private CompanionAdvertisementChange Fail(CompanionFailureReason failure)
    {
        var kind = _stage == Stage.Starting ? CompanionAdvertisementChangeKind.StartFailed : CompanionAdvertisementChangeKind.Stopped;
        _stage = Stage.Ended;
        return new(kind, failure);
    }
}
