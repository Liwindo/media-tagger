namespace Medientagger.Core;

/// <summary>
/// How much of the program the window shows. <see cref="Simple"/> hides the parts only a specialist needs; what is
/// hidden keeps working with its value. <see cref="All"/> shows everything.
/// </summary>
public enum AppView
{
    Simple,
    All,
}

/// <summary>A setting that the view <see cref="AppView.Simple"/> hides, in the order of the setup page.</summary>
public enum HiddenSetting
{
    NewPhotosTiming,
    OllamaHost,
    OwnModels,
    OllamaBinding,
    Strictness,
    Areas,
    NamesOnAllTypes,
    Descriptions,
    OwnDescriptions,
    ImageTexts,
    ErrorLimit,
    Files,
    Places,
}

/// <summary>Hidden settings that differ from what a new installation starts with.</summary>
public static class HiddenSettings
{
    /// <summary>
    /// The hidden settings in effect that differ from their default, in the order of the setup page.
    /// <paramref name="placesChanged"/>: a storage place was moved (<see cref="AppLocations.NamesPlaces"/>).
    /// </summary>
    public static IReadOnlyList<HiddenSetting> Deviations(AppConfig config, LocalSettings settings, bool placesChanged)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        var found = new List<HiddenSetting>();
        var defaults = new LocalSettings();
        if ((settings.Mode == NewPhotosMode.Idle && settings.IdleNeeded != defaults.IdleNeeded)
            || (settings.Mode == NewPhotosMode.Time && settings.At != defaults.At))
        {
            found.Add(HiddenSetting.NewPhotosTiming); // only the detail of the chosen way counts
        }
        if (config.Ollama.Host != OllamaSettings.Default.Host)
        {
            found.Add(HiddenSetting.OllamaHost);
        }
        if (config.Ollama.ExpertMode && !config.Ollama.UsesStandardModels)
        {
            found.Add(HiddenSetting.OwnModels);
        }
        if (!settings.BindOllama)
        {
            found.Add(HiddenSetting.OllamaBinding);
        }
        var a = config.Analysis;
        if (a.Strictness != Strictness.Normal)
        {
            found.Add(HiddenSetting.Strictness);
        }
        if (a.DisabledAreas.Count > 0)
        {
            found.Add(HiddenSetting.Areas);
        }
        if (!a.NamesOnAllTypes)
        {
            found.Add(HiddenSetting.NamesOnAllTypes); // a new installation starts with it on
        }
        if (a.Descriptions != ContentSwitch.On)
        {
            found.Add(HiddenSetting.Descriptions);
        }
        else if (!a.OwnDescriptions)
        {
            found.Add(HiddenSetting.OwnDescriptions); // it has no effect while the descriptions are off
        }
        if (a.ImageTexts != ContentSwitch.On)
        {
            found.Add(HiddenSetting.ImageTexts);
        }
        if (a.ErrorLimit.Tenths != ErrorLimit.DefaultTenths)
        {
            found.Add(HiddenSetting.ErrorLimit);
        }
        if (!config.Files.Equals(FileSettings.Default))
        {
            found.Add(HiddenSetting.Files);
        }
        if (placesChanged)
        {
            found.Add(HiddenSetting.Places);
        }
        return found;
    }
}
