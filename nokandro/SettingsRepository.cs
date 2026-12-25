using System;
using System.Linq;
using Android.Content;

namespace nokandro
{
    public class SettingsRepository
    {
        private const string PREFS_NAME = "nokandro_prefs";

        // Keys
        public const string PREF_NSEC = "pref_nsec";
        public const string PREF_BUNKER_ENABLED = "pref_bunker_enabled";
        public const string PREF_BUNKER_RELAY = "pref_bunker_relay";
        public const string PREF_BUNKER_LAST_ACTIVE_RELAYS = "pref_bunker_last_active_relays";
        public const string PREF_BUNKER_SECRET = "pref_bunker_secret";
        public const string PREF_BUNKER_AUTOSTART_BOOT = "pref_bunker_autostart_boot";
        public const string PREF_BUNKER_BATTERY_PROMPT_SHOWN = "pref_bunker_battery_prompt_shown";
        public const string PREF_NIP46_CONFIRM_SENSITIVE_KINDS = "pref_nip46_confirm_sensitive_kinds";
        public const string PREF_NIP46_SEPARATE_SIGNER_KEY = "pref_nip46_separate_signer_key";
        public const string PREF_SKIP_CW = "pref_skip_cw";
        public const string PREF_SPEAK_REACTION = "pref_speak_reaction";
        public const string PREF_TRUNCATE_LEN = "pref_truncate_len";
        public const string PREF_SPEECH_RATE = "pref_speech_rate";
        public const string PREF_SPEAK_PETNAME = "pref_speak_petname";
        public const string PREF_ALLOW_OTHERS = "pref_allow_others";
        public const string PREF_AUTO_STOP = "pref_auto_stop";
        public const string PREF_ENABLE_TTS = "pref_enable_tts";
        public const string PREF_ENABLE_MUSIC_STATUS = "pref_enable_music_status";
        public const string PREF_FONT_SCALE = "pref_font_scale";
        public const string PREF_OFF_TIMER_MINUTES = "pref_off_timer_minutes";
        public const string PREF_OFF_TIMER_ENABLED = "pref_off_timer_enabled";
        public const string PREF_MUTED_WORDS = "pref_muted_words";
        public const string PREF_NC_NAMES = "pref_nc_names";
        public const string PREF_VOICE_FOLLOWED = "pref_voice_followed";
        public const string PREF_VOICE_OTHER = "pref_voice_other";

        private readonly ISharedPreferences _prefs;

        public SettingsRepository(Context context)
        {
            _prefs = context.GetSharedPreferences(PREFS_NAME, FileCreationMode.Private) 
                ?? throw new InvalidOperationException("SharedPreferences not available");
        }

        public string GetNsec(Context context) => SecurePreferences.GetNsec(context);
        public void SaveNsec(Context context, string nsec) => SecurePreferences.SaveNsec(context, nsec);

        public bool BunkerEnabled
        {
            get => _prefs.GetBoolean(PREF_BUNKER_ENABLED, false);
            set => _prefs.Edit()?.PutBoolean(PREF_BUNKER_ENABLED, value).Apply();
        }

        public const string PREF_NOSTRCONNECT_SWITCH_RELAYS = "pref_nostrconnect_switch_relays";
        public const string DEFAULT_NOSTRCONNECT_SWITCH_RELAYS = "wss://ephemeral.snowflare.cc/, wss://relay.nip46.com/, wss://nrs.primal.net/";
        public const string DEFAULT_BUNKER_RELAYS = DEFAULT_NOSTRCONNECT_SWITCH_RELAYS;

        public string BunkerRelay
        {
            get => _prefs.GetString(PREF_BUNKER_RELAY, DEFAULT_BUNKER_RELAYS) ?? DEFAULT_BUNKER_RELAYS;
            set => _prefs.Edit()?.PutString(PREF_BUNKER_RELAY, value).Apply();
        }

        public string? LastActiveBunkerRelays
        {
            get => _prefs.GetString(PREF_BUNKER_LAST_ACTIVE_RELAYS, null);
            set => _prefs.Edit()?.PutString(PREF_BUNKER_LAST_ACTIVE_RELAYS, value).Apply();
        }

        public static string[] ParseRelayList(string? raw) => NostrBunker.ParseRelayList(raw);

