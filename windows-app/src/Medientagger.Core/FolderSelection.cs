using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>
/// A folder (server path) that contains media somewhere below it. <see cref="IsChecked"/> means "the media directly in
/// this folder are included"; toggling a folder applies the same state to all subfolders.
/// </summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    private bool _isChecked;

    public FolderNode(string name, string remotePath, FolderNode? parent)
    {
        Name = name;
        RemotePath = remotePath;
        Parent = parent;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; }

    public string RemotePath { get; }

    public FolderNode? Parent { get; }

    public List<FolderNode> Children { get; } = [];

    /// <summary>Media directly in this folder.</summary>
    public int OwnImages { get; internal set; }

    public int OwnVideos { get; internal set; }

    /// <summary>Media in this folder and all subfolders.</summary>
    public int Images { get; internal set; }

    public int Videos { get; internal set; }

    /// <summary>
    /// Media directly in this folder that are only online (Nextcloud "virtual files" not on this PC): not analysed until
    /// they are downloaded.
    /// </summary>
    public int OwnOnline { get; internal set; }

    /// <summary>Online-only media in this folder and all subfolders.</summary>
    public int Online { get; internal set; }

    /// <summary>Sync folder roots start expanded in the window.</summary>
    public bool IsRootExpanded => Parent is null;

    /// <summary>What the folder holds, shown next to its name: "3 photos, 1 video · 2 online only" (a text of
    /// its own instead of a label padded with spaces). Written once by <see cref="FolderTree.Build"/>, in the language of
    /// the page that builds the tree - not when a binding reads it: WPF may read a binding in another execution context
    /// whose UI culture is an earlier one (English page, German counts on the test bench).</summary>
    public string Details { get; private set; } = "";

    /// <summary>Name and details in one text: the name of the folder's check box for screen readers and UI tests.</summary>
    public string Label { get; private set; } = "";

    internal void Describe()
    {
        var images = Texts.L10n.Plural(Images, Texts.Strings.Common_Images_One, Texts.Strings.Common_Images_Other);
        var counts = Videos > 0
            ? Texts.L10n.Format(Texts.Strings.Folders_Counts, images, Texts.L10n.Plural(Videos, Texts.Strings.Common_Videos_One, Texts.Strings.Common_Videos_Other))
            : images;
        Details = Online > 0 ? Texts.L10n.Format(Texts.Strings.Folders_CountsOnline, counts, Online) : counts;
        Label = Texts.L10n.Format(Texts.Strings.Folders_Label, Name, Details);
    }

    public bool IsChecked
    {
        get => _isChecked;
        set => SetChecked(value, cascade: true);
    }

    internal void SetChecked(bool value, bool cascade)
    {
        if (_isChecked != value)
        {
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
        if (cascade)
        {
            foreach (var c in Children)
            {
                c.SetChecked(value, cascade: true);
            }
        }
    }

    public IEnumerable<FolderNode> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);
}

/// <summary>The selection; <paramref name="Online"/> = selected media that are only online (not analysed until downloaded).</summary>
public sealed record FolderSelectionResult(IReadOnlyList<string> Selected, IReadOnlyList<string> Excluded, int Images, int Videos, int Online = 0);

public static partial class FolderTree
{
    /// <summary>
    /// Builds one tree per sync folder from a scan of all sync folders (only folders that contain media, also media that
    /// are only online - <paramref name="onlineOnly"/>, see <see cref="MediaScanner.Scan"/>).
    /// </summary>
    public static IReadOnlyList<FolderNode> Build(NextcloudAccount account, IEnumerable<ScannedFile> files, IEnumerable<ScannedFile>? onlineOnly = null)
    {
        var roots = account.Folders.Select(f => f.Remote).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
        var nodes = new Dictionary<string, FolderNode>(StringComparer.Ordinal);
        var result = new List<FolderNode>();
        foreach (var r in roots)
        {
            if (roots.Any(o => o != r && (o == "/" || r.StartsWith(o + "/", StringComparison.Ordinal))))
            {
                continue; // nested sync folder: shown inside its parent
            }
            var n = new FolderNode(r.TrimStart('/').Length == 0 ? "/" : r.TrimStart('/'), r, null);
            nodes[r] = n;
            result.Add(n);
        }

        FolderNode GetNode(string dir)
        {
            if (nodes.TryGetValue(dir, out var n))
            {
                return n;
            }
            var cut = dir.LastIndexOf('/');
            var parentPath = cut <= 0 ? "/" : dir[..cut];
            var parent = GetNode(parentPath);
            n = new FolderNode(dir[(cut + 1)..], dir, parent);
            parent.Children.Add(n);
            nodes[dir] = n;
            return n;
        }

        FolderNode? NodeOf(ScannedFile f)
        {
            var cut = f.RemotePath.LastIndexOf('/');
            var dir = cut <= 0 ? "/" : f.RemotePath[..cut];
            return result.Any(r => dir == r.RemotePath || r.RemotePath == "/" || dir.StartsWith(r.RemotePath + "/", StringComparison.Ordinal))
                ? GetNode(dir) : null;
        }

        foreach (var f in files)
        {
            if (NodeOf(f) is not { } node)
            {
                continue;
            }
            if (f.Kind == MediaKind.Video)
            {
                node.OwnVideos++;
            }
            else
            {
                node.OwnImages++;
            }
        }
        foreach (var f in onlineOnly ?? [])
        {
            if (NodeOf(f) is { } node)
            {
                node.OwnOnline++;
            }
        }
        foreach (var r in result)
        {
            Sum(r);
            foreach (var n in r.SelfAndDescendants())
            {
                n.Describe();
            }
        }
        return result;
    }

