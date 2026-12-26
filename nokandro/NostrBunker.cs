using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace nokandro
{
    /// <summary>
    /// NIP-46 bunker:// remote signer with Amber-style persistent client pairing.
    /// </summary>
    public sealed class NostrBunker
    {
        private const string TAG = "NostrBunker";
        public static readonly string[] DefaultRelays = ["wss://ephemeral.snowflare.cc/", "wss://relay.nip46.com/", "wss://nrs.primal.net/"];

        private readonly List<NostrWebSocketClient> _wsClients = [];
        private CancellationTokenSource? _cts;
        private readonly byte[] _userPrivKey;
        private readonly string _userPubkeyHex;
        private readonly byte[] _transportPrivKey;
        private readonly string _transportPubkeyHex;
        private readonly bool _usesSeparatedTransportKey;
        private readonly string[] _relays;
        private string _secret;
        private readonly Nip46Handler _handler;
        private readonly Nip46Handler? _legacyHandler;
        private readonly object _authLock = new();
        private readonly HashSet<string> _authorizedClients;
        private readonly HashSet<string> _legacyAuthorizedClients;
        private readonly BunkerOptions? _options;
        private readonly Nip46EventDeduplicator _eventDeduplicator;

        public bool IsRunning { get; private set; }
        private int _connectedCount;
        public int ConnectedClientCount => _connectedCount;
        public string BunkerUri => Nip46Json.BuildBunkerUri(_transportPubkeyHex, _relays, _secret);
        public string TransportPubkeyHex => _transportPubkeyHex;
        public bool UsesSeparatedTransportKey => _usesSeparatedTransportKey;
        public string[] Relays => [.. _relays];
        public string CurrentSecret => _secret;

        public event Action<string>? OnLog;
        /// <summary>Newly paired client (first connect).</summary>
        public event Action<string>? OnClientAuthorized;
        /// <summary>Known client reconnected.</summary>
        public event Action<string>? OnClientReconnected;
        /// <summary>Client logged out via NIP-46 logout method.</summary>
        public event Action<string>? OnClientLoggedOut;
        /// <summary>Client activity performed (pubkey, method summary).</summary>
        public event Action<string, string>? OnActivity;

        public static string[] ParseRelayList(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                var norm = part.TrimEnd('/');
                if (seen.Add(norm))
                    list.Add(part);
            }
            return [.. list];
        }

        public IReadOnlyCollection<string> GetAuthorizedClientPubkeys()
        {
            lock (_authLock)
            {
                if (_legacyAuthorizedClients.Count == 0) return [.. _authorizedClients];
                var combined = new HashSet<string>(_authorizedClients, StringComparer.OrdinalIgnoreCase);
                combined.UnionWith(_legacyAuthorizedClients);
                return [.. combined];
            }
        }

        public void AddAuthorizedClient(string pubkey, Nip46Permissions? perms = null)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            lock (_authLock) { _authorizedClients.Add(pubkey); }
            _handler.MarkConnected(pubkey);
            if (perms != null)
                _handler.SetPermissions(pubkey, perms);
            Log($"Authorized client added: {pubkey[..Math.Min(12, pubkey.Length)]}...");
        }

        public void RemoveAuthorizedClient(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            lock (_authLock)
            {
                _authorizedClients.Remove(pubkey);
                _legacyAuthorizedClients.Remove(pubkey);
            }
            var removed = _handler.DisconnectClient(pubkey);
            if (_legacyHandler != null && _legacyHandler.DisconnectClient(pubkey))
                removed = true;
            if (removed)
                _connectedCount = Math.Max(0, _connectedCount - 1);
            Log($"Authorized client removed: {pubkey[..Math.Min(12, pubkey.Length)]}...");
        }

        /// <summary>Rotates the global bunker secret; returns the new secret.</summary>
        public string RotateGlobalSecret()
        {
            _secret = GenerateSecret();
            Log("Bunker global secret rotated");
            return _secret;
        }

        public static string GenerateBunkerSecret() => GenerateSecret();

        public NostrBunker(byte[] privKey, string relay, string? secret = null, IEnumerable<string>? authorizedClients = null, BunkerOptions? options = null)
            : this(privKey, ParseRelayList(relay), secret, authorizedClients, options)
        {
        }

        public NostrBunker(byte[] privKey, string[] relays, string? secret = null, IEnumerable<string>? authorizedClients = null, BunkerOptions? options = null)
        {
            _userPrivKey = privKey;
            _options = options;

            var parsedRelays = new List<string>();
            var seenRelays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (relays != null)
            {
                foreach (var entry in relays)
                {
                    foreach (var r in ParseRelayList(entry))
                    {
                        if (seenRelays.Add(r.TrimEnd('/')))
                            parsedRelays.Add(r);
                    }
                }
            }
            _relays = parsedRelays.Count > 0 ? [.. parsedRelays] : [.. DefaultRelays];

            _authorizedClients = authorizedClients != null
                ? new HashSet<string>(authorizedClients, StringComparer.OrdinalIgnoreCase)
                : [];

            var pubBytes = NostrCrypto.GetPublicKey(privKey);
            _userPubkeyHex = BitConverter.ToString(pubBytes).Replace("-", "").ToLowerInvariant();

            if (options?.TransportPrivKey != null && options.TransportPrivKey.Length == 32)
            {
                _transportPrivKey = options.TransportPrivKey;
                _transportPubkeyHex = Nip46Json.BytesToHex(NostrCrypto.GetPublicKey(options.TransportPrivKey));
            }
            else
            {
                _transportPrivKey = _userPrivKey;
                _transportPubkeyHex = _userPubkeyHex;
            }
            _usesSeparatedTransportKey = !string.Equals(_transportPubkeyHex, _userPubkeyHex, StringComparison.OrdinalIgnoreCase);

            _legacyAuthorizedClients = (_usesSeparatedTransportKey && options?.LegacyAuthorizedClients != null)
                ? new HashSet<string>(options.LegacyAuthorizedClients.Where(pk => !string.IsNullOrWhiteSpace(pk)), StringComparer.OrdinalIgnoreCase)
                : [];

            _secret = !string.IsNullOrEmpty(secret) ? secret : GenerateSecret();
            _eventDeduplicator = options?.EventDeduplicator ?? new Nip46EventDeduplicator(1000);
            _handler = new Nip46Handler(
                _userPrivKey,
                _userPubkeyHex,
                _relays,
                approveSignEventAsync: _options?.ApproveSignEventAsync,
                transportPrivKey: _transportPrivKey,
                transportPubkeyHex: _transportPubkeyHex);
            _handler.OnActivity += (pk, summary) => OnActivity?.Invoke(pk, summary);

            foreach (var pk in _authorizedClients)
            {
                _handler.MarkConnected(pk);
                var perms = _options?.GetPermissions?.Invoke(pk);
                if (perms != null)
                    _handler.SetPermissions(pk, perms);
            }

            if (_usesSeparatedTransportKey && _legacyAuthorizedClients.Count > 0)
            {
                _legacyHandler = new Nip46Handler(
                    _userPrivKey,
                    _userPubkeyHex,
                    _relays,
                    approveSignEventAsync: _options?.ApproveSignEventAsync);
                _legacyHandler.OnActivity += (pk, summary) => OnActivity?.Invoke(pk, summary);
                foreach (var pk in _legacyAuthorizedClients)
                {
                    _legacyHandler.MarkConnected(pk);
                    var perms = _options?.GetPermissions?.Invoke(pk);
                    if (perms != null)
                        _legacyHandler.SetPermissions(pk, perms);
                }
            }
        }

        private static string GenerateSecret()
        {
            var secretBytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(secretBytes);
            return BitConverter.ToString(secretBytes).Replace("-", "").ToLowerInvariant();
        }

        public void Start()
        {
            if (IsRunning) return;
            IsRunning = true;
            _cts = new CancellationTokenSource();
            Task.Run(() => RunAsync(_cts.Token));
        }

        public void Stop()
        {
            IsRunning = false;
            try { _cts?.Cancel(); } catch { }
            StopAllClients();
            _handler.DisconnectAll();
            _legacyHandler?.DisconnectAll();
            _connectedCount = 0;
        }

        private void StopAllClients()
        {
            List<NostrWebSocketClient> clients;
            lock (_wsClients)
            {
                clients = [.. _wsClients];
                _wsClients.Clear();
            }
            foreach (var client in clients)
            {
                try { client.Stop(); client.Dispose(); } catch { }
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var relayDesc = _relays.Length == 1 ? _relays[0] : $"{_relays.Length} relays";
            if (_usesSeparatedTransportKey)
            {
                var legacySuffix = _legacyHandler != null ? $", legacy fallback: {_legacyAuthorizedClients.Count}" : "";
                Log($"Bunker starting ({relayDesc}, separated transport: {_transportPubkeyHex[..12]}...{legacySuffix})...");
            }
            else
            {
                Log($"Bunker starting ({relayDesc})...");
            }

            StopAllClients();
            var created = new List<NostrWebSocketClient>(_relays.Length);
            foreach (var relay in _relays)
            {
                var r = relay;
                var tag = _relays.Length == 1 ? "NostrBunker" : $"NostrBunker_{r.GetHashCode():x}";
                var client = new NostrWebSocketClient(r, tag);
                client.OnMessageReceived += async msg =>
                {
                    try { await HandleRawMessage(msg, ct); }
                    catch (System.OperationCanceledException) { }
                    catch (Exception ex) { Log("HandleRawMessage error: " + ex.Message); }
                };
                client.OnStateChanged += async state =>
                {
                    if (state == WebSocketState.Open)
                    {
                        Log(_relays.Length == 1 ? "Connected to relay" : $"Connected to {r}");
                        var subId = _relays.Length == 1 ? "bunker" : "bunker_" + r.GetHashCode().ToString("x");
                        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
                        var pFilter = _legacyHandler != null
                            ? $"[\"{_transportPubkeyHex}\",\"{_userPubkeyHex}\"]"
                            : $"[\"{_transportPubkeyHex}\"]";
                        var reqJson = $"[\"REQ\",\"{subId}\",{{\"kinds\":[24133],\"#p\":{pFilter},\"since\":{since}}}]";
                        await client.SendTextAsync(reqJson, ct);
                        Log(_relays.Length == 1 ? "Subscribed (kind:24133)" : $"Subscribed (kind:24133) on {r}");
                    }
                };
                client.OnLog += msg => Log(msg);
                created.Add(client);
            }

            bool canceled;
            lock (_wsClients)
            {
                canceled = ct.IsCancellationRequested;
                if (!canceled)
                    _wsClients.AddRange(created);
            }

            if (canceled)
            {
                foreach (var client in created)
                {
                    try { client.Stop(); client.Dispose(); } catch { }
                }
                IsRunning = false;
                Log("Bunker stopped");
                return;
            }

            foreach (var client in created)
            {
                client.Start();
            }

            try
            {
                await Task.Delay(-1, ct);
            }
            catch (System.OperationCanceledException) { }
            finally
            {
                StopAllClients();
            }

            IsRunning = false;
            Log("Bunker stopped");
        }

        private async Task HandleRawMessage(string data, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2) return;

            var type = root[0].GetString();
            if (type == "OK")
            {
                try
                {
                    if (root.GetArrayLength() >= 3 && !root[2].GetBoolean())
                        Log($"Relay rejected: {(root.GetArrayLength() >= 4 ? root[3].GetString() : "")}");
                }
                catch { }
                return;
            }

            if (type == "NOTICE")
            {
                try { Log($"Notice: {(root.GetArrayLength() >= 2 ? root[1].GetString() : "")}"); } catch { }
                return;
            }

            if (type != "EVENT" || root.GetArrayLength() < 3) return;

            var ev = root[2];
            if (!ev.TryGetProperty("kind", out var kEl) || kEl.GetInt32() != 24133) return;

            if (!ev.TryGetProperty("pubkey", out var pkEl)) return;
            var senderPubkey = pkEl.GetString();
            if (string.IsNullOrEmpty(senderPubkey)) return;

            if (_options?.ShouldIgnoreClient?.Invoke(senderPubkey) == true)
                return;

            Nip46Handler targetHandler;
            Func<string, JsonElement, string> connectHandler;
            if (EventTargetsPubkey(ev, _transportPubkeyHex))
            {
                targetHandler = _handler;
                connectHandler = HandleConnect;
            }
            else if (_legacyHandler != null && EventTargetsPubkey(ev, _userPubkeyHex))
            {
                // Stay completely silent for unknown clients on user pubkey (avoids interfering with Amber/Clave).
                if (!IsKnownLegacyClient(senderPubkey))
                    return;
                targetHandler = _legacyHandler;
                connectHandler = HandleLegacyConnect;
            }
            else
            {
                return;
            }

            if (!Nip46Json.VerifyEventSignature(ev))
            {
                Log($"Ignored NIP-46 event with invalid id/sig from {senderPubkey[..Math.Min(12, senderPubkey.Length)]}...");
                return;
            }

            if (ev.TryGetProperty("id", out var evIdEl))
            {
                var evId = evIdEl.GetString();
                if (!string.IsNullOrEmpty(evId) && !_eventDeduplicator.TryMarkProcessed(evId))
                    return;
            }

            if (!ev.TryGetProperty("content", out var contentEl)) return;
            var encryptedContent = contentEl.GetString();
            if (string.IsNullOrEmpty(encryptedContent)) return;

            try
            {
                var (sent, method, ok, err, ignored) = await targetHandler.ProcessRequestAsync(
                    senderPubkey,
                    encryptedContent,
                    SendTextAsync,
                    ct,
                    connectHandler);

                if (ignored)
                {
                    Log($"{method} → ignored ({err})");
                    return;
                }

                Log($"{method} → {(ok ? "OK" : "ERR: " + err)}");
                if (!sent) Log($"Failed to send {method} response (WebSocket not open)");

                if (ok && method == "logout")
                {
                    HandleClientLoggedOut(senderPubkey);
                }
            }
            catch (Exception ex)
            {
                Log($"NIP-46 request failed: {ex.Message}");
            }
        }

        private void HandleClientLoggedOut(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return;
            bool wasKnown;
            lock (_authLock)
            {
                wasKnown = _authorizedClients.Remove(pubkey);
                if (_legacyAuthorizedClients.Remove(pubkey))
                    wasKnown = true;
            }
            _handler.DisconnectClient(pubkey);
            _legacyHandler?.DisconnectClient(pubkey);
            if (wasKnown)
                _connectedCount = Math.Max(0, _connectedCount - 1);
            Log($"Client logged out (removed): {pubkey[..Math.Min(12, pubkey.Length)]}...");
            _options?.OnClientLoggedOut?.Invoke(pubkey);
            OnClientLoggedOut?.Invoke(pubkey);
        }

        private static bool EventTargetsPubkey(JsonElement ev, string pubkeyHex)
        {
            if (!ev.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var tag in tags.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.Array
                    && tag.GetArrayLength() >= 2
                    && tag[0].ValueKind == JsonValueKind.String
                    && tag[0].GetString() == "p"
                    && tag[1].ValueKind == JsonValueKind.String
                    && string.Equals(tag[1].GetString(), pubkeyHex, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsKnownLegacyClient(string senderPubkey)
        {
            lock (_authLock)
            {
                return _legacyAuthorizedClients.Contains(senderPubkey);
            }
        }

        private string HandleLegacyConnect(string senderPubkey, JsonElement paramsArr)
        {
            if (!IsKnownLegacyClient(senderPubkey))
                throw new Nip46IgnoreRequestException("unknown legacy client");

            if (!ParamsHasExpectedSignerPubkey(paramsArr, _userPubkeyHex))
                throw new UnauthorizedAccessException("invalid remote-signer-pubkey");

            Log($"Legacy client reconnecting: {senderPubkey[..Math.Min(12, senderPubkey.Length)]}...");

            // Preserve stored permissions on reconnect; do not allow silent permission escalation.
            var storedPerms = _options?.GetPermissions?.Invoke(senderPubkey);
            _legacyHandler?.SetPermissions(senderPubkey, storedPerms);

            var clientMeta = Nip46ClientMetadata.FromConnectParams(paramsArr);
            if (clientMeta != null)
            {
                _options?.SaveClientMetadata?.Invoke(senderPubkey, clientMeta);
            }

            if (_legacyHandler != null && !_legacyHandler.IsClientConnected(senderPubkey))
                _connectedCount++;
            _legacyHandler?.MarkConnected(senderPubkey);

            _options?.OnClientPaired?.Invoke(senderPubkey, null, false);
            OnClientReconnected?.Invoke(senderPubkey);

            Log($"Legacy client connected: {senderPubkey[..Math.Min(12, senderPubkey.Length)]}... (total: {_connectedCount})");
            return "ack";
        }

        private string HandleConnect(string senderPubkey, JsonElement paramsArr)
        {
            var isNew = !IsKnownClient(senderPubkey);

            if (!ParamsHasExpectedSignerPubkey(paramsArr, _transportPubkeyHex))
            {
                if (isNew)
                    throw new Nip46IgnoreRequestException("remote-signer-pubkey mismatch");
                throw new UnauthorizedAccessException("invalid remote-signer-pubkey");
            }

            if (isNew)
            {
                if (!ParamsHasSecretAtPosition1(paramsArr, _secret))
                    throw new Nip46IgnoreRequestException("invalid or expired secret");
                Log($"New client auto-authorized: {senderPubkey[..12]}...");
            }
            else
            {
                Log($"Known client reconnecting: {senderPubkey[..12]}... (secret check skipped)");
            }

            string? permsStrForNew = null;
            if (isNew)
            {
                permsStrForNew = Nip46Permissions.ExtractPermsString(paramsArr);
                var connectPerms = Nip46Permissions.Parse(permsStrForNew);
                if (connectPerms != null)
                {
                    _options?.SavePermissions?.Invoke(senderPubkey, permsStrForNew);
                }
                _handler.SetPermissions(senderPubkey, connectPerms);
            }
            else
            {
                // Preserve stored permissions on reconnect; do not allow silent permission escalation.
                var storedPerms = _options?.GetPermissions?.Invoke(senderPubkey);
                _handler.SetPermissions(senderPubkey, storedPerms);
            }

            var clientMeta = Nip46ClientMetadata.FromConnectParams(paramsArr);
            if (clientMeta != null)
            {
                _options?.SaveClientMetadata?.Invoke(senderPubkey, clientMeta);
            }

            if (!_handler.IsClientConnected(senderPubkey))
                _connectedCount++;
            _handler.MarkConnected(senderPubkey);
            lock (_authLock) { _authorizedClients.Add(senderPubkey); }

            if (isNew)
            {
                Log($"New client paired: {senderPubkey[..12]}...");
                _options?.OnClientPaired?.Invoke(senderPubkey, permsStrForNew, true);
                OnClientAuthorized?.Invoke(senderPubkey);
            }
            else
            {
                _options?.OnClientPaired?.Invoke(senderPubkey, null, false);
                OnClientReconnected?.Invoke(senderPubkey);
            }

            Log($"Client connected: {senderPubkey[..12]}... (total: {_connectedCount})");
            return "ack";
        }

        private bool IsKnownClient(string senderPubkey)
        {
            lock (_authLock)
            {
                if (_authorizedClients.Contains(senderPubkey)) return true;
            }
            return _options?.IsAuthorized?.Invoke(senderPubkey) == true;
        }

        private static bool ParamsHasExpectedSignerPubkey(JsonElement paramsArr, string expectedPubkeyHex)
        {
            if (paramsArr.ValueKind != JsonValueKind.Array || paramsArr.GetArrayLength() < 1)
                return false;
            var el = paramsArr[0];
            if (el.ValueKind != JsonValueKind.String) return false;
            var provided = el.GetString()?.Trim();
            return !string.IsNullOrEmpty(provided)
                && string.Equals(provided, expectedPubkeyHex, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ParamsHasSecretAtPosition1(JsonElement paramsArr, string secret)
        {
            if (paramsArr.ValueKind != JsonValueKind.Array || paramsArr.GetArrayLength() < 2)
                return false;
            var el = paramsArr[1];
            return el.ValueKind == JsonValueKind.String
                && string.Equals(el.GetString(), secret, StringComparison.Ordinal);
        }

        private async Task<bool> SendTextAsync(string text, CancellationToken ct)
        {
            List<NostrWebSocketClient> clients;
            lock (_wsClients) { clients = [.. _wsClients]; }
            var anySent = false;
            foreach (var client in clients)
            {
                try
                {
                    if (await client.SendTextAsync(text, ct))
                        anySent = true;
                }
                catch { }
            }
            return anySent;
        }

        public void DisconnectAllClients()
        {
            _handler.DisconnectAll();
            _legacyHandler?.DisconnectAll();
            _connectedCount = 0;
            Log("All clients disconnected");
        }

        public void ReconnectAll(string reason = "network change")
        {
            if (!IsRunning) return;
            List<NostrWebSocketClient> clients;
            lock (_wsClients) { clients = [.. _wsClients]; }
            foreach (var client in clients)
            {
                try { client.ReconnectNow(reason); } catch { }
            }
        }

        private void Log(string msg)
        {
            AppLog.D(TAG, msg);
            OnLog?.Invoke(msg);
        }
    }
}
