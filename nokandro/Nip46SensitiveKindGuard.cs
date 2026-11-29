using Android.Content;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace nokandro
{
    public enum Nip46ApprovalDecision
    {
        ApproveOnce,
        AlwaysAllow,
        Deny,
        TimedOut
    }

    public sealed class Nip46ApprovalRequest
    {
        public string RequestId { get; }
        public string ClientPubkey { get; }
        public string ClientDisplayName { get; }
        public int Kind { get; }
        public string UnsignedEventJson { get; }
        public string PreviewSummary { get; }
        public DateTime CreatedAtUtc { get; }
        internal TaskCompletionSource<Nip46ApprovalDecision> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<Nip46ApprovalDecision>? OnResolved;

        public Nip46ApprovalRequest(
            string requestId,
            string clientPubkey,
            string clientDisplayName,
            int kind,
            string unsignedEventJson,
            string previewSummary)
        {
            RequestId = requestId;
            ClientPubkey = clientPubkey;
            ClientDisplayName = clientDisplayName;
            Kind = kind;
            UnsignedEventJson = unsignedEventJson;
            PreviewSummary = previewSummary;
            CreatedAtUtc = DateTime.UtcNow;
        }

        internal bool TryResolve(Nip46ApprovalDecision decision)
        {
            if (!Tcs.TrySetResult(decision))
                return false;
            try { OnResolved?.Invoke(decision); } catch { }
            return true;
        }
    }

    /// <summary>
    /// Guards sensitive NIP-46 sign_event kinds (0, 3, 10000, 10002) with real-time user approval.
    /// </summary>
    public static class Nip46SensitiveKindGuard
    {
        private const string TAG = "Nip46SensitiveGuard";
        public static readonly int[] SensitiveKinds = [0, 3, 10000, 10002];
        public static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(60);

        private static readonly ConcurrentDictionary<string, Nip46ApprovalRequest> _pending = new(StringComparer.Ordinal);

        public static bool IsSensitiveKind(int kind) => kind is 0 or 3 or 10000 or 10002;

        public static string? GetKindLabel(int kind) => kind switch
        {
            0 => "Profile",
            1 => "Note",
            3 => "Follows",
            4 => "Direct Message (legacy)",
            5 => "Event Deletion",
            6 => "Repost",
            7 => "Reaction",
            42 => "Channel Message",
            9734 => "Zap Request",
            10000 => "Mute List",
            10002 => "Relay List",
            22242 => "Client Auth",
            30023 => "Long-form Article",
            _ => null
        };

        public static string FormatKindTitle(int kind)
        {
            var label = GetKindLabel(kind);
            return label != null ? $"kind {kind} ({label})" : $"kind {kind}";
        }

        public static Nip46ApprovalRequest? TryGetPending(string? requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            return _pending.TryGetValue(requestId, out var req) ? req : null;
        }

        public static bool Resolve(Context? context, string? requestId, Nip46ApprovalDecision decision)
        {
            if (string.IsNullOrEmpty(requestId)) return false;
            if (!_pending.TryRemove(requestId, out var req)) return false;

            if (context != null)
            {
                try { SignerApprovalNotifier.CancelNip46ApprovalNotification(context, requestId); } catch { }
            }

            return req.TryResolve(decision);
        }

        public static async Task<(bool approved, string? reason)> RequestApprovalAsync(
            Context context,
            string clientPubkey,
            int kind,
            string unsignedEventJson,
            CancellationToken ct,
            Action<string>? onLog = null)
        {
            if (!IsSensitiveKind(kind))
                return (true, null);

            try
            {
                if (!new SettingsRepository(context).Nip46ConfirmSensitiveKinds)
                    return (true, null);
            }
            catch { }

            var store = new BunkerClientStore(context);
            if (store.IsSensitiveKindAlwaysAllowed(clientPubkey, kind))
                return (true, null);

            var displayName = ResolveClientDisplayName(context, store, clientPubkey);
            var preview = BuildEventPreview(kind, unsignedEventJson);
            var requestId = Guid.NewGuid().ToString("N");

            var req = new Nip46ApprovalRequest(
                requestId,
                clientPubkey,
                displayName,
                kind,
                unsignedEventJson,
                preview);

            _pending[requestId] = req;
            onLog?.Invoke($"Awaiting user approval for {FormatKindTitle(kind)} ({displayName})");

            try
            {
                SignerApprovalNotifier.NotifyNip46ApprovalRequest(context, req);

                if (MainActivity.IsInForeground)
                {
                    try
                    {
                        var dlgIntent = new Intent(context, typeof(Nip46ApprovalActivity));
                        dlgIntent.PutExtra(Nip46ApprovalActivity.ExtraRequestId, requestId);
                        dlgIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
                        context.StartActivity(dlgIntent);
                    }
                    catch { }
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(ApprovalTimeout);

                using var reg = timeoutCts.Token.Register(() =>
                {
                    if (_pending.TryRemove(requestId, out var pendingReq))
                    {
                        pendingReq.TryResolve(ct.IsCancellationRequested
                            ? Nip46ApprovalDecision.Deny
                            : Nip46ApprovalDecision.TimedOut);
                    }
                });

                var decision = await req.Tcs.Task.ConfigureAwait(false);

                switch (decision)
                {
                    case Nip46ApprovalDecision.AlwaysAllow:
                        try
                        {
                            store.SetSensitiveKindAlwaysAllowed(clientPubkey, kind, true);
                            var changed = new Intent("nokandro.ACTION_BUNKER_CLIENTS_CHANGED");
                            LocalBroadcast.SendBroadcast(context, changed);
                        }
                        catch { }
                        onLog?.Invoke($"Approved (always) {FormatKindTitle(kind)} for {displayName}");
                        return (true, null);

                    case Nip46ApprovalDecision.ApproveOnce:
                        onLog?.Invoke($"Approved (once) {FormatKindTitle(kind)} for {displayName}");
                        return (true, null);

                    case Nip46ApprovalDecision.TimedOut:
                        onLog?.Invoke($"Approval timed out for {FormatKindTitle(kind)} ({displayName})");
                        return (false, $"approval timed out: sign_event:{kind}");

                    default:
                        onLog?.Invoke($"Denied {FormatKindTitle(kind)} for {displayName}");
                        return (false, $"user rejected: sign_event:{kind}");
                }
            }
            catch (OperationCanceledException)
            {
                return (false, "cancelled");
            }
            catch (Exception ex)
            {
                AppLog.W(TAG, "Approval flow error: " + ex.Message);
                return (false, "approval failed");
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
                try { SignerApprovalNotifier.CancelNip46ApprovalNotification(context, requestId); } catch { }
            }
        }

        public static string ResolveClientDisplayName(Context context, BunkerClientStore store, string clientPubkey)
        {
            var name = store.GetName(clientPubkey);
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();

            try
            {
                var prefs = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
                var rawNames = prefs?.GetString(SettingsRepository.PREF_NC_NAMES, "") ?? "";
                foreach (var line in rawNames.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0 && string.Equals(line[..eq].Trim(), clientPubkey, StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line[(eq + 1)..].Trim();
                        if (!string.IsNullOrEmpty(val)) return val;
                    }
                }

                var rawUris = prefs?.GetString("pref_nc_clients", "") ?? "";
                foreach (var line in rawUris.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (NostrConnectUri.TryParse(line, out var parsed) && parsed != null
                        && string.Equals(parsed.ClientPubkey, clientPubkey, StringComparison.OrdinalIgnoreCase))
                    {
                        var metaName = parsed.GetClientName();
                        if (!string.IsNullOrWhiteSpace(metaName)) return metaName.Trim();
                    }
                }
            }
            catch { }

            return clientPubkey.Length >= 12 ? clientPubkey[..12] + "..." : clientPubkey;
        }

        public static string BuildEventPreview(int kind, string unsignedEventJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(unsignedEventJson);
                var root = doc.RootElement;
                var content = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? cEl.GetString() ?? ""
                    : "";

                switch (kind)
                {
                    case 0:
                        return BuildProfilePreview(content);

                    case 3:
                        return BuildFollowListPreview(root);

                    case 10000:
                        return BuildMuteListPreview(root, content);

                    case 10002:
                        return BuildRelayListPreview(root);
                }
            }
            catch { }

            return $"Overwrite {FormatKindTitle(kind)} event.";
        }

        private static string BuildProfilePreview(string content)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(content))
                {
                    using var pDoc = JsonDocument.Parse(content);
                    var p = pDoc.RootElement;
                    var sb = new StringBuilder();
                    var displayName = TryGetProp(p, "display_name");
                    var name = TryGetProp(p, "name");
                    var nip05 = TryGetProp(p, "nip05");
                    var about = TryGetProp(p, "about");

                    if (!string.IsNullOrEmpty(displayName)) sb.AppendLine($"Display name: {Truncate(displayName, 80)}");
                    if (!string.IsNullOrEmpty(name)) sb.AppendLine($"Name: {Truncate(name, 80)}");
                    if (!string.IsNullOrEmpty(nip05)) sb.AppendLine($"NIP-05: {Truncate(nip05, 80)}");
                    if (!string.IsNullOrEmpty(about)) sb.AppendLine($"About: {Truncate(about, 120)}");
                    if (sb.Length > 0) return sb.ToString().TrimEnd();
                }
            }
            catch { }
            return "Profile metadata update (empty or custom JSON).";
        }

        private static string BuildFollowListPreview(JsonElement root)
        {
            int pCount = 0;
            if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.Array && tag.GetArrayLength() >= 2
                        && tag[0].ValueKind == JsonValueKind.String && tag[0].GetString() == "p")
                    {
                        pCount++;
                    }
                }
            }
            return pCount == 0
                ? "Follow list: 0 pubkeys (WARNING: this will clear all follows!)"
                : $"Follow list: {pCount} followed pubkey(s)";
        }

        private static string BuildMuteListPreview(JsonElement root, string content)
        {
            int pCount = 0, wordCount = 0, tCount = 0, eCount = 0;
            if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind != JsonValueKind.Array || tag.GetArrayLength() < 2 || tag[0].ValueKind != JsonValueKind.String)
                        continue;
                    switch (tag[0].GetString())
                    {
                        case "p": pCount++; break;
                        case "word": wordCount++; break;
                        case "t": tCount++; break;
                        case "e": eCount++; break;
                    }
                }
            }
            var parts = new List<string>();
            if (pCount > 0) parts.Add($"{pCount} user(s)");
            if (wordCount > 0) parts.Add($"{wordCount} word(s)");
            if (tCount > 0) parts.Add($"{tCount} hashtag(s)");
            if (eCount > 0) parts.Add($"{eCount} note(s)");
            if (!string.IsNullOrWhiteSpace(content)) parts.Add("private encrypted entries");

            return parts.Count == 0
                ? "Mute list: empty (WARNING: this may clear your mute list!)"
                : "Mute list: " + string.Join(", ", parts);
        }

        private static string BuildRelayListPreview(JsonElement root)
        {
            var relays = new List<string>();
            if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.Array && tag.GetArrayLength() >= 2
                        && tag[0].ValueKind == JsonValueKind.String && tag[0].GetString() == "r"
                        && tag[1].ValueKind == JsonValueKind.String)
                    {
                        var url = tag[1].GetString() ?? "";
                        var mode = tag.GetArrayLength() >= 3 && tag[2].ValueKind == JsonValueKind.String
                            ? $" ({tag[2].GetString()})"
                            : "";
                        if (!string.IsNullOrEmpty(url))
                            relays.Add(url + mode);
                    }
                }
            }

            if (relays.Count == 0)
                return "Relay list: 0 relays (WARNING: this will clear your relay list!)";

            var sb = new StringBuilder();
            sb.AppendLine($"Relay list ({relays.Count}):");
            foreach (var r in relays.Take(5))
                sb.AppendLine($"• {Truncate(r, 64)}");
            if (relays.Count > 5)
                sb.AppendLine($"...and {relays.Count - 5} more");
            return sb.ToString().TrimEnd();
        }

        private static string? TryGetProp(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()?.Trim()
                : null;

        private static string Truncate(string s, int max) =>
            s.Length <= max ? s : s[..max] + "…";
    }
}
