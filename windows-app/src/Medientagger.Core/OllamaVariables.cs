namespace Medientagger.Core;

/// <summary>
/// Variables of Windows that change how Ollama works for the analysis: more requests at once (memory for each), only one
/// model at a time (a reload for nearly every question), another cache type or flash attention (answers other than those
/// the precision was measured with), a shorter load limit, memory held back, llama.cpp fitting a model to the memory. A
/// server the app starts runs with Ollama's defaults for them - the setup the need and the precision were measured with;
/// for a server started elsewhere the app can only name them. The choice of the graphics card is not among them.
/// </summary>
public static class OllamaVariables
{
    public static IReadOnlyList<string> Names { get; } =
    [
        "OLLAMA_NUM_PARALLEL", "OLLAMA_MAX_LOADED_MODELS", "OLLAMA_KV_CACHE_TYPE", "OLLAMA_FLASH_ATTENTION",
        "OLLAMA_LOAD_TIMEOUT", "OLLAMA_GPU_OVERHEAD", "LLAMA_ARG_FIT", "LLAMA_ARG_FIT_TARGET",
    ];

    /// <summary>Takes them out of the environment of a server about to start; returns those that were set, as "NAME=value".</summary>
    public static IReadOnlyList<string> Reset(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var removed = new List<string>();
        foreach (var name in Names)
        {
            var key = environment.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key is null)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(environment[key]))
            {
                removed.Add($"{name}={environment[key]!.Trim()}");
            }
            environment.Remove(key);
        }
        return removed;
    }

    /// <summary>
    /// Those the Windows account or the machine sets (as Windows hands them to programs started from then on, the account
    /// first), as "NAME=value".
    /// </summary>
    public static IReadOnlyList<string> Configured(Func<string, EnvironmentVariableTarget, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var set = new List<string>();
        foreach (var name in Names)
        {
            var value = new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
                .Select(t => read(name, t)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            if (value is not null)
            {
                set.Add($"{name}={value.Trim()}");
            }
        }
        return set;
    }
}
