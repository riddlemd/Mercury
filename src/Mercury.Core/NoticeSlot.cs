namespace Mercury.Core;

/// <summary>One toast: a newer notice replaces the shown one, and an older notice's timer can no longer clear the newer one.</summary>
public sealed class NoticeSlot<T> where T : struct
{
    private int _ticket;

    public T? Current { get; private set; }

    /// <summary>Shows <paramref name="notice"/>; the ticket belongs to this notice alone.</summary>
    public int Show(T notice)
    {
        Current = notice;
        return ++_ticket;
    }

    /// <summary>Clears the notice when <paramref name="ticket"/> is still the shown one; true when it cleared.</summary>
    public bool Expire(int ticket)
    {
        if (ticket != _ticket) return false;
        Current = null;
        return true;
    }
}
