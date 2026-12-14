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
