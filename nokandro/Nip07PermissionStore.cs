using Android.Content;
using System;
using System.Collections.Generic;
using System.Linq;

namespace nokandro
{
    /// <summary>
    /// Stores per-origin NIP-07 browser permissions (grant/reject) in SharedPreferences.
    /// Uses '|' delimiter because origins contain 'https://' and optional ':port'.
    /// Sensitive event kinds (0, 3, 10000, 10002) never inherit a wildcard 'signEvent' grant.
    /// </summary>
    internal static class Nip07PermissionStore
    {
        public const string ACTION_NIP07_PERMISSIONS_CHANGED = "nokandro.ACTION_NIP07_PERMISSIONS_CHANGED";

        private const string PrefsName = "nip07_permissions";
        private const string PrefixGrant = "grant|";
        private const string PrefixReject = "reject|";

        public static string? NormalizeOrigin(string? urlOrOrigin)
        {
            if (string.IsNullOrWhiteSpace(urlOrOrigin)) return null;
            try
            {
                if (!Uri.TryCreate(urlOrOrigin.Trim(), UriKind.Absolute, out var uri))
                    return null;

                var scheme = uri.Scheme.ToLowerInvariant();
                var host = uri.Host.ToLowerInvariant();
                if (string.IsNullOrEmpty(host)) return null;

                var isLocalhost = host == "localhost" || host == "127.0.0.1";
                if (scheme != "https" && !(scheme == "http" && isLocalhost))
                    return null;

                var portPart = uri.IsDefaultPort ? "" : $":{uri.Port}";
                return $"{scheme}://{host}{portPart}";
            }
            catch
            {
                return null;
            }
        }

        public static string FormatDisplayHost(string? urlOrOrigin)
        {
            if (string.IsNullOrWhiteSpace(urlOrOrigin)) return "";
            if (Uri.TryCreate(urlOrOrigin.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            {
                var host = uri.Host.ToLowerInvariant();
                return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
            }
            return urlOrOrigin.Trim();
        }

        private static string BuildMethodKey(string method, int? eventKind) =>
            method == "signEvent" && eventKind.HasValue ? $"signEvent:{eventKind.Value}" : method;

        public static bool IsAlwaysRejected(Context context, string origin, string method, int? eventKind = null)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null || string.IsNullOrWhiteSpace(method)) return false;

            var prefs = Prefs(context);
            if (prefs == null) return false;

            if (method == "signEvent" && eventKind.HasValue)
            {
                if (prefs.GetBoolean($"{PrefixReject}{norm}|signEvent:{eventKind.Value}", false))
                    return true;
                if (prefs.GetBoolean($"{PrefixReject}{norm}|signEvent", false))
                    return true;
                return false;
            }

            return prefs.GetBoolean($"{PrefixReject}{norm}|{method}", false);
        }

        public static bool HasPermission(Context context, string origin, string method, int? eventKind = null)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null || string.IsNullOrWhiteSpace(method)) return false;

            var prefs = Prefs(context);
            if (prefs == null) return false;

            if (method == "signEvent" && eventKind.HasValue)
            {
                if (prefs.GetBoolean($"{PrefixGrant}{norm}|signEvent:{eventKind.Value}", false))
                    return true;

                // Sensitive kinds (0, 3, 10000, 10002) require explicit per-kind approval.
                if (Nip46SensitiveKindGuard.IsSensitiveKind(eventKind.Value))
                    return false;

                return prefs.GetBoolean($"{PrefixGrant}{norm}|signEvent", false);
            }

