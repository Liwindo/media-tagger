using System.Diagnostics;
using System.Globalization;

namespace Medientagger.Core;

/// <summary>What <see cref="ModelGate"/> asks of Ollama (<see cref="OllamaClient"/>; a fake in tests).</summary>
public interface IModelHost
{
    /// <summary>Loads a model with the time limit for loading; returns what the load took.</summary>
    Task<TimeSpan> LoadAsync(string model, CancellationToken ct);

    Task UnloadAsync(string model, CancellationToken ct);

    /// <summary>The models Ollama holds in memory now (<c>/api/ps</c>).</summary>
    Task<IReadOnlyList<string>> LoadedModelsAsync(CancellationToken ct);

    /// <summary>How much of each loaded model lies in graphics memory (<c>/api/ps</c>, size_vram); empty when unknown.</summary>
    Task<IReadOnlyDictionary<string, long>> GraphicsMemoryAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
}

/// <summary>
/// Switching from one model to the other failed: the load took too long or Ollama refused it, or the other model stayed
/// in memory. Never the fault of the file at hand: <see cref="AnalysisRunner"/> stops the run without counting it.
/// </summary>
public sealed class ModelSwitchException : Exception
{
    public ModelSwitchException(string message, Exception? inner = null, bool unloadTimedOut = false)
        : base(message, inner)
    {
        UnloadTimedOut = unloadTimedOut;
    }

    /// <summary>The other model was still in memory <see cref="ModelGate.UnloadWait"/> after the request to unload it.</summary>
    public bool UnloadTimedOut { get; }
}

/// <summary>
/// Between the analysis and Ollama: decides which of the run's models are in graphics memory. Normally both stay loaded
/// (Ollama keeps them between requests). With <see cref="OneAtATime"/> only one is: before a request to the other model
/// the gate unloads the loaded one, waits until Ollama no longer lists it and only then loads the other - with the time
/// limit for loading, not the one for answers. The switch can be changed at any time; the next request follows it.
/// Models of other tools in Ollama are never touched.
/// </summary>
public sealed class ModelGate : IDisposable
{
    /// <summary>How long Ollama may take to free a model after the request to unload it.</summary>
    public static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(30);

