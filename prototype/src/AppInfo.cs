// AppInfo.cs -- v0.15: one place for the product name and the version.
//
// Before 0.15 the version was typed by hand in several places: the root README said
// 0.7.1, Program.cs --help said 0.12, SettingsForm said 0.14 and the built binaries
// were 0.14. Update Version here and rebuild -- every user-visible title and --help
// line follows.
namespace KeyFlow
{
    public static class AppInfo
    {
        public const string ProductName = "KeyFlow";
        public const string Version = "0.15.2";
        public const string SettingsTitle = "KeyFlow " + Version + " - keyboard layout auto-switcher (prototype)";
        public const string AssemblyTitle = "KeyFlow " + Version;
    }
}
