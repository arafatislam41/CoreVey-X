namespace CoreVeyX;

/// <summary>
/// Identifiers used only to locate and validate existing installations and user data.
/// New profiles, packages, update URLs and shortcuts use the current application identity.
/// The standalone installer links this file so it can check ownership before loading a payload.
/// </summary>
public static class LegacyProfile
{
    private const string Edition = "Pro";
    public static readonly string Family = string.Concat("System", "Pulse");
    public static readonly string Id = Family + Edition;
    public static readonly string DisplayName = Family + " " + Edition;
    public static readonly string Launcher = Id + ".exe";
    public static readonly string Worker = Id + ".Worker.exe";
    public static readonly string Updater = Id + ".Updater.exe";
    public static readonly string Uninstaller = "Uninstall-" + Launcher;
    public static readonly string Shortcut = DisplayName + ".lnk";
    public static readonly string Database = Family.ToLowerInvariant() + ".db";
}