    private readonly IModelHost _host;
    private readonly IReadOnlyList<string> _models;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal); // loaded by this gate, as far as it knows
    private readonly Lock _record = new();
    private readonly List<ModelLoad> _switches = [];
    private readonly Dictionary<string, long> _memory = new(StringComparer.Ordinal); // measured per model, under _record
    private readonly Dictionary<string, long> _vram = new(StringComparer.Ordinal); // graphics memory per model after its load, under _record
    private readonly List<ModelLoad> _loads = []; // every load of the run, under _record
    private volatile bool _oneAtATime;

    public ModelGate(IModelHost host, IEnumerable<string> models)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(models);
        _host = host;
        _models = [.. models.Distinct(StringComparer.Ordinal)];
    }

    public void Dispose() => _turn.Dispose();

    /// <summary>Only one of the run's models in graphics memory at a time.</summary>
    public bool OneAtATime
    {
        get => _oneAtATime;
        set => _oneAtATime = value;
    }

    /// <summary>
    /// Reads the available working memory (<see cref="ISystemSignals.RamAvailable"/>): read before and after every load,
    /// the difference is what the model takes (<see cref="Memory"/>). Null: nothing is measured.
    /// </summary>
    public Func<long?>? RamAvailable { get; init; }

    /// <summary>
    /// The working memory the run's models take once loaded: per model the last measurement in this run (a difference
    /// above zero), else <see cref="ModelMemory.Guess"/>.
    /// </summary>
    public ModelMemory Memory()
    {
        lock (_record)
        {
            return ModelMemory.Of(_models, m => _memory.TryGetValue(m, out var b) ? b : null);
        }
    }

    /// <summary>
    /// The model switches of the run for the log: their number, median and longest load; null without one.
    /// </summary>
    public string? SwitchSummary()
    {
        var loads = Switches.Select(l => l.Took.TotalSeconds).Order().ToList();
        return loads.Count == 0 ? null
            : string.Create(CultureInfo.InvariantCulture, $"model switches n={loads.Count} median {loads[loads.Count / 2]:0.0} s max {loads[^1]:0.0} s");
    }

    /// <summary>
    /// Whether Ollama holds the run's models on the processor: true when every model read after its load lay with 0 bytes
    /// in graphics memory, false when one lay there, null without a reading.
    /// </summary>
    public bool? OnProcessor()
    {
        lock (_record)
        {
            return _vram.Count == 0 ? null : _vram.Values.All(v => v == 0);
        }
    }

    /// <summary>Loads needed before the load speed counts: a single slow first load (after a restart) says little.</summary>
    public const int LoadsForSpeed = 3;

    /// <summary>
    /// The median seconds per GB of the run's loads of models with a known download size; null with fewer than
    /// <see cref="LoadsForSpeed"/> of them.
    /// </summary>
    public double? SecondsPerGb()
    {
        List<double> each;
        lock (_record)
        {
            each = [.. _loads.Where(l => HardwareCheck.ModelBytes(l.Model) is > 0)
                .Select(l => l.Took.TotalSeconds / (HardwareCheck.ModelBytes(l.Model)!.Value / (double)HardwareCheck.GiB)).Order()];
        }
        return each.Count < LoadsForSpeed ? null : each[each.Count / 2];
    }

    /// <summary>Pause between two looks at Ollama's list while a model is being unloaded.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary><see cref="UnloadWait"/>; shorter in tests.</summary>
    internal TimeSpan UnloadLimit { get; init; } = UnloadWait;

    /// <summary>The loads of model switches with <see cref="OneAtATime"/> (not the loads before the first file).</summary>
    public IReadOnlyList<ModelLoad> Switches
    {
        get
        {
            lock (_record)
            {
                return [.. _switches];
            }
        }
    }

    /// <summary>
    /// Before the first file: both models, or with <see cref="OneAtATime"/> only <paramref name="first"/> (the one the
    /// analysis starts with). Returns what each load took.
    /// </summary>
    public async Task<IReadOnlyList<ModelLoad>> PrepareAsync(string first, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _loaded.Clear(); // a run unloads the models while it waits; the next part starts here
            if (OneAtATime)
            {
                return await SwitchToAsync(first, ct).ConfigureAwait(false) is { } load ? [load] : [];
            }
            var loads = new List<ModelLoad>();
            foreach (var m in _models)
            {
                loads.Add(new ModelLoad(m, await MeasuredLoadAsync(m, ct).ConfigureAwait(false)));
                _loaded.Add(m);
            }
            return loads;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Before a request to <paramref name="model"/>: it is loaded, and with <see cref="OneAtATime"/> it is the only one.</summary>
    public async Task EnterAsync(string model, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (OneAtATime)
            {
                if (_loaded.Count != 1 || !_loaded.Contains(model))
                {
                    if (await SwitchToAsync(model, ct).ConfigureAwait(false) is { } load)
                    {
                        lock (_record)
                        {
                            _switches.Add(load);
                        }
                    }
                }
            }
            else if (!_loaded.Contains(model))
            {
                // back from one at a time: the other model is loaded with the time limit for loading, not inside the
                // first request with the limit for answers
                if (!Listed(await _host.LoadedModelsAsync(ct).ConfigureAwait(false), model))
                {
                    await LoadAsync(model, ct).ConfigureAwait(false);
                }
                _loaded.Add(model);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Unloads the run's other models Ollama lists, waits until they are gone, loads <paramref name="model"/> if needed.</summary>
    private async Task<ModelLoad?> SwitchToAsync(string model, CancellationToken ct)
    {
        var listed = await _host.LoadedModelsAsync(ct).ConfigureAwait(false);
        var others = _models.Where(m => !Same(m, model) && Listed(listed, m)).ToList();
        foreach (var other in others)
        {
            try
            {
                await _host.UnloadAsync(other, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (e.StatusCode is not null)
            {
                throw new ModelSwitchException($"{other}: unloading failed ({e.Message})", e);
            }
        }
        if (others.Count > 0)
        {
            await WaitUntilGoneAsync(others, ct).ConfigureAwait(false);
        }
        _loaded.Clear();
        ModelLoad? load = Listed(listed, model) ? null : new ModelLoad(model, await LoadAsync(model, ct).ConfigureAwait(false));
        _loaded.Add(model);
        return load;
    }

    private async Task WaitUntilGoneAsync(IReadOnlyList<string> models, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var listed = await _host.LoadedModelsAsync(ct).ConfigureAwait(false);
            var still = models.Where(m => Listed(listed, m)).ToList();
            if (still.Count == 0)
            {
                return;
            }
            if (clock.Elapsed >= UnloadLimit)
            {
                throw new ModelSwitchException(string.Create(CultureInfo.InvariantCulture,
                    $"{string.Join(", ", still)} still in memory {UnloadLimit.TotalSeconds:0} s after the request to unload"), unloadTimedOut: true);
            }
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task<TimeSpan> LoadAsync(string model, CancellationToken ct)
    {
        try
        {
            return await MeasuredLoadAsync(model, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // paused or stopped: not a failure
        }
        catch (TaskCanceledException e)
        {
            throw new ModelSwitchException(string.Create(CultureInfo.InvariantCulture,
                $"{model}: loading took longer than {OllamaClient.LoadTimeout.TotalMinutes:0} min"), e);
        }
        catch (VisionException e)
        {
            throw new ModelSwitchException($"{model}: loading failed ({e.Message})", e);
        }
    }

    // what a load took, the working memory the model took with it (when both readings are known and differ above zero -
    // another program freeing memory meanwhile can make it look like less) and where Ollama put it
    private async Task<TimeSpan> MeasuredLoadAsync(string model, CancellationToken ct)
    {
        var before = RamAvailable?.Invoke();
        var took = await _host.LoadAsync(model, ct).ConfigureAwait(false);
        var after = RamAvailable?.Invoke();
        lock (_record)
        {
            _loads.Add(new ModelLoad(model, took));
            if (before is { } b && after is { } a && b - a > 0)
            {
                _memory[model] = b - a;
            }
        }
        await ReadGraphicsMemoryAsync(model, ct).ConfigureAwait(false);
        return took;
    }

    private async Task ReadGraphicsMemoryAsync(string model, CancellationToken ct)
    {
        try
        {
            var sizes = await _host.GraphicsMemoryAsync(ct).ConfigureAwait(false);
            foreach (var (name, bytes) in sizes)
            {
                if (Same(name, model))
                {
                    lock (_record)
                    {
                        _vram[model] = bytes;
                    }
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // not readable: nothing is claimed about where the model lies
        }
    }

    private static bool Same(string a, string b) => Situation.FullModelName(a) == Situation.FullModelName(b);

    private static bool Listed(IEnumerable<string> listed, string model) => listed.Any(m => Same(m, model));
}
