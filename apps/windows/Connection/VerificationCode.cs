namespace LocalBridge.Windows.Connection;

internal sealed class VerificationCode(string peerId, string association, string value)
{
    public string PeerId { get; } = peerId;
    public string Association { get; } = association;
    public string Value { get; } = value;

    public static bool IsValid(string? value) => value is { Length: >= 4 and <= 8 } &&
        value.All(digit => digit is >= '0' and <= '9');
}
