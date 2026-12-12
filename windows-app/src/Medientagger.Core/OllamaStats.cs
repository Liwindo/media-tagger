using System.Globalization;

namespace Medientagger.Core;

/// <summary>
/// What Ollama's answers took during one run, for one line in the log at its end: per model and kind of question the
/// number, median and maximum; every load (the explicit one before the first file and loads Ollama did inside a request,
/// e.g. after its model process restarted); the longest request against the context size. Thread-safe.
/// </summary>
public sealed class OllamaStats
{
    /// <summary>A load inside a request shorter than this is a model that was still loaded (Ollama reports a few ms).</summary>
    public static readonly TimeSpan NoticeableLoad = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Model, string Kind), List<double>> _seconds = [];
    private readonly List<(string Model, TimeSpan Took, bool InRequest)> _loads = [];
    private int _longestPrompt;

    public int Requests
    {
        get
        {
            lock (_gate)
            {
                return _seconds.Values.Sum(v => v.Count);
            }
        }
    }

    internal void Request(string model, string kind, TimeSpan took, TimeSpan load, int promptTokens)
    {
        lock (_gate)
        {
            if (!_seconds.TryGetValue((model, kind), out var list))
            {
                _seconds[(model, kind)] = list = [];
            }
            list.Add(took.TotalSeconds);
            _longestPrompt = Math.Max(_longestPrompt, promptTokens);
            if (load >= NoticeableLoad)
            {
                _loads.Add((model, load, true));
            }
        }
    }

    internal void Load(string model, TimeSpan took)
    {
        lock (_gate)
        {
            _loads.Add((model, took, false));
        }
    }

    /// <summary>One line (English, invariant numbers); null if nothing was recorded.</summary>
    public string? Summary(int contextTokens)
    {
        lock (_gate)
        {
            if (_seconds.Count == 0 && _loads.Count == 0)
            {
                return null;
            }
            var inv = CultureInfo.InvariantCulture;
            var parts = _seconds.OrderBy(kv => kv.Key.Model, StringComparer.Ordinal).ThenBy(kv => kv.Key.Kind, StringComparer.Ordinal).Select(kv =>
            {
                var s = kv.Value.Order().ToList();
                return string.Create(inv, $"{kv.Key.Model} {kv.Key.Kind} n={s.Count} median {s[s.Count / 2]:0.0} s max {s[^1]:0.0} s");
            });
            var loads = _loads.Select(l => string.Create(inv, $"{l.Model} {l.Took.TotalSeconds:0.0} s{(l.InRequest ? " (in a request)" : "")}"));
            return "Ollama answers: " + (_seconds.Count == 0 ? "none" : string.Join("; ", parts))
                + (_loads.Count == 0 ? "" : "; loads: " + string.Join(", ", loads))
                + (_longestPrompt == 0 ? "" : string.Create(inv, $"; longest request {_longestPrompt} of {contextTokens} tokens"));
        }
    }
}