    private static void Sum(FolderNode n)
    {
        n.Children.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        n.Images = n.OwnImages;
        n.Videos = n.OwnVideos;
        n.Online = n.OwnOnline;
        foreach (var c in n.Children)
        {
            Sum(c);
            n.Images += c.Images;
            n.Videos += c.Videos;
            n.Online += c.Online;
        }
    }

    /// <summary>Applies a saved selection: the nearest selected/excluded ancestor-or-self decides.</summary>
    public static void Apply(IReadOnlyList<FolderNode> roots, IReadOnlyCollection<string> selected, IReadOnlyCollection<string> excluded)
    {
        var sel = selected.ToHashSet(StringComparer.Ordinal);
        var exc = excluded.ToHashSet(StringComparer.Ordinal);
        void Walk(FolderNode n, bool inherited)
        {
            var state = exc.Contains(n.RemotePath) ? false : sel.Contains(n.RemotePath) || inherited;
            n.SetChecked(state, cascade: false);
            foreach (var c in n.Children)
            {
                Walk(c, state);
            }
        }
        foreach (var r in roots)
        {
            // a selection above this root (e.g. "/") also counts
            Walk(r, sel.Any(s => s == "/" || r.RemotePath.StartsWith(s + "/", StringComparison.Ordinal)));
        }
    }

    /// <summary>First-run default: everything except folders every PC has that hold no photos of the user (caches,
    /// thumbnails, packages) - never a folder named after a particular program.</summary>
    public static void ApplyDefault(IReadOnlyList<FolderNode> roots)
    {
        foreach (var n in roots.SelectMany(r => r.SelfAndDescendants()))
        {
            n.SetChecked(n.Parent is null ? !NotPhotos().IsMatch(n.Name) : n.Parent.IsChecked && !NotPhotos().IsMatch(n.Name), cascade: false);
        }
    }

    /// <summary>Minimal description of the tree state: checked folders below unchecked parents, and vice versa.</summary>
    public static FolderSelectionResult ToSelection(IReadOnlyList<FolderNode> roots)
    {
        var selected = new List<string>();
        var excluded = new List<string>();
        int images = 0, videos = 0, online = 0;
        foreach (var n in roots.SelectMany(r => r.SelfAndDescendants()))
        {
            var parentChecked = n.Parent?.IsChecked ?? false;
            if (n.IsChecked && !parentChecked)
            {
                selected.Add(n.RemotePath);
            }
            else if (!n.IsChecked && parentChecked)
            {
                excluded.Add(n.RemotePath);
            }
            if (n.IsChecked)
            {
                images += n.OwnImages;
                videos += n.OwnVideos;
                online += n.OwnOnline;
            }
        }
        return new FolderSelectionResult(selected, excluded, images, videos, online);
    }

    [GeneratedRegex(@"cache|thumbnails?|\.thumbs|node_modules", RegexOptions.IgnoreCase)]
    private static partial Regex NotPhotos();
}

/// <summary>Writes folders.selected / folders.excluded into config.json while keeping comments and formatting.</summary>
public static class ConfigFolders
{
    private static readonly JsonSerializerOptions StringOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Save(string configPath, IReadOnlyList<string> selected, IReadOnlyList<string> excluded)
    {
        var sel = selected.Select(MediaScanner.NormalizeRemote).ToList();
        var exc = excluded.Select(MediaScanner.NormalizeRemote).ToList();
        var original = File.ReadAllBytes(configPath);
        var bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bom ? original[3..] : original);
        var updated = Splice(text, sel, exc);

        // Validate before writing: the result must load and contain exactly what we wanted.
        var tmp = configPath + ".tmp";
        File.WriteAllText(tmp, updated, new UTF8Encoding(bom));
        try
        {
            var check = AppConfig.Load(tmp);
            if (!check.SelectedFolders.SequenceEqual(sel) || !check.ExcludedFolders.SequenceEqual(exc))
            {
                throw new ConfigException("config.json could not be updated safely");
            }
            File.Move(tmp, configPath, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    internal static string Splice(string json, IReadOnlyList<string> selected, IReadOnlyList<string> excluded)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        string? top = null;
        (int Start, int End)? selRange = null, excRange = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                top = reader.GetString();
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 2 && top == "folders"
                     && reader.GetString() is "selected" or "excluded")
            {
                var name = reader.GetString();
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                var range = (start, (int)reader.TokenStartIndex + 1);
                if (name == "selected")
                {
                    selRange = range;
                }
                else
                {
                    excRange = range;
                }
            }
        }
        if (selRange is null)
        {
            throw new ConfigException("config.json has no folders.selected entry - please restore it");
        }

        // Replace from the back so earlier byte offsets stay valid.
        var edits = new List<(int Start, int End, string Text)> { (selRange.Value.Start, selRange.Value.End, Array(selected)) };
        if (excRange is { } er)
        {
            edits.Add((er.Start, er.End, Array(excluded)));
        }
        else
        {
            edits.Add((selRange.Value.End, selRange.Value.End, ",\n    \"excluded\": " + Array(excluded)));
        }
        var result = bytes.ToList();
        foreach (var (start, end, text) in edits.OrderByDescending(e => e.Start))
        {
            result.RemoveRange(start, end - start);
            result.InsertRange(start, Encoding.UTF8.GetBytes(text));
        }
        return Encoding.UTF8.GetString([.. result]);
    }

    private static string Array(IReadOnlyList<string> items) =>
        items.Count == 0 ? "[]" : "[\n      " + string.Join(",\n      ", items.Select(i => JsonSerializer.Serialize(i, StringOptions))) + "\n    ]";
}