            return prefs.GetBoolean($"{PrefixGrant}{norm}|{method}", false);
        }

        public static void Grant(Context context, string origin, string method, int? eventKind = null)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null || string.IsNullOrWhiteSpace(method)) return;

            var keyMethod = BuildMethodKey(method, eventKind);
            var edit = Prefs(context)?.Edit();
            if (edit == null) return;
            edit.Remove($"{PrefixReject}{norm}|{keyMethod}");
            edit.PutBoolean($"{PrefixGrant}{norm}|{keyMethod}", true);
            edit.Apply();
            NotifyChanged(context);
        }

        public static void SetAlwaysRejected(Context context, string origin, string method, int? eventKind = null)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null || string.IsNullOrWhiteSpace(method)) return;

            var keyMethod = BuildMethodKey(method, eventKind);
            var edit = Prefs(context)?.Edit();
            if (edit == null) return;
            edit.Remove($"{PrefixGrant}{norm}|{keyMethod}");
            edit.PutBoolean($"{PrefixReject}{norm}|{keyMethod}", true);
            edit.Apply();
            NotifyChanged(context);
        }

        public static bool HasAnyGrantForOrigin(Context context, string origin)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null) return false;
            var p = Prefs(context);
            var all = p?.All;
            if (all == null) return false;

            var prefix = $"{PrefixGrant}{norm}|";
            foreach (var kvp in all)
            {
                if (kvp.Key.StartsWith(prefix, StringComparison.Ordinal) && kvp.Value is bool val && val)
                    return true;
            }
            return false;
        }

        public static List<Nip07PermissionEntry> GetPermissionsForOrigin(Context context, string origin)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null) return [];
            return GetAllPermissions(context)
                .Where(e => string.Equals(e.Origin, norm, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => GetSortOrder(e.Method))
                .ThenBy(e => e.EventKind ?? -1)
                .ToList();
        }

        public static List<Nip07PermissionEntry> GetAllPermissions(Context context)
        {
            var list = new List<Nip07PermissionEntry>();
            var all = Prefs(context)?.All;
            if (all == null) return list;

            foreach (var kvp in all)
            {
                if (kvp.Value is not bool val || !val) continue;
                var key = kvp.Key;
                bool isGranted;
                string rem;
                if (key.StartsWith(PrefixGrant, StringComparison.Ordinal))
                {
                    isGranted = true;
                    rem = key[PrefixGrant.Length..];
                }
                else if (key.StartsWith(PrefixReject, StringComparison.Ordinal))
                {
                    isGranted = false;
                    rem = key[PrefixReject.Length..];
                }
                else
                {
                    continue;
                }

                var sep = rem.IndexOf('|');
                if (sep <= 0 || sep >= rem.Length - 1) continue;

                var origin = rem[..sep];
                var methodPart = rem[(sep + 1)..];
                var entry = new Nip07PermissionEntry
                {
                    RawKey = key,
                    Origin = origin,
                    IsGranted = isGranted
                };

                var colon = methodPart.IndexOf(':');
                if (colon > 0)
                {
                    entry.Method = methodPart[..colon];
                    if (int.TryParse(methodPart[(colon + 1)..], out var kind))
                        entry.EventKind = kind;
                }
                else
                {
                    entry.Method = methodPart;
                }

                list.Add(entry);
            }

            return list;
        }

        public static void DeletePermission(Context context, string rawKey)
        {
            if (string.IsNullOrEmpty(rawKey)) return;
            Prefs(context)?.Edit()?.Remove(rawKey)?.Apply();
            NotifyChanged(context);
        }

        public static void DeleteAllPermissionsForOrigin(Context context, string origin)
        {
            var norm = NormalizeOrigin(origin);
            if (norm == null) return;

            var p = Prefs(context);
            var all = p?.All;
            if (p == null || all == null) return;

            var edit = p.Edit();
            if (edit == null) return;

            var grantPrefix = $"{PrefixGrant}{norm}|";
            var rejectPrefix = $"{PrefixReject}{norm}|";
            var changed = false;
            foreach (var kvp in all)
            {
                if (kvp.Key.StartsWith(grantPrefix, StringComparison.Ordinal)
                    || kvp.Key.StartsWith(rejectPrefix, StringComparison.Ordinal))
                {
                    edit.Remove(kvp.Key);
                    changed = true;
                }
            }
            if (changed)
            {
                edit.Apply();
                NotifyChanged(context);
            }
        }

        public static int GetSortOrder(string method) => method switch
        {
            "getPublicKey" => 0,
            "getRelays" => 1,
            "signEvent" => 2,
            "nip04.encrypt" => 3,
            "nip04.decrypt" => 4,
            "nip44.encrypt" => 5,
            "nip44.decrypt" => 6,
            _ => 99
        };

        public static string FormatMethodLabel(string method, int? eventKind) => method switch
        {
            "getPublicKey" => "Read public key",
            "getRelays" => "Read relay list",
            "signEvent" => eventKind.HasValue
                ? $"Sign {Nip46SensitiveKindGuard.FormatKindTitle(eventKind.Value)}"
                : "Sign event",
            "nip04.encrypt" => "Encrypt (NIP-04)",
            "nip04.decrypt" => "Decrypt (NIP-04)",
            "nip44.encrypt" => "Encrypt (NIP-44)",
            "nip44.decrypt" => "Decrypt (NIP-44)",
            _ => method
        };

        private static ISharedPreferences? Prefs(Context context) =>
            context.GetSharedPreferences(PrefsName, FileCreationMode.Private);

        private static void NotifyChanged(Context context)
        {
            try
            {
                var intent = new Intent(ACTION_NIP07_PERMISSIONS_CHANGED);
                LocalBroadcast.SendBroadcast(context, intent);
            }
            catch { }
        }
    }

    internal sealed class Nip07PermissionEntry
    {
        public string RawKey { get; set; } = "";
        public string Origin { get; set; } = "";
        public string Method { get; set; } = "";
        public int? EventKind { get; set; }
        public bool IsGranted { get; set; }
    }
}
