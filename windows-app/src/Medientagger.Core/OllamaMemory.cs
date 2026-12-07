using System.Globalization;

namespace Medientagger.Core;

/// <summary>
/// Llama-server, which Ollama starts for each model, keeps a prompt cache in RAM (by default up
/// to 8 GB per model). In a run the two model processes grew to 8.5 + 10.2 GB and left 1.6 of 32 GB free. Measured with
/// tests/probes/ram_check.cs: with the cache switched off (LLAMA_ARG_CACHE_RAM=0, which llama-server reads from the
/// environment it inherits from "ollama serve") both stay flat at about 3.2 GB, equally fast, 40 of 40 answers identical
/// - the cache only keeps earlier requests to skip recomputing their beginning, and in a run every file is a new one.
/// A server the Medientagger starts always gets the setting (<see cref="OllamaLauncher"/>); one started elsewhere (e.g.
/// Ollama's own app at logon) only has it if the Windows account or the machine carries the variable.
/// </summary>
public static class OllamaMemory
{
    public const string CacheVariable = "LLAMA_ARG_CACHE_RAM";

    /// <summary>Cache size in MiB; 0 switches the cache off.</summary>
    public const string CacheOff = "0";

    /// <summary>
    /// The value of the Windows account, else of the machine (as Windows hands it to programs started afterwards); null if
    /// neither has one.
    /// </summary>
    public static string? Configured(Func<string, EnvironmentVariableTarget, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var value = read(CacheVariable, target);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether a value limits the cache: a whole number of MiB from 0 (0 = off; another number is the user's own choice).
    /// Missing, -1 (llama.cpp: no limit) or anything unreadable does not.
    /// </summary>
    public static bool Limits(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>Whether an Ollama started from now on gets a limited cache through the account's or machine's variable.</summary>
    public static bool AccountLimits(Func<string, EnvironmentVariableTarget, string?>? read = null) => Limits(Configured(read));

    /// <summary>
    /// Sets the variable to "0" for the user's Windows account (HKCU\Environment; Windows tells running programs such as
    /// Explorer). Takes effect for every Ollama started afterwards, not for one that is already running.
    /// </summary>
    public static void SetForAccount(Action<string, string?, EnvironmentVariableTarget>? write = null)
    {
        write ??= Environment.SetEnvironmentVariable;
        write(CacheVariable, CacheOff, EnvironmentVariableTarget.User);
    }
}
