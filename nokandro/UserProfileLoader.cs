using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Google.Android.Material.TextField;

namespace nokandro
{
    /// <summary>
    /// Fetches kind 0 metadata (picture) for a Nostr public key,
    /// caches the avatar image, and applies it as circular icon to the npub TextInputLayout.
    /// </summary>
    public static class UserProfileLoader
    {
        internal sealed class ProfileCacheMeta
        {
            public string? DisplayName { get; set; }
            public string? PictureUrl { get; set; }
            public long FetchedAt { get; set; }
        }

        internal const long ProfileCacheTtlSeconds = 24 * 60 * 60;
        private static readonly ConcurrentDictionary<string, Bitmap> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, ProfileCacheMeta> MetaCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> SelfRevalidateInFlight = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(6) };

        private static readonly string[] DefaultRelays =
        [
            "wss://directory.yabu.me",
            "wss://purplepag.es",
            "wss://relay-jp.nostr.wirednet.jp",
            "wss://yabu.me",
            "wss://nos.lol",
            "wss://relay.damus.io"
        ];

        private const string PREF_AVATAR_CACHE_VERSION = "pref_avatar_cache_version";
        private const int CURRENT_AVATAR_CACHE_VERSION = 3; // bumped to purge non-EXIF-corrected cache

        public static void EnsureCacheVersion(Context context)
        {
            try
            {
                var prefs = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
                var ver = prefs?.GetInt(PREF_AVATAR_CACHE_VERSION, 1) ?? 1;
                if (ver < CURRENT_AVATAR_CACHE_VERSION)
                {
                    var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "profile_avatars");
                    if (System.IO.Directory.Exists(cacheDir))
                    {
                        System.IO.Directory.Delete(cacheDir, true);
                    }
                    MemoryCache.Clear();
                    MetaCache.Clear();
                    LiveNoteAvatarHelper.ClearMemoryCache();
                    prefs?.Edit()?.PutInt(PREF_AVATAR_CACHE_VERSION, CURRENT_AVATAR_CACHE_VERSION)?.Apply();
                    Android.Util.Log.Info("UserProfileLoader", $"EnsureCacheVersion: Purged profile_avatars cache for version {CURRENT_AVATAR_CACHE_VERSION}");
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("UserProfileLoader", $"EnsureCacheVersion failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Loads the user's Nostr profile avatar asynchronously and applies it to the TextInputLayout.
        /// </summary>
        public static void LoadAvatar(Context context, TextInputLayout layout, string? npubOrHex, string? preferredRelay)
        {
            if (layout == null) return;
            EnsureCacheVersion(context);

            var pubkeyHex = ResolvePubkeyHex(npubOrHex);
            if (string.IsNullOrEmpty(pubkeyHex))
            {
                layout.Tag = null;
                ResetToDefaultIcon(context, layout);
                return;
            }

            layout.Tag = pubkeyHex;

            // 1. Check in-memory cache
            if (MemoryCache.TryGetValue(pubkeyHex, out var cached) && cached != null && !cached.IsRecycled)
            {
                ApplyAvatar(layout, pubkeyHex, cached);
                if (!IsProfileCacheFresh(context, pubkeyHex))
                {
                    RevalidateSelfAvatarInBackground(context, layout, pubkeyHex, preferredRelay);
                }
                return;
            }

            // 2. Check disk cache
            var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "profile_avatars");
            System.IO.Directory.CreateDirectory(cacheDir);
            var srcFilePath = System.IO.Path.Combine(cacheDir, $"{pubkeyHex}_src.png");
            var legacyFilePath = System.IO.Path.Combine(cacheDir, $"{pubkeyHex}.png");

            // Delete legacy oversize cache file if present so it gets re-downloaded/re-processed cleanly
            if (System.IO.File.Exists(legacyFilePath))
            {
                try { System.IO.File.Delete(legacyFilePath); } catch { }
            }

            if (System.IO.File.Exists(srcFilePath))
            {
                try
                {
                    var diskSrcBmp = BitmapFactory.DecodeFile(srcFilePath);
                    if (diskSrcBmp != null)
                    {
                        var avatarBmp = CreateCircularAvatar(diskSrcBmp, context);
                        diskSrcBmp.Recycle();
                        if (avatarBmp != null)
                        {
                            MemoryCache[pubkeyHex] = avatarBmp;
                            ApplyAvatar(layout, pubkeyHex, avatarBmp);
                            if (!IsProfileCacheFresh(context, pubkeyHex))
                            {
                                RevalidateSelfAvatarInBackground(context, layout, pubkeyHex, preferredRelay);
                            }
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Warn("UserProfileLoader", $"Disk cache load failed: {ex}");
                }
            }

            // 3. Fetch kind 0 metadata from relays in background
            RevalidateSelfAvatarInBackground(context, layout, pubkeyHex, preferredRelay);
        }

        private static void RevalidateSelfAvatarInBackground(Context context, TextInputLayout layout, string pubkeyHex, string? preferredRelay)
        {
            if (!SelfRevalidateInFlight.TryAdd(pubkeyHex, 0)) return;
            var appCtx = context.ApplicationContext ?? context;

            Task.Run(async () =>
            {
                try
                {
                    var cacheDir = System.IO.Path.Combine(appCtx.CacheDir?.AbsolutePath ?? "", "profile_avatars");
                    System.IO.Directory.CreateDirectory(cacheDir);
                    var srcFilePath = System.IO.Path.Combine(cacheDir, $"{pubkeyHex}_src.png");
                    var prevMeta = GetCachedProfileMeta(appCtx, pubkeyHex);

                    var (found, pictureUrl, displayName) = await FetchProfileAsync(pubkeyHex, preferredRelay).ConfigureAwait(false);
                    if (!found) return;

                    var picChanged = !string.Equals(prevMeta?.PictureUrl ?? "", pictureUrl ?? "", StringComparison.Ordinal);
                    var srcExists = System.IO.File.Exists(srcFilePath);
                    SaveProfileMeta(appCtx, pubkeyHex, displayName, pictureUrl);

                    if (!string.IsNullOrEmpty(pictureUrl) && (picChanged || !srcExists))
                    {
                        var bitmap = await DownloadAndProcessAvatarAsync(pictureUrl, srcFilePath, appCtx).ConfigureAwait(false);
                        if (bitmap != null)
                        {
                            MemoryCache[pubkeyHex] = bitmap;
                            LiveNoteAvatarHelper.InvalidateMemoryCacheForPubkey(pubkeyHex);
                            ApplyAvatar(layout, pubkeyHex, bitmap);
                        }
                    }
                    else if (string.IsNullOrEmpty(pictureUrl) && picChanged && srcExists)
                    {
                        try { System.IO.File.Delete(srcFilePath); } catch { }
                        MemoryCache.TryRemove(pubkeyHex, out _);
                        LiveNoteAvatarHelper.InvalidateMemoryCacheForPubkey(pubkeyHex);
                    }
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Debug("UserProfileLoader", $"Failed to fetch avatar for {pubkeyHex}: {ex.Message}");
                }
                finally
                {
                    SelfRevalidateInFlight.TryRemove(pubkeyHex, out _);
                }
            });
        }

        internal static ProfileCacheMeta? GetCachedProfileMeta(Context context, string pubkeyHex)
        {
            if (string.IsNullOrWhiteSpace(pubkeyHex)) return null;
            if (MetaCache.TryGetValue(pubkeyHex, out var cached))
                return cached;

            try
            {
                var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "profile_avatars");
                var metaPath = System.IO.Path.Combine(cacheDir, $"{pubkeyHex}_meta.json");
                if (System.IO.File.Exists(metaPath))
                {
                    var json = System.IO.File.ReadAllText(metaPath);
                    var meta = JsonSerializer.Deserialize<ProfileCacheMeta>(json);
                    if (meta != null)
                    {
                        MetaCache[pubkeyHex] = meta;
                        return meta;
                    }
                }
            }
            catch { }

            return null;
        }

        internal static string? GetCachedDisplayName(Context context, string pubkeyHex)
        {
            var name = GetCachedProfileMeta(context, pubkeyHex)?.DisplayName;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        internal static bool IsProfileCacheFresh(Context context, string pubkeyHex)
        {
            var meta = GetCachedProfileMeta(context, pubkeyHex);
            if (meta == null || meta.FetchedAt <= 0) return false;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return (now - meta.FetchedAt) < ProfileCacheTtlSeconds;
        }

        internal static void SaveProfileMeta(Context context, string pubkeyHex, string? displayName, string? pictureUrl)
        {
            if (string.IsNullOrWhiteSpace(pubkeyHex)) return;
            var meta = new ProfileCacheMeta
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
                PictureUrl = string.IsNullOrWhiteSpace(pictureUrl) ? null : pictureUrl.Trim(),
                FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            MetaCache[pubkeyHex] = meta;
            try
            {
                var cacheDir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? "", "profile_avatars");
                System.IO.Directory.CreateDirectory(cacheDir);
                var metaPath = System.IO.Path.Combine(cacheDir, $"{pubkeyHex}_meta.json");
                System.IO.File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
            }
            catch { }
        }

        internal static void InvalidateAvatarMemoryCache(string pubkeyHex)
        {
            if (!string.IsNullOrWhiteSpace(pubkeyHex))
                MemoryCache.TryRemove(pubkeyHex, out _);
        }

        private static string? ResolvePubkeyHex(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;

            var s = input.Trim();
            var hex = NostrKeyDecoder.NormalizeHexPubkey(s);
            if (!string.IsNullOrEmpty(hex)) return hex;

            if (s.StartsWith("npub1", StringComparison.OrdinalIgnoreCase))
            {
                return NostrKeyDecoder.DecodeBech32Npub(s);
            }

            return null;
        }

        private static void ApplyAvatar(TextInputLayout layout, string expectedPubkey, Bitmap bitmap)
        {
            layout.Post(() =>
            {
                try
                {
                    if (!string.Equals(layout.Tag?.ToString(), expectedPubkey, StringComparison.OrdinalIgnoreCase))
                        return;

                    var drawable = new BitmapDrawable(layout.Resources, bitmap);
                    layout.StartIconDrawable = drawable;
                    layout.SetStartIconTintList(null); // Clear tint to preserve avatar photo colors
                    Android.Util.Log.Info("UserProfileLoader", $"Applied avatar successfully to TextInputLayout (bitmap size: {bitmap.Width}x{bitmap.Height}, density: {bitmap.Density})");
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Error("UserProfileLoader", $"Failed to apply avatar: {ex}");
                }
            });
        }

        private static void ResetToDefaultIcon(Context context, TextInputLayout layout)
        {
            try
            {
                layout.SetStartIconDrawable(Resource.Drawable.ic_user);
                // Reapply theme tint
                var typedValue = new Android.Util.TypedValue();
                if (context.Theme?.ResolveAttribute(Resource.Attribute.colorOnSurfaceVariant, typedValue, true) == true)
                {
                    layout.SetStartIconTintList(Android.Content.Res.ColorStateList.ValueOf(new Android.Graphics.Color(typedValue.Data)));
                }
            }
            catch { }
        }

        internal static async Task<string?> FetchPictureUrlAsync(string pubkeyHex, string? preferredRelay)
        {
            var (_, pictureUrl, _) = await FetchProfileAsync(pubkeyHex, preferredRelay).ConfigureAwait(false);
            return pictureUrl;
        }

        internal static async Task<(bool found, string? pictureUrl, string? displayName)> FetchProfileAsync(string pubkeyHex, string? preferredRelay)
        {
            var relays = new List<string>();
            if (!string.IsNullOrWhiteSpace(preferredRelay) &&
                (preferredRelay.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) || preferredRelay.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)))
            {
                relays.Add(preferredRelay.Trim());
            }

            foreach (var r in DefaultRelays)
            {
                if (!relays.Contains(r, StringComparer.OrdinalIgnoreCase))
                    relays.Add(r);
            }

            foreach (var relayUrl in relays)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(relayUrl), cts.Token).ConfigureAwait(false);

                    Android.Util.Log.Info("UserProfileLoader", $"Fetching kind 0 for {pubkeyHex} from {relayUrl}");
                    var subId = "avatar" + Random.Shared.Next(1000, 9999);
                    var req = $"[\"REQ\",\"{subId}\",{{\"kinds\":[0],\"authors\":[\"{pubkeyHex}\"],\"limit\":1}}]";
                    var bytes = Encoding.UTF8.GetBytes(req);
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);

