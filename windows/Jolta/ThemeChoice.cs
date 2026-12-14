namespace Jolta;

public enum ThemeModePreference
{
    System,
    Dark,
    Light,
}

internal static class ThemeChoice
{
    internal static ThemeModePreference Pick(ThemeModePreference current, bool systemDark, bool pickedDark)
        => pickedDark ? ThemeModePreference.Dark : ThemeModePreference.Light;
}
