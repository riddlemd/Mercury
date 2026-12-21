namespace Mercury.Core.Groups;

/// <summary>Where a group's text is read and edited when it isn't a file in the old folder (a store group lives on the Hermes
/// machines). <see cref="EditAsync"/> returns why the edit was refused, or null.</summary>
public interface IGroupText
{
    Task<string> ReadAsync(CancellationToken ct = default);

    Task<string?> EditAsync(Func<string, string> edit, string action, string detail, CancellationToken ct = default);
}
