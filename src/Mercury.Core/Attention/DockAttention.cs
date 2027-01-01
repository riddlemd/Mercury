namespace Mercury.Core.Attention;

/// <summary>
/// The macOS Dock bounce for attention: it keeps bouncing until Mercury is brought forward, as the person asked, rather
/// than the single bounce a window flash gives there. <paramref name="bounce"/> starts a lasting bounce and returns its
/// id, or 0 when the app is already active; <paramref name="cancel"/> stops one. Not thread-safe: the caller keeps every
/// call on one thread (the UI thread, where the Dock calls run anyway).
/// </summary>
public sealed class DockAttention(Func<int> bounce, Action<int> cancel)
{
    private int _id;

    public void Flash(bool on)
    {
        if (on)
        {
            if (_id == 0) _id = bounce();
            return;
        }
        if (_id == 0) return;
        cancel(_id);
        _id = 0;
    }
}
