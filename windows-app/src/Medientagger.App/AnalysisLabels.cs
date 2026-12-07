using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>Names of the analysis settings (setup card and solution assistant use the same words).</summary>
public static class AnalysisLabels
{
    public static string Name(Strictness s) => s switch
    {
        Strictness.Strict => Strings.Labels_Strict,
        Strictness.VeryStrict => Strings.Labels_VeryStrict,
        _ => Strings.Labels_Normal,
    };

    public static string Description(Strictness s) => s switch
    {
        Strictness.Strict => Strings.Labels_StrictText,
        Strictness.VeryStrict => Strings.Labels_VeryStrictText,
        _ => Strings.Labels_NormalText,
    };

    public static string Name(AnalysisArea a) => a switch
    {
        AnalysisArea.Celebrities => Strings.Labels_Celebrities,
        AnalysisArea.Franchises => Strings.Labels_Franchises,
        AnalysisArea.Templates => Strings.Labels_Templates,
        AnalysisArea.Topics => Strings.Labels_Topics,
        AnalysisArea.Greetings => Strings.Labels_Greetings,
        _ => Strings.Labels_ImageTypes,
    };

    public static string Brief(AnalysisArea a) => a switch
    {
        AnalysisArea.Celebrities => Strings.Labels_CelebritiesBrief,
        AnalysisArea.Franchises => Strings.Labels_FranchisesBrief,
        AnalysisArea.Templates => Strings.Labels_TemplatesBrief,
        AnalysisArea.Topics => Strings.Labels_TopicsBrief,
        AnalysisArea.Greetings => Strings.Labels_GreetingsBrief,
        _ => Strings.Labels_ImageTypesBrief,
    };

    /// <summary>English names for the log (which is never translated).</summary>
    public static string English(Strictness s) => s.ToString();

    public static string English(AnalysisArea a) => a.ToString();
}
