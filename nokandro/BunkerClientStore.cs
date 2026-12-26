using Android.Content;
using System.Text.Json;

namespace nokandro
{
    /// <summary>
    /// Persists bunker:// paired clients (names, permissions).
    /// Amber-style long-lived pairing.
    /// </summary>
    public sealed class BunkerClientStore
    {
        private const string PrefsName = "nokandro_prefs";
        private const string KeyClientsJson = "pref_bunker_clients_json";
        private const string KeyAuthorized = "pref_bunker_authorized";
        private const string KeyLegacyPending = "pref_bunker_pending";
        private const string KeyLegacyRequireApproval = "pref_bunker_require_approval";
        private const string KeyNostrConnectClients = "pref_nc_clients";

        private readonly Context _context;
        private readonly ISharedPreferences _prefs;

        public BunkerClientStore(Context context)
        {
            _context = context;
            _prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)
                ?? throw new InvalidOperationException("SharedPreferences unavailable");
        }

        /// <summary>Pubkeys from persisted nostrconnect:// URIs (not bunker:// clients).</summary>
        public static HashSet<string> LoadNostrConnectClientPubkeys(Context context)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var raw = prefs?.GetString(KeyNostrConnectClients, "") ?? "";
                foreach (var uri in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (NostrConnectUri.TryParse(uri, out var parsed) && parsed != null)
                        set.Add(Normalize(parsed.ClientPubkey));
                }
            }
            catch { }
            return set;
        }

        /// <summary>Permissions from persisted nostrconnect:// URIs.</summary>
        public static string? LoadNostrConnectClientPerms(Context context, string pubkey)
        {
            try
            {
                var norm = Normalize(pubkey);
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var raw = prefs?.GetString(KeyNostrConnectClients, "") ?? "";
                foreach (var uri in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (NostrConnectUri.TryParse(uri, out var parsed) && parsed != null && Normalize(parsed.ClientPubkey) == norm)
                        return parsed.Perms;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Removes a nostrconnect:// client URI (and optional legacy name mapping) from SharedPreferences.</summary>
        public static void RemovePersistedNostrConnectClient(Context context, string clientPubkey)
        {
            if (string.IsNullOrWhiteSpace(clientPubkey)) return;
            try
            {
                var norm = Normalize(clientPubkey);
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var edit = prefs?.Edit();
                if (prefs == null || edit == null) return;

                var existing = prefs.GetString(KeyNostrConnectClients, "") ?? "";
                if (!string.IsNullOrEmpty(existing))
                {
                    var list = new List<string>(existing.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                    var removedCount = list.RemoveAll(u =>
                        NostrConnectUri.TryParse(u, out var p) && p != null && Normalize(p.ClientPubkey) == norm);
                    if (removedCount > 0)
                        edit.PutString(KeyNostrConnectClients, string.Join('\n', list));
                }

                var rawNames = prefs.GetString(SettingsRepository.PREF_NC_NAMES, "") ?? "";
                if (!string.IsNullOrEmpty(rawNames))
                {
                    var nameLines = new List<string>(rawNames.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                    var removedNames = nameLines.RemoveAll(line =>
                    {
                        var eq = line.IndexOf('=');
                        return eq > 0 && string.Equals(line[..eq].Trim(), norm, StringComparison.OrdinalIgnoreCase);
                    });
                    if (removedNames > 0)
                        edit.PutString(SettingsRepository.PREF_NC_NAMES, string.Join('\n', nameLines));
                }

                edit.Apply();
            }
            catch { }
        }

        /// <summary>Authorized bunker:// clients only (excludes nostrconnect://).</summary>
        public IReadOnlyCollection<string> GetBunkerAuthorized(Context context)
        {
            var ncSet = LoadNostrConnectClientPubkeys(context);
            return GetAuthorizedSet()
                .Where(pk => !ncSet.Contains(pk))
                .ToList();
        }

        public bool IsAuthorized(string pubkey)
        {
            var norm = Normalize(pubkey);
            if (GetAuthorizedSet().Contains(norm)) return true;
            return LoadNostrConnectClientPubkeys(_context).Contains(norm);
        }

        public IReadOnlyCollection<string> GetAuthorized() => GetAuthorizedSet();

        public void Authorize(string pubkey, string? perms = null, string? name = null)
        {
            pubkey = Normalize(pubkey);
            var set = GetAuthorizedSet();
            set.Add(pubkey);
            SaveAuthorizedSet(set);

            UpdateClientRecord(pubkey, name, perms);
        }

        private static readonly object _clientsLock = new();

        public void Revoke(string pubkey)
        {
            pubkey = Normalize(pubkey);
            var set = GetAuthorizedSet();
            var removed = set.Remove(pubkey);
            if (removed)
            {
                SaveAuthorizedSet(set);
            }

            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (data.Clients.Remove(pubkey))
                {
                    SaveClientsRoot(data);
                }
            }
        }

        public string? GetName(string pubkey)
        {
            var rec = GetRecord(Normalize(pubkey));
            return rec?.Name;
        }

        public void SetName(string pubkey, string? name)
        {
            pubkey = Normalize(pubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                rec.Name = name;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public string? GetPermsString(string pubkey)
        {
            var norm = Normalize(pubkey);
            var recPerms = GetRecord(norm)?.Perms;
            if (!string.IsNullOrEmpty(recPerms)) return recPerms;
            return LoadNostrConnectClientPerms(_context, norm);
        }

        public Nip46Permissions? GetPermissions(string pubkey)
        {
            var perms = GetPermsString(pubkey);
            return Nip46Permissions.Parse(perms);
        }

        public void SetPermissions(string pubkey, string? perms)
        {
            UpdateClientRecord(Normalize(pubkey), null, perms);
        }

        public HashSet<int> GetAlwaysAllowedSensitiveKinds(string pubkey)
        {
            var result = new HashSet<int>();
            if (string.IsNullOrEmpty(pubkey)) return result;
            var rec = GetRecord(Normalize(pubkey));
            if (rec?.AlwaysAllowedSensitiveKinds == null) return result;
            foreach (var k in rec.AlwaysAllowedSensitiveKinds)
                result.Add(k);
            return result;
        }

        public bool IsSensitiveKindAlwaysAllowed(string pubkey, int kind)
        {
            if (string.IsNullOrEmpty(pubkey)) return false;
            var rec = GetRecord(Normalize(pubkey));
            return rec?.AlwaysAllowedSensitiveKinds?.Contains(kind) == true;
        }

        public void SetSensitiveKindAlwaysAllowed(string pubkey, int kind, bool allowed)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            pubkey = Normalize(pubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    if (!allowed) return;
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }

                var set = rec.AlwaysAllowedSensitiveKinds != null
                    ? new HashSet<int>(rec.AlwaysAllowedSensitiveKinds)
                    : new HashSet<int>();
                var changed = allowed ? set.Add(kind) : set.Remove(kind);
                if (!changed) return;

                rec.AlwaysAllowedSensitiveKinds = set.Count > 0 ? set.OrderBy(k => k).ToList() : null;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public void SetAlwaysAllowedSensitiveKinds(string pubkey, IEnumerable<int> kinds)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            pubkey = Normalize(pubkey);
            var normalized = kinds.Distinct().OrderBy(k => k).ToList();
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    if (normalized.Count == 0) return;
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }

                rec.AlwaysAllowedSensitiveKinds = normalized.Count > 0 ? normalized : null;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public (string? url, string? image) GetClientMetadata(string pubkey)
        {
            var rec = GetRecord(Normalize(pubkey));
            if (rec == null) return (null, null);
            return (rec.Url, rec.Image);
        }

        public void SetClientMetadata(string pubkey, Nip46ClientMetadata metadata)
        {
            if (string.IsNullOrEmpty(pubkey) || metadata == null) return;
            pubkey = Normalize(pubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                else if (rec.CreatedAt == 0)
                {
                    rec.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                var changed = false;
                if (string.IsNullOrWhiteSpace(rec.Name) && !string.IsNullOrWhiteSpace(metadata.Name))
                {
                    rec.Name = metadata.Name;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(metadata.Url) && !string.Equals(rec.Url, metadata.Url, StringComparison.Ordinal))
                {
                    rec.Url = metadata.Url;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(metadata.Image) && !string.Equals(rec.Image, metadata.Image, StringComparison.Ordinal))
                {
                    rec.Image = metadata.Image;
                    changed = true;
                }

                if (changed || !data.Clients.ContainsKey(pubkey))
                {
                    data.Clients[pubkey] = rec;
                    SaveClientsRoot(data);
                }
            }
        }

        public void RecordActivity(string pubkey, string methodSummary)
        {
            pubkey = Normalize(pubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                else if (rec.CreatedAt == 0)
                {
                    rec.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                rec.LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                rec.LastMethod = methodSummary;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public (long lastUsedAt, string? lastMethod, long createdAt) GetActivity(string pubkey)
        {
            var rec = GetRecord(Normalize(pubkey));
            if (rec == null) return (0, null, 0);
            return (rec.LastUsedAt, rec.LastMethod, rec.CreatedAt);
        }

        public bool IsRelaysSwitched(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return false;
            var rec = GetRecord(Normalize(pubkey));
            return rec?.RelaysSwitched == true;
        }

        public string[]? GetSwitchedRelays(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return null;
            var rec = GetRecord(Normalize(pubkey));
            if (rec?.RelaysSwitched != true || rec.SwitchedRelays == null || rec.SwitchedRelays.Count == 0)
                return null;
            return rec.SwitchedRelays
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .ToArray();
        }

        public void SetRelaysSwitched(string pubkey, bool switched, IEnumerable<string>? switchedRelays = null)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            pubkey = Normalize(pubkey);
            var normalizedRelays = switched && switchedRelays != null
                ? NostrBunker.ParseRelayList(string.Join(",", switchedRelays)).ToList()
                : null;
            if (normalizedRelays != null && normalizedRelays.Count == 0)
                normalizedRelays = null;

            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    if (!switched) return;
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }

                var relaysUnchanged = (rec.SwitchedRelays == null && normalizedRelays == null)
                    || (rec.SwitchedRelays != null && normalizedRelays != null && SettingsRepository.AreRelayListsEqual(rec.SwitchedRelays, normalizedRelays));
                if (rec.RelaysSwitched == switched && relaysUnchanged) return;

                rec.RelaysSwitched = switched;
                rec.SwitchedRelays = switched ? normalizedRelays : null;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public string? GetTransportPubkey(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return null;
            var val = GetRecord(Normalize(pubkey))?.TransportPubkey;
            return string.IsNullOrWhiteSpace(val) ? null : Normalize(val);
        }

        public void SetTransportPubkey(string pubkey, string? transportPubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            pubkey = Normalize(pubkey);
            var normalizedTransport = string.IsNullOrWhiteSpace(transportPubkey) ? null : Normalize(transportPubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    if (normalizedTransport == null) return;
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                else if (rec.CreatedAt == 0)
                {
                    rec.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                if (string.Equals(rec.TransportPubkey, normalizedTransport, StringComparison.OrdinalIgnoreCase))
                    return;

                rec.TransportPubkey = normalizedTransport;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public void RecordPairing(string pubkey, string? name = null)
        {
            pubkey = Normalize(pubkey);
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                else if (rec.CreatedAt == 0)
                {
                    rec.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                if (!string.IsNullOrEmpty(name))
                    rec.Name = name;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        public static string FormatRelativeTime(long unixSeconds)
        {
            if (unixSeconds <= 0) return "never";
            var diff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSeconds;
            if (diff < 0) diff = 0;

            if (diff < 60) return "just now";
            var mins = diff / 60;
            if (mins < 60) return $"{mins}m ago";
            var hours = mins / 60;
            if (hours < 24) return $"{hours}h ago";
            var days = hours / 24;
            if (days < 30) return $"{days}d ago";
            var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
            return dt.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        }

        public void ClearAllPairings()
        {
            _prefs.Edit()?
                .Remove(KeyAuthorized)
                .Remove(KeyLegacyPending)
                .Remove(KeyLegacyRequireApproval)
                .Remove(KeyClientsJson)
                ?.Apply();
        }

        private void UpdateClientRecord(string pubkey, string? name, string? perms)
        {
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                if (!data.Clients.TryGetValue(pubkey, out var rec))
                {
                    rec = new ClientRecord
                    {
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                }
                else if (rec.CreatedAt == 0)
                {
                    rec.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                if (name != null) rec.Name = name;
                if (perms != null) rec.Perms = perms;
                data.Clients[pubkey] = rec;
                SaveClientsRoot(data);
            }
        }

        private ClientRecord? GetRecord(string pubkey)
        {
            lock (_clientsLock)
            {
                var data = LoadClientsRoot();
                return data.Clients.TryGetValue(pubkey, out var rec) ? rec : null;
            }
        }

        private ClientsRoot LoadClientsRoot()
        {
            try
            {
                var json = _prefs.GetString(KeyClientsJson, null);
                if (string.IsNullOrEmpty(json)) return new ClientsRoot();
                return JsonSerializer.Deserialize<ClientsRoot>(json) ?? new ClientsRoot();
            }
            catch
            {
                return new ClientsRoot();
            }
        }

        private void SaveClientsRoot(ClientsRoot data)
        {
            _prefs.Edit()?.PutString(KeyClientsJson, JsonSerializer.Serialize(data))?.Apply();
        }

        private HashSet<string> ReadAuthorizedSetFromPrefs()
        {
            var raw = _prefs.GetString(KeyAuthorized, "") ?? "";
            return new HashSet<string>(
                raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        private HashSet<string> GetAuthorizedSet()
        {
            var set = ReadAuthorizedSetFromPrefs();

            if (set.Count == 0)
            {
                var data = LoadClientsRoot();
                if (data.Clients.Count > 0)
                {
                    foreach (var pk in data.Clients.Keys)
                    {
                        if (!string.IsNullOrEmpty(pk))
                            set.Add(Normalize(pk));
                    }
                    if (set.Count > 0)
                        SaveAuthorizedSet(set);
                }
            }

            return set;
        }

        private void SaveAuthorizedSet(HashSet<string> set) =>
            _prefs.Edit()?.PutString(KeyAuthorized, string.Join(",", set))?.Apply();

        private static string Normalize(string pubkey) => pubkey.Trim().ToLowerInvariant();

        private sealed class ClientsRoot
        {
            public Dictionary<string, ClientRecord> Clients { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ClientRecord
        {
            public string? Name { get; set; }
            public string? Perms { get; set; }
            public string? Url { get; set; }
            public string? Image { get; set; }
            public long CreatedAt { get; set; }
            public long LastUsedAt { get; set; }
            public string? LastMethod { get; set; }
            public bool RelaysSwitched { get; set; }
            public List<string>? SwitchedRelays { get; set; }
            public List<int>? AlwaysAllowedSensitiveKinds { get; set; }
            public string? TransportPubkey { get; set; }
        }
    }
}
