using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Park.Core.Configuration;
using Park.Core.Diagnostics;
using Park.Core.Lifecycle;
using Park.Core.Models;
using Park.Engine.Network;
using Park.Engine.Runtime;

namespace Park.Engine.Sources;

public sealed class InstalledSourceRecord
{
    // 卡片可能在插件加载前取得静态清单。保留同版运行时的实际清单，供图片管线按站点读取。
    internal sealed record ImageSource(string Script, SourceManifest Manifest);
    internal volatile ImageSource? RuntimeImages;
    internal readonly SemaphoreSlim ManifestProbe = new(1, 1);

    public required string Key { get; init; }
    public required string ScriptPath { get; set; }
    public required string ScriptSha256 { get; set; }
    public required SourceManifest Manifest { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; init; }
    public string ReverseSearchCategory { get; init; } = "general";
    public long? LastLatencyMs { get; set; }
}

public sealed record DetailSectionPage(IReadOnlyList<JsonObject> Items, int Page, bool HasNext, bool Reset, JsonNode? Cursor, JsonArray? Sorts);

public sealed record AlbumPage(IReadOnlyList<JsonObject> Items, int Page, string? Cursor);

/// <summary>
/// Manages bundled & user-installed source plugins, manifest SHA-256 caching (instant cold launch without executing JS),
/// per-source atomic install recovery logs (source_install_&lt;key&gt;.json), latency speed-testing (ephemeral order),
/// and strongly typed invocations (feed, search, detail, chapter, videos, textChapter, reverseSearch).
/// </summary>
public sealed partial class SourceManager
{
    private readonly WebViewJsEngine _js;
    private readonly ParkHttpService _http;
    private readonly SourceCookieStore _cookies;

