using LocalBridge.Windows.Connection;

namespace LocalBridge.Windows;

internal sealed class VerificationCodeInbox(
    Func<string, string, bool> authorized,
    Func<string, uint> writeClipboard,
    Func<uint, bool> clearClipboard,
    TimeProvider? timeProvider = null)
{
    private sealed record ClipboardWrite(string Peer, string Association, uint Sequence, long Time);

    public const int DefaultDisplaySeconds = 30;
    public const int MinDisplaySeconds = 5;
    public const int MaxDisplaySeconds = 120;
    private static readonly TimeSpan ClipboardLifetime = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private VerificationCode? _pending;
    private long _received;
    private TimeSpan _displayLifetime;
    private ClipboardWrite? _clipboard;
    private bool _clearRequested;
    private bool _unlocked;

    public bool PrivacyMode { get; set; }
    public bool HasPending => _pending is not null;
    public bool HasWork => HasPending || _clipboard is not null;
    public string? Display => _pending is { } pending ? PrivacyMode ? "••••••" : pending.Value : null;

    public bool Receive(VerificationCode code, int seconds, bool fullScreen)
    {
        Refresh(fullScreen);
        if (!_unlocked || fullScreen || !authorized(code.PeerId, code.Association) || !VerificationCode.IsValid(code.Value))
            return false;

        _pending = code;
        _received = _time.GetTimestamp();
        _displayLifetime = TimeSpan.FromSeconds(Math.Clamp(seconds, MinDisplaySeconds, MaxDisplaySeconds));
        return true;
    }

    public bool Copy(bool fullScreen)
    {
        Refresh(fullScreen);
        if (_pending is not { } code) return false;
        var sequence = writeClipboard(code.Value);
        if (sequence == 0) return false;

        _clipboard = new(code.PeerId, code.Association, sequence, _time.GetTimestamp());
        _clearRequested = false;
        _pending = null;
        return true;
    }

    public void Dismiss() => _pending = null;

    public void SetUnlocked(bool unlocked)
    {
        _unlocked = unlocked;
        Refresh(fullScreen: false);
    }

    public void Refresh(bool fullScreen)
    {
        if (_pending is { } code && (!_unlocked || fullScreen ||
            _time.GetElapsedTime(_received) >= _displayLifetime || !authorized(code.PeerId, code.Association)))
            Dismiss();

        if (_clipboard is { } receipt && (_clearRequested || !_unlocked ||
            _time.GetElapsedTime(receipt.Time) >= ClipboardLifetime || !authorized(receipt.Peer, receipt.Association)))
        {
            _clearRequested = true;
            if (clearClipboard(receipt.Sequence)) _clipboard = null;
        }
    }
}
