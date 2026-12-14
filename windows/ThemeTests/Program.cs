using Jolta;
using static Jolta.ThemeModePreference;

foreach (var systemDark in new[] { false, true })
{
    foreach (var pickedDark in new[] { false, true })
    {
        var fixedMode = pickedDark ? Dark : Light;
        Check(ThemeModePreference.System, systemDark == pickedDark ? ThemeModePreference.System : fixedMode);
        Check(Dark, fixedMode);
        Check(Light, fixedMode);

        void Check(ThemeModePreference current, ThemeModePreference expected)
        {
            var result = ThemeChoice.Pick(current, systemDark, pickedDark);
            if (result != expected)
                throw new Exception($"Picking {fixedMode} from {current} with Windows dark={systemDark} gave {result}, expected {expected}.");
        }
    }
}

GraphiteTheme[] themes =
{
    new("z", "Zinc", false), new("a", "Amber", true), new("kanagawa", "Kanagawa", true),
    new("nord", "Nord", true), new("glacier", "Glacier", false), new("graphite-light", "Graphite Light", false),
    new("graphite-dark", "Graphite Dark", true), new("flexoki-light", "Flexoki Light", false),
    new("b", "Birch", false), new("graphite-paper", "Graphite Paper", false),
};

CheckResults("", "graphite-dark", "nord", "kanagawa", "a", "graphite-light", "graphite-paper", "flexoki-light", "glacier", "b", "z");
CheckResults("dark", "graphite-dark", "nord", "kanagawa", "a");
CheckResults("light mode", "graphite-light", "graphite-paper", "flexoki-light", "glacier", "b", "z");
CheckResults("light graphite", "graphite-light", "graphite-paper");
CheckResults("nord light");

void CheckResults(string query, params string[] expected)
{
    var ids = ThemeChoice.Options(themes, query).Select(p => p.Id).ToArray();
    if (!ids.SequenceEqual(expected))
        throw new Exception($"Search for '{query}' returned {string.Join(", ", ids)}.");
}

internal record GraphiteTheme(string Id, string Name, bool IsDark);
