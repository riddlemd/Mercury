namespace Mercury.Core.ChatItems;

/// <summary>Whether the chat items panel is open in a window. Resting closed; opening it is a choice for this run, as in
/// Hermes desktop's simple mode (<c>store/chat-items.ts</c>).</summary>
public sealed class ChatItemsPaneState
{
    private readonly Lock _lock = new();
    private bool _open;

    public event Action? Changed;

    public bool Open { get { lock (_lock) return _open; } }

    public void SetOpen(bool value)
    {
        lock (_lock)
        {
            if (_open == value) return;
            _open = value;
        }
        Changed?.Invoke();
    }

    public void Toggle() => SetOpen(!Open);
}
