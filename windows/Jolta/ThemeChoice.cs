using static Jolta.Palette.PaletteSearch;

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
    {
        if (current == ThemeModePreference.System && systemDark == pickedDark)
            return ThemeModePreference.System;
        return pickedDark ? ThemeModePreference.Dark : ThemeModePreference.Light;
    }

    internal static IEnumerable<GraphiteTheme> Options(IEnumerable<GraphiteTheme> themes, string query = "")
    {
        var words = Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return themes.Where(theme => words.All(word =>
                (theme.IsDark ? "dark mode" : "light mode").Contains(word) ||
                ScoreMatch(Fold(theme.Name), word) != null))
            .OrderByDescending(theme => theme.IsDark)
            .ThenBy(theme => FeaturedOrder(theme.Id))
            .ThenBy(theme => theme.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static int FeaturedOrder(string id) => id switch
    {
        "graphite-dark" or "graphite-light" => 0,
        "nord" or "graphite-paper" => 1,
        "kanagawa" or "flexoki-light" => 2,
        "glacier" => 3,
        _ => 4,
    };
}
