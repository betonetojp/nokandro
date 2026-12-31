using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace nokandro
{
    /// <summary>
    /// Loads, circular-crops, and caches site/app icons for NIP-46 NostrConnect clients.
    /// Supports direct image URLs, PWA apple-touch-icon, and Google Favicon service with earth-icon filtering.
    /// </summary>
    public static class ClientIconLoader
    {
        private static readonly ConcurrentDictionary<string, Bitmap> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient HttpClient;

        static ClientIconLoader()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };
            HttpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(6)
            };
            try
            {
                HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 10; Mobile) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36");
            }
            catch { }
        }

        private static readonly Dictionary<string, string> KnownClientTargets = new(StringComparer.OrdinalIgnoreCase)
        {
            { "streets", "streets.eyemono.moe" },
            { "nokakoi", "nokakoi.com" },
            { "rabbit", "rabbit.syusui.net" },
            { "lumilumi", "lumilumi.app" },
            { "nostter", "nostter.app" },
            { "nos-haiku", "nos-haiku.pages.dev" },
            { "okra", "okra.naczuki.workers.dev" },
            { "showstr", "showstr.hyuga-app.workers.dev" },
            { "ehagaki", "https://lokuyow.github.io/ehagaki/" },
            { "coracle", "coracle.social" },
            { "amethyst", "amethyst.social" },
            { "snort", "snort.social" },
            { "primal", "primal.net" },
            { "damus", "damus.io" },
            { "lume", "lume.nu" },
            { "yana", "yana.nostr.band" },
            { "satellite", "satellite.earth" },
            { "habla", "habla.news" },
            { "zapstream", "zap.stream" },
            { "nostrnests", "nostrnests.com" },
            { "wherestr", "wherestr.social" },
            { "flockstr", "flockstr.com" },
            { "highlighter", "highlighter.com" },
            { "stemstr", "stemstr.app" },
            { "nostrudel", "nostrudel.ninja" },
            { "iris", "iris.to" },
            { "yaki", "yakihonne.com" },
            { "yakihonne", "yakihonne.com" },
            { "badgestr", "badgestr.net" },
            { "chorus", "chorus.page" }
        };

        /// <summary>
        /// Generates a prioritized list of candidate image URLs to fetch for the client.
        /// Supports domain-root and subpath-hosted PWAs (e.g., GitHub Pages).
        /// </summary>
        public static List<string> ResolveIconCandidates(string? rawUri, string? clientName, string? clientImage = null, string? clientUrl = null)
        {
            var (candidates, _, fallbackCandidates) = ResolveCandidatesAndPages(rawUri, clientName, clientImage, clientUrl);
            return candidates.Concat(fallbackCandidates).ToList();
        }

        // Candidates are split in two: page-specific candidates (explicit image,
        // subpath icons) are tried first, then icons discovered from the page
        // HTML/manifest, and only then domain-root fallbacks. Trying the domain
        // root first made every subpath app on a host (e.g. /games/diauro/ on
        // nokakoi.com) inherit the host site's icon.
        private static (List<string> Candidates, List<string> PageUrls, List<string> FallbackCandidates) ResolveCandidatesAndPages(string? rawUri, string? clientName, string? clientImage = null, string? clientUrl = null)
        {
            var candidates = new List<string>();
            var fallbackCandidates = new List<string>();
            var targets = new List<string>();

            if (!string.IsNullOrEmpty(clientImage) && IsHttpUrl(clientImage))
                candidates.Add(clientImage);

            if (!string.IsNullOrEmpty(clientUrl) && IsHttpUrl(clientUrl))
                targets.Add(clientUrl);

            if (!string.IsNullOrEmpty(rawUri) && NostrConnectUri.TryParse(rawUri, out var parsed) && parsed != null)
            {
                // 1. Direct image parameter
                if (!string.IsNullOrEmpty(parsed.Image) && IsHttpUrl(parsed.Image))
                    candidates.Add(parsed.Image);

                // 2. Metadata JSON icons / images
                if (!string.IsNullOrEmpty(parsed.Metadata))
                {
                    var metaIcon = ExtractIconFromMetadata(parsed.Metadata);
                    if (!string.IsNullOrEmpty(metaIcon) && IsHttpUrl(metaIcon))
                        candidates.Add(metaIcon);

                    var metaUrl = ExtractUrlFromMetadata(parsed.Metadata);
                    if (!string.IsNullOrEmpty(metaUrl) && IsHttpUrl(metaUrl))
                        targets.Add(metaUrl);
                }

                // 3. Client URL parameter
                if (!string.IsNullOrEmpty(parsed.Url) && IsHttpUrl(parsed.Url))
                    targets.Add(parsed.Url);
            }

            // 4. Resolve domain/URL by client name
            if (!string.IsNullOrEmpty(clientName))
            {
                var cleanName = clientName.Trim();
                var lower = cleanName.ToLowerInvariant();

                // Direct or substring match in known clients
                foreach (var kvp in KnownClientTargets)
                {
                    if (lower.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        targets.Add(kvp.Value);
                        break;
                    }
                }

                // Direct HTTP(S) URL or domain format check (e.g. "foo.bar.org")
                if (IsHttpUrl(cleanName))
                {
                    targets.Add(cleanName);
                }
                else if (cleanName.Contains('.') && !cleanName.Contains(' ') && !cleanName.Contains('/') && cleanName.Length >= 4)
                {
                    targets.Add(lower);
                }
            }

            var pageUrls = new List<string>();
            var pageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Expand targets into candidate icon URLs (PWA apple-touch-icon, Google Favicon, and favicon.ico)
            foreach (var target in targets)
            {
                AddTargetCandidates(candidates, fallbackCandidates, pageUrls, pageSet, target);
            }

            // Return unique candidate URLs
            static List<string> Unique(List<string> list)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var result = new List<string>();
                foreach (var c in list)
                {
                    if (set.Add(c)) result.Add(c);
                }
                return result;
            }
            return (Unique(candidates), pageUrls, Unique(fallbackCandidates));
        }

        private static void AddTargetCandidates(List<string> candidates, List<string> fallbackCandidates, List<string> pageUrls, HashSet<string> pageSet, string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;

            target = target.Trim();

            if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                var host = uri.Host.ToLowerInvariant();
                if (host == "localhost" || host == "127.0.0.1") return;

                var scheme = uri.Scheme.ToLowerInvariant();
                var portPart = uri.IsDefaultPort ? "" : $":{uri.Port}";

                if (pageSet.Add(target))
                    pageUrls.Add(target);

                // Subpath PWA handling (e.g. GitHub Pages /repo/)
                var path = uri.AbsolutePath;
                if (!string.IsNullOrEmpty(path) && path != "/")
                {
                    var baseDir = $"{scheme}://{host}{portPart}{path}";
                    if (!baseDir.EndsWith('/'))
                    {
                        var lastSegment = System.IO.Path.GetFileName(path);
                        if (!lastSegment.Contains('.'))
                        {
                            baseDir += "/";
                        }
                        else
                        {
                            var idx = baseDir.LastIndexOf('/');
                            if (idx >= 0)
                                baseDir = baseDir.Substring(0, idx + 1);
                        }
                    }

                    candidates.Add($"{baseDir}apple-touch-icon.png");
                    candidates.Add($"{baseDir}apple-touch-icon-precomposed.png");
                    candidates.Add($"{baseDir}icons/apple-touch-icon.png");
                    candidates.Add($"{baseDir}icons/icon-512.png");
                    candidates.Add($"{baseDir}icons/icon-192.png");
                    candidates.Add($"{baseDir}favicon.ico");
                }

                // Domain-root candidates: primary when the target is the root
                // itself, otherwise fallback after page-specific discovery
                var rootCandidates = string.IsNullOrEmpty(path) || path == "/" ? candidates : fallbackCandidates;
                rootCandidates.Add($"{scheme}://{host}{portPart}/apple-touch-icon.png");
                rootCandidates.Add($"{scheme}://{host}{portPart}/apple-touch-icon-precomposed.png");
                rootCandidates.Add($"https://www.google.com/s2/favicons?domain={host}&sz=128");
                rootCandidates.Add($"{scheme}://{host}{portPart}/favicon.ico");
            }
            else
            {
                var domain = target.ToLowerInvariant().Trim('/');
                if (domain != "localhost" && domain != "127.0.0.1")
                {
                    var originRoot = $"https://{domain}/";
                    if (pageSet.Add(originRoot))
                        pageUrls.Add(originRoot);

                    candidates.Add($"https://{domain}/apple-touch-icon.png");
                    candidates.Add($"https://{domain}/apple-touch-icon-precomposed.png");
                    candidates.Add($"https://www.google.com/s2/favicons?domain={domain}&sz=128");
                    candidates.Add($"https://{domain}/favicon.ico");
                }
            }
        }

        private static bool IsHttpUrl(string url) =>
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        private static string? ExtractIconFromMetadata(string metadataJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(metadataJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("icons", out var iconsProp))
                {
                    if (iconsProp.ValueKind == JsonValueKind.Array && iconsProp.GetArrayLength() > 0)
                    {
                        var first = iconsProp[0].GetString();
                        if (!string.IsNullOrEmpty(first)) return first;
                    }
                    else if (iconsProp.ValueKind == JsonValueKind.String)
                    {
                        var s = iconsProp.GetString();
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }

                string[] candidates = ["icon", "image", "picture", "logo"];
                foreach (var candidate in candidates)
                {
                    if (root.TryGetProperty(candidate, out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        var s = prop.GetString();
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
            }
            catch { }
            return null;
        }

        private static string? ExtractUrlFromMetadata(string metadataJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(metadataJson);
                if (doc.RootElement.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                    return urlProp.GetString();
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Loads and applies the client icon asynchronously into an ImageView, falling back to initial TextView.
        /// </summary>
        public static void LoadIcon(Context context, ImageView imageView, TextView fallbackAvatar, string? rawUri, string? clientName, string? clientImage = null, string? clientUrl = null)
        {
            var (candidates, pageUrls, fallbackCandidates) = ResolveCandidatesAndPages(rawUri, clientName, clientImage, clientUrl);
            var cacheSeed = !string.IsNullOrEmpty(rawUri)
                ? rawUri
                : !string.IsNullOrEmpty(clientImage) || !string.IsNullOrEmpty(clientUrl)
                    ? $"{clientImage}|{clientUrl}|{clientName}"
                    : clientName ?? Guid.NewGuid().ToString();
            var cacheKey = ComputeHash(cacheSeed);
            var pageFallbackKey = string.IsNullOrEmpty(rawUri) && string.IsNullOrEmpty(clientImage)
                ? BuildPageCacheKey(clientUrl)
                : null;

            imageView.Tag = cacheKey;

            // Check in-memory cache first
            if (MemoryCache.TryGetValue(cacheKey, out var cached) && cached != null && !cached.IsRecycled)
            {
                imageView.SetImageBitmap(cached);
                imageView.Visibility = ViewStates.Visible;
                fallbackAvatar.Visibility = ViewStates.Gone;
                return;
            }

            // Show fallback initially while loading
            imageView.Visibility = ViewStates.Gone;
            fallbackAvatar.Visibility = ViewStates.Visible;

            if (candidates.Count == 0 && pageUrls.Count == 0 && fallbackCandidates.Count == 0 && string.IsNullOrEmpty(pageFallbackKey)) return;

            Task.Run(async () =>
            {
                var bitmap = await FetchCircularBitmapAsync(context, cacheKey, candidates, pageUrls, fallbackCandidates, pageFallbackKey).ConfigureAwait(false);
                if (bitmap != null)
                {
                    imageView.Post(() =>
                    {
                        if (string.Equals(imageView.Tag?.ToString(), cacheKey, StringComparison.Ordinal))
                        {
                            imageView.SetImageBitmap(bitmap);
                            imageView.Visibility = ViewStates.Visible;
                            fallbackAvatar.Visibility = ViewStates.Gone;
                        }
                    });
                }
            });
        }

        /// <summary>
        /// Resolves and fetches the cached circular icon bitmap for a URL (used for pinned Home Screen shortcuts).
        /// </summary>
        public static async Task<Bitmap?> FetchIconBitmapAsync(Context context, string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var (candidates, pageUrls, fallbackCandidates) = ResolveCandidatesAndPages(null, null, null, url);
            var pageFallbackKey = BuildPageCacheKey(url);
            if (candidates.Count == 0 && pageUrls.Count == 0 && fallbackCandidates.Count == 0 && string.IsNullOrEmpty(pageFallbackKey)) return null;

            var cacheKey = ComputeHash($"|url|{url.Trim()}");
            if (MemoryCache.TryGetValue(cacheKey, out var cached) && cached != null && !cached.IsRecycled)
                return cached;

            return await FetchCircularBitmapAsync(context, cacheKey, candidates, pageUrls, fallbackCandidates, pageFallbackKey).ConfigureAwait(false);
        }

        /// <summary>
        /// Caches a favicon bitmap received from WebChromeClient.OnReceivedIcon under the page directory key.
        /// </summary>
        public static void CacheWebViewIcon(Context context, string? url, Bitmap? rawBitmap)
        {
            try
            {
                if (rawBitmap == null || rawBitmap.IsRecycled || rawBitmap.Width < 24 || rawBitmap.Height < 24)
                    return;

                var pageKey = BuildPageCacheKey(url);
                if (string.IsNullOrEmpty(pageKey))
                    return;

                // Crop immediately before WebView can recycle rawBitmap
                var circular = CreateCircularBitmap(rawBitmap, 100);
                if (circular == null)
                    return;

                MemoryCache[pageKey] = circular;

                var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "client_icons_v2");
                var filePath = System.IO.Path.Combine(cacheDir, $"{pageKey}.png");
                Task.Run(() =>
                {
                    try
                    {
                        System.IO.Directory.CreateDirectory(cacheDir);
                        using var fs = System.IO.File.OpenWrite(filePath);
                        circular.Compress(Bitmap.CompressFormat.Png, 100, fs);
                    }
                    catch { }
                });
            }
            catch { }
        }

        // Icons are scoped to a directory, not an origin: /app/ and
        // /games/diauro/ on one host have different icons and must not
        // overwrite each other's cached favicon.
        private static string? BuildPageCacheKey(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
            if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                return null;

            var host = uri.Host.ToLowerInvariant();
            if (host == "localhost" || host == "127.0.0.1") return null;

            var scheme = uri.Scheme.ToLowerInvariant();
            var portPart = uri.IsDefaultPort ? "" : $":{uri.Port}";
            var path = uri.AbsolutePath;
            var idx = path.LastIndexOf('/');
            var dir = idx >= 0 ? path[..(idx + 1)] : "/";
            return ComputeHash($"page|{scheme}://{host}{portPart}{dir}");
        }

        private static async Task<Bitmap?> FetchCircularBitmapAsync(Context context, string cacheKey, List<string> candidates, List<string>? pageUrls = null, List<string>? fallbackCandidates = null, string? pageFallbackKey = null)
        {
            try
            {
                // 1. Try disk cache
                var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "client_icons_v2");
                System.IO.Directory.CreateDirectory(cacheDir);

                var filePath = System.IO.Path.Combine(cacheDir, $"{cacheKey}.png");
                var diskBmp = TryLoadDiskBitmap(filePath, cacheKey);
                if (diskBmp != null) return diskBmp;

                // 2. Fetch from candidate URLs in order
                foreach (var url in candidates)
                {
                    var bmp = await TryDownloadAndCropAsync(url, filePath, cacheKey).ConfigureAwait(false);
                    if (bmp != null) return bmp;
                }

                // 3. Discover custom icon URLs from HTML <link rel="icon" / "apple-touch-icon"> tags
                if (pageUrls != null && pageUrls.Count > 0)
                {
                    var discovered = await DiscoverHtmlIconCandidatesAsync(pageUrls).ConfigureAwait(false);
                    foreach (var url in discovered)
                    {
                        var bmp = await TryDownloadAndCropAsync(url, filePath, cacheKey).ConfigureAwait(false);
                        if (bmp != null) return bmp;
                    }
                }

                // 4. Domain-root fallbacks, only after page-specific discovery
                if (fallbackCandidates != null)
                {
                    foreach (var url in fallbackCandidates)
                    {
                        var bmp = await TryDownloadAndCropAsync(url, filePath, cacheKey).ConfigureAwait(false);
                        if (bmp != null) return bmp;
                    }
                }

                // 5. Fallback to favicon previously captured from WebView OnReceivedIcon for this page directory
                if (!string.IsNullOrEmpty(pageFallbackKey))
                {
                    if (MemoryCache.TryGetValue(pageFallbackKey, out var pageMem) && pageMem != null && !pageMem.IsRecycled)
                        return pageMem;

                    var pagePath = System.IO.Path.Combine(cacheDir, $"{pageFallbackKey}.png");
                    var pageDisk = TryLoadDiskBitmap(pagePath, pageFallbackKey);
                    if (pageDisk != null) return pageDisk;
                }
            }
            catch { }

            return null;
        }

        private static Bitmap? TryLoadDiskBitmap(string filePath, string cacheKey)
        {
            if (!System.IO.File.Exists(filePath)) return null;
            try
            {
                var diskBmp = BitmapFactory.DecodeFile(filePath);
                if (diskBmp != null)
                {
                    MemoryCache[cacheKey] = diskBmp;
                    return diskBmp;
                }
            }
            catch { }
            return null;
        }

        private static async Task<Bitmap?> TryDownloadAndCropAsync(string url, string filePath, string cacheKey)
        {
            try
            {
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = url.IndexOf(',');
                    if (comma < 0 || !url[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase))
                        return null;
                    var dataBytes = Convert.FromBase64String(url[(comma + 1)..]);
                    var dataBitmap = await BitmapFactory.DecodeByteArrayAsync(dataBytes, 0, dataBytes.Length).ConfigureAwait(false);
                    if (dataBitmap == null) return null;
                    var dataCircular = CreateCircularBitmap(dataBitmap, 100);
                    dataBitmap.Recycle();
                    if (dataCircular != null)
                    {
                        try
                        {
                            using var fs = System.IO.File.OpenWrite(filePath);
                            dataCircular.Compress(Bitmap.CompressFormat.Png, 100, fs);
                        }
                        catch { }
                        MemoryCache[cacheKey] = dataCircular;
                    }
                    return dataCircular;
                }

                using var response = await HttpClient.GetAsync(url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;

                // Skip HTML fallback responses (common on SPAs when asset not found)
                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) && mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                    return null;

                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return null;

                var rawBitmap = await BitmapFactory.DecodeByteArrayAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                if (rawBitmap == null) return null;

                rawBitmap = UserProfileLoader.ApplyExifOrientation(rawBitmap, bytes);

                // Filter out Google Favicon's 16x16 default earth icon dummy; keep legitimate 16x16 site icons
                var isGoogleFavicon = url.Contains("google.com/s2/favicons", StringComparison.OrdinalIgnoreCase);
                if (isGoogleFavicon ? (rawBitmap.Width <= 16 && rawBitmap.Height <= 16) : (rawBitmap.Width < 16 && rawBitmap.Height < 16))
                {
                    rawBitmap.Recycle();
                    return null;
                }

                // Valid icon found! Crop and round to circular bitmap
                var circular = CreateCircularBitmap(rawBitmap, 100);
                rawBitmap.Recycle();

                if (circular != null)
                {
                    try
                    {
                        using var fs = System.IO.File.OpenWrite(filePath);
                        circular.Compress(Bitmap.CompressFormat.Png, 100, fs);
                    }
                    catch { }

                    MemoryCache[cacheKey] = circular;
                    return circular;
                }
            }
            catch { }
            return null;
        }

        private static readonly Regex LinkTagRegex = new("<link\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AttrRegex = new("([a-zA-Z0-9_:-]+)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'=<>`]+))", RegexOptions.Compiled);

        private static async Task<List<string>> DiscoverHtmlIconCandidatesAsync(List<string> pageUrls)
        {
            var discovered = new List<(string Url, int Priority, int Size)>();
            const int maxBytes = 65536;
            const int maxPages = 2;

            foreach (var pageUrl in pageUrls.Take(maxPages))
            {
                try
                {
                    using var response = await HttpClient.GetAsync(pageUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;

                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (!string.IsNullOrEmpty(mediaType) &&
                        !mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase) &&
                        !mediaType.Contains("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var buffer = new byte[maxBytes];
                    int totalRead = 0;
                    using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        while (totalRead < maxBytes)
                        {
                            var read = await stream.ReadAsync(buffer, totalRead, maxBytes - totalRead).ConfigureAwait(false);
                            if (read <= 0) break;
                            totalRead += read;
                        }
                    }

                    if (totalRead == 0) continue;
                    var html = Encoding.UTF8.GetString(buffer, 0, totalRead);
                    var baseUri = response.RequestMessage?.RequestUri ?? new Uri(pageUrl);
                    string? manifestUrl = null;

                    foreach (Match tagMatch in LinkTagRegex.Matches(html))
                    {
                        string? rel = null;
                        string? href = null;
                        string? sizes = null;
                        string? type = null;

                        foreach (Match attrMatch in AttrRegex.Matches(tagMatch.Value))
                        {
                            var name = attrMatch.Groups[1].Value;
                            var val = attrMatch.Groups[2].Success ? attrMatch.Groups[2].Value
                                : attrMatch.Groups[3].Success ? attrMatch.Groups[3].Value
                                : attrMatch.Groups[4].Value;

                            if (name.Equals("rel", StringComparison.OrdinalIgnoreCase)) rel = val;
                            else if (name.Equals("href", StringComparison.OrdinalIgnoreCase)) href = val;
                            else if (name.Equals("sizes", StringComparison.OrdinalIgnoreCase)) sizes = val;
                            else if (name.Equals("type", StringComparison.OrdinalIgnoreCase)) type = val;
                        }

                        if (string.IsNullOrWhiteSpace(rel) || string.IsNullOrWhiteSpace(href))
                            continue;

                        var relTokens = rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        bool isAppleTouch = relTokens.Any(t =>
                            t.Equals("apple-touch-icon", StringComparison.OrdinalIgnoreCase) ||
                            t.Equals("apple-touch-icon-precomposed", StringComparison.OrdinalIgnoreCase));
                        bool isIcon = relTokens.Any(t => t.Equals("icon", StringComparison.OrdinalIgnoreCase));
                        bool isManifest = relTokens.Any(t => t.Equals("manifest", StringComparison.OrdinalIgnoreCase));

                        href = href.Trim();
                        if (isManifest)
                        {
                            if (Uri.TryCreate(baseUri, href, out var manifestUri)
                                && (manifestUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                                    || manifestUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                                manifestUrl = manifestUri.ToString();
                            continue;
                        }

                        if (!isAppleTouch && !isIcon)
                            continue;

                        if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            // Inline PNG icons are the only icon some subpath
                            // apps ship; keep them instead of falling back to
                            // the host site's icon.
                            if (href.StartsWith("data:image/png", StringComparison.OrdinalIgnoreCase)
                                || href.StartsWith("data:image/jpeg", StringComparison.OrdinalIgnoreCase)
                                || href.StartsWith("data:image/webp", StringComparison.OrdinalIgnoreCase))
                                discovered.Add((href, isAppleTouch ? 0 : 2, ParseMaxIconSize(sizes)));
                            continue;
                        }

                        if (!string.IsNullOrEmpty(type) && type.Contains("svg", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!Uri.TryCreate(baseUri, href, out var resolved))
                            continue;

                        if (!resolved.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                            !resolved.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (resolved.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                            continue;

                        int priority = isAppleTouch ? 0 : 2;
                        int size = ParseMaxIconSize(sizes);
                        discovered.Add((resolved.ToString(), priority, size));
                    }

                    if (!string.IsNullOrEmpty(manifestUrl))
                    {
                        foreach (var manifestIcon in await DiscoverManifestIconCandidatesAsync(manifestUrl).ConfigureAwait(false))
                            discovered.Add(manifestIcon);
                    }

                    if (discovered.Count > 0)
                        break;
                }
                catch { }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>();
            foreach (var item in discovered.OrderBy(x => x.Priority).ThenByDescending(x => x.Size))
            {
                if (seen.Add(item.Url))
                    ordered.Add(item.Url);
            }
            return ordered;
        }

        private static async Task<List<(string Url, int Priority, int Size)>> DiscoverManifestIconCandidatesAsync(string manifestUrl)
        {
            var result = new List<(string Url, int Priority, int Size)>();
            try
            {
                using var response = await HttpClient.GetAsync(manifestUrl).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return result;
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("icons", out var icons)
                    || icons.ValueKind != JsonValueKind.Array)
                    return result;

                var baseUri = response.RequestMessage?.RequestUri ?? new Uri(manifestUrl);
                foreach (var icon in icons.EnumerateArray())
                {
                    if (!icon.TryGetProperty("src", out var srcProp)
                        || srcProp.ValueKind != JsonValueKind.String)
                        continue;
                    var src = srcProp.GetString();
                    if (string.IsNullOrWhiteSpace(src)) continue;
                    if (icon.TryGetProperty("type", out var typeProp)
                        && typeProp.ValueKind == JsonValueKind.String
                        && (typeProp.GetString()?.Contains("svg", StringComparison.OrdinalIgnoreCase) == true))
                        continue;
                    if (!Uri.TryCreate(baseUri, src.Trim(), out var resolved)) continue;
                    if (!resolved.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                        && !resolved.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (resolved.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var size = icon.TryGetProperty("sizes", out var sizesProp)
                        && sizesProp.ValueKind == JsonValueKind.String
                        ? ParseMaxIconSize(sizesProp.GetString())
                        : 0;
                    result.Add((resolved.ToString(), 1, size));
                }
            }
            catch { }
            return result;
        }

        private static int ParseMaxIconSize(string? sizes)
        {
            if (string.IsNullOrWhiteSpace(sizes)) return 0;
            int max = 0;
            foreach (var token in sizes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = token.Split('x', 'X');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                {
                    var dim = Math.Max(w, h);
                    if (dim > max) max = dim;
                }
            }
            return max;
        }

        private static Bitmap? CreateCircularBitmap(Bitmap source, int targetSize)
        {
            try
            {
                var output = Bitmap.CreateBitmap(targetSize, targetSize, Bitmap.Config.Argb8888!);
                using var canvas = new Canvas(output!);
                using var paint = new Paint { AntiAlias = true };

                var matrix = new Matrix();
                var scale = Math.Max((float)targetSize / source.Width, (float)targetSize / source.Height);
                var dx = (targetSize - source.Width * scale) * 0.5f;
                var dy = (targetSize - source.Height * scale) * 0.5f;
                matrix.SetScale(scale, scale);
                matrix.PostTranslate(dx, dy);

                using var shader = new BitmapShader(source, Shader.TileMode.Clamp!, Shader.TileMode.Clamp!);
                shader.SetLocalMatrix(matrix);
                paint.SetShader(shader);

                var radius = targetSize / 2f;
                canvas.DrawCircle(radius, radius, radius, paint);

                return output;
            }
            catch
            {
                return null;
            }
        }

        private static string ComputeHash(string input)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
