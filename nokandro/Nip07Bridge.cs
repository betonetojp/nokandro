using Android.Content;
using Android.Webkit;
using AndroidX.WebKit;
using Java.Interop;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace nokandro
{
    internal enum Nip07ApprovalDecision
    {
        AllowOnce,
        AlwaysAllow,
        Deny,
        AlwaysDeny
    }

    internal sealed class Nip07ApprovalRequest
    {
        public string Origin { get; }
        public string Method { get; }
        public int? EventKind { get; }
        public string? PubkeyParam { get; }
        public string? PayloadPreview { get; }
        public string? RawPayloadJson { get; }

        public Nip07ApprovalRequest(
            string origin,
            string method,
            int? eventKind,
            string? pubkeyParam,
            string? payloadPreview,
            string? rawPayloadJson)
        {
            Origin = origin;
            Method = method;
            EventKind = eventKind;
            PubkeyParam = pubkeyParam;
            PayloadPreview = payloadPreview;
            RawPayloadJson = rawPayloadJson;
        }
    }

    /// <summary>
    /// Injects window.nostr (NIP-07) into WebView via WebViewCompat.AddDocumentStartJavaScript
    /// and handles asynchronous requests over AddWebMessageListener with strict origin/main-frame checks.
    /// Falls back to EvaluateJavascript + JavascriptInterface on older WebView builds.
    /// </summary>
    internal sealed class Nip07Bridge : IDisposable
    {
        private const string TAG = "Nip07Bridge";
        private const string BridgeObjectName = "__nokandroBridge";
        private const string FallbackObjectName = "__nokandroFallback";
        private const string PrefsName = "nokandro_prefs";
        private const string PrefRelay = "pref_relay";

        private readonly Context _context;
        private readonly WebView _webView;
        private readonly Func<Nip07ApprovalRequest, CancellationToken, Task<Nip07ApprovalDecision>> _approvalCallback;
        private readonly Action<string>? _onOriginActivity;
        private readonly SemaphoreSlim _approvalLock = new(1, 1);
        private readonly CancellationTokenSource _disposeCts = new();
        private bool _disposed;

        public bool NeedsFallbackInjection { get; private set; }

        public Nip07Bridge(
            Context context,
            WebView webView,
            Func<Nip07ApprovalRequest, CancellationToken, Task<Nip07ApprovalDecision>> approvalCallback,
            Action<string>? onOriginActivity = null)
        {
            _context = context;
            _webView = webView;
            _approvalCallback = approvalCallback;
            _onOriginActivity = onOriginActivity;
        }

        public void Attach()
        {
            var supportsListener = false;
            var supportsDocStart = false;
            try
            {
                supportsListener = WebViewFeature.IsFeatureSupported(WebViewFeature.WebMessageListener);
                supportsDocStart = WebViewFeature.IsFeatureSupported(WebViewFeature.DocumentStartScript);
            }
            catch (Exception ex)
            {
                AppLog.W(TAG, "WebViewFeature check failed: " + ex.Message);
            }

            if (supportsListener && supportsDocStart)
            {
                try
                {
                    var origins = new HashSet<string> { "*" };
                    WebViewCompat.AddWebMessageListener(
                        _webView,
                        BridgeObjectName,
                        origins,
                        new WebMessageListenerImpl(this));
                    WebViewCompat.AddDocumentStartJavaScript(
                        _webView,
                        InjectedScript,
                        origins);
                    NeedsFallbackInjection = false;
                    AppLog.D(TAG, "Attached NIP-07 bridge via DocumentStartScript + WebMessageListener");
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.W(TAG, "Modern WebMessageListener setup failed, falling back: " + ex.Message);
                }
            }

            NeedsFallbackInjection = true;
            try
            {
                _webView.AddJavascriptInterface(new FallbackJsInterface(this), FallbackObjectName);
                AppLog.D(TAG, "Attached NIP-07 bridge via fallback JavascriptInterface");
            }
            catch (Exception ex)
            {
                AppLog.W(TAG, "Fallback JavascriptInterface setup failed: " + ex.Message);
            }
        }

        public void InjectFallbackIfNeeded()
        {
            if (!NeedsFallbackInjection || _disposed) return;
            try
            {
                _webView.EvaluateJavascript(InjectedScript, null);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _disposeCts.Cancel(); } catch { }
            try { _disposeCts.Dispose(); } catch { }
            try { _approvalLock.Dispose(); } catch { }
        }

        private void HandleIncomingMessage(string? messageJson, string? sourceOrigin, bool isMainFrame, Action<string> sendResponse)
        {
            if (_disposed || string.IsNullOrWhiteSpace(messageJson)) return;
            if (!isMainFrame) return;

            var origin = Nip07PermissionStore.NormalizeOrigin(sourceOrigin);
            if (origin == null) return;

            _ = Task.Run(async () =>
            {
                string reqId = "";
                try
                {
                    using var doc = JsonDocument.Parse(messageJson);
                    var root = doc.RootElement;
                    reqId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString() ?? ""
                        : "";
                    var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                        ? mEl.GetString() ?? ""
                        : "";
                    var paramsEl = root.TryGetProperty("params", out var pEl) ? pEl : default;

                    if (string.IsNullOrEmpty(reqId) || string.IsNullOrEmpty(method))
                        return;

                    var responseJson = await ProcessRequestAsync(origin, reqId, method, paramsEl, _disposeCts.Token)
                        .ConfigureAwait(false);
                    PostResponse(sendResponse, responseJson);
                }
                catch (OperationCanceledException)
                {
                    if (!string.IsNullOrEmpty(reqId))
                        PostResponse(sendResponse, BuildErrorResponse(reqId, "Browser closed"));
                }
                catch (Exception ex)
                {
                    if (!string.IsNullOrEmpty(reqId))
                        PostResponse(sendResponse, BuildErrorResponse(reqId, ex.Message));
                }
            });
        }

        private void PostResponse(Action<string> sendResponse, string responseJson)
        {
            if (_disposed) return;
            try
            {
                _webView.Post(() =>
                {
                    if (_disposed) return;
                    try
                    {
                        sendResponse(responseJson);
                    }
                    catch { }
                });
            }
            catch { }
        }

        private async Task<string> ProcessRequestAsync(
            string origin,
            string reqId,
            string method,
            JsonElement paramsEl,
            CancellationToken ct)
        {
            if (!IsSupportedMethod(method))
                return BuildErrorResponse(reqId, $"Unsupported NIP-07 method: {method}");

            if (!NostrSignerOperations.TryLoadPrivateKey(_context, out var privKey, out var pubkeyHex) || privKey == null)
                return BuildErrorResponse(reqId, "nsec is not configured in nokandro");

            int? eventKind = null;
            string? unsignedEventJson = null;
            string? pubkeyParam = null;
            string? textParam = null;

            switch (method)
            {
                case "signEvent":
                    if (paramsEl.ValueKind != JsonValueKind.Object)
                        return BuildErrorResponse(reqId, "Invalid event object");
                    unsignedEventJson = paramsEl.GetRawText();
                    if (paramsEl.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k))
                        eventKind = k;
                    else
                        return BuildErrorResponse(reqId, "Event is missing numeric kind");
                    break;

                case "nip04.encrypt":
                case "nip04.decrypt":
                case "nip44.encrypt":
                case "nip44.decrypt":
                    if (paramsEl.ValueKind != JsonValueKind.Object)
                        return BuildErrorResponse(reqId, "Invalid encryption parameters");
                    pubkeyParam = paramsEl.TryGetProperty("pubkey", out var pkEl) && pkEl.ValueKind == JsonValueKind.String
                        ? pkEl.GetString()
                        : null;
                    textParam = paramsEl.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(pubkeyParam) || textParam == null)
                        return BuildErrorResponse(reqId, "Missing pubkey or text parameter");
                    break;
            }

            if (Nip07PermissionStore.IsAlwaysRejected(_context, origin, method, eventKind))
                return BuildErrorResponse(reqId, "User rejected request");

            if (!Nip07PermissionStore.HasPermission(_context, origin, method, eventKind))
            {
                await _approvalLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Nip07PermissionStore.IsAlwaysRejected(_context, origin, method, eventKind))
                        return BuildErrorResponse(reqId, "User rejected request");

                    if (!Nip07PermissionStore.HasPermission(_context, origin, method, eventKind))
                    {
                        var preview = BuildApprovalPreview(method, eventKind, pubkeyParam, unsignedEventJson, textParam);
                        var req = new Nip07ApprovalRequest(origin, method, eventKind, pubkeyParam, preview, unsignedEventJson);
                        var decision = await _approvalCallback(req, ct).ConfigureAwait(false);

                        switch (decision)
                        {
                            case Nip07ApprovalDecision.AlwaysAllow:
                                Nip07PermissionStore.Grant(_context, origin, method, eventKind);
                                break;
                            case Nip07ApprovalDecision.AllowOnce:
                                break;
                            case Nip07ApprovalDecision.AlwaysDeny:
                                Nip07PermissionStore.SetAlwaysRejected(_context, origin, method, eventKind);
                                return BuildErrorResponse(reqId, "User rejected request");
                            default:
                                return BuildErrorResponse(reqId, "User rejected request");
                        }
                    }
                }
                finally
                {
                    _approvalLock.Release();
                }
            }

            try
            {
                string responseJson = method switch
                {
                    "getPublicKey" => BuildStringResultResponse(reqId, pubkeyHex),
                    "getRelays" => BuildRawResultResponse(reqId, BuildRelaysJson()),
                    "signEvent" => BuildRawResultResponse(reqId, NostrSignerOperations.SignEvent(unsignedEventJson!, privKey)),
                    "nip04.encrypt" => BuildStringResultResponse(reqId, NostrSignerOperations.Encrypt(textParam!, NormalizePubkeyHex(pubkeyParam!), privKey, nip44: false)),
                    "nip04.decrypt" => BuildStringResultResponse(reqId, NostrSignerOperations.Decrypt(textParam!, NormalizePubkeyHex(pubkeyParam!), privKey, nip44: false)),
                    "nip44.encrypt" => BuildStringResultResponse(reqId, NostrSignerOperations.Encrypt(textParam!, NormalizePubkeyHex(pubkeyParam!), privKey, nip44: true)),
                    "nip44.decrypt" => BuildStringResultResponse(reqId, NostrSignerOperations.Decrypt(textParam!, NormalizePubkeyHex(pubkeyParam!), privKey, nip44: true)),
                    _ => BuildErrorResponse(reqId, $"Unsupported method: {method}")
                };

                try { _onOriginActivity?.Invoke(origin); } catch { }
                return responseJson;
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(reqId, ex.Message);
            }
        }

        private static bool IsSupportedMethod(string method) => method is
            "getPublicKey" or
            "getRelays" or
            "signEvent" or
            "nip04.encrypt" or
            "nip04.decrypt" or
            "nip44.encrypt" or
            "nip44.decrypt";

        private static string NormalizePubkeyHex(string pk)
        {
            var trimmed = pk.Trim().ToLowerInvariant();
            if (trimmed.StartsWith("npub1", StringComparison.Ordinal))
            {
                var (hrp, data) = NostrKeyDecoder.Bech32Decode(trimmed);
                if (hrp == "npub" && data != null)
                {
                    var bytes = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                    if (bytes != null && bytes.Length == 32)
                        return Nip46Json.BytesToHex(bytes);
                }
            }
            return trimmed;
        }

        private string BuildRelaysJson()
        {
            var relays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var prefs = _context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var mainRelay = prefs?.GetString(PrefRelay, null);
                if (!string.IsNullOrWhiteSpace(mainRelay))
                {
                    foreach (var r in SettingsRepository.ParseRelayList(mainRelay))
                        relays.Add(r);
                }
            }
            catch { }

            if (relays.Count == 0)
                return "{}";

            var sb = new StringBuilder();
            sb.Append('{');
            var first = true;
            foreach (var r in relays)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Nip46Json.EscapeJsonString(r));
                sb.Append(":{\"read\":true,\"write\":true}");
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string BuildApprovalPreview(string method, int? eventKind, string? pubkeyParam, string? unsignedEventJson, string? textParam)
        {
            switch (method)
            {
                case "getPublicKey":
                    return "This site wants to read your Nostr public key (npub/hex) to identify your account.";
                case "getRelays":
                    return "This site wants to read your configured relay list.";
                case "signEvent":
                    if (eventKind.HasValue && !string.IsNullOrEmpty(unsignedEventJson))
                    {
                        if (Nip46SensitiveKindGuard.IsSensitiveKind(eventKind.Value))
                            return Nip46SensitiveKindGuard.BuildEventPreview(eventKind.Value, unsignedEventJson);

                        try
                        {
                            using var doc = JsonDocument.Parse(unsignedEventJson);
                            var root = doc.RootElement;
                            var content = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                                ? cEl.GetString() ?? ""
                                : "";
                            if (string.IsNullOrWhiteSpace(content))
                                return $"Sign {Nip46SensitiveKindGuard.FormatKindTitle(eventKind.Value)} event (empty content).";
                            return content.Length <= 240 ? content : content[..240] + "…";
                        }
                        catch { }
                    }
                    return "Sign a Nostr event with your private key.";
                case "nip04.encrypt":
                case "nip44.encrypt":
                    var targetEnc = ShortenPubkey(pubkeyParam);
                    var snippet = string.IsNullOrEmpty(textParam) ? "(empty)" : (textParam.Length <= 120 ? textParam : textParam[..120] + "…");
                    return $"Encrypt message for {targetEnc}:\n{snippet}";
                case "nip04.decrypt":
                case "nip44.decrypt":
                    return $"Decrypt encrypted content from {ShortenPubkey(pubkeyParam)}.";
                default:
                    return $"Allow {method}?";
            }
        }

        private static string ShortenPubkey(string? pk)
        {
            if (string.IsNullOrWhiteSpace(pk)) return "unknown";
            var s = pk.Trim();
            return s.Length > 16 ? $"{s[..8]}…{s[^6..]}" : s;
        }

        private static string BuildStringResultResponse(string reqId, string result) =>
            $"{{\"id\":{Nip46Json.EscapeJsonString(reqId)},\"result\":{Nip46Json.EscapeJsonString(result)}}}";

        private static string BuildRawResultResponse(string reqId, string rawJsonValue) =>
            $"{{\"id\":{Nip46Json.EscapeJsonString(reqId)},\"result\":{rawJsonValue}}}";

        private static string BuildErrorResponse(string reqId, string error) =>
            $"{{\"id\":{Nip46Json.EscapeJsonString(reqId)},\"error\":{Nip46Json.EscapeJsonString(error)}}}";

        internal sealed class WebMessageListenerImpl : Java.Lang.Object, WebViewCompat.IWebMessageListener
        {
            private readonly Nip07Bridge _owner;

            public WebMessageListenerImpl(Nip07Bridge owner)
            {
                _owner = owner;
            }

            public void OnPostMessage(
                WebView? view,
                WebMessageCompat? message,
                Android.Net.Uri? sourceOrigin,
                bool isMainFrame,
                JavaScriptReplyProxy? replyProxy)
            {
                if (message == null || replyProxy == null) return;
                var data = message.Data;
                var originStr = sourceOrigin?.ToString();
                _owner.HandleIncomingMessage(data, originStr, isMainFrame, json => replyProxy.PostMessage(json));
            }
        }

        internal sealed class FallbackJsInterface : Java.Lang.Object
        {
            private readonly Nip07Bridge _owner;

            public FallbackJsInterface(Nip07Bridge owner)
            {
                _owner = owner;
            }

            [JavascriptInterface]
            [Export("postMessage")]
            public void PostMessage(string? messageJson)
            {
                if (string.IsNullOrWhiteSpace(messageJson)) return;
                _owner._webView.Post(() =>
                {
                    if (_owner._disposed) return;
                    var currentUrl = _owner._webView.Url;
                    _owner.HandleIncomingMessage(messageJson, currentUrl, true, json =>
                    {
                        var escaped = Nip46Json.EscapeJsonString(json);
                        _owner._webView.EvaluateJavascript($"window.__nokandroOnFallbackResponse && window.__nokandroOnFallbackResponse({escaped});", null);
                    });
                });
            }
        }

        public const string InjectedScript = """
(() => {
  if (window.__nokandroNip07Injected) return;
  if (window.top !== window.self) return;
  const proto = window.location.protocol;
  const host = window.location.hostname;
  const isAllowed = proto === 'https:' || (proto === 'http:' && (host === 'localhost' || host === '127.0.0.1'));
  if (!isAllowed) return;
  window.__nokandroNip07Injected = true;

  let seq = 0;
  const pending = new Map();

  function handleResponse(raw) {
    try {
      const msg = typeof raw === 'string' ? JSON.parse(raw) : raw;
      if (!msg || !msg.id) return;
      const entry = pending.get(msg.id);
      if (!entry) return;
      pending.delete(msg.id);
      clearTimeout(entry.timer);
      if (msg.error !== undefined && msg.error !== null && msg.error !== '') {
        entry.reject(new Error(String(msg.error)));
      } else {
        entry.resolve(msg.result);
      }
    } catch (_) {}
  }

  window.__nokandroOnFallbackResponse = handleResponse;

  function attachMessageListener() {
    if (window.__nokandroBridge && !window.__nokandroBridgeListenerAttached) {
      window.__nokandroBridgeListenerAttached = true;
      window.__nokandroBridge.addEventListener('message', (event) => {
        handleResponse(event.data);
      });
    }
  }
  attachMessageListener();

  function send(method, params) {
    return new Promise((resolve, reject) => {
      attachMessageListener();
      const id = 'nk_' + Date.now() + '_' + (++seq);
      const timer = setTimeout(() => {
        if (pending.has(id)) {
          pending.delete(id);
          reject(new Error('NIP-07 request timed out: ' + method));
        }
      }, 120000);
      pending.set(id, { resolve, reject, timer });

      const payload = JSON.stringify({ id, method, params: params === undefined ? null : params });
      try {
        if (window.__nokandroBridge && typeof window.__nokandroBridge.postMessage === 'function') {
          window.__nokandroBridge.postMessage(payload);
        } else if (window.__nokandroFallback && typeof window.__nokandroFallback.postMessage === 'function') {
          window.__nokandroFallback.postMessage(payload);
        } else {
          pending.delete(id);
          clearTimeout(timer);
          reject(new Error('nokandro NIP-07 bridge unavailable'));
        }
      } catch (err) {
        pending.delete(id);
        clearTimeout(timer);
        reject(new Error(err && err.message ? err.message : String(err)));
      }
    });
  }

  function normalizeUnsignedEvent(event) {
    if (!event || typeof event !== 'object') {
      throw new Error('Invalid event object');
    }
    const createdAt = (typeof event.created_at === 'number' && Number.isFinite(event.created_at))
      ? Math.floor(event.created_at)
      : Math.floor(Date.now() / 1000);
    const kind = typeof event.kind === 'number' ? Math.trunc(event.kind) : Number(event.kind);
    if (!Number.isFinite(kind)) {
      throw new Error('Event is missing numeric kind');
    }
    const tags = Array.isArray(event.tags)
      ? event.tags.map((t) => Array.isArray(t) ? t.map((v) => String(v)) : [])
      : [];
    const content = typeof event.content === 'string'
      ? event.content
      : (event.content == null ? '' : String(event.content));

    const out = { kind, created_at: createdAt, tags, content };
    if (typeof event.pubkey === 'string') out.pubkey = event.pubkey;
    if (typeof event.id === 'string') out.id = event.id;
    return out;
  }

  const nostrApi = {
    getPublicKey() {
      return send('getPublicKey', null);
    },
    signEvent(event) {
      let normalized;
      try {
        normalized = normalizeUnsignedEvent(event);
      } catch (err) {
        return Promise.reject(err instanceof Error ? err : new Error(String(err)));
      }
      return send('signEvent', normalized);
    },
    getRelays() {
      return send('getRelays', null);
    },
    nip04: {
      encrypt(pubkey, plaintext) {
        return send('nip04.encrypt', { pubkey: String(pubkey), text: String(plaintext) });
      },
      decrypt(pubkey, ciphertext) {
        return send('nip04.decrypt', { pubkey: String(pubkey), text: String(ciphertext) });
      }
    },
    nip44: {
      encrypt(pubkey, plaintext) {
        return send('nip44.encrypt', { pubkey: String(pubkey), text: String(plaintext) });
      },
      decrypt(pubkey, ciphertext) {
        return send('nip44.decrypt', { pubkey: String(pubkey), text: String(ciphertext) });
      }
    }
  };

  try {
    Object.defineProperty(window, 'nostr', {
      value: nostrApi,
      enumerable: true,
      configurable: true,
      writable: false
    });
  } catch (_) {
    window.nostr = nostrApi;
  }
})();
""";
    }
}