    private readonly ConcurrentDictionary<string, InstalledSourceRecord> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Hash, SourceManifest Manifest)> _probeManifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonObject> _sourceSettings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonObject> _sourceStore = new(StringComparer.Ordinal);
    private List<string>? _speedSortedKeys;
    private readonly List<string> _bundledOrder = [];
    private int _orderRevision;

    public nint HostWindowHandle { get; set; }

    public event Action? SourcesChanged;

    public SourceManager(WebViewJsEngine js, ParkHttpService http, SourceCookieStore cookies)
    {
        _js = js;
        _http = http;
        _http.SiteRequestHeaders = key => _sourceSettings.TryGetValue(key, out var settings)
            ? SiteRequests.Headers(settings) : new Dictionary<string, string>();
        _cookies = cookies;
    }

    public IReadOnlyList<InstalledSourceRecord> AllSources
    {
        get
        {
            var order = (_speedSortedKeys ?? []).Concat(AppSettings.Instance.SourceOrder).Concat(_bundledOrder)
                .Distinct(StringComparer.Ordinal).Select((key, i) => (key, i)).ToDictionary(x => x.key, x => x.i);
            return _records.Values.OrderBy(r => order.GetValueOrDefault(r.Key, int.MaxValue))
                .ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
        }
    }

    public InstalledSourceRecord? GetSource(string key) =>
        _records.TryGetValue(key, out var rec) ? rec : null;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        AppPaths.EnsureDirectories();
        await RecoverPendingInstallLogsAsync(ct).ConfigureAwait(false);
        await LoadPersistedSourceStatesAsync(ct).ConfigureAwait(false);

        var sourcesDir = Path.Combine(AppPaths.AssetsRoot, "sources");
        var indexPath = Path.Combine(sourcesDir, "index.json");
        if (!File.Exists(indexPath)) return;

        var cachePath = Path.Combine(AppPaths.DataRoot, "source_manifests.json");
        JsonObject cachedManifests = [];
        if (File.Exists(cachePath))
        {
            try { cachedManifests = JsonNode.Parse(await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false)) as JsonObject ?? []; }
            catch { cachedManifests = []; }
        }

        var runtimeHash = await _js.GetRuntimeHashAsync(ct).ConfigureAwait(false);
        using var indexDoc = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false));
        var sourcesArr = indexDoc.RootElement.TryGetProperty("sources", out var sEl) && sEl.ValueKind == JsonValueKind.Array
            ? sEl
            : default;

        if (sourcesArr.ValueKind != JsonValueKind.Array) return;

        var cacheDirty = false;
        _bundledOrder.Clear();
        foreach (var entry in sourcesArr.EnumerateArray())
        {
            var key = entry.GetProperty("key").GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(key)) continue;

            var fileRel = entry.TryGetProperty("file", out var fEl) ? fEl.GetString() : $"{key}.js";
            var scriptPath = Path.Combine(sourcesDir, fileRel ?? $"{key}.js");
            if (!File.Exists(scriptPath)) continue;
            _bundledOrder.Add(key);

            var scriptBytes = await File.ReadAllBytesAsync(scriptPath, ct).ConfigureAwait(false);
            var sha = Convert.ToHexStringLower(SHA256.HashData(scriptBytes));
            var cacheKey = $"{key}:{sha}:{runtimeHash}";

            SourceManifest manifest;
            if (cachedManifests[cacheKey] is JsonObject hitObj)
            {
                manifest = SourceManifest.FromJson(hitObj);
            }
            else
            {
                var code = Encoding.UTF8.GetString(scriptBytes);
                var synthesized = SynthesizeStaticManifestFromIndexAndScript(entry, code);
                manifest = SourceManifest.FromJson(synthesized);
                cachedManifests[cacheKey] = synthesized;
                cacheDirty = true;
            }

            _records[key] = new InstalledSourceRecord
            {
                Key = key,
                ScriptPath = scriptPath,
                ScriptSha256 = sha,
                Manifest = manifest,
                ReverseSearchCategory = entry.TryGetProperty("reverseSearchCategory", out var group) ? group.GetString() ?? "general" : "general",
                Enabled = GetSavedEnabledState(key),
                IsBuiltIn = true,
            };
        }

        await LoadRepositoriesAsync(ct).ConfigureAwait(false);
        foreach (var record in _records.Values) ApplyCategory(record);
        if (cacheDirty)
        {
            await AppPaths.WriteTextAtomicAsync(cachePath, cachedManifests.ToJsonString(), ct).ConfigureAwait(false);
        }

        SourcesChanged?.Invoke();
    }

    public async Task SetSourceEnabledAsync(string key, bool enabled)
    {
        if (!_records.TryGetValue(key, out var rec)) return;
        var change = new JsonObject { ["__enabled"] = enabled };
        await SaveSourceFieldsAsync(key, change, null, updateCache:true);
        rec.Enabled = GetSavedEnabledState(key);
        if (!rec.Enabled) await _js.DisposeRuntimeAsync(key);
        SourcesChanged?.Invoke();
    }

    /// <summary>
    /// Manual single-run latency probe per ANDROID.md:
    /// Adjusts current session display order of resource sites without rewriting persistent default/manual order.
    /// </summary>
    public async Task RunLatencyTestAsync(CancellationToken ct = default)
    {
        var revision = Interlocked.Increment(ref _orderRevision);
        var candidates = _records.Values
            .Where(r => r.Enabled && !r.Manifest.Capabilities.MetadataOnly && !r.Manifest.Capabilities.RankingOnly && !r.Manifest.Capabilities.ReverseSearch)
            .ToList();

        using var sem = new SemaphoreSlim(6, 6);
        var tasks = candidates.Select(async rec =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var hash = rec.ScriptSha256;
                var manifest = await ReadPluginManifestAsync(rec, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (hash != rec.ScriptSha256 || !Uri.TryCreate(manifest.Homepage, UriKind.Absolute, out var home))
                {
                    return (rec, latency: 9999L);
                }
                var sw = Stopwatch.StartNew();
                using var probeDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { url = home.AbsoluteUri, method = "HEAD", timeout = 6000 }));
                var response = await _http.SendSourceRequestAsync(rec.Key, manifest.Domains, "native", probeDoc.RootElement, ct).ConfigureAwait(false);
                sw.Stop();
                return (rec, latency: response.Status is >= 200 and < 400 ? sw.ElapsedMilliseconds : 9999L);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return (rec, latency: 9999L);
            }
            finally
            {
                sem.Release();
            }
        });

        var measurements = await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _orderRevision)) return;
        foreach (var (rec, latency) in measurements) rec.LastLatencyMs = latency;
        _speedSortedKeys = measurements.OrderBy(m => m.latency).ThenBy(m => m.rec.Key, StringComparer.Ordinal)
            .Select(m => m.rec.Key).ToList();
        SourcesChanged?.Invoke();
    }

    public void ResetLatencyOrder()
    {
        Interlocked.Increment(ref _orderRevision);
        _speedSortedKeys = null;
        foreach (var rec in _records.Values) rec.LastLatencyMs = null;
        SourcesChanged?.Invoke();
    }

    public async Task SaveOrderAsync(IReadOnlyList<string> keys)
    {
        AppSettings.Instance.SourceOrder = keys;
        await AppSettings.Instance.FlushAsync().ConfigureAwait(false);
        ResetLatencyOrder();
    }

    public (InstalledSourceRecord Source, string WorkId)? TryResolveDirectInput(string query)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        foreach (var rec in AllSources.Where(r => r.Enabled))
        {
            foreach (var pat in rec.Manifest.LinkPatterns)
            {
                try
                {
                    var m = Regex.Match(trimmed, pat, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    if (m.Success && m.Groups.Count > 1 && !string.IsNullOrEmpty(m.Groups[1].Value))
                        return (rec, m.Groups[1].Value);
                }
                catch { /* skip invalid pattern */ }
            }

            if (!string.IsNullOrEmpty(rec.Manifest.IdPattern))
            {
                try
                {
                    var m = Regex.Match(trimmed, rec.Manifest.IdPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    if (m.Success)
                        return (rec, m.Groups.Count > 1 && !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Value);
                }
                catch { /* skip */ }
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<FeedChoice>> FilterChoicesAsync(string source, JsonObject request, CancellationToken ct)
    {
        var record = RequireSource(source);
        var response = await InvokeRawAsync(record, "filterOptions", [request.DeepClone()], ct);
        if (response is not JsonArray rows || rows.Count > 500)
            throw new SourceError("PARSE", "站点返回了无效结果");
        var choices = new List<FeedChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row is not JsonObject obj || obj["value"] is not JsonValue raw ||
                !(raw.TryGetValue<string>(out _) || (raw.TryGetValue<double>(out var n) && double.IsFinite(n))) ||
                !seen.Add(raw.ToString()) || obj["label"] is not JsonValue text ||
                !text.TryGetValue<string>(out var label) || string.IsNullOrWhiteSpace(label) ||
                label.Length > 256 || label.Any(char.IsControl))
                throw new SourceError("PARSE", "站点返回了无效结果");
            choices.Add(new FeedChoice(raw.ToString(), label));
        }
        return choices;
    }

    public async Task<WorkPage> FetchFeedAsync(
        string sourceKey,
        string? feedKey = null,
        int page = 1,
        string? cursor = null,
        JsonObject? options = null,
        CancellationToken ct = default, SiteVerification? resume = null)
    {
        var rec = RequireSource(sourceKey);
        var effectiveFeed = feedKey
                            ?? rec.Manifest.DefaultFeed
                            ?? rec.Manifest.Feeds.FirstOrDefault()?.Key
                            ?? "latest";

        var req = new JsonObject { ["page"] = page };
        if (!string.IsNullOrEmpty(cursor)) req["cursor"] = cursor;
        if (options is not null) req["options"] = options.DeepClone();

        var res = await InvokeRawAsync(rec, "feed", [effectiveFeed, req], ct, resume: resume, manualVerification: true);
        return ParseWorkPage(sourceKey, rec.Manifest.Type, res as JsonObject);
    }

    public async Task<(string Kind, string Source, string Target)> ResolveContentLinkAsync(
        string sourceKey, string address, CancellationToken token, ReviewSitePage? review)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https") || link.UserInfo.Length != 0)
            throw new SourceError("CONFIG", "无法打开原站");

        var sources = AllSources.Where(s => s.Enabled).OrderByDescending(s => s.Key == sourceKey);
        foreach (var record in sources)
        {
            // 列表索引仅含启动摘要，当前详情已加载的实际插件才声明作者路由和域名。
            var manifest = record.Key == sourceKey ? await ReadPluginManifestAsync(record, token) : record.Manifest;
            bool Owns(Uri url) => url.Scheme == "https" && url.IsDefaultPort && url.UserInfo.Length == 0 &&
                manifest.Domains.Any(domain => !string.IsNullOrWhiteSpace(domain) &&
                    (url.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                     url.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)));
            if (!Owns(link)) continue;
            if (manifest.Capabilities.ResolveContentLink)
            {
                var result = await InvokeRawAsync(record, "resolveContentLink", [address], token, review: review) as JsonObject;
                if (result is null) continue;
                var type = result["type"]?.ToString();
                if (type == "work" && result["id"]?.ToString() is { Length: > 0 and <= 8192 } id)
                    return ("work", record.Key, id);
                if (Uri.TryCreate(result["url"]?.ToString(), UriKind.Absolute, out var target) && Owns(target))
                {
                    if (type == "search" && manifest.Capabilities.SearchLink)
                        return (result["authorPlaylist"] is JsonValue flag && flag.TryGetValue<bool>(out var offered) && offered && manifest.Capabilities.Videos
                            ? "author-playlist" : "search", record.Key, target.AbsoluteUri);
                    if (type == "external") return ("external", record.Key, target.AbsoluteUri);
                }
            }
            else if (manifest.Capabilities.Detail)
            {
                foreach (var pattern in manifest.LinkPatterns)
                {
                    var match = Regex.Match(address, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    if (!match.Success) continue;
                    var id = match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
                    if (id.Length is > 0 and <= 8192) return ("work", record.Key, id);
                }
            }
        }
        return ("external", sourceKey, link.AbsoluteUri);
    }

    public async Task<WorkItem> RandomWorkAsync(string source, CancellationToken ct, ReviewSitePage review)
    {
        var record = RequireSource(source);
        if (!record.Manifest.Capabilities.Random) throw new SourceError("UNSUPPORTED", "此站点不支持此操作");
        var raw = await InvokeRawAsync(record, "random", [new JsonObject()], ct, review: review);
        string Validate(JsonNode? value)
        {
            var text = value is JsonValue v && (v.GetValueKind() is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number)
                ? v.ToString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl))
                throw new SourceError("PARSE", "媒体数据无效");
            return text;
        }
        var id = Validate(raw);
        if (record.Manifest.Capabilities.ResolveLink)
            id = Validate(await InvokeRawAsync(record, "resolveLink", [id], ct, review: review));
        return WorkItem.FromJson(source, new JsonObject { ["id"] = id }, record.Manifest.Type);
    }

    public async Task<WorkPage> SearchLinkAsync(string source, string address, int page, string? cursor, CancellationToken ct = default, ReviewSitePage? review = null, SiteVerification? resume = null)
    {
        var record = RequireSource(source);
        var options = new JsonObject { ["page"] = page, ["cursor"] = cursor };
        var response = await InvokeRawAsync(record, "searchLink", [address, options], ct, review: review, resume: resume, manualVerification: true);
        return ParseWorkPage(source, record.Manifest.Type, response as JsonObject);
    }

    public async Task<WorkPage> SearchSourceAsync(
        string sourceKey,
        string keyword,
        int page = 1,
        string? cursor = null,
        JsonObject? filters = null,
        CancellationToken ct = default, ReviewSitePage? review = null, string? category = null,
        SiteVerification? resume = null, bool manualVerification = false)
    {
        var rec = RequireSource(sourceKey);
        if (rec.Manifest.Capabilities.MetadataSearch && !rec.Manifest.Capabilities.Search)
        {
            object?[] arguments = category == null ? [keyword] : [keyword, new JsonObject { ["category"] = category }];
            var rows = await InvokeRawAsync(rec, "metadataSearch", arguments, ct, review: review,
                resume: resume, manualVerification: manualVerification) as JsonArray
                       ?? throw new SourceError("PARSE", "作品资料无效");
            var items = rows.Select(row => WorkItem.FromJson(sourceKey,
                row as JsonObject ?? throw new SourceError("PARSE", "作品资料无效"), rec.Manifest.Type)).ToList();
            return new WorkPage(items, [], 1, 1, items.Count, false, null);
        }
        var req = new JsonObject
        {
            ["keyword"] = keyword,
            ["page"] = page,
        };
        if (!string.IsNullOrEmpty(cursor)) req["cursor"] = cursor;
        if (filters is not null) req["filters"] = filters.DeepClone();

        var res = await InvokeRawAsync(rec, "search", [req], ct, review: review,
            resume: resume, manualVerification: manualVerification);
        return ParseWorkPage(sourceKey, rec.Manifest.Type, res as JsonObject);
    }

    public async Task<JsonObject> FetchMetadataAsync(string sourceKey, string workId, CancellationToken ct, ReviewSitePage review, SiteVerification? resume = null)
    {
        var source = RequireSource(sourceKey);
        if (!source.Manifest.Capabilities.MetadataOnly && !source.Manifest.Capabilities.MetadataDetail)
            throw new SourceError("UNSUPPORTED", "站点不支持此功能");
        var result = await InvokeRawAsync(source, "metadataDetail", [workId], ct, review: review,
            resume: resume, manualVerification: true) as JsonObject;
        if (result?["id"]?.ToString() != workId || string.IsNullOrWhiteSpace(result["title"]?.ToString()))
            throw new SourceError("PARSE", "作品资料无效");
        return result;
    }

    public async Task<IReadOnlyList<SiteInteraction>> SiteInteractionsAsync(string sourceKey, string workId, JsonObject action, CancellationToken ct)
    {
        var source = RequireSource(sourceKey);
        if (!source.Manifest.Capabilities.Interaction) throw new SourceError("UNSUPPORTED", "本站未提供原站互动");
        var rows = await InvokeRawAsync(source, "interaction", [workId, action], ct) as JsonArray;
        static SourceError Invalid() => new("PARSE", "原站互动数据无效");
        if (rows is null || rows.Count is < 1 or > 3) throw Invalid();
        var results = new List<SiteInteraction>();
        foreach (var node in rows)
        {
            if (node is not JsonObject row || row["type"] is not JsonValue key || !key.TryGetValue<string>(out var type)
                || results.Any(previous => previous.Type == type) || !row.ContainsKey("value")) throw Invalid();
            bool canUnset = true;
            if (row.ContainsKey("canUnset") && (row["canUnset"] is not JsonValue flag || !flag.TryGetValue(out canUnset))) throw Invalid();
            if (type is "like" or "favorite" && row["value"] is JsonValue toggle && toggle.TryGetValue<bool>(out var enabled))
                results.Add(new(type, enabled, null, canUnset));
            else if (type == "rating" && row["value"] is null) results.Add(new(type, null, null, canUnset));
            else if (type == "rating" && row["value"] is JsonValue number && number.TryGetValue<double>(out var rating)
                && rating is >= 0.5 and <= 5 && rating * 2 == Math.Truncate(rating * 2))
                results.Add(new(type, null, rating, canUnset));
            else throw Invalid();
        }
        if (action["type"] is JsonValue changed && changed.TryGetValue<string>(out var target))
        {
            var accepted = results.FirstOrDefault(row => row.Type == target);
            if (accepted is null || !(target == "rating" ? accepted.Rating == action["value"]!.GetValue<double>()
                : accepted.Enabled == action["value"]!.GetValue<bool>())) throw Invalid();
        }
        return results;
    }

    public async Task<WorkDetail> FetchDetailAsync(string sourceKey, string workId, WorkItem? preview = null, CancellationToken ct = default,
        ReviewSitePage? review = null, SiteVerification? resume = null, bool manualVerification = false)
    {
        var rec = RequireSource(sourceKey);
        object? previewArg = preview is not null && preview.Source == sourceKey && preview.Id == workId
            ? preview.RawJson
            : null;

        var activeManifest = rec.Manifest;
        var res = await InvokeRawAsync(rec, "detail", [workId, previewArg], ct, loaded: manifest => activeManifest = manifest,
            review: review, resume: resume, manualVerification: manualVerification) as JsonObject
                  ?? throw new SourceError("PARSE", "详情数据无效");
        return ParseDetail(sourceKey, workId, activeManifest, activeManifest.Capabilities, res);
    }

    public async Task<WorkDetail> FetchSubscriptionPostAsync(string source, string target, string id, CancellationToken ct, ReviewSitePage review)
    {
        var rec = RequireSource(source);
        string? cursor = null;
        var seen = new HashSet<string>();
        do
        {
            var batch = await InvokeRawAsync(rec, "subscription.posts", [target, new JsonObject { ["cursor"] = cursor }], ct, review: review) as JsonObject;
            if (batch?["items"] is not JsonArray items) throw new SourceError("PARSE", "帖子数据无效");
            var post = items.OfType<JsonObject>().FirstOrDefault(item => item["id"]?.ToString() == id);
            if (post is not null)
                return ReadPost(rec.Manifest, post);
            if (batch["hasNext"]?.GetValue<bool>() != true) break;
            cursor = batch["cursor"]?.ToString();
            if (string.IsNullOrEmpty(cursor) || !seen.Add(cursor)) throw new SourceError("PARSE", "帖子分页无效");
        } while (true);
        throw new SourceError("NOT_FOUND", "帖子不存在");
    }

    public static WorkDetail ReadPost(SourceManifest manifest, JsonObject entry)
    {
        var post = (JsonObject)entry.DeepClone();
        var id = post["id"]?.ToString() ?? throw new SourceError("PARSE", "帖子数据无效");
        var blocks = new JsonArray();
        if (post["text"]?.ToString() is { Length: > 0 } text)
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        if (post["media"] is JsonArray media)
            foreach (var item in media.OfType<JsonObject>()) blocks.Add(item.DeepClone());
        post["blocks"] = blocks;
        post["mediaKind"] = "article";
        if (string.IsNullOrWhiteSpace(post["title"]?.ToString())) post["title"] = post["text"]?.ToString().Split('\n')[0] ?? id;
        return ParseDetail(manifest.Key, id, manifest, manifest.Capabilities, post);
    }

    public async Task<AlbumPage> FetchAlbumAsync(string sourceKey, JsonObject scope, string? cursor, int page = 1,
        CancellationToken ct = default, ReviewSitePage? review = null)
    {
        var source = RequireSource(sourceKey);
        if (!source.Manifest.Capabilities.Album)
            throw new SourceError("UNSUPPORTED", "此站点不支持相册");
        var request = new JsonObject { ["page"] = Math.Max(1, page), ["cursor"] = cursor };
        var result = await InvokeRawAsync(source, "subscription.media", [scope, request], ct, review: review) as JsonObject
                     ?? throw new SourceError("PARSE", "相册数据无效");
        if (result["items"] is not JsonArray items)
            throw new SourceError("PARSE", "相册数据无效");
        var rows = items.OfType<JsonObject>().Select(item => (JsonObject)item.DeepClone()).ToList();
        string? next = null;
        if (result["hasNext"]?.GetValue<bool>() == true)
        {
            next = result["cursor"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(next) || next == cursor) throw new SourceError("PARSE", "帖子分页无效");
        }
        return new AlbumPage(rows, Math.Max(1, page), next);
    }

    public async Task<byte[]> FetchAlbumPreviewAsync(string sourceKey, JsonObject preview, Park.Engine.Images.ImagePipeline images,
        CancellationToken ct, bool refresh = false)
    {
        var source = RequireSource(sourceKey);
        if (!source.Enabled || !source.Manifest.Capabilities.Album) throw new SourceError("UNSUPPORTED", "此站点不支持相册");
        if (preview["size"] is not JsonValue length || !length.TryGetValue<int>(out var size) || size is < 1 or > 2 * 1024 * 1024 ||
            preview["cacheKey"]?.GetValue<string>() is not { Length: > 0 and <= 512 } name)
            throw new SourceError("PARSE", "相册数据无效");
        var script = source.ScriptSha256;
        var context = SubscriptionContext(sourceKey);
        var identity = JsonSerializer.Serialize(new object[] { "album-preview", context, name, size });
        var bytes = await images.FetchCachedAsync(sourceKey, identity, async () =>
        {
            var result = new byte[size];
            for (var offset = 0; offset < size;)
            {
                ct.ThrowIfCancellationRequested();
                var part = await InvokeRawAsync(source, "subscription.mediaChunk", [preview.DeepClone(), offset], ct, expectedScript: script);
                var count = Math.Min(size - offset, 131072);
                if (part?["base64"]?.GetValue<string>() is not string encoded || encoded.Length != (count + 2) / 3 * 4 ||
                    !Convert.TryFromBase64String(encoded, result.AsSpan(offset, count), out var written) || written != count)
                    throw new SourceError("PARSE", "相册数据无效");
                offset += written;
            }
            if (!Park.Engine.Images.ImagePipeline.IsSupportedImageMagic(result) || SubscriptionContext(sourceKey) != context)
                throw new SourceError("PARSE", "相册数据无效");
            return result;
        }, ct, refresh);
        ct.ThrowIfCancellationRequested();
        if (SubscriptionContext(sourceKey) != context) throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        return bytes;
    }

    private static WorkDetail ParseDetail(string sourceKey, string workId, SourceManifest manifest, SourceCapabilities capabilities, JsonObject res)
    {
        res["id"] ??= workId;
        var item = WorkItem.FromJson(sourceKey, res, manifest.Type);
        var url = res["url"]?.GetValue<string>() ?? manifest.Homepage;
        var desc = res["description"]?.GetValue<string>() ?? string.Empty;
        var singleChId = res["singleChapterId"]?.GetValue<string>() ?? "_";

        var tagGroups = new List<TagGroup>();
        if ((res["tags"] ?? res["tagGroups"]) is JsonArray tgArr)
        {
            var flat = tgArr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "")
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => new TagEntry(s, s)).ToList();
            if (flat.Count > 0) tagGroups.Add(new TagGroup("", "标签", flat));
            foreach (var g in tgArr.OfType<JsonObject>())
            {
                var entries = new List<TagEntry>();
                if (g["tags"] is JsonArray inner)
                {
                    foreach (var t in inner.OfType<JsonObject>())
                    {
                        var tName = t["name"]?.GetValue<string>() ?? string.Empty;
                        var tKw = t["keyword"]?.GetValue<string>() ?? tName;
                        int? tCnt = t["count"] is JsonValue cv && cv.TryGetValue<int>(out var ci) ? ci : null;
                        var term=t["searchTerm"] is JsonValue tv && tv.TryGetValue<string>(out var rawTerm) && rawTerm.Length>0 ? rawTerm : null;
                        if (!string.IsNullOrEmpty(tName)) entries.Add(new TagEntry(tName, tKw, tCnt, t["filters"]?.DeepClone() as JsonObject,term));
                    }
                }
                if (entries.Count > 0)
                {
                    tagGroups.Add(new TagGroup(
                        g["namespace"]?.GetValue<string>() ?? "",
                        g["label"]?.GetValue<string>() ?? "标签",
                        entries));
                }
            }
        }

        var chapters = ChapterInfo.ReadDirectory(res);

        var thumbs = ParseThumbnails(res["thumbnails"] as JsonArray);

        var related = new List<WorkItem>();
        if (res["related"] is JsonArray relArr)
        {
            foreach (var r in relArr.OfType<JsonObject>())
                related.Add(WorkItem.FromJson(sourceKey, r, manifest.Type));
        }

        var variants = new List<WorkItem>();
        if (res["variants"] is JsonArray varArr)
        {
            foreach (var v in varArr.OfType<JsonObject>())
                variants.Add(WorkItem.FromJson(sourceKey, v, manifest.Type));
        }

        var blocks = new List<ArticleBlock>();
        if (res["blocks"] is JsonArray blkArr)
        {
            foreach (var b in blkArr.OfType<JsonObject>())
            {
                var bType = b["type"]?.GetValue<string>() ?? "text";
                blocks.Add(new ArticleBlock(
                    bType,
                    b["text"]?.GetValue<string>(),
                    b["url"]?.GetValue<string>(),
                    b["id"]?.ToString(),
                    b["preview"]?.GetValue<string>()));
            }
        }

        var closed = res["commentsAvailable"] is JsonValue flag && flag.TryGetValue<bool>(out var allowed) && !allowed;
        return new WorkDetail(item, url, desc, tagGroups, chapters, singleChId, thumbs, related, variants, blocks,
            capabilities.Comments && !closed, capabilities.Related, capabilities.Thumbnails,
            res["thumbnailsTotal"] is JsonValue total && total.TryGetValue<int>(out var count) && count >= 0 ? count : null,
            manifest.OffersSubscription("filter"),manifest.OffersSubscription("work"));
    }

    private static IReadOnlyList<PageThumbnail> ParseThumbnails(JsonArray? previews)
    {
        var pages = new List<PageThumbnail>();
        if (previews is null) return pages;
        foreach (var node in previews)
        {
            var row = node as JsonObject;
            var address = row?["url"]?.ToString() ?? (node as JsonValue)?.ToString();
            if (string.IsNullOrWhiteSpace(address)) continue;
            int? Number(string key) => row?[key] is JsonValue value && value.TryGetValue<int>(out var n) && n >= 0 ? n : null;
            pages.Add(new PageThumbnail(Number("index"), address, Number("offsetX") ?? 0, Number("offsetY") ?? 0,
                Number("width") ?? 0, Number("height") ?? 0));
        }
        return pages;
    }

    public async Task<(IReadOnlyList<PageThumbnail> Items, bool HasNext)> ReadThumbnailPageAsync(
        WorkDetail detail, int page, CancellationToken token, ReviewSitePage review)
    {
        var source = RequireSource(detail.Item.Source);
        var result = await InvokeRawAsync(source, "thumbnails", [detail.Item.Id, page], token, review: review) as JsonObject;
        if (result?["thumbnails"] is not JsonArray items) throw new SourceError("PARSE", "站点返回的数据无效");
        return (ParseThumbnails(items), (bool?)result["hasNext"] == true);
    }

    public async Task<DetailSectionPage> ReadDetailSectionAsync(WorkDetail work, bool comments, int page, JsonNode? cursor,
        CancellationToken ct, ReviewSitePage review, string sort = "default", string? parentId = null)
    {
        var source = RequireSource(work.Item.Source);
        if (!(comments ? work.HasComments : work.HasRelated)) throw new SourceError("UNSUPPORTED", "站点不支持此功能");
        var request = new JsonObject { ["page"] = page };
        if (cursor is not null) request["cursor"] = cursor.DeepClone();
        if (comments)
        {
            request["sort"] = sort;
            if (parentId is not null) request["parentId"] = parentId;
            if (!string.IsNullOrEmpty(work.Url)) request["context"] = new JsonObject { ["url"] = work.Url };
        }
        var result = await InvokeRawAsync(source, comments ? "comments" : "related", [work.Item.Id, request], ct, review: review) as JsonObject;
        if (result?["items"] is not JsonArray items) throw new SourceError("PARSE", "详情数据无效");
        var rows = items.Select(item => item is JsonObject row && !string.IsNullOrWhiteSpace(row["id"]?.ToString())
            ? row : throw new SourceError("PARSE", "详情数据无效")).ToList();
        var next = result["cursor"];
        return new DetailSectionPage(rows, (int?)result["page"] ?? page,
            (bool?)result["hasNext"] == true && (next is null || !JsonNode.DeepEquals(next, cursor)),
            (bool?)result["reset"] == true, next, result["sorts"] as JsonArray);
    }

    public async Task<IReadOnlyList<ChapterPage>> FetchChapterPagesAsync(string sourceKey, string workId, string chapterId, CancellationToken ct = default)
    {
        var rec = RequireSource(sourceKey);
        // 只保存章节身份，实际请求页面时再让同版脚本解析，避免提前访问整章。
        var origin = new ChapterImageOrigin(sourceKey, rec.ScriptSha256, workId, chapterId);
        var res = await InvokeRawAsync(rec, "chapter", [workId, chapterId], ct, expectedScript: origin.Script) as JsonObject
                  ?? throw new SourceError("PARSE", "章节数据无效");

        var pages = new List<ChapterPage>();
        if (res["pages"] is JsonArray arr)
        {
            var index = 0;
            foreach (var p in arr.OfType<JsonObject>())
            {
                Dictionary<string, string>? headers = null;
                if (p["headers"] is JsonObject hObj)
                {
                    headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in hObj) if (kv.Value is not null) headers[kv.Key] = kv.Value.ToString();
                }

                var fallbacks = new List<string>();
                if (p["fallbacks"] is JsonArray fbArr)
                {
                    foreach (var f in fbArr)
                        if (f is JsonValue fv && fv.TryGetValue<string>(out var fs) && !string.IsNullOrEmpty(fs))
                            fallbacks.Add(fs);
                }

                PageTransform? transform = null;
                if (p["transform"] is JsonObject trObj)
                {
                    var tType = trObj["type"]?.GetValue<string>() ?? string.Empty;
                    var segs = trObj["segments"] is JsonValue sv && sv.TryGetValue<int>(out var si) ? si : 1;
                    if (!string.IsNullOrEmpty(tType) && segs > 1)
                        transform = new PageTransform(tType, segs);
                }

                pages.Add(new ChapterPage(
                    index++,
                    p["url"]?.GetValue<string>(),
                    p["token"]?.ToString(),
                    headers,
                    fallbacks,
                    p["width"] is JsonValue wv && wv.TryGetValue<int>(out var wi) ? wi : null,
                    p["height"] is JsonValue hv && hv.TryGetValue<int>(out var hi) ? hi : null,
                    transform) { Origin = p["token"] is null ? null : origin });
            }
        }
        return pages;
    }

    // 输入页码从零开始。重取失效的地址时保留原始 token，让插件按 retry 选择新地址。
    public async Task<ChapterPage> ResolveComicPageAsync(string sourceKey, string workId, string chapterId, ChapterPage page, int retry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (page.Origin is not { } origin || string.IsNullOrWhiteSpace(page.Token))
            throw new SourceError("PARSE", "章节数据无效");
        if (origin.Source != sourceKey || origin.WorkId != workId || origin.ChapterId != chapterId)
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        var record = RequireSource(origin.Source);
        var request = new
        {
            id = origin.WorkId,
            chapterId = origin.ChapterId == "_" ? null : origin.ChapterId,
            index = page.Index,
            token = page.Token,
            retry,
        };
        var result = await InvokeRawAsync(record, "resolveImage", [request], ct, expectedScript: origin.Script) as JsonObject;
        ct.ThrowIfCancellationRequested();
        if (!record.Enabled || record.ScriptSha256 != origin.Script || GetSource(origin.Source) != record)
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        if (result?["url"] is not JsonValue value || !value.TryGetValue<string>(out var url) || string.IsNullOrWhiteSpace(url))
            throw new SourceError("PARSE", "无效的图片地址");
        // 插件首次可能给出高端口节点，交给图片管线请求换源，不能直接连接。换源后只接受 HTTPS 443。
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            (!uri.IsDefaultPort && (uri.Port < 1024 || retry != 0)) ||
            uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns ||
            PublicAddressValidator.HostInDomains(uri.IdnHost, ["localhost", "local"]))
            throw new SourceError("CONFIG", "无效的图片地址");

        // 解析结果覆盖本页同名头，图片管线继续校验来源、过滤凭据并合并站点默认头。
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (page.Headers != null)
            foreach (var header in page.Headers) headers[header.Key] = header.Value;
        if (result["headers"] is JsonObject supplied)
            foreach (var (name, header) in supplied)
                if (header is JsonValue item && item.TryGetValue<string>(out var text)) headers[name] = text;
        return page with { Url = url, Headers = headers };
    }

    public async Task<TextChapterData> FetchNovelChapterAsync(string sourceKey, string workId, string chapterId, CancellationToken ct = default)
    {
        var rec = RequireSource(sourceKey);
        var res = await InvokeRawAsync(rec, "textChapter", [workId, chapterId], ct) as JsonObject
                  ?? throw new SourceError("PARSE", "小说正文无效");

        var title = res["title"]?.GetValue<string>() ?? string.Empty;
        if (res["paragraphs"] is not JsonArray lines)
            throw new SourceError("PARSE", "小说正文格式无效");

        var paragraphs = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            if (line is not JsonValue value || !value.TryGetValue<string>(out var raw))
                throw new SourceError("PARSE", "小说正文格式无效");
            var paragraph = raw.Trim();
            if (paragraph.Length > 0) paragraphs.Add(paragraph);
        }
        if (paragraphs.Count == 0) throw new SourceError("PARSE", "小说正文为空或受限");
        return new TextChapterData(title, paragraphs);
    }

    private async Task<(string Manifest, string Entries)> VideoEntriesAsync(string source, string work, string episode, CancellationToken ct)
    {
        SourceManifest? manifest = null;
        var result = await InvokeRawAsync(RequireSource(source), "videos", [work, episode], ct, loaded => manifest = loaded);
        if (result is not JsonArray lines || manifest is null)
            throw new SourceError("PARSE", "未返回可用视频线路");
        return (manifest.RawManifest.ToJsonString(), lines.ToJsonString());
    }

    public async Task<Park.Native.VideoPlayback> OpenVideoAsync(string source, string work, string episode, CancellationToken ct)
    {
        var result = await VideoEntriesAsync(source, work, episode, ct).ConfigureAwait(false);
        if(GetSource(source)?.Manifest is { Category:"live", Capabilities.Videos:true })return await Park.Native.VideoPlayback.OpenLiveAsync(source,work,result.Manifest,result.Entries,AppPaths.CacheDir,AppSettings.Instance.Proxy,ct).ConfigureAwait(false);
        return await Park.Native.VideoPlayback.OpenAsync(source, result.Manifest, result.Entries,
            AppPaths.CacheDir, AppSettings.Instance.Proxy, ct).ConfigureAwait(false);
    }

    public async Task<Park.Native.Bindings.HostLiveRecording> RenewLiveCaptureAsync(WorkItem work,string directory,CancellationToken ct)
    {
        // A second explicit Start requires a new plugin grant. Never retry an expired signed URL in the background.
        var r=await VideoEntriesAsync(work.Source,work.Id,"_",ct).ConfigureAwait(false);
        return await Task.Run(()=>{
            using var request=new Park.Native.Bindings.Request();using var hook=ct.Register(request.Cancel);ct.ThrowIfCancellationRequested();
            using var grant=Park.Native.Bindings.ParkFfiMethods.HostLiveLines(new(work.Source,work.Id,"_"),r.Manifest,r.Entries,AppPaths.CacheDir,AppSettings.Instance.Proxy,Park.Native.WindowsTrust.Roots(),request);
            using var store=Park.Native.Bindings.ProgressStore.OpenWindowsDatabase(AppPaths.DatabaseFile);
            return grant.CreateHostRecording(store,grant.PreferredIndex(),work.Title,directory,request);
        },ct).ConfigureAwait(false);
    }

    public async Task<Park.Native.Bindings.VideoLines> DownloadLinesAsync(WorkItem work, ChapterInfo episode, CancellationToken ct)
    {
        var result = await VideoEntriesAsync(work.Source, work.Id, episode.Id, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var request = new Park.Native.Bindings.Request();
            using var registration = ct.Register(request.Cancel);
            ct.ThrowIfCancellationRequested();
            return Park.Native.Bindings.ParkFfiMethods.HostEpisodeLines(new(work.Source, work.Id, episode.Id),
                result.Manifest, result.Entries, AppPaths.CacheDir, AppSettings.Instance.Proxy, Park.Native.WindowsTrust.Roots(), request);
        }, ct).ConfigureAwait(false);
    }

    public async Task<Park.Native.Bindings.ReverseCandidates> ReverseImageAsync(string key, byte[] png, CancellationToken ct)
    {
        var rec = RequireSource(key);
        if (!rec.Enabled || !rec.Manifest.Capabilities.ReverseSearch)
            throw new SourceError("UNSUPPORTED", "本站不支持反搜");
        if (png.Length > 1_800_000 || !png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new SourceError("CONFIG", "图片无法处理");
        var result = await InvokeRawAsync(rec, "reverseSearch", [new { mimeType = "image/png", base64 = Convert.ToBase64String(png) }], ct);
        ct.ThrowIfCancellationRequested();
        if (result is JsonObject obj && obj.ContainsKey("browser"))
            throw new SourceError("BROWSER_REQUIRED", "此反搜服务需要在应用内打开浏览器");
        return Park.Native.Bindings.ReverseCandidates.Parse(result?.ToJsonString() ?? "null");
    }

    public async Task<JsonArray> AllReverseMatchesAsync(string key, Park.Native.Bindings.ReverseCandidates candidates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (candidates.ContinuationJson() is not string continuation)
            return JsonNode.Parse(candidates.CachedRows())!.AsArray();
        var rec = RequireSource(key);
        if (!rec.Enabled) throw new SourceError("UNSUPPORTED", "本站不支持反搜");
        var result = await InvokeRawAsync(rec, "reverseSearchMore", [JsonNode.Parse(continuation)], ct);
        ct.ThrowIfCancellationRequested();
        using var all = Park.Native.Bindings.ReverseCandidates.Parse(result?.ToJsonString() ?? "null");
        return JsonNode.Parse(all.CachedRows())!.AsArray();
    }

    public Task HandleRuntimePersistAsync(string sourceKey, JsonObject storeData, bool flush)
    {
        var store = (JsonObject)storeData.DeepClone();
        _sourceStore[sourceKey] = store;
        return SaveSourceFieldsAsync(sourceKey, null, store);
    }

    public async Task<SourceManifest> ReadPluginManifestAsync(InstalledSourceRecord source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Downloaded plugins use the declaration saved during installation,
        // including image/account settings. A later probe cannot grant access.
        if (!source.IsBuiltIn) return source.Manifest;
        var hash = source.ScriptSha256;
        if (_probeManifests.TryGetValue(source.Key, out var cached) && cached.Hash == hash) return cached.Manifest;

        // 冷启从历史或收藏同时请求多张封面时，只为当前站点创建一次预览。
        // 等待者可单独取消。首个请求取消后由下一个仍有效的请求接续。
        await source.ManifestProbe.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (hash != source.ScriptSha256 || GetSource(source.Key) != source)
                throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
            if (_probeManifests.TryGetValue(source.Key, out cached) && cached.Hash == hash) return cached.Manifest;
            var bytes = await File.ReadAllBytesAsync(source.ScriptPath, ct).ConfigureAwait(false);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
                throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
            var script = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            var probe = await _js.ProbeScriptAsync(script, HostWindowHandle, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (probe.Key != source.Key || hash != source.ScriptSha256 || GetSource(source.Key) != source)
                throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
            _probeManifests[source.Key] = (hash, probe.Manifest);
            return probe.Manifest;
        }
        finally { source.ManifestProbe.Release(); }
    }

    // 插件初始化可能改变图片设置。优先使用当前运行时的结果，不用它覆盖设置页的独立探测清单。
    public async Task<SourceManifest> ReadImageManifestAsync(SourceManifest source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var record = RequireSource(source.Key);
        var script = record.ScriptSha256;
        SourceManifest? Loaded() => record.RuntimeImages is { } images && images.Script == script ? images.Manifest : null;
        if (Loaded() is { } live) return live;
        var preview = await ReadPluginManifestAsync(record, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (GetSource(source.Key) != record || record.ScriptSha256 != script)
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        return Loaded() ?? preview;
    }

    public JsonObject PluginSettings(string key) =>
        _sourceSettings.TryGetValue(key, out var settings) ? (JsonObject)settings.DeepClone() : new JsonObject();

    public async Task<JsonObject> AccountStatusAsync(InstalledSourceRecord source, string hash, CancellationToken ct)
    {
        if (!ReferenceEquals(GetSource(source.Key),source) || !source.Enabled)
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        var result = await InvokeRawAsync(source, "account.status", [], ct, expectedScript: hash);
        if (result is not JsonObject status || status["loggedIn"] is not JsonValue flag || !flag.TryGetValue<bool>(out _))
            throw new SourceError("PARSE", "账号状态无效");
        return status;
    }

    public async Task<JsonObject> ChangeAccountAsync(InstalledSourceRecord source, string hash, JsonObject? fields, CancellationToken ct)
    {
        var manifest = await ReadPluginManifestAsync(source, ct);
        if (!ReferenceEquals(GetSource(source.Key),source) || !source.Enabled || source.ScriptSha256 != hash)
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        if (manifest.RawManifest["account"] is not JsonObject account)
            throw new SourceError("UNSUPPORTED", "本站不支持此操作");
        if (fields is not null)
        {
            var allowed = (account["fields"] as JsonArray)?.OfType<JsonObject>().Select(f => f["key"]?.ToString()).ToHashSet();
            if (allowed is null || fields.Count == 0 || fields.Any(f => !allowed.Contains(f.Key)))
                throw new SourceError("CONFIG", "账号状态无效");
        }
        await InvokeRawAsync(source, fields is null ? "account.logout" : "account.login",
            fields is null ? [] : [fields], ct, expectedScript: hash);
        await WaitForWritesAsync();
        return await AccountStatusAsync(source, hash, ct);
    }

    public async Task SavePluginSettingsAsync(InstalledSourceRecord source, string hash, JsonObject changes)
    {
        if (hash != source.ScriptSha256 || !_probeManifests.TryGetValue(source.Key, out var probe) ||
            probe.Hash != hash || changes.Any(p => p.Key.StartsWith("__", StringComparison.Ordinal) ||
                p.Key == "managedAccount" && probe.Manifest.RawManifest["account"]?["managedAccount"]?.GetValue<bool>() == true ||
                !probe.Manifest.Settings.Any(option => option.Key == p.Key)))
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        var settings = PluginSettings(source.Key);
        foreach (var (key, value) in changes) settings[key] = value?.DeepClone();
        SiteRequests.Headers(settings);
        if (changes["siteCookieImport"] is JsonValue raw && raw.GetValue<string>() is { Length: > 0 } cookie)
        {
            var origins = new[] { probe.Manifest.Homepage, probe.Manifest.RawManifest["media"]?["origin"]?.GetValue<string>() };
            var homepage = origins.Select(raw => Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? uri : null)
                .FirstOrDefault(uri => uri?.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                    PublicAddressValidator.HostInDomains(uri.Host, probe.Manifest.Domains))
                ?? throw new SourceError("CONFIG", "站点设置无效");
            var values = SiteRequests.Cookies(cookie);
            await _cookies.ImportCookiesAsync(source.Key, homepage, values);
        }
        var saved = (JsonObject)changes.DeepClone();
        saved.Remove("siteCookieImport");
        if (saved.Count > 0) await SaveSourceFieldsAsync(source.Key, saved, null, updateCache: true);
    }

    private void UpdateSettingsCache(string key, JsonObject changes)
    {
        _sourceSettings.AddOrUpdate(key, _ => (JsonObject)changes.DeepClone(), (_, old) =>
        {
            var next = (JsonObject)old.DeepClone();
            foreach (var (name, value) in changes) next[name] = value?.DeepClone();
            return next;
        });
    }

    private readonly SerialExecutor stateWrites = new();
    public Task WaitForWritesAsync() => stateWrites.Settled;

    public string BackupRegistry()
    {
        var registry=new JsonObject();
        var order=0;
        foreach(var source in AllSources)
            registry[source.Key]=new JsonObject {
                ["key"]=source.Key,["enabled"]=source.Enabled,["order"]=order++,["origin"]=source.IsBuiltIn?"official":"file",
                ["domains"]=JsonSerializer.SerializeToNode(source.Manifest.Domains)
            };
        return registry.ToJsonString();
    }

    public async Task ReloadStateAsync()
    {
        foreach(var key in _records.Keys) await _js.DisposeRuntimeAsync(key);
        _sourceSettings.Clear();
        _sourceStore.Clear();
        await LoadPersistedSourceStatesAsync(CancellationToken.None);
        foreach(var record in _records.Values) record.Enabled=GetSavedEnabledState(record.Key);
        SourcesChanged?.Invoke();
    }

    private InstalledSourceRecord RequireSource(string key) =>
        _records.TryGetValue(key, out var rec) ? rec : throw new SourceError("CONFIG", "站点未安装");

    public async Task<string> NormalizeSubscriptionAsync(string key, string dimension, string input, CancellationToken ct)
    {
        var result = await ResolveSubscriptionTargetAsync(key, dimension, input, ct);
        return result.Id;
    }

    public async Task<(string Id, string Label)> ResolveSubscriptionTargetAsync(string key, string dimension, string input, CancellationToken ct)
    {
        var source = RequireSource(key);
        if (!source.Enabled) throw new SourceError("CONFIG", "站点未启用");
        var normalized = await InvokeRawAsync(source, "updateSubscriptions.normalize", [dimension, input], ct) as JsonObject;
        var id = normalized?["id"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(id)) throw new SourceError("PARSE", "订阅目标无效");
        var label = normalized?["label"]?.GetValue<string>()?.Trim();
        return (id, string.IsNullOrEmpty(label) ? id : label);
    }

    public string SubscriptionContext(string key)
    {
        var source = RequireSource(key);
        if (!source.Enabled) return "";
        var cookieNames = source.Manifest.RawManifest["account"]?["requiredCookies"] as JsonArray;
        var required = cookieNames?.Select(name => name?.ToString()).ToHashSet(StringComparer.Ordinal);
        var cookies = _cookies.GetCookies(key, new Uri(source.Manifest.Homepage))
            .Where(kv => required?.Contains(kv.Key) == true).OrderBy(kv => kv.Key, StringComparer.Ordinal);
        _sourceSettings.TryGetValue(key, out var settings);
        _sourceStore.TryGetValue(key, out var data);
        var account = (data ?? new JsonObject()).Where(kv => new[] {"account", "user", "credential", "session"}
            .Any(prefix => kv.Key.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new {key=kv.Key, identity=AccountIdentity(kv.Value)});
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new {source.ScriptSha256, settings = settings ?? new JsonObject(), cookies, account, AppSettings.Instance.Proxy});
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static JsonNode? AccountIdentity(JsonNode? value)
    {
        if (value is JsonArray items) return new JsonArray(items.Select(AccountIdentity).ToArray());
        if (value is not JsonObject fields) return value?.DeepClone();
        var identity = new JsonObject();
        foreach (var (key, item) in fields.OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            if (key.Replace("_","").ToLowerInvariant() is "token" or "accesstoken" or "refreshtoken" or
                "expires" or "expiresat" or "expiry" or "retryat" or "failures" or "ratelimited" or "name" or "updatedat")
                continue;
            identity[key] = AccountIdentity(item);
        }
        return identity;
    }

    public async Task<string> SubscriptionPageAsync(string key, string dimension, string target, string? cursor, CancellationToken ct)
    {
        try
        {
            var result = await InvokeRawAsync(RequireSource(key), "updateSubscriptions.check",
                [new { dimension, target }, new { cursor }], ct);
            return JsonSerializer.Serialize(new {ok = true, value = result});
        }
        catch (SourceError error) { return JsonSerializer.Serialize(new {ok = false, error = new { code = error.Code }}); }
    }

    private async Task<JsonNode?> InvokeRawAsync(InstalledSourceRecord rec, string method, object?[] args, CancellationToken ct, Action<SourceManifest>? loaded = null, ReviewSitePage? review = null, string? expectedScript = null,
        SiteVerification? resume = null, bool manualVerification = false)
    {
        if (HostWindowHandle == 0)
            throw new SourceError("CONFIG", "浏览器宿主窗口尚未就绪");

        if (resume != null)
        {
            if (!resume.CanOpen(rec.Key, rec.ScriptSha256, rec.Enabled, AppSettings.Instance.AdultConfirmed))
                throw new SourceError("CANCELLED", "已取消");
            expectedScript = resume.ScriptIdentity;
        }
        var script = rec.ScriptSha256;
        var bytes = await File.ReadAllBytesAsync(rec.ScriptPath, ct);
        if (rec.ScriptSha256 != script || Convert.ToHexStringLower(SHA256.HashData(bytes)) != script ||
            expectedScript is not null && (!rec.Enabled || script != expectedScript))
            throw new SourceError("CONFIG", "站点脚本已更改，请重新打开资源");
        var code = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var pluginOptions = PluginSettings(rec.Key);
        pluginOptions.Remove("siteRequestHeaders");
        pluginOptions.Remove("siteUserAgent");
        var state = new JsonObject
        {
            ["settings"] = pluginOptions,
            ["data"] = _sourceStore.TryGetValue(rec.Key, out var st) ? st.DeepClone() : new JsonObject(),
        };

        void OnLoaded(SourceManifest manifest)
        {
            if (manifest.Key == rec.Key && rec.ScriptSha256 == script && GetSource(rec.Key) == rec)
                rec.RuntimeImages = new InstalledSourceRecord.ImageSource(script, manifest);
            loaded?.Invoke(manifest);
        }

        try
        {
            // Bundled index manifests are synthesized for fast startup; their
            // trusted script digest is checked above. Installed plugins must
            // also match the complete declaration confirmed during installation.
            return await _js.InvokeAsync(rec.Key, code, rec.IsBuiltIn ? null : rec.Manifest, state, method, args, HostWindowHandle, ct, OnLoaded, review, expectedScript is not null,
                resume, manualVerification);
        }
        catch (Exception ex)
        {
            AppLog.Instance.Error(ex, site: rec.Key, action: method);
            throw;
        }
    }

    private static WorkPage ParseWorkPage(string sourceKey, string fallbackType, JsonObject? obj)
    {
        if (obj is null) return new WorkPage([], [], 1, null, null, false, null);

        var items = new List<WorkItem>();
        if (obj["items"] is JsonArray arr)
        {
            foreach (var el in arr.OfType<JsonObject>())
                items.Add(WorkItem.FromJson(sourceKey, el, fallbackType));
        }

        var sections = new List<WorkSection>();
        if (obj["sections"] is JsonArray secArr)
        {
            foreach (var sec in secArr.OfType<JsonObject>())
            {
                var secItems = new List<WorkItem>();
                if (sec["items"] is JsonArray sItems)
                {
                    foreach (var si in sItems.OfType<JsonObject>())
                        secItems.Add(WorkItem.FromJson(sourceKey, si, fallbackType));
                }
                sections.Add(new WorkSection(sec["title"]?.GetValue<string>() ?? string.Empty, secItems));
            }
        }

        var page = obj["page"] is JsonValue pv && pv.TryGetValue<int>(out var pi) ? pi : 1;
        int? totalPages = obj["totalPages"] is JsonValue tpv && tpv.TryGetValue<int>(out var tpi) ? tpi : null;
        int? total = obj["total"] is JsonValue tv && tv.TryGetValue<int>(out var ti) ? ti : null;
        var hasNext = obj["hasNext"]?.GetValue<bool>() ?? false;
        var cursor = obj["cursor"]?.ToString();
        return new WorkPage(items, sections, page, totalPages, total, hasNext, cursor);
    }

    private static JsonObject SynthesizeStaticManifestFromIndexAndScript(JsonElement indexEntry, string script)
    {
        string ExtractProp(string prop, string fallback = "")
        {
            var m = Regex.Match(script, $@"\b{prop}\s*:\s*['""]([^'""]+)['""]");
            return m.Success ? m.Groups[1].Value : fallback;
        }

        bool HasMethod(string method) =>
            Regex.IsMatch(script, $@"\b(?:async\s+)?{method}\s*\(") ||
            Regex.IsMatch(script, $@"\b{method}\s*:\s*(?:async\s+)?function");

        var key = indexEntry.GetProperty("key").GetString() ?? string.Empty;
        var name = indexEntry.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? key : key;
        var version = indexEntry.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "0.0.1" : "0.0.1";
        var minApp = indexEntry.TryGetProperty("minAppVersion", out var mEl) ? mEl.GetString() ?? "0.9.0" : "0.9.0";
        var desc = indexEntry.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? string.Empty : string.Empty;

        var type = indexEntry.TryGetProperty("type", out var tEl) ? tEl.GetString()! : ExtractProp("type", "comic");
        var category = indexEntry.TryGetProperty("category", out var cEl) ? cEl.GetString()! : ExtractProp("category", "doujin");
        var color = ExtractProp("color", "#C96442");
        var homepage = ExtractProp("homepage", string.Empty);
        var defaultFeed = ExtractProp("defaultFeed", string.Empty);

        var caps = new JsonObject
        {
            ["feed"] = HasMethod("feed"),
            ["search"] = HasMethod("search"),
            ["detail"] = HasMethod("detail"),
            ["chapter"] = HasMethod("chapter"),
            ["videos"] = HasMethod("videos"),
            ["webVideo"] = HasMethod("webVideo"),
            ["textChapter"] = HasMethod("textChapter"),
            ["reverseSearch"] = HasMethod("reverseSearch"),
            ["metadataSearch"] = HasMethod("metadataSearch"),
            ["metadataDetail"] = HasMethod("metadataDetail"),
            ["rankings"] = HasMethod("ranking") || script.Contains("rankings:", StringComparison.Ordinal),
            ["onlineGame"] = HasMethod("onlineGame"),
            ["gameResources"] = HasMethod("gameResources"),
            ["resolveGameResource"] = HasMethod("resolveGameResource"),
            ["comments"] = HasMethod("comments"),
            ["subscription"] = script.Contains("subscription:", StringComparison.Ordinal),
        };

        var obj = new JsonObject
        {
            ["key"] = key,
            ["name"] = name,
            ["version"] = version,
            ["minAppVersion"] = minApp,
            ["description"] = desc,
            ["type"] = type,
            ["category"] = category,
            ["color"] = color,
            ["homepage"] = homepage,
            ["defaultFeed"] = string.IsNullOrEmpty(defaultFeed) ? null : defaultFeed,
            ["metadataOnly"] = script.Contains("metadataOnly: true", StringComparison.Ordinal),
            ["rankingOnly"] = script.Contains("rankingOnly: true", StringComparison.Ordinal),
            ["capabilities"] = caps,
        };

        if (indexEntry.TryGetProperty("i18n", out var i18nEl) && i18nEl.ValueKind == JsonValueKind.Object)
        {
            obj["i18n"] = JsonNode.Parse(i18nEl.GetRawText());
        }

        return obj;
    }

    private bool GetSavedEnabledState(string key) =>
        !_sourceSettings.TryGetValue(key, out var cfg) || cfg["__enabled"]?.GetValue<bool>() != false;

    private async Task LoadPersistedSourceStatesAsync(CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(AppPaths.SourceStateDir, "*.json"))
        {
            var fname = Path.GetFileName(file);
            if (fname.StartsWith("source_install_", StringComparison.Ordinal)) continue;
            var key = Path.GetFileNameWithoutExtension(fname);
            var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            var root = JsonNode.Parse(Park.Native.Bindings.ParkFfiMethods.UnprotectSiteData(file, bytes)) as JsonObject;
            if (root?["settings"] is JsonObject st) _sourceSettings[key] = st;
            if (root?["store"] is JsonObject sr) _sourceStore[key] = sr;
        }
    }

    private Task SaveSourceFieldsAsync(string key, JsonObject? changes, JsonObject? store, bool updateCache = false)
    {
        var path = Path.Combine(AppPaths.SourceStateDir, $"{key}.json");
        return stateWrites.RunAsync(async () => {
            var saved = File.Exists(path)
                ? JsonNode.Parse(Park.Native.Bindings.ParkFfiMethods.UnprotectSiteData(path, await File.ReadAllBytesAsync(path)))!.AsObject()
                : new JsonObject();
            saved["settings"] ??= new JsonObject();
            saved["store"] ??= new JsonObject();
            if (changes != null)
                foreach (var (name, value) in changes) saved["settings"]![name] = value?.DeepClone();
            if (store != null) saved["store"] = store.DeepClone();
            var encrypted = Park.Native.Bindings.ParkFfiMethods.ProtectSiteData(path, Encoding.UTF8.GetBytes(saved.ToJsonString()));
            await AppPaths.WriteFileAtomicAsync(path, encrypted);
            if (updateCache && changes != null) UpdateSettingsCache(key, changes);
        });
    }

    private static Task RecoverPendingInstallLogsAsync(CancellationToken ct)
    {
        foreach (var logFile in Directory.EnumerateFiles(AppPaths.SourceStateDir, "source_install_*.json"))
        {
            try { File.Delete(logFile); } catch { /* ignore */ }
        }
        return Task.CompletedTask;
    }
}