                    var buffer = new byte[8192];
                    using var ms = new MemoryStream();
                    while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                    {
                        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) break;

                        ms.Write(buffer, 0, result.Count);
                        if (result.EndOfMessage)
                        {
                            var msg = Encoding.UTF8.GetString(ms.ToArray());
                            ms.SetLength(0);

                            if (msg.Contains("\"EOSE\"")) break;

                            if (msg.Contains("\"EVENT\""))
                            {
                                var (parsed, picture, displayName) = ParseProfileFromEvent(msg);
                                if (parsed)
                                {
                                    Android.Util.Log.Info("UserProfileLoader", $"Found kind 0 profile: name={displayName ?? "(none)"}, picture={picture ?? "(none)"}");
                                    return (true, picture, displayName);
                                }
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Debug("UserProfileLoader", $"Relay {relayUrl} fetch error: {ex.Message}");
                }
            }

            return (false, null, null);
        }

        private static (bool parsed, string? pictureUrl, string? displayName) ParseProfileFromEvent(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() >= 3)
                {
                    var ev = root[2];
                    if (ev.TryGetProperty("kind", out var kindProp) && kindProp.GetInt32() == 0 &&
                        ev.TryGetProperty("content", out var contentProp))
                    {
                        var content = contentProp.GetString();
                        if (!string.IsNullOrEmpty(content))
                        {
                            using var profileDoc = JsonDocument.Parse(content);
                            var pRoot = profileDoc.RootElement;

                            string? pictureUrl = null;
                            if (pRoot.TryGetProperty("picture", out var picProp) &&
                                picProp.ValueKind == JsonValueKind.String)
                            {
                                var url = picProp.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(url) &&
                                    (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                     url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                                {
                                    pictureUrl = url;
                                }
                            }

                            string? displayName = null;
                            if (pRoot.TryGetProperty("display_name", out var dnProp) &&
                                dnProp.ValueKind == JsonValueKind.String)
                            {
                                var dn = dnProp.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(dn))
                                    displayName = dn;
                            }
                            if (string.IsNullOrEmpty(displayName) &&
                                pRoot.TryGetProperty("name", out var nameProp) &&
                                nameProp.ValueKind == JsonValueKind.String)
                            {
                                var n = nameProp.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(n))
                                    displayName = n;
                            }

                            return (true, pictureUrl, displayName);
                        }
                    }
                }
            }
            catch { }
            return (false, null, null);
        }

        internal static async Task<Bitmap?> DownloadAndProcessAvatarAsync(string pictureUrl, string diskCachePath, Context context)
        {
            try
            {
                var bytes = await HttpClient.GetByteArrayAsync(pictureUrl).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return null;

                var rawBitmap = await BitmapFactory.DecodeByteArrayAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                if (rawBitmap == null) return null;

                rawBitmap = ApplyExifOrientation(rawBitmap, bytes);

                // Save to disk cache for instant offline restore (truncate/overwrite cleanly)
                try
                {
                    using var fs = System.IO.File.Create(diskCachePath);
                    rawBitmap.Compress(Bitmap.CompressFormat.Png, 100, fs);
                }
                catch { }

                var avatar = CreateCircularAvatar(rawBitmap, context);
                rawBitmap.Recycle();
                return avatar;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("UserProfileLoader", $"DownloadAndProcessAvatarAsync error: {ex}");
            }
            return null;
        }

        private static Bitmap? CreateCircularAvatar(Bitmap source, Context context, float canvasDp = 48f, float avatarDp = 24f)
        {
            try
            {
                var metrics = context.Resources?.DisplayMetrics;
                var density = metrics?.Density ?? 2.0f;
                var densityDpi = (int)(metrics?.DensityDpi ?? Android.Util.DisplayMetricsDensity.Default);

                var canvasPx = Math.Max(48, (int)Math.Round(canvasDp * density));
                var avatarPx = Math.Max(24, (int)Math.Round(avatarDp * density));

                var output = Bitmap.CreateBitmap(canvasPx, canvasPx, Bitmap.Config.Argb8888!);
                if (output == null) return null;
                output.Density = densityDpi;

                using var canvas = new Canvas(output);
                using var paint = new Paint { AntiAlias = true, FilterBitmap = true };

                var offset = (canvasPx - avatarPx) * 0.5f;

                var matrix = new Matrix();
                var scale = Math.Max((float)avatarPx / source.Width, (float)avatarPx / source.Height);
                var dx = offset + (avatarPx - source.Width * scale) * 0.5f;
                var dy = offset + (avatarPx - source.Height * scale) * 0.5f;
                matrix.SetScale(scale, scale);
                matrix.PostTranslate(dx, dy);

                using var shader = new BitmapShader(source, Shader.TileMode.Clamp!, Shader.TileMode.Clamp!);
                shader.SetLocalMatrix(matrix);
                paint.SetShader(shader);

                var cx = canvasPx * 0.5f;
                var cy = canvasPx * 0.5f;
                var radius = avatarPx * 0.5f;
                canvas.DrawCircle(cx, cy, radius, paint);

                // Subtle border to outline the avatar against dark/light backgrounds
                var strokeWidth = Math.Max(1f, density * 0.75f);
                using var borderPaint = new Paint
                {
                    AntiAlias = true,
                    Color = new Color(128, 128, 128, 60),
                    StrokeWidth = strokeWidth
                };
                borderPaint.SetStyle(Paint.Style.Stroke);
                canvas.DrawCircle(cx, cy, radius - strokeWidth * 0.5f, borderPaint);

                return output;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("UserProfileLoader", $"CreateCircularAvatar error: {ex}");
                return null;
            }
        }

        internal static Bitmap ApplyExifOrientation(Bitmap bitmap, byte[] bytes)
        {
            string? tempFile = null;
            try
            {
                tempFile = System.IO.Path.GetTempFileName();
                System.IO.File.WriteAllBytes(tempFile, bytes);

                var exif = new Android.Media.ExifInterface(tempFile);
                var orientation = exif.GetAttributeInt(Android.Media.ExifInterface.TagOrientation, 1);
                Android.Util.Log.Info("UserProfileLoader", $"ApplyExifOrientation: detected orientation = {orientation}, size = {bitmap.Width}x{bitmap.Height}");

                var matrix = new Matrix();
                switch (orientation)
                {
                    case 6: // Rotate 90 CW
                        matrix.PostRotate(90);
                        break;
                    case 3: // Rotate 180
                        matrix.PostRotate(180);
                        break;
                    case 8: // Rotate 270 CW (or 90 CCW)
                        matrix.PostRotate(270);
                        break;
                    case 2: // Flip Horizontal
                        matrix.PostScale(-1, 1);
                        break;
                    case 4: // Flip Vertical
                        matrix.PostScale(1, -1);
                        break;
                    case 5: // Transpose
                        matrix.PostRotate(90);
                        matrix.PostScale(-1, 1);
                        break;
                    case 7: // Transverse
                        matrix.PostRotate(270);
                        matrix.PostScale(-1, 1);
                        break;
                    default:
                        Android.Util.Log.Info("UserProfileLoader", "ApplyExifOrientation: orientation is normal (1), no rotation needed");
                        return bitmap;
                }

                var rotated = Bitmap.CreateBitmap(bitmap, 0, 0, bitmap.Width, bitmap.Height, matrix, true);
                if (rotated != null && rotated != bitmap)
                {
                    Android.Util.Log.Info("UserProfileLoader", $"ApplyExifOrientation: successfully rotated to {rotated.Width}x{rotated.Height}");
                    bitmap.Recycle();
                    return rotated;
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("UserProfileLoader", $"ApplyExifOrientation failed: {ex.Message}");
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempFile))
                {
                    try { System.IO.File.Delete(tempFile); } catch { }
                }
            }
            return bitmap;
        }
    }
}
