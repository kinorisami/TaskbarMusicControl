using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaskbarMusicControls.Services;

internal sealed record LookupResult(
    string Query,
    string ShortExplain,
    string FullExplain);

/// <summary>
/// One dictionary/translation answer per deliberate lookup. Youdao's suggest
/// endpoint handles a word, a phrase and a sentence the same way; results are
/// cached by the normalized query so a repeated lookup never touches the
/// network. The query is sent out, so it is not logged and is capped.
/// </summary>
internal sealed class LookupService
{
    private const int MaxQueryChars = 200;
    private const int MaxExplainChars = 1200;
    private const int ShortExplainChars = 90;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMusicControls", "Lookup", "Cache");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    static LookupService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "TaskbarMusicControls/1.0");
    }

    public async Task<LookupResult?> LookupAsync(
        string query, CancellationToken cancellationToken)
    {
        var normalized = Normalize(query);
        if (normalized.Length == 0)
            return null;
        if (normalized.Length > MaxQueryChars)
            normalized = normalized[..MaxQueryChars];

        var cachePath = Path.Combine(
            CacheRoot, CacheKey(normalized) + ".json");
        var cached = TryReadCache(cachePath);
        if (cached is not null)
        {
            LookupDiagnostics.Write(
                $"cache hit query={normalized.Length} chars");
            return cached;
        }

        // A word or a short phrase is a dictionary entry. A whole sentence is
        // not - Youdao answers a long query with 400 - so fall back to a
        // translator when the dictionary has nothing.
        var result = await LookupDictionaryAsync(
            normalized, cancellationToken);
        if (result is null && !cancellationToken.IsCancellationRequested)
        {
            LookupDiagnostics.Write("dictionary empty; translating");
            result = await TranslateAsync(normalized, cancellationToken);
        }

        if (result is null)
        {
            LookupDiagnostics.Write("empty result");
            return null;
        }

        TryWriteCache(cachePath, result);
        LookupDiagnostics.Write(
            $"ok short={result.ShortExplain.Length} " +
            $"full={result.FullExplain.Length}");
        return result;
    }

    private async Task<LookupResult?> LookupDictionaryAsync(
        string query, CancellationToken cancellationToken)
    {
        var url =
            "https://dict.youdao.com/suggest" +
            "?num=3&ver=3.0&doctype=json&cache=false&le=en&q=" +
            Uri.EscapeDataString(query);

        string json;
        try
        {
            using var response = await Http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LookupDiagnostics.Write(
                    $"dictionary http {(int)response.StatusCode}");
                return null;
            }

            json = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"dictionary failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }

        return Parse(query, json);
    }

    private async Task<LookupResult?> TranslateAsync(
        string query, CancellationToken cancellationToken)
    {
        var google = await TranslateGoogleAsync(query, cancellationToken);
        if (google is not null)
            return google;
        if (cancellationToken.IsCancellationRequested)
            return null;
        return await TranslateMyMemoryAsync(query, cancellationToken);
    }

    private async Task<LookupResult?> TranslateGoogleAsync(
        string query, CancellationToken cancellationToken)
    {
        var url =
            "https://translate.googleapis.com/translate_a/single" +
            "?client=gtx&sl=auto&tl=zh-CN&dt=t&q=" +
            Uri.EscapeDataString(query);

        try
        {
            using var response = await Http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LookupDiagnostics.Write(
                    $"google http {(int)response.StatusCode}");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array ||
                root.GetArrayLength() == 0)
                return null;

            var segments = root[0];
            if (segments.ValueKind != JsonValueKind.Array)
                return null;

            var builder = new StringBuilder();
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.Array &&
                    segment.GetArrayLength() > 0 &&
                    segment[0].ValueKind == JsonValueKind.String)
                {
                    builder.Append(segment[0].GetString());
                }
            }

            return FromTranslation(query, builder.ToString());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"google failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private async Task<LookupResult?> TranslateMyMemoryAsync(
        string query, CancellationToken cancellationToken)
    {
        var url =
            "https://api.mymemory.translated.net/get?q=" +
            Uri.EscapeDataString(query) + "&langpair=en%7Czh-CN";

        try
        {
            using var response = await Http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LookupDiagnostics.Write(
                    $"mymemory http {(int)response.StatusCode}");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(
                    "responseData", out var data) ||
                !data.TryGetProperty("translatedText", out var textElement))
                return null;

            return FromTranslation(
                query, textElement.GetString() ?? "");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"mymemory failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static LookupResult? FromTranslation(string query, string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return null;
        if (text.Length > MaxExplainChars)
            text = text[..MaxExplainChars];
        return new LookupResult(query, Shorten(text), text);
    }

    /// <summary>
    /// The selection arrives with punctuation and line breaks from the source
    /// app; the dictionary wants the bare word or phrase.
    /// </summary>
    internal static string Normalize(string query)
    {
        var text = query.Replace('\r', ' ').Replace('\n', ' ').Trim();
        text = Regex.Replace(text, @"\s+", " ");
        return text.Trim(
            ',', '.', ';', ':', '"', '\'', '!', '?',
            '(', ')', '[', ']', '“', '”', '‘', '’');
    }

    private static LookupResult? Parse(string query, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("entries", out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
                return null;

            string? explain = null;
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("entry", out var entryName) ||
                    !entry.TryGetProperty("explain", out var entryExplain))
                    continue;

                var name = entryName.GetString() ?? "";
                var value = entryExplain.GetString() ?? "";
                if (value.Length == 0)
                    continue;

                if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
                {
                    explain = value;
                    break;
                }

                explain ??= value;
            }

            if (explain is null)
                return null;

            explain = Regex.Replace(explain, "<[^>]+>", "").Trim();
            if (explain.Length == 0)
                return null;
            if (explain.Length > MaxExplainChars)
                explain = explain[..MaxExplainChars];

            return new LookupResult(query, Shorten(explain), explain);
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"parse failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string Shorten(string explain)
    {
        var end = explain.IndexOfAny(new[] { ';', '；', '\n' });
        var segment = end > 0 ? explain[..end] : explain;
        segment = segment.Trim();
        if (segment.Length == 0)
            segment = explain;
        return segment.Length <= ShortExplainChars
            ? segment
            : segment[..ShortExplainChars] + "…";
    }

    private static string CacheKey(string query)
    {
        var bytes = Encoding.UTF8.GetBytes(
            "en|" + query.ToLowerInvariant());
        return Convert.ToHexString(SHA256.HashData(bytes))
            .ToLowerInvariant();
    }

    private static LookupResult? TryReadCache(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<LookupResult>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"cache read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void TryWriteCache(string path, LookupResult result)
    {
        try
        {
            Directory.CreateDirectory(CacheRoot);
            var temporary = path + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(result, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"cache write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
