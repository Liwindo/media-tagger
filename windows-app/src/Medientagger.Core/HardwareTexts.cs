using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// The texts on the hardware: the graphics card, the same in the setup assistant and on the page "Analysis", and what a
/// run measured about this PC.
/// </summary>
public static class HardwareTexts
{
    /// <summary>The minimum requirement of the models in whole GB, rounded up (a 16 GB card is reported as 15.98 GB).</summary>
    public static int MinimumGb(HardwareReport hw) => (int)Math.Ceiling((hw ?? throw new ArgumentNullException(nameof(hw))).MinimumVram / (double)HardwareCheck.GiB);

    /// <summary>Sizes like Windows shows them (1 GB = 1024³ bytes).</summary>
    public static string Gb(long bytes) => L10n.Format(Strings.Common_Gb, bytes / (double)HardwareCheck.GiB);

    /// <summary>
    /// The card, its size and how the models work on it: both together, mostly one after the other (with the measured
    /// factor only for the default models), or below the minimum requirement - not tested.
    /// </summary>
    public static string Card(HardwareReport hw)
    {
        var minimum = MinimumGb(hw);
        return hw.Gpu is not { } g ? L10n.Format(Strings.Hardware_NoGpu, minimum)
            : L10n.Format(hw.Rating switch
            {
                HardwareRating.Both => Strings.Hardware_GpuBoth,
                HardwareRating.OneAtATime => hw.StandardModels ? Strings.Hardware_GpuOneAtATime : Strings.Hardware_GpuOneAtATimeOther,
                _ => Strings.Hardware_GpuBelowMinimum,
            }, g.Name, Gb(g.DedicatedBytes), minimum);
    }

    /// <summary>
    /// What applies to this PC for good, one note per entry: the card when it is too small for both models or below the
    /// minimum requirement; Ollama on the processor; slow loading (<paramref name="slowSecondsPerGb"/>), with the place of
    /// the models as the remedy when it explains it (<paramref name="place"/> is read only then).
    /// </summary>
    public static List<string> PcNotes(HardwareReport? hw, bool onProcessor, double? slowSecondsPerGb, Func<ModelsPlace> place)
    {
        ArgumentNullException.ThrowIfNull(place);
        var notes = new List<string>();
        if (hw is { Rating: not HardwareRating.Both })
        {
            notes.Add(Card(hw));
        }
        if (onProcessor)
        {
            notes.Add(Strings.Hardware_OnProcessor);
        }
        if (slowSecondsPerGb is { } slow)
        {
            var remedy = place() switch
            {
                ModelsPlace.Network => Strings.Hardware_SlowLoadNetwork,
                ModelsPlace.Removable => Strings.Hardware_SlowLoadRemovable,
                ModelsPlace.Cloud => Strings.Hardware_SlowLoadCloud,
                _ => null,
            };
            notes.Add(L10n.Format(Strings.Hardware_SlowLoad, slow) + (remedy is null ? "" : "\n" + remedy));
        }
        return notes;
    }

    /// <summary>The question before the first run by hand on a card below the minimum requirement.</summary>
    public static string UntestedQuestion(HardwareReport hw) =>
        (hw ?? throw new ArgumentNullException(nameof(hw))).Gpu is { } g
            ? L10n.Format(Strings.Run_Untested, g.Name, Gb(g.DedicatedBytes), MinimumGb(hw))
            : L10n.Format(Strings.Run_UntestedNoCard, MinimumGb(hw));
}
