using Android.Content;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace nokandro
{
    /// <summary>
    /// Stores in-app browser bookmarks (seeded once with curated Japanese Nostr clients)
    /// and recent visit history in SharedPreferences.
    /// </summary>
    internal static class BrowserBookmarkStore
    {
        private const string PrefsName = "nokandro_browser_prefs";
        private const string KeySeededV1 = "pref_bookmarks_seeded_v1";
        private const string KeyBookmarks = "pref_bookmarks_json";
        private const string KeyHistory = "pref_history_json";
        private const string KeyDesktopMode = "pref_desktop_mode";
        private const string KeyTopAddressBar = "pref_top_address_bar";
        private const string KeySavedTabs = "pref_saved_tabs_json";
        private const int MaxHistoryCount = 20;

        public sealed class BookmarkItem
        {
            public string Title { get; set; } = "";
            public string Url { get; set; } = "";
        }

        public sealed class HistoryItem
        {
            public string Title { get; set; } = "";
            public string Url { get; set; } = "";
            public long VisitedAtUnix { get; set; }
        }

        public sealed class SavedTabState
        {
            public string? Url { get; set; }
            public string? Title { get; set; }
            public bool IsShowingHome { get; set; } = true;
            public bool IsStandalone { get; set; }
            public string? StandaloneLaunchUrl { get; set; }
            public bool IsDesktopMode { get; set; }
        }

        public sealed class SavedTabSession
        {
            public int ActiveIndex { get; set; }
            public List<SavedTabState> Tabs { get; set; } = [];
        }

        private static readonly BookmarkItem[] DefaultBookmarks =
        [
            new() { Title = "nokakoi", Url = "https://nokakoi.com/app/" },
            new() { Title = "Rabbit", Url = "https://rabbit.syusui.net/" },
            new() { Title = "Nostter", Url = "https://nostter.app/" },
            new() { Title = "Lumilumi", Url = "https://lumilumi.app/" },
            new() { Title = "nos-haiku", Url = "https://nos-haiku.pages.dev/" },
            new() { Title = "Streets", Url = "https://streets.eyemono.moe/" },
            new() { Title = "Okra", Url = "https://okra.naczuki.workers.dev/" },
            new() { Title = "Showstr", Url = "https://showstr.hyuga-app.workers.dev/" }
        ];

        public static bool IsDesktopMode(Context context) =>
            Prefs(context)?.GetBoolean(KeyDesktopMode, false) ?? false;

        public static void SetDesktopMode(Context context, bool enabled) =>
            Prefs(context)?.Edit()?.PutBoolean(KeyDesktopMode, enabled)?.Apply();

        public static bool IsTopAddressBar(Context context) =>
            Prefs(context)?.GetBoolean(KeyTopAddressBar, false) ?? false;

        public static void SetTopAddressBar(Context context, bool enabled) =>
            Prefs(context)?.Edit()?.PutBoolean(KeyTopAddressBar, enabled)?.Apply();

        public static string NormalizeUrlForMatch(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            var trimmed = url.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
            {
                var scheme = uri.Scheme.ToLowerInvariant();
                var host = uri.Host.ToLowerInvariant();
                var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
                var path = uri.AbsolutePath;
                if (string.IsNullOrEmpty(path)) path = "/";
                var query = uri.Query ?? "";
                return $"{scheme}://{host}{port}{path}{query}";
            }
            return trimmed;
        }

        public static List<BookmarkItem> GetBookmarks(Context context)
        {
            EnsureSeeded(context);
            var raw = Prefs(context)?.GetString(KeyBookmarks, null);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            try
            {
                return JsonSerializer.Deserialize<List<BookmarkItem>>(raw) ?? [];
            }
            catch
            {
                return [];
            }
        }

        public static bool IsBookmarked(Context context, string? url)
        {
            var norm = NormalizeUrlForMatch(url);
            if (string.IsNullOrEmpty(norm)) return false;
            return GetBookmarks(context).Any(b =>
                string.Equals(NormalizeUrlForMatch(b.Url), norm, StringComparison.OrdinalIgnoreCase));
        }

        public static void AddOrUpdateBookmark(Context context, string? title, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var list = GetBookmarks(context);
            var norm = NormalizeUrlForMatch(url);
            var displayTitle = string.IsNullOrWhiteSpace(title)
                ? Nip07PermissionStore.FormatDisplayHost(url)
                : title.Trim();

            var existing = list.FirstOrDefault(b =>
                string.Equals(NormalizeUrlForMatch(b.Url), norm, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Title = displayTitle;
                existing.Url = url.Trim();
            }
            else
            {
                list.Add(new BookmarkItem { Title = displayTitle, Url = url.Trim() });
            }

            SaveBookmarks(context, list);
        }

        public static void RemoveBookmark(Context context, string? url)
        {
            var norm = NormalizeUrlForMatch(url);
            if (string.IsNullOrEmpty(norm)) return;
            var list = GetBookmarks(context);
            var removed = list.RemoveAll(b =>
                string.Equals(NormalizeUrlForMatch(b.Url), norm, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
                SaveBookmarks(context, list);
        }

        public static List<HistoryItem> GetHistory(Context context)
        {
            var raw = Prefs(context)?.GetString(KeyHistory, null);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            try
            {
                var list = JsonSerializer.Deserialize<List<HistoryItem>>(raw) ?? [];
                return list.OrderByDescending(h => h.VisitedAtUnix).Take(MaxHistoryCount).ToList();
            }
            catch
            {
                return [];
            }
        }

        public static void RecordVisit(Context context, string? title, string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var norm = NormalizeUrlForMatch(url);
            if (!norm.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !norm.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return;

            var list = GetHistory(context);
            var cleanTitle = string.IsNullOrWhiteSpace(title)
                ? Nip07PermissionStore.FormatDisplayHost(url)
                : title.Trim();

            var existing = list.FirstOrDefault(h =>
                string.Equals(NormalizeUrlForMatch(h.Url), norm, StringComparison.OrdinalIgnoreCase));
            if (existing != null && string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(existing.Title))
            {
                cleanTitle = existing.Title;
            }

            list.RemoveAll(h =>
                string.Equals(NormalizeUrlForMatch(h.Url), norm, StringComparison.OrdinalIgnoreCase));

            list.Insert(0, new HistoryItem
            {
                Title = cleanTitle,
                Url = url.Trim(),
                VisitedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            if (list.Count > MaxHistoryCount)
                list.RemoveRange(MaxHistoryCount, list.Count - MaxHistoryCount);

            SaveHistory(context, list);
        }

        public static void RemoveHistoryItem(Context context, string? url)
        {
            var norm = NormalizeUrlForMatch(url);
            if (string.IsNullOrEmpty(norm)) return;
            var list = GetHistory(context);
            if (list.RemoveAll(h => string.Equals(NormalizeUrlForMatch(h.Url), norm, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveHistory(context, list);
        }

        public static void ClearHistory(Context context)
        {
            Prefs(context)?.Edit()?.Remove(KeyHistory)?.Apply();
        }

        public static SavedTabSession? GetSavedTabSession(Context context)
        {
            var raw = Prefs(context)?.GetString(KeySavedTabs, null);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try
            {
                return JsonSerializer.Deserialize<SavedTabSession>(raw);
            }
            catch
            {
                return null;
            }
        }

        public static void SaveTabSession(Context context, SavedTabSession session)
        {
            try
            {
                var json = JsonSerializer.Serialize(session);
                Prefs(context)?.Edit()?.PutString(KeySavedTabs, json)?.Apply();
            }
            catch { }
        }

        private static void EnsureSeeded(Context context)
        {
            var prefs = Prefs(context);
            if (prefs == null) return;
            if (prefs.GetBoolean(KeySeededV1, false)) return;

            try
            {
                var json = JsonSerializer.Serialize(DefaultBookmarks.ToList());
                prefs.Edit()
                    ?.PutString(KeyBookmarks, json)
                    ?.PutBoolean(KeySeededV1, true)
                    ?.Apply();
            }
            catch { }
        }

        public static void SaveBookmarkOrder(Context context, List<BookmarkItem> list)
            => SaveBookmarks(context, list);

        private static void SaveBookmarks(Context context, List<BookmarkItem> list)
        {
            try
            {
                var json = JsonSerializer.Serialize(list);
                Prefs(context)?.Edit()?.PutString(KeyBookmarks, json)?.Apply();
            }
            catch { }
        }

        private static void SaveHistory(Context context, List<HistoryItem> list)
        {
            try
            {
                var json = JsonSerializer.Serialize(list);
                Prefs(context)?.Edit()?.PutString(KeyHistory, json)?.Apply();
            }
            catch { }
        }

        private static ISharedPreferences? Prefs(Context context) =>
            context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
    }
}
