using System;
using System.Collections.Generic;
using System.Linq;
using Android.Content;

namespace nokandro
{
    /// <summary>
    /// Stores recent NIP-55 signing/encryption/approval logs (in-memory + SharedPreferences)
    /// so entries survive process restarts between background ContentProvider calls.
    /// </summary>
    internal static class Nip55LogStore
    {
        public const string ACTION_NIP55_LOG = "nokandro.ACTION_NIP55_LOG";
        private const string PrefsName = "nokandro_nip55_logs_prefs";
        private const string KeyLogs = "nip55_logs_lines";
        private const int MaxLogCount = 100;

        private static readonly object Lock = new();
        private static List<string>? _logs;

        public static void AddLog(Context? context, string? callerPackage, string method, int? kind, string channel, string outcome)
        {
            var timestamp = DateTime.Now.ToString("MM-dd HH:mm:ss");
            var appLabel = ResolveAppLabel(context, callerPackage);
            var methodLabel = kind.HasValue && string.Equals(method, "sign_event", StringComparison.OrdinalIgnoreCase)
                ? $"sign_event (kind {kind.Value})"
                : method;
            var entry = $"[{timestamp}] {appLabel} • {methodLabel} [{channel}] → {outcome}";

            lock (Lock)
            {
                EnsureLoaded(context);
                _logs!.Add(entry);
                if (_logs.Count > MaxLogCount)
                    _logs.RemoveRange(0, _logs.Count - MaxLogCount);
                Persist(context);
            }

            if (context != null)
            {
                try
                {
                    var b = new Intent(ACTION_NIP55_LOG);
                    b.PutExtra("message", entry);
                    LocalBroadcast.SendBroadcast(context, b);
                }
                catch { }
            }
        }

        public static IReadOnlyList<string> GetLogs(Context? context = null)
        {
            lock (Lock)
            {
                EnsureLoaded(context);
                return _logs!.ToList();
            }
        }

        public static void Clear(Context? context)
        {
            lock (Lock)
            {
                _logs = [];
                Persist(context);
            }

            if (context != null)
            {
                try
                {
                    var b = new Intent(ACTION_NIP55_LOG);
                    b.PutExtra("cleared", true);
                    LocalBroadcast.SendBroadcast(context, b);
                }
                catch { }
            }
        }

        private static void EnsureLoaded(Context? context)
        {
            if (_logs != null) return;
            _logs = [];
            if (context == null) return;

            try
            {
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var raw = prefs?.GetString(KeyLogs, null);
                if (!string.IsNullOrEmpty(raw))
                {
                    foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        _logs.Add(line);
                    }
                    if (_logs.Count > MaxLogCount)
                        _logs.RemoveRange(0, _logs.Count - MaxLogCount);
                }
            }
            catch { }
        }

        private static void Persist(Context? context)
        {
            if (context == null || _logs == null) return;
            try
            {
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                prefs?.Edit()?.PutString(KeyLogs, string.Join("\n", _logs))?.Apply();
            }
            catch { }
        }

        private static string ResolveAppLabel(Context? context, string? callerPackage)
        {
            if (string.IsNullOrWhiteSpace(callerPackage))
                return "unknown";
            if (context?.PackageManager == null)
                return callerPackage;

            try
            {
#pragma warning disable CA1422
                var appInfo = context.PackageManager.GetApplicationInfo(callerPackage, 0);
#pragma warning restore CA1422
                var label = context.PackageManager.GetApplicationLabel(appInfo)?.ToString();
                if (!string.IsNullOrWhiteSpace(label))
                    return label;
            }
            catch { }
            return callerPackage;
        }
    }
}
