using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace nokandro
{
    /// <summary>
    /// Parsed nostrconnect:// URI (NIP-46 client-initiated).
    /// </summary>
    public sealed class NostrConnectUri
    {
        public string ClientPubkey { get; }
        public string[] Relays { get; }
        public string Secret { get; }
        public string? Metadata { get; }
        public string? Name { get; }
        public string? Url { get; }
        public string? Image { get; }
        public string? Perms { get; }
        public string RawUri { get; }

        private NostrConnectUri(string clientPubkey, string[] relays, string secret, string? metadata, string? name, string? url, string? image, string? perms, string rawUri)
        {
            ClientPubkey = clientPubkey;
            Relays = relays;
            Secret = secret;
            Metadata = metadata;
            Name = name;
            Url = url;
            Image = image;
            Perms = perms;
            RawUri = rawUri;
        }

        public static bool TryParse(string uri, out NostrConnectUri? result)
        {
            result = null;
            if (string.IsNullOrEmpty(uri)) return false;

            uri = uri.Trim();
            if (!uri.StartsWith("nostrconnect://", StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                var withoutScheme = uri["nostrconnect://".Length..];
                var qIndex = withoutScheme.IndexOf('?');
                var clientPubkey = qIndex >= 0 ? withoutScheme[..qIndex] : withoutScheme;

                if (clientPubkey.Length != 64) return false;
                foreach (var c in clientPubkey)
                {
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                        return false;
                }
                clientPubkey = clientPubkey.ToLowerInvariant();

                var relays = new List<string>();
                string? secret = null;
                string? metadata = null;
                string? name = null;
                string? url = null;
                string? image = null;
                string? perms = null;

                if (qIndex >= 0)
                {
                    var qs = withoutScheme[(qIndex + 1)..];
                    foreach (var param in qs.Split('&'))
                    {
                        var eqIdx = param.IndexOf('=');
                        if (eqIdx < 0) continue;
                        var key = param[..eqIdx];
                        var rawVal = param[(eqIdx + 1)..];
                        var val = key is "name" or "metadata"
                            ? Uri.UnescapeDataString(rawVal.Replace('+', ' '))
                            : Uri.UnescapeDataString(rawVal);
                        switch (key)
                        {
                            case "relay":
                                if (!string.IsNullOrEmpty(val)) relays.Add(val);
                                break;
                            case "secret":
                                secret = val;
                                break;
                            case "metadata":
                                metadata = val;
                                break;
                            case "name":
                                if (!string.IsNullOrEmpty(val)) name = val;
                                break;
                            case "url":
                                if (!string.IsNullOrEmpty(val)) url = val;
                                break;
                            case "image":
                                if (!string.IsNullOrEmpty(val)) image = val;
                                break;
                            case "perms":
                                if (!string.IsNullOrEmpty(val)) perms = val;
                                break;
                        }
                    }
                }

                if (relays.Count == 0 || string.IsNullOrEmpty(secret))
                    return false;

                if (!string.IsNullOrWhiteSpace(metadata))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(metadata);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            var root = doc.RootElement;
                            if (string.IsNullOrEmpty(name))
                                name = TryGetJsonString(root, "name");
                            if (string.IsNullOrEmpty(url))
                                url = TryGetJsonString(root, "url");
                            if (string.IsNullOrEmpty(image))
                            {
                                image = TryGetJsonString(root, "image")
                                    ?? TryGetJsonString(root, "icon")
                                    ?? TryGetJsonString(root, "picture")
                                    ?? TryGetJsonString(root, "logo");
                            }
                            if (string.IsNullOrEmpty(perms))
                                perms = TryGetJsonString(root, "perms");
                        }
                    }
                    catch { }
                }

                result = new NostrConnectUri(clientPubkey, [.. relays], secret, metadata, name, url, image, perms, uri);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string? TryGetJsonString(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return null;
        }

        public string? GetClientName() => Name;
    }

    /// <summary>
    /// Manages a nostrconnect:// session (NIP-46 client-initiated).
    /// </summary>
    public sealed class NostrConnectSession
    {
        private const string TAG = "NostrConnectSession";
        private readonly byte[] _userPrivKey;
        private readonly string _userPubkeyHex;
        private readonly byte[] _transportPrivKey;
        private readonly string _transportPubkeyHex;
        private volatile string[]? _switchRelays;
        private readonly NostrConnectUri _connectUri;
        private readonly Nip46Handler _handler;
        private CancellationTokenSource? _cts;
        private readonly List<NostrWebSocketClient> _wsClients = [];
        private readonly HashSet<string> _connectAckSentRelays = new(StringComparer.OrdinalIgnoreCase);
        private readonly Nip46EventDeduplicator _eventDeduplicator;
        private int _clientPairedNotified;
        private bool _clientAuthenticated;
        private readonly bool _preAuthenticated;
        private volatile bool _relaysSwitched;
        private volatile bool _switchRelaysRequested;
        private int _legacyDropScheduled;
        private string? _initialConnectResponseEvent;

        public bool IsRunning { get; private set; }
        public bool IsRelaysSwitched => _relaysSwitched;
        public string ClientPubkey => _connectUri.ClientPubkey;
        public string TransportPubkeyHex => _transportPubkeyHex;
        public string[] Relays => _connectUri.Relays;
        public string RawUri => _connectUri.RawUri;

        public event Action<string>? OnLog;
        /// <summary>pubkey, perms string</summary>
        public event Action<string, string?>? OnClientPaired;
        /// <summary>Client activity performed (pubkey, method summary).</summary>
        public event Action<string, string>? OnActivity;
        /// <summary>Fired when legacy URI relays have been dropped after switch_relays (clientPubkey, switchedRelays).</summary>
        public event Action<string, string[]>? OnRelaysSwitched;
        /// <summary>Fired after responding "ack" to a NIP-46 logout request from the client.</summary>
        public event Action<string>? OnClientLoggedOut;

        /// <summary>
        /// Updates the preferred switch_relays list for sessions that have not yet switched,
        /// leaving already-switched sessions bound to their negotiated relays.
        /// Also opens connections to any newly added switch relays while running.
        /// </summary>
        public void UpdateSwitchRelays(IEnumerable<string>? switchRelays)
        {
            if (_relaysSwitched) return;
            var updated = switchRelays?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToArray();
            _switchRelays = updated;
            _handler.UpdatePreferredRelays(updated);

            if (!IsRunning || _cts == null || _cts.IsCancellationRequested || updated == null || updated.Length == 0)
                return;

            var cToken = _cts.Token;
            lock (_wsClients)
            {
                if (_relaysSwitched || !IsRunning) return;
                foreach (var relay in updated)
                {
                    if (string.IsNullOrEmpty(relay)) continue;
                    if (_wsClients.Any(c => string.Equals(NormalizeRelayUrl(c.Url), NormalizeRelayUrl(relay), StringComparison.OrdinalIgnoreCase)))
                        continue;
                    AddAndStartRelayClientLocked(relay, cToken);
                }
            }
        }

        public NostrConnectSession(
            byte[] privKey,
            NostrConnectUri connectUri,
            bool preAuthenticated = false,
            Nip46Permissions? initialPerms = null,
            IEnumerable<string>? switchRelays = null,
            bool relaysSwitched = false,
            Func<string, int, string, CancellationToken, Task<(bool approved, string? reason)>>? approveSignEventAsync = null,
            Nip46EventDeduplicator? eventDeduplicator = null,
            byte[]? transportPrivKey = null)
        {
            _userPrivKey = privKey;
            _connectUri = connectUri;
            _switchRelays = switchRelays?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToArray();
            _clientAuthenticated = preAuthenticated;
            _preAuthenticated = preAuthenticated;
            _relaysSwitched = relaysSwitched && _switchRelays != null && _switchRelays.Length > 0;
            _eventDeduplicator = eventDeduplicator ?? new Nip46EventDeduplicator(1000);
            var pubBytes = NostrCrypto.GetPublicKey(privKey);
            _userPubkeyHex = BitConverter.ToString(pubBytes).Replace("-", "").ToLowerInvariant();
            if (transportPrivKey != null && transportPrivKey.Length == 32)
            {
                _transportPrivKey = transportPrivKey;
                _transportPubkeyHex = Nip46Json.BytesToHex(NostrCrypto.GetPublicKey(transportPrivKey));
            }
            else
            {
                _transportPrivKey = _userPrivKey;
                _transportPubkeyHex = _userPubkeyHex;
            }
            _handler = new Nip46Handler(
                _userPrivKey,
                _userPubkeyHex,
                _connectUri.Relays,
                _switchRelays,
                approveSignEventAsync,
                transportPrivKey: _transportPrivKey,
                transportPubkeyHex: _transportPubkeyHex,
                getSwitchRelays: GetEffectiveSwitchRelaysForClient);
            _handler.OnActivity += (pk, summary) => OnActivity?.Invoke(pk, summary);
            var perms = initialPerms ?? Nip46Permissions.Parse(_connectUri.Perms);
            if (preAuthenticated)
            {
                _handler.MarkConnected(_connectUri.ClientPubkey);
                if (perms != null)
                    _handler.SetPermissions(_connectUri.ClientPubkey, perms);
            }
        }

        public void Start()
        {
            if (IsRunning) return;
            IsRunning = true;
            _cts = new CancellationTokenSource();

            var targetRelays = new List<string>();
            if (_relaysSwitched && _switchRelays != null && _switchRelays.Length > 0)
            {
                foreach (var relay in _switchRelays)
                {
                    if (!string.IsNullOrEmpty(relay) && !targetRelays.Any(r => string.Equals(NormalizeRelayUrl(r), NormalizeRelayUrl(relay), StringComparison.OrdinalIgnoreCase)))
                    {
                        targetRelays.Add(relay);
                    }
                }
                Log($"Starting with switched relays only ({targetRelays.Count})");
            }
            else
            {
                targetRelays.AddRange(_connectUri.Relays);
                if (_switchRelays != null)
                {
                    foreach (var relay in _switchRelays)
                    {
                        if (!string.IsNullOrEmpty(relay) && !targetRelays.Any(r => string.Equals(NormalizeRelayUrl(r), NormalizeRelayUrl(relay), StringComparison.OrdinalIgnoreCase)))
                        {
                            targetRelays.Add(relay);
                        }
                    }
                }
            }

            lock (_wsClients)
            {
                _wsClients.Clear();
                _connectAckSentRelays.Clear();
                Interlocked.Exchange(ref _clientPairedNotified, 0);
                _initialConnectResponseEvent = null;
                var cToken = _cts.Token;
                foreach (var relay in targetRelays)
                {
                    AddAndStartRelayClientLocked(relay, cToken);
                }
            }
        }

        private void AddAndStartRelayClientLocked(string relay, CancellationToken cToken)
        {
            var client = new NostrWebSocketClient(relay, $"NostrConnectSession_{relay.GetHashCode():x}");
            _wsClients.Add(client);

            var r = relay;

            client.OnMessageReceived += async msg =>
            {
                try { await HandleRawMessage(client, msg, cToken); }
                catch (System.OperationCanceledException) { }
                catch (Exception ex) { Log("HandleRawMessage error: " + ex.Message); }
            };

            client.OnStateChanged += async state =>
            {
                if (state == WebSocketState.Open)
                {
                    Log($"Connected to {r}");
                    var subId = "nc_" + r.GetHashCode().ToString("x");
                    var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
                    var reqJson = $"[\"REQ\",\"{subId}\",{{\"kinds\":[24133],\"authors\":[\"{_connectUri.ClientPubkey}\"],\"#p\":[\"{_transportPubkeyHex}\"],\"since\":{since}}}]";
                    await SendTextAsync(client, reqJson, cToken);

                    bool shouldSendAck = false;
                    lock (_connectAckSentRelays)
                    {
                        if (!_preAuthenticated && _connectAckSentRelays.Add(r))
                            shouldSendAck = true;
                    }
                    if (shouldSendAck)
                    {
                        await SendConnectResponseAsync(client, cToken);
                    }
                }
            };

            client.OnLog += msg => Log(msg);
            client.Start();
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

        public void Stop()
        {
            IsRunning = false;
            try { _cts?.Cancel(); } catch { }
            lock (_wsClients)
            {
                foreach (var client in _wsClients)
                {
                    try { client.Stop(); client.Dispose(); } catch { }
                }
                _wsClients.Clear();
            }
            lock (_connectAckSentRelays)
            {
                _connectAckSentRelays.Clear();
            }
            _handler.DisconnectAll();
            _clientAuthenticated = false;
            _switchRelaysRequested = false;
            Interlocked.Exchange(ref _legacyDropScheduled, 0);
            Interlocked.Exchange(ref _clientPairedNotified, 0);
            _initialConnectResponseEvent = null;
        }

        /// <summary>NIP-46: initial nostrconnect:// response result MUST be the URI secret.</summary>
        private async Task SendConnectResponseAsync(NostrWebSocketClient targetClient, CancellationToken ct)
        {
            try
            {
                string signedEvent;
                lock (_connectAckSentRelays)
                {
                    _initialConnectResponseEvent ??= _handler.BuildConnectResponseForClient(
                        Guid.NewGuid().ToString("N")[..16],
                        _connectUri.Secret,
                        _connectUri.ClientPubkey);
                    signedEvent = _initialConnectResponseEvent;
                }
                await SendTextAsync(targetClient, $"[\"EVENT\",{signedEvent}]", ct);
                if (Interlocked.Exchange(ref _clientPairedNotified, 1) == 0)
                {
                    _clientAuthenticated = true;
                    _handler.MarkConnected(_connectUri.ClientPubkey);
                    var perms = Nip46Permissions.Parse(_connectUri.Perms);
                    if (perms != null)
                        _handler.SetPermissions(_connectUri.ClientPubkey, perms);
                    OnClientPaired?.Invoke(_connectUri.ClientPubkey, _connectUri.Perms);
                    Log("Sent connect response (secret)");
                }
            }
            catch (Exception ex)
            {
                Log("Failed to send connect response: " + ex.Message);
            }
        }

        private async Task HandleRawMessage(NostrWebSocketClient client, string data, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2) return;

            var type = root[0].GetString();
            if (type is "OK" or "NOTICE") return;
            if (type != "EVENT" || root.GetArrayLength() < 3) return;

            var ev = root[2];
            if (!ev.TryGetProperty("kind", out var kEl) || kEl.GetInt32() != 24133) return;

            if (!ev.TryGetProperty("pubkey", out var pkEl)) return;
            var senderPubkey = pkEl.GetString();
            if (string.IsNullOrEmpty(senderPubkey)) return;
            if (!string.Equals(senderPubkey, _connectUri.ClientPubkey, StringComparison.OrdinalIgnoreCase)) return;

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
                var shouldSwitchRelays = GetEffectiveSwitchRelaysForClient() != null;
                var (sent, method, ok, err, ignored) = await _handler.ProcessRequestAsync(
                    senderPubkey,
                    encryptedContent,
                    BroadcastTextAsync,
                    ct,
                    HandleConnect);

                if (ignored)
                {
                    Log($"{method} → ignored ({err})");
                    return;
                }

                Log($"{method} → {(ok ? "OK" : "ERR: " + err)}");
                if (!sent) Log($"Failed to send {method} response");

                if (ok && method == "logout")
                {
                    _clientAuthenticated = false;
                    Log("Client logged out; scheduling session removal");
                    var loggedOutPk = senderPubkey;
                    _ = Task.Run(async () =>
                    {
                        try { await Task.Delay(150).ConfigureAwait(false); } catch { }
                        try { OnClientLoggedOut?.Invoke(loggedOutPk); } catch { }
                    });
                    return;
                }

                if (ok && _switchRelays != null && _switchRelays.Length > 0)
                {
                    if (method == "switch_relays" && shouldSwitchRelays)
                    {
                        _switchRelaysRequested = true;
                        if (!_relaysSwitched && Interlocked.Exchange(ref _legacyDropScheduled, 1) == 0)
                        {
                            ScheduleLegacyRelayDrop(ct);
                        }
                    }
                    else if (!_relaysSwitched && _switchRelaysRequested && IsSwitchRelay(client.Url))
                    {
                        DropLegacyRelays(requireOpenSwitchRelay: false);
                    }
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                Log($"Rejected: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log($"NIP-46 request failed: {ex.Message}");
            }
        }

        private static string NormalizeRelayUrl(string url) => url.Trim().TrimEnd('/');

        private bool IsSwitchRelay(string url)
        {
            if (_switchRelays == null || _switchRelays.Length == 0 || string.IsNullOrWhiteSpace(url))
                return false;
            var norm = NormalizeRelayUrl(url);
            return _switchRelays.Any(r => string.Equals(NormalizeRelayUrl(r), norm, StringComparison.OrdinalIgnoreCase));
        }

        private void ScheduleLegacyRelayDrop(CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && IsRunning && !_relaysSwitched)
                    {
                        DropLegacyRelays(requireOpenSwitchRelay: true);
                    }
                }
                catch (System.OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log("Legacy relay drop error: " + ex.Message);
                }
            }, ct);
        }

        private void DropLegacyRelays(bool requireOpenSwitchRelay)
        {
            if (_relaysSwitched || _switchRelays == null || _switchRelays.Length == 0)
                return;

            List<NostrWebSocketClient> legacyClients;
            lock (_wsClients)
            {
                if (_relaysSwitched) return;

                if (requireOpenSwitchRelay)
                {
                    var hasOpenSwitch = _wsClients.Any(c => IsSwitchRelay(c.Url) && c.State == WebSocketState.Open);
                    if (!hasOpenSwitch)
                    {
                        Log("Deferred legacy relay drop (no switch relay open yet)");
                        return;
                    }
                }

                legacyClients = _wsClients.Where(c => !IsSwitchRelay(c.Url)).ToList();
                foreach (var legacy in legacyClients)
                {
                    _wsClients.Remove(legacy);
                }
                _relaysSwitched = true;
            }

            foreach (var legacy in legacyClients)
            {
                try
                {
                    legacy.Stop();
                    legacy.Dispose();
                }
                catch { }
            }

            Log(legacyClients.Count > 0
                ? $"Switched to preferred relays; disconnected {legacyClients.Count} legacy relay(s)"
                : "Switched to preferred relays");
            OnRelaysSwitched?.Invoke(_connectUri.ClientPubkey, _switchRelays ?? []);
        }

        private string[]? GetEffectiveSwitchRelaysForClient()
        {
            if (_relaysSwitched) return null;
            var targets = _switchRelays;
            if (targets == null || targets.Length == 0) return null;
            if (Nip46Handler.AreRelaySetsEqual(targets, _connectUri.Relays)) return null;
            return targets;
        }

        private string HandleConnect(string senderPubkey, JsonElement paramsArr)
        {
            if (paramsArr.ValueKind == JsonValueKind.Array
                && paramsArr.GetArrayLength() >= 1
                && paramsArr[0].ValueKind == JsonValueKind.String)
            {
                var targetPk = paramsArr[0].GetString()?.Trim();
                if (!string.IsNullOrEmpty(targetPk)
                    && !string.Equals(targetPk, _transportPubkeyHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("invalid remote-signer-pubkey");
                }
            }

            if (!_clientAuthenticated
                && !string.IsNullOrEmpty(_connectUri.Secret)
                && paramsArr.ValueKind == JsonValueKind.Array
                && paramsArr.GetArrayLength() >= 2
                && paramsArr[1].ValueKind == JsonValueKind.String)
            {
                var providedSecret = paramsArr[1].GetString();
                if (!string.IsNullOrEmpty(providedSecret)
                    && providedSecret != _connectUri.Secret)
                {
                    throw new Nip46IgnoreRequestException("invalid secret");
                }
            }

            var wasAuthenticated = _clientAuthenticated;
            _clientAuthenticated = true;
            _handler.MarkConnected(senderPubkey);
            if (!wasAuthenticated)
            {
                var uriPerms = Nip46Permissions.Parse(_connectUri.Perms);
                var perms = uriPerms ?? Nip46Permissions.FromConnectParams(paramsArr);
                if (perms != null)
                    _handler.SetPermissions(senderPubkey, perms);
                var effectivePermsStr = !string.IsNullOrEmpty(_connectUri.Perms)
                    ? _connectUri.Perms
                    : Nip46Permissions.ExtractPermsString(paramsArr);
                OnClientPaired?.Invoke(senderPubkey, effectivePermsStr);
            }
            Log($"Client connect accepted: {senderPubkey[..12]}...");
            return "ack";
        }

        private async Task<bool> BroadcastTextAsync(string text, CancellationToken ct)
        {
            List<NostrWebSocketClient> clients;
            lock (_wsClients) { clients = [.. _wsClients]; }
            var anySent = false;
            foreach (var c in clients)
            {
                try
                {
                    if (await c.SendTextAsync(text, ct))
                        anySent = true;
                }
                catch { }
            }
            return anySent;
        }

        private async Task<bool> SendTextAsync(NostrWebSocketClient client, string text, CancellationToken ct)
        {
            return await client.SendTextAsync(text, ct);
        }

        private void Log(string msg)
        {
            AppLog.D(TAG, msg);
            OnLog?.Invoke(msg);
        }
    }
}
