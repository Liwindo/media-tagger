using System.Text.Json;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// The public list of the 100 most popular meme templates of imgflip (instead of a web search
/// per meme). Only this one fixed HTTPS address is fetched, on request (button on the approval page): no account, no
/// cookies, no redirects, no proxy, nothing from the user is sent (plain GET, generic user agent), short time limit,
/// size limit. The names are normalised to valid tags and only shown for approval - recognising stays local.
/// </summary>
public static class ImgflipTemplates
{
    public static readonly Uri Address = new("https://api.imgflip.com/get_memes");
    public const int MaxBytes = 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task<IReadOnlyList<string>> FetchAsync(HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var http = new HttpClient(handler ?? ServerClient.CreateDefaultHandler(), disposeHandler: true)
        {
            Timeout = Timeout,
            MaxResponseContentBufferSize = MaxBytes,
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        request.Headers.UserAgent.ParseAdd("Medientagger");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"imgflip: HTTP {(int)response.StatusCode}");
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return Parse(bytes);
    }

    /// <summary>Template names from the imgflip answer, as valid tags, without duplicates (first spelling wins).</summary>
    public static IReadOnlyList<string> Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaxBytes)
        {
            throw new InvalidDataException(Strings.Imgflip_TooLarge);
        }
        using var doc = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("memes", out var memes) || memes.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(Strings.Imgflip_Unexpected);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var m in memes.EnumerateArray().Take(500))
        {
            if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                && VocabularyChanges.ToTag(n.GetString()!) is { } tag && seen.Add(tag))
            {
                names.Add(tag);
            }
        }
        return names;
    }
}
