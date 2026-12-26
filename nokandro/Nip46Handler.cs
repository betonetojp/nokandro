using System.Text;
using System.Text.Json;

namespace nokandro
{
    internal sealed class Nip46IgnoreRequestException(string message) : Exception(message);

    internal sealed class Nip46Handler
    {
        private readonly byte[] _userPrivKey;
        private readonly string _userPubkeyHex;
        private readonly byte[] _transportPrivKey;
        private readonly string _transportPubkeyHex;
        private readonly string[] _relays;
        private volatile string[]? _preferredRelays;
        private readonly Func<string[]?>? _getSwitchRelays;
        private readonly HashSet<string> _connectedClients = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Nip46Permissions?> _clientPermissions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, int, string, CancellationToken, Task<(bool approved, string? reason)>>? _approveSignEventAsync;

        public Nip46Handler(
            byte[] privKey,
            string signerPubkeyHex,
            IEnumerable<string> relays,
            IEnumerable<string>? preferredRelays = null,
            Func<string, int, string, CancellationToken, Task<(bool approved, string? reason)>>? approveSignEventAsync = null,
            byte[]? transportPrivKey = null,
            string? transportPubkeyHex = null,
            Func<string[]?>? getSwitchRelays = null)
        {
            _userPrivKey = privKey;
            _userPubkeyHex = signerPubkeyHex.ToLowerInvariant();
            if (transportPrivKey != null && transportPrivKey.Length == 32)
            {
                _transportPrivKey = transportPrivKey;
                _transportPubkeyHex = !string.IsNullOrWhiteSpace(transportPubkeyHex)
                    ? transportPubkeyHex.Trim().ToLowerInvariant()
                    : Nip46Json.BytesToHex(NostrCrypto.GetPublicKey(transportPrivKey));
            }
            else
            {
                _transportPrivKey = _userPrivKey;
                _transportPubkeyHex = _userPubkeyHex;
            }
            _relays = relays.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToArray();
            _preferredRelays = preferredRelays?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToArray();
            _approveSignEventAsync = approveSignEventAsync;
            _getSwitchRelays = getSwitchRelays;
        }

        public void UpdatePreferredRelays(IEnumerable<string>? preferredRelays)
        {
            _preferredRelays = preferredRelays?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToArray();
        }

        public bool IsClientConnected(string pubkey) => _connectedClients.Contains(pubkey);

        public void DisconnectAll()
        {
            _connectedClients.Clear();
            _clientPermissions.Clear();
        }

        public bool DisconnectClient(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return false;
            var removed = _connectedClients.Remove(pubkey);
            _clientPermissions.Remove(pubkey);
            return removed;
        }

        public event Action<string, string>? OnActivity;

