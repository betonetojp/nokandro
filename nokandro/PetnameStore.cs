using System;
using System.Collections.Generic;
using System.Text.Json;
using Android.Content;

namespace nokandro
{
    public static class PetnameStore
    {
        private const string PREFS_NAME = "nokandro_petname_prefs";
        private const string KEY_PETNAMES_JSON = "petnames_json";

        private static readonly object Lock = new();
        private static Dictionary<string, string> _petnames = new(StringComparer.OrdinalIgnoreCase);
        private static bool _initialized = false;

        public static void EnsureInitialized(Context? context)
        {
            if (context == null) return;
            lock (Lock)
            {
                if (_initialized) return;
                _initialized = true;
                LoadFromPrefs(context);
            }
        }

        public static void ReplaceAll(Context? context, IReadOnlyDictionary<string, string> petnames)
        {
            lock (Lock)
            {
                _initialized = true;
                var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in petnames)
                {
                    var hex = NostrKeyDecoder.NormalizeHexPubkey(kv.Key);
                    if (!string.IsNullOrEmpty(hex) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        next[hex] = kv.Value.Trim();
                    }
                }
                _petnames = next;
                if (context != null)
                {
                    SaveToPrefs(context, next);
                }
            }
        }

        public static string? TryGet(Context? context, string? pubkeyHex)
        {
            var hex = NostrKeyDecoder.NormalizeHexPubkey(pubkeyHex ?? string.Empty);
            if (string.IsNullOrEmpty(hex)) return null;

            lock (Lock)
            {
                if (!_initialized && context != null)
                {
                    _initialized = true;
                    LoadFromPrefs(context);
                }

                if (_petnames.TryGetValue(hex, out var pet) && !string.IsNullOrWhiteSpace(pet))
                {
                    return pet;
                }
            }
            return null;
        }

        private static void LoadFromPrefs(Context context)
        {
            try
            {
                var prefs = context.GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var json = prefs?.GetString(KEY_PETNAMES_JSON, null);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (loaded != null)
                    {
                        _petnames = new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("PetnameStore", $"Failed to load petnames: {ex.Message}");
            }
        }

        private static void SaveToPrefs(Context context, Dictionary<string, string> data)
        {
            try
            {
                var prefs = context.GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var editor = prefs?.Edit();
                if (editor != null)
                {
                    editor.PutString(KEY_PETNAMES_JSON, JsonSerializer.Serialize(data));
                    editor.Apply();
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("PetnameStore", $"Failed to save petnames: {ex.Message}");
            }
        }
    }
}