        public static bool HasRelayOverlap(IEnumerable<string> prevRelays, IEnumerable<string> nextRelays)
        {
            var prevSet = new HashSet<string>(
                prevRelays.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')),
                StringComparer.OrdinalIgnoreCase);
            if (prevSet.Count == 0) return true;
            foreach (var r in nextRelays)
            {
                if (!string.IsNullOrWhiteSpace(r) && prevSet.Contains(r.Trim().TrimEnd('/')))
                    return true;
            }
            return false;
        }

        public static bool AreRelayListsEqual(IEnumerable<string> a, IEnumerable<string> b)
        {
            var listA = a.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')).ToArray();
            var listB = b.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')).ToArray();
            if (listA.Length != listB.Length) return false;
            for (int i = 0; i < listA.Length; i++)
            {
                if (!string.Equals(listA[i], listB[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        public string[] GetBunkerRelaysList() => ParseRelayList(BunkerRelay);

        public string NostrConnectSwitchRelays
        {
            get => _prefs.GetString(PREF_NOSTRCONNECT_SWITCH_RELAYS, DEFAULT_NOSTRCONNECT_SWITCH_RELAYS) ?? DEFAULT_NOSTRCONNECT_SWITCH_RELAYS;
            set => _prefs.Edit()?.PutString(PREF_NOSTRCONNECT_SWITCH_RELAYS, value).Apply();
        }

        public string[] GetNostrConnectSwitchRelaysList() => ParseRelayList(NostrConnectSwitchRelays);

        public string? BunkerSecret
        {
            get => _prefs.GetString(PREF_BUNKER_SECRET, null);
            set => _prefs.Edit()?.PutString(PREF_BUNKER_SECRET, value).Apply();
        }

        public bool BunkerAutostartBoot
        {
            get => _prefs.GetBoolean(PREF_BUNKER_AUTOSTART_BOOT, false);
            set => _prefs.Edit()?.PutBoolean(PREF_BUNKER_AUTOSTART_BOOT, value).Apply();
        }

        public bool BunkerBatteryPromptShown
        {
            get => _prefs.GetBoolean(PREF_BUNKER_BATTERY_PROMPT_SHOWN, false);
            set => _prefs.Edit()?.PutBoolean(PREF_BUNKER_BATTERY_PROMPT_SHOWN, value).Apply();
        }

        public bool Nip46ConfirmSensitiveKinds
        {
            get => _prefs.GetBoolean(PREF_NIP46_CONFIRM_SENSITIVE_KINDS, true);
            set => _prefs.Edit()?.PutBoolean(PREF_NIP46_CONFIRM_SENSITIVE_KINDS, value).Apply();
        }

        public bool Nip46SeparateSignerKey
        {
            get => _prefs.GetBoolean(PREF_NIP46_SEPARATE_SIGNER_KEY, true);
            set => _prefs.Edit()?.PutBoolean(PREF_NIP46_SEPARATE_SIGNER_KEY, value).Apply();
        }

        public bool SkipContentWarning
        {
            get => _prefs.GetBoolean(PREF_SKIP_CW, false);
            set => _prefs.Edit()?.PutBoolean(PREF_SKIP_CW, value).Apply();
        }

        public bool SpeakReaction
        {
            get => _prefs.GetBoolean(PREF_SPEAK_REACTION, true);
            set => _prefs.Edit()?.PutBoolean(PREF_SPEAK_REACTION, value).Apply();
        }

        public int TruncateLength
        {
            get => _prefs.GetInt(PREF_TRUNCATE_LEN, 20);
            set => _prefs.Edit()?.PutInt(PREF_TRUNCATE_LEN, value).Apply();
        }

        public float SpeechRate
        {
            get => _prefs.GetFloat(PREF_SPEECH_RATE, 1.0f);
            set => _prefs.Edit()?.PutFloat(PREF_SPEECH_RATE, value).Apply();
        }

        public bool SpeakPetname
        {
            get => _prefs.GetBoolean(PREF_SPEAK_PETNAME, false);
            set => _prefs.Edit()?.PutBoolean(PREF_SPEAK_PETNAME, value).Apply();
        }

        public bool AllowOthers
        {
            get => _prefs.GetBoolean(PREF_ALLOW_OTHERS, false);
            set => _prefs.Edit()?.PutBoolean(PREF_ALLOW_OTHERS, value).Apply();
        }

        public bool AutoStop
        {
            get => _prefs.GetBoolean(PREF_AUTO_STOP, true);
            set => _prefs.Edit()?.PutBoolean(PREF_AUTO_STOP, value).Apply();
        }

        public bool EnableTts
        {
            get => _prefs.GetBoolean(PREF_ENABLE_TTS, true);
            set => _prefs.Edit()?.PutBoolean(PREF_ENABLE_TTS, value).Apply();
        }

        public bool EnableMusicStatus
        {
            get => _prefs.GetBoolean(PREF_ENABLE_MUSIC_STATUS, false);
            set => _prefs.Edit()?.PutBoolean(PREF_ENABLE_MUSIC_STATUS, value).Apply();
        }

        public float FontScale
        {
            get => _prefs.GetFloat(PREF_FONT_SCALE, 1.0f);
            set => _prefs.Edit()?.PutFloat(PREF_FONT_SCALE, value).Apply();
        }

        public int OffTimerMinutes
        {
            get => _prefs.GetInt(PREF_OFF_TIMER_MINUTES, 60);
            set => _prefs.Edit()?.PutInt(PREF_OFF_TIMER_MINUTES, value).Apply();
        }

        public bool OffTimerEnabled
        {
            get => _prefs.GetBoolean(PREF_OFF_TIMER_ENABLED, false);
            set => _prefs.Edit()?.PutBoolean(PREF_OFF_TIMER_ENABLED, value).Apply();
        }

        public string MutedWords
        {
            get => _prefs.GetString(PREF_MUTED_WORDS, "") ?? "";
            set => _prefs.Edit()?.PutString(PREF_MUTED_WORDS, value).Apply();
        }

        public string NcNames
        {
            get => _prefs.GetString(PREF_NC_NAMES, "") ?? "";
            set => _prefs.Edit()?.PutString(PREF_NC_NAMES, value).Apply();
        }

        public string? VoiceFollowed
        {
            get => _prefs.GetString(PREF_VOICE_FOLLOWED, null);
            set => _prefs.Edit()?.PutString(PREF_VOICE_FOLLOWED, value).Apply();
        }

        public string? VoiceOther
        {
            get => _prefs.GetString(PREF_VOICE_OTHER, null);
            set => _prefs.Edit()?.PutString(PREF_VOICE_OTHER, value).Apply();
        }

        public const string PREF_WIDGET_OPEN_IN_BROWSER = "pref_widget_open_in_browser";
        public const string PREF_WIDGET_CLIENT_URL = "pref_widget_client_url";
        public const string DEFAULT_WIDGET_CLIENT_URL = "https://nokakoi.com/app/";

        public bool WidgetOpenInBrowser
        {
            get => _prefs.GetBoolean(PREF_WIDGET_OPEN_IN_BROWSER, true);
            set => _prefs.Edit()?.PutBoolean(PREF_WIDGET_OPEN_IN_BROWSER, value).Apply();
        }

        public string WidgetClientUrl
        {
            get
            {
                var saved = _prefs.GetString(PREF_WIDGET_CLIENT_URL, null);
                return string.IsNullOrWhiteSpace(saved) ? DEFAULT_WIDGET_CLIENT_URL : saved.Trim();
            }
            set => _prefs.Edit()?.PutString(PREF_WIDGET_CLIENT_URL, value?.Trim() ?? "").Apply();
        }

        public static string BuildWidgetLinkUrl(string? templateOrBase, string bech32Ref)
        {
            var trimmed = string.IsNullOrWhiteSpace(templateOrBase)
                ? DEFAULT_WIDGET_CLIENT_URL
                : templateOrBase.Trim();

            string result;
            if (trimmed.Contains("{id}", StringComparison.OrdinalIgnoreCase))
            {
                result = trimmed.Replace("{id}", bech32Ref, StringComparison.OrdinalIgnoreCase);
            }
            else if (trimmed.EndsWith('/') || trimmed.EndsWith('=') || trimmed.EndsWith('#') || trimmed.EndsWith('?') || trimmed.EndsWith(':'))
            {
                result = trimmed + bech32Ref;
            }
            else
            {
                result = trimmed + "/" + bech32Ref;
            }

            if (result.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || result.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || result.StartsWith("nostr:", StringComparison.OrdinalIgnoreCase))
            {
                return result;
            }

            return DEFAULT_WIDGET_CLIENT_URL + bech32Ref;
        }

        public static string BuildWidgetLinkUrl(Context context, string bech32Ref)
        {
            try
            {
                var repo = new SettingsRepository(context);
                return BuildWidgetLinkUrl(repo.WidgetClientUrl, bech32Ref);
            }
            catch
            {
                return DEFAULT_WIDGET_CLIENT_URL + bech32Ref;
            }
        }
    }
}