        public async Task<(bool sent, string method, bool ok, string? error, bool ignored)> ProcessRequestAsync(
            string senderPubkey,
            string encryptedContent,
            Func<string, CancellationToken, Task<bool>> sendEventAsync,
            CancellationToken ct,
            Func<string, JsonElement, string>? handleConnect = null)
        {
            var isNip04 = encryptedContent.Contains("?iv=", StringComparison.Ordinal);
            var plaintext = NostrCrypto.Decrypt(encryptedContent, senderPubkey, _transportPrivKey);
            if (string.IsNullOrEmpty(plaintext))
                throw new InvalidOperationException("Failed to decrypt NIP-46 request");

            using var reqDoc = JsonDocument.Parse(plaintext);
            var reqRoot = reqDoc.RootElement;
            var id = reqRoot.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var method = reqRoot.TryGetProperty("method", out var methodEl) ? methodEl.GetString() ?? "" : "";
            var paramsArr = reqRoot.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Array ? pEl : default;

            if (method != "connect" && !_connectedClients.Contains(senderPubkey))
                throw new UnauthorizedAccessException("client not connected");

            string result;
            string error = "";
            try
            {
                result = method switch
                {
                    "connect" => handleConnect != null
                        ? handleConnect(senderPubkey, paramsArr)
                        : HandleConnect(senderPubkey, paramsArr),
                    "get_public_key" => _userPubkeyHex,
                    "sign_event" => await HandleSignEventAsync(senderPubkey, paramsArr, ct),
                    "nip04_encrypt" => HandleNip04Encrypt(senderPubkey, paramsArr),
                    "nip04_decrypt" => HandleNip04Decrypt(senderPubkey, paramsArr),
                    "nip44_encrypt" => HandleNip44Encrypt(senderPubkey, paramsArr),
                    "nip44_decrypt" => HandleNip44Decrypt(senderPubkey, paramsArr),
                    "describe" => HandleDescribe(),
                    "get_relays" => HandleGetRelays(),
                    "disconnect" => HandleDisconnect(senderPubkey),
                    "logout" => HandleLogout(senderPubkey),
                    "switch_relays" => HandleSwitchRelays(),
                    "ping" => "pong",
                    _ => throw new NotSupportedException($"Unknown method: {method}")
                };
            }
            catch (Nip46IgnoreRequestException ex)
            {
                return (false, method, false, ex.Message, true);
            }
            catch (Exception ex)
            {
                result = "";
                error = ex.Message;
            }

            if (string.IsNullOrEmpty(error) && method is not "ping" and not "logout" and not "disconnect")
            {
                try
                {
                    var summary = method;
                    if (method == "sign_event" && paramsArr.ValueKind == JsonValueKind.Array && paramsArr.GetArrayLength() > 0)
                    {
                        var eventParam = paramsArr[0];
                        using var evDoc = eventParam.ValueKind == JsonValueKind.String
                            ? JsonDocument.Parse(eventParam.GetString() ?? "")
                            : JsonDocument.Parse(eventParam.GetRawText());
                        if (evDoc.RootElement.TryGetProperty("kind", out var kindProp) && kindProp.TryGetInt32(out var kind))
                        {
                            summary = $"sign_event (kind {kind})";
                        }
                    }
                    OnActivity?.Invoke(senderPubkey, summary);
                }
                catch { }
            }

            var responseJson = string.IsNullOrEmpty(error)
                ? $"{{\"id\":{Nip46Json.EscapeJsonString(id)},\"result\":{Nip46Json.EscapeJsonString(result)}}}"
                : $"{{\"id\":{Nip46Json.EscapeJsonString(id)},\"result\":{Nip46Json.EscapeJsonString(result)},\"error\":{Nip46Json.EscapeJsonString(error)}}}";
            var encrypted = isNip04
                ? NostrCrypto.EncryptNip04(responseJson, senderPubkey, _transportPrivKey)
                : NostrCrypto.EncryptNip44(responseJson, senderPubkey, _transportPrivKey);
            var signedEvent = Nip46Json.BuildSignedKind24133(_transportPubkeyHex, senderPubkey, encrypted, _transportPrivKey);
            var sent = await sendEventAsync($"[\"EVENT\",{signedEvent}]", ct);
            return (sent, method, string.IsNullOrEmpty(error), string.IsNullOrEmpty(error) ? null : error, false);
        }

        public string BuildConnectResponseForClient(string requestId, string connectResult, string clientPubkey)
        {
            var responseJson = $"{{\"id\":{Nip46Json.EscapeJsonString(requestId)},\"result\":{Nip46Json.EscapeJsonString(connectResult)}}}";
            var encrypted = NostrCrypto.EncryptNip44(responseJson, clientPubkey, _transportPrivKey);
            return Nip46Json.BuildSignedKind24133(_transportPubkeyHex, clientPubkey, encrypted, _transportPrivKey);
        }

        private static string HandleDescribe() =>
            "[\"describe\",\"get_public_key\",\"sign_event\",\"connect\",\"disconnect\",\"logout\",\"nip04_encrypt\",\"nip04_decrypt\",\"nip44_encrypt\",\"nip44_decrypt\",\"ping\",\"get_relays\",\"switch_relays\"]";

        private string HandleGetRelays()
        {
            if (_relays.Length == 0) return "[]";
            var items = string.Join(",", _relays.Select(r => Nip46Json.EscapeJsonString(r)));
            return $"[{items}]";
        }

        private string HandleDisconnect(string senderPubkey)
        {
            DisconnectClient(senderPubkey);
            return "ack";
        }

        private string HandleLogout(string senderPubkey)
        {
            DisconnectClient(senderPubkey);
            return "ack";
        }

