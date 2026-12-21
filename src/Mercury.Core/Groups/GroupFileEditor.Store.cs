namespace Mercury.Core.Groups;

public static partial class GroupFileEditor
{
    /// <summary>The text with the group store's front-matter keys set: <c>id:</c> (the group's stable id) and <c>home:</c> (the
    /// machine holding its home copy, as group files name machines). Values that already read the same stay exactly as written;
    /// nothing else in the file moves.</summary>
    public static string SetStoreKeys(string text, string id, string home)
    {
        var cleanHome = SingleLine(home);
        if (!Store.StorePaths.ValidId(id)) throw new GroupEditException($"“{id}” isn't a valid group id.");
        if (cleanHome.Length == 0) throw new GroupEditException("A group's home needs a machine.");
        var before = ReadFile(text);
        var doc = new Doc(text);
        if (before.Id != id) doc.SetKey("id", Scalar(id));
        if (before.Home != cleanHome) doc.SetKey("home", Scalar(cleanHome));
        var result = doc.Text();
        var after = ReadFile(result);
        if (after.Id != id || after.Home != cleanHome || after.Members.Count != before.Members.Count || after.Name != before.Name)
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }
}
