namespace Mercury.Core;

/// <summary>Product identity shown in the window title and about box.</summary>
public static class AppInfo
{
    public const string Name = "Mercury";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