        private string HandleConnect(string senderPubkey, JsonElement paramsArr)
        {
            if (paramsArr.ValueKind != JsonValueKind.Array
                || paramsArr.GetArrayLength() < 1
                || paramsArr[0].ValueKind != JsonValueKind.String
                || !string.Equals(paramsArr[0].GetString()?.Trim(), _transportPubkeyHex, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("invalid remote-signer-pubkey");
            }
            ApplyPermissions(senderPubkey, Nip46Permissions.FromConnectParams(paramsArr));
            _connectedClients.Add(senderPubkey);
            return "ack";
        }

        private string HandleSwitchRelays()
        {
            string[]? targets;
            if (_getSwitchRelays != null)
            {
                targets = _getSwitchRelays();
            }
            else
            {
                targets = (_preferredRelays != null && _preferredRelays.Length > 0 && !AreRelaySetsEqual(_preferredRelays, _relays))
                    ? _preferredRelays
                    : null;
            }

            if (targets == null || targets.Length == 0) return "null";
            var items = string.Join(",", targets.Select(r => Nip46Json.EscapeJsonString(r)));
            return $"[{items}]";
        }

        internal static bool AreRelaySetsEqual(IEnumerable<string>? a, IEnumerable<string>? b)
        {
            var setA = new HashSet<string>(
                (a ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')),
                StringComparer.OrdinalIgnoreCase);
            var setB = new HashSet<string>(
                (b ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')),
                StringComparer.OrdinalIgnoreCase);
            return setA.SetEquals(setB);
        }

        private async Task<string> HandleSignEventAsync(string senderPubkey, JsonElement paramsArr, CancellationToken ct)
        {
            GetPermissions(senderPubkey)?.EnsureAllowed("sign_event", paramsArr);
            if (paramsArr.ValueKind != JsonValueKind.Array || paramsArr.GetArrayLength() < 1)
                throw new ArgumentException("Missing event parameter");
            var eventParam = paramsArr[0];
            var unsignedJson = eventParam.ValueKind == JsonValueKind.String
                ? eventParam.GetString() ?? throw new ArgumentException("Empty event")
                : eventParam.GetRawText();

            if (_approveSignEventAsync != null)
            {
                var kind = ExtractEventKind(unsignedJson);
                if (Nip46SensitiveKindGuard.IsSensitiveKind(kind))
                {
                    var (approved, reason) = await _approveSignEventAsync(senderPubkey, kind, unsignedJson, ct);
                    if (!approved)
                        throw new UnauthorizedAccessException(reason ?? $"user rejected: sign_event:{kind}");
                }
            }

            return Nip46Json.SignUnsignedEvent(unsignedJson, _userPubkeyHex, _userPrivKey);
        }

        private static int ExtractEventKind(string unsignedJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(unsignedJson);
                if (doc.RootElement.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k))
                    return k;
            }
            catch { }
            return 1;
        }

        private string HandleNip04Encrypt(string senderPubkey, JsonElement paramsArr)
        {
            GetPermissions(senderPubkey)?.EnsureAllowed("nip04_encrypt", paramsArr);
            if (paramsArr.GetArrayLength() < 2) throw new ArgumentException("params: [thirdPartyPubkey, plaintext]");
            return NostrCrypto.EncryptNip04(paramsArr[1].GetString() ?? "", paramsArr[0].GetString() ?? "", _userPrivKey);
        }

        private string HandleNip04Decrypt(string senderPubkey, JsonElement paramsArr)
        {
            GetPermissions(senderPubkey)?.EnsureAllowed("nip04_decrypt", paramsArr);
            if (paramsArr.GetArrayLength() < 2) throw new ArgumentException("params: [thirdPartyPubkey, ciphertext]");
            return NostrCrypto.Decrypt(paramsArr[1].GetString() ?? "", paramsArr[0].GetString() ?? "", _userPrivKey)
                ?? throw new InvalidOperationException("Decryption failed");
        }

        private string HandleNip44Encrypt(string senderPubkey, JsonElement paramsArr)
        {
            GetPermissions(senderPubkey)?.EnsureAllowed("nip44_encrypt", paramsArr);
            if (paramsArr.GetArrayLength() < 2) throw new ArgumentException("params: [thirdPartyPubkey, plaintext]");
            return NostrCrypto.EncryptNip44(paramsArr[1].GetString() ?? "", paramsArr[0].GetString() ?? "", _userPrivKey);
        }

        private string HandleNip44Decrypt(string senderPubkey, JsonElement paramsArr)
        {
            GetPermissions(senderPubkey)?.EnsureAllowed("nip44_decrypt", paramsArr);
            if (paramsArr.GetArrayLength() < 2) throw new ArgumentException("params: [thirdPartyPubkey, ciphertext]");
            return NostrCrypto.DecryptNip44(paramsArr[1].GetString() ?? "", paramsArr[0].GetString() ?? "", _userPrivKey)
                ?? throw new InvalidOperationException("Decryption failed");
        }

        public void SetPermissions(string pubkey, Nip46Permissions? permissions) =>
            ApplyPermissions(pubkey, permissions);

        public void MarkConnected(string pubkey) => _connectedClients.Add(pubkey);

        private void ApplyPermissions(string pubkey, Nip46Permissions? permissions)
        {
            if (permissions == null) return;
            _clientPermissions[pubkey] = permissions;
        }

        private Nip46Permissions? GetPermissions(string pubkey) =>
            _clientPermissions.TryGetValue(pubkey, out var p) ? p : null;
    }
}
