using Android.Content;
using Android.OS;
using Android.Speech.Tts;
using Android.Views;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Tabs;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace nokandro
{
    [Activity(Label = "@string/app_name", MainLauncher = true, LaunchMode = Android.Content.PM.LaunchMode.SingleTop)]
    [IntentFilter([Android.Service.QuickSettings.TileService.ActionQsTilePreferences])]
    [MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
    public partial class MainActivity : AppCompatActivity
    {
        public static bool IsInForeground { get; private set; }

        const string PREFS_NAME = "nokandro_prefs";
        const string PREF_VOICE_FOLLOWED = "pref_voice_followed";
        const string PREF_VOICE_OTHER = "pref_voice_other";
        const string PREF_VOICE_LANG = "pref_voice_lang";
        const string PREF_RELAY = "pref_relay";
        const string PREF_BUNKER_RELAY = "pref_bunker_relay";
        const string PREF_BUNKER_SECRET = "pref_bunker_secret";
        const string PREF_BUNKER_ENABLED = "pref_bunker_enabled";
        const string PREF_BUNKER_AUTOSTART_BOOT = "pref_bunker_autostart_boot";
        const string PREF_NPUB = "pref_npub";
        const string PREF_NSEC = "pref_nsec";
        const string PREF_TRUNCATE_LEN = "pref_truncate_len";
        const string PREF_TRUNCATE_ELLIPSIS = "pref_truncate_ellipsis";
        const string PREF_ALLOW_OTHERS = "pref_allow_others";
        const string PREF_SPEAK_PETNAME = "pref_speak_petname";
        const string PREF_MUSIC_STATUS = "pref_music_status";
        const string PREF_ENABLE_TTS = "pref_enable_tts";
        const string PREF_AUTO_STOP = "pref_auto_stop";
        const string PREF_SKIP_CW = "pref_skip_cw";
        const string PREF_SPEAK_REACTION = "pref_speak_reaction";
        const string PREF_OFF_TIMER_ENABLED = "pref_off_timer_enabled";
        const string PREF_OFF_TIMER_MINUTES = "pref_off_timer_minutes";
        const string PREF_OFF_TIMER_DISABLE_ON_END = "pref_off_timer_disable_on_end";
        const string PREF_OFF_TIMER_END_TICKS = "pref_off_timer_end_ticks";
        // maximum length for displayed content before truncation
        private const int CONTENT_TRUNCATE_LENGTH = 50;

        private const string ACTION_LAST_CONTENT = "nokandro.ACTION_LAST_CONTENT";

        private TextView? _lastContentView;
        private TextView? _musicDebugText;
        private TextView? _offTimerCountdownView;
        private System.Threading.Timer? _countdownTimer;
        private bool _isUpdatingOffTimerUi = false;
        private BroadcastReceiver? _receiver;
        private BroadcastReceiver? _serviceStateReceiver;
        // keep references to EditText fields used elsewhere
        private EditText? _npubEdit_field;
        private EditText? _truncateEllipsisField;

        // Language spinner state to avoid resetting while user interacts
        private bool _langPopulating = false;
        private List<string> _availableLangCodes = [];
        private string? _lastSelectedLangCode = null;
        private string _lastMusicInfo = "Music: (waiting)"; // State holder for music info

        // NIP-46 Bunker
        private LinearLayout? _bunkerStatusContainer;
        private View? _bunkerStatusDot;
        private TextView? _bunkerStatusText;
        private Android.Widget.Button? _bunkerBatteryOptBtn;
        private BroadcastReceiver? _bunkerReceiver;

        // nostrconnect://
        private const string PREF_NC_CLIENTS = "pref_nc_clients";
        private const string PREF_NC_NAMES = "pref_nc_names";
        private View? _ncStatusDot;
        private TextView? _ncStatusText;
        private LinearLayout? _ncStatusContainer;
        private LinearLayout? _ncClientList;
        private LinearLayout? _nip55LogContainer;
        private View? _nip55LogDot;
        private TextView? _nip55LogText;
        private LinearLayout? _nip55ClientList;
        private readonly HashSet<string> _expandedNip55Apps = new();
        private LinearLayout? _nip07ClientList;
        private readonly HashSet<string> _expandedNip07Origins = new(StringComparer.OrdinalIgnoreCase);
        private BroadcastReceiver? _ncReceiver;
        private string[] _lastNcPubkeys = [];
        private string[] _lastNcUris = [];
        private string? _pendingNostrConnectDeepLinkUri;
        private SettingsRepository _settingsRepo = null!;
        private BunkerSessionController _bunkerController = null!;
        private TextView? _versionTextView;
        private string _currentVersionName = "v0.0.0";

        // Swipe gesture switching
        private GestureDetector? _gestureDetector;
        private bool _isSwipeIgnored;

        private void SwitchToTab(int index)
        {
            var mainSelected = index == 0;
            var tabMainContent = FindViewById<View>(Resource.Id.tabMainContent);
            var tabBunkerContent = FindViewById<View>(Resource.Id.tabBunkerContent);
            var stickyFooter = FindViewById<View>(Resource.Id.stickyFooter);
            if (tabMainContent != null) tabMainContent.Visibility = mainSelected ? ViewStates.Visible : ViewStates.Gone;
            if (tabBunkerContent != null) tabBunkerContent.Visibility = mainSelected ? ViewStates.Gone : ViewStates.Visible;
            if (stickyFooter != null) stickyFooter.Visibility = mainSelected ? ViewStates.Visible : ViewStates.Gone;
            try
            {
                var tabLayout = FindViewById<TabLayout>(Resource.Id.tabLayout);
                var tab = tabLayout?.GetTabAt(index);
                if (tab != null && !tab.IsSelected) tab.Select();
            }
            catch { }
        }

        private void setControlEnabled(View? v, bool enabled)
        {
            if (v == null) return;
            try
            {
                v.Enabled = enabled;
                v.Alpha = enabled ? 1.0f : 0.45f;
                if (v is EditText et)
                {
                    try { et.Focusable = enabled; } catch { }
                    try { et.FocusableInTouchMode = enabled; } catch { }
                    et.Clickable = enabled;
                    try { et.SetTextColor(enabled ? DialogHelper.OnSurfaceColor(this) : DialogHelper.OnSurfaceVariantColor(this)); } catch { }
                }
            }
            catch { }
        }

        protected override void OnCreate(Bundle? savedInstanceState)
        {
#pragma warning disable CS8600,CS8601,CS8602
            base.OnCreate(savedInstanceState);
            _settingsRepo = new SettingsRepository(this);
            _bunkerController = new BunkerSessionController(this, _settingsRepo);

            // Set our view from the "main" layout resource
            SetContentView(Resource.Layout.activity_main);

            // Toolbar with app title and version link
            var versionName = "v0.0.0";
            try
            {
                var pkg = PackageManager.GetPackageInfo(PackageName, 0);
                versionName = "v" + (pkg?.VersionName ?? "0.0.0");
            }
            catch { }

            try
            {
                var toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar);
                if (toolbar != null)
                {
                    SetSupportActionBar(toolbar);
                    SupportActionBar?.SetDisplayShowTitleEnabled(false);
                    var custom = LayoutInflater.From(this)!.Inflate(Resource.Layout.actionbar_title_with_version, toolbar, false);
                    toolbar.AddView(custom, new Toolbar.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
                    var titleTv = custom.FindViewById<TextView>(Resource.Id.appTitleText);
                    var verTv = custom.FindViewById<TextView>(Resource.Id.versionText);
                    var openBrowserBtn = custom.FindViewById<ImageButton>(Resource.Id.openBrowserBtn);
                    if (openBrowserBtn != null)
                    {
                        openBrowserBtn.Click += (s, e) =>
                        {
                            try { StartActivity(new Intent(this, typeof(BrowserActivity))); } catch { }
                        };
                    }
                    _versionTextView = verTv;
                    _currentVersionName = versionName ?? "v0.0.0";
                    titleTv?.Text = GetString(Resource.String.app_name);
                    verTv?.Text = versionName;
                    if (verTv != null)
                    {
                        verTv.Clickable = true;
                        verTv.PaintFlags |= Android.Graphics.PaintFlags.UnderlineText;
                        verTv.Click += (s, e) =>
                        {
                            var current = versionName ?? "v0.0.0";
                            var info = AppUpdater.LatestUpdateInfo;
                            if (info != null && info.HasUpdate)
                            {
                                AppUpdater.ShowUpdateDialog(this, info);
                            }
                            else
                            {
                                Toast.MakeText(this, "Checking for updates...", ToastLength.Short)?.Show();
                                Task.Run(async () =>
                                {
                                    var latest = await AppUpdater.CheckForUpdateAsync(current).ConfigureAwait(false);
                                    if (latest != null && latest.HasUpdate)
                                    {
                                        AppUpdater.ShowUpdateDialog(this, latest);
                                    }
                                    else
                                    {
                                        RunOnUiThread(() =>
                                        {
                                            var upToDateDlg = DialogHelper.CreateBuilder(this)
                                                .SetTitle("Up to date")
                                                .SetMessage($"nokandro is up to date!\n\nCurrent version: {current}")
                                                .SetPositiveButton("OK", (sender, args) => { })
                                                .SetNeutralButton("View Releases", (sender, args) =>
                                                {
                                                    try
                                                    {
                                                        var intent = new Intent(Intent.ActionView, Android.Net.Uri.Parse("https://github.com/betonetojp/nokandro/releases"));
                                                        StartActivity(intent);
                                                    }
                                                    catch { }
                                                })
                                                .Create();
                                            upToDateDlg.Show();
                                            DialogHelper.ApplyThemeColors(upToDateDlg, this);
                                        });
                                    }
                                });
                            }
                        };
                        var openUpdateFromNotif = Intent?.GetBooleanExtra(AppUpdateNotifier.ExtraOpenUpdateDialog, false) == true;
                        _ = CheckForUpdateAsync(verTv, versionName ?? "v0.0.0", showDialogIfAvailable: openUpdateFromNotif);
                    }
                }
                else
                {
                    Title = GetString(Resource.String.app_name) + " " + versionName;
                }
            }
            catch { }

            // Request POST_NOTIFICATIONS runtime permission (Android 13+)
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            {
                if (CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Android.Content.PM.Permission.Granted)
                {
                    RequestPermissions([Android.Manifest.Permission.PostNotifications], 1001);
                }
            }

            // Ensure notification channel exists so system Settings shows controllable channel
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var chanId = "nostr_tts_channel";
                var nm = (NotificationManager)GetSystemService(NotificationService);
                try
                {
                    var existing = nm.GetNotificationChannel(chanId);
                    if (existing == null)
                    {
                        var chan = new NotificationChannel(chanId, "Nostr TTS", NotificationImportance.Low);
                        nm.CreateNotificationChannel(chan);
                    }
                }
                catch { }
            }

            AppUpdateNotifier.EnsureChannel(this);
            AppUpdateNotifier.SchedulePeriodicCheck(this);

            // --- Tab switching ---
            var tabLayout = FindViewById<TabLayout>(Resource.Id.tabLayout);
            EditText? ncUriEdit = null;

            if (tabLayout != null)
            {
                tabLayout.AddTab(tabLayout.NewTab().SetText("Main"));
                tabLayout.AddTab(tabLayout.NewTab().SetText("Signer"));
            }

            tabLayout?.AddOnTabSelectedListener(new SimpleTabSelectedListener(tab =>
            {
                if (tab != null) SwitchToTab(tab.Position);
            }));

            // --- Swipe gesture switching ---
            try
            {
                var vc = ViewConfiguration.Get(this);
                var swipeThreshold = vc != null ? vc.ScaledTouchSlop * 2 : 100;
                var swipeVelocityThreshold = vc != null ? vc.ScaledMinimumFlingVelocity : 100;

                _gestureDetector = new GestureDetector(this, new SimpleGestureListener(
                    onSwipeLeft: () => SwitchToTab(1),
                    onSwipeRight: () => SwitchToTab(0),
                    swipeThreshold,
                    swipeVelocityThreshold
                ));
            }
            catch { }

            // nostrconnect_uriがIntentに含まれていればBunker/Signerタブを初期表示し、入力欄に貼り付け（接続確認はUI構築後）
            var nostrconnectUri = Intent?.GetStringExtra("nostrconnect_uri");
            if (!string.IsNullOrEmpty(nostrconnectUri))
            {
                _pendingNostrConnectDeepLinkUri = nostrconnectUri;
                SwitchToTab(1);
                ncUriEdit = FindViewById<EditText>(Resource.Id.ncUriEdit);
                if (ncUriEdit != null) ncUriEdit.Text = nostrconnectUri;
            }
            else
            {
                SwitchToTab(0);
            }

            // If launched from Bunker/Signer notification, switch to Signer tab
            try
            {
                var openTab = Intent?.GetStringExtra("openTab");
                if (openTab == "bunker" || openTab == "signer")
                    SwitchToTab(1);
            }
            catch { }

            // Find views
            var relayEdit = FindViewById<EditText>(Resource.Id.relayEdit);
            var npubEdit = FindViewById<EditText>(Resource.Id.npubEdit);
            var nsecEdit = FindViewById<EditText>(Resource.Id.nsecEdit);
            var allowOthersSwitch = FindViewById<Switch>(Resource.Id.allowOthersSwitch);
            var voiceFollowedSpinner = FindViewById<Spinner>(Resource.Id.voiceFollowedSpinner);
            var voiceOtherSpinner = FindViewById<Spinner>(Resource.Id.voiceOtherSpinner);
            var refreshVoicesBtn = FindViewById<Button>(Resource.Id.refreshVoicesBtn);
            var voiceLangSpinner = FindViewById<Spinner>(Resource.Id.voiceLangSpinner);
            // speak petname switch (optional)
            TextView? npubError = null;
            Switch? speakPetSwitch = null;
            try
            {
                var npubErrId = Resources.GetIdentifier("npubErrorText", "id", PackageName);
                if (npubErrId != 0) npubError = FindViewById<TextView>(npubErrId);
            }
            catch { }
            try
            {
                var speakId = Resources.GetIdentifier("speakPetnameSwitch", "id", PackageName);
                if (speakId != 0) speakPetSwitch = FindViewById<Switch>(speakId);
            }
            catch { }
            var speechRateSeekBarId = Resources.GetIdentifier("speechRateSeekBar", "id", PackageName);
            var speechRateValueId = Resources.GetIdentifier("speechRateValue", "id", PackageName);
            var speechRateSeekBar = speechRateSeekBarId != 0 ? FindViewById<SeekBar>(speechRateSeekBarId) : null;
            var speechRateValue = speechRateValueId != 0 ? FindViewById<TextView>(speechRateValueId) : null;
            var startBtn = FindViewById<Button>(Resource.Id.startBtn);
            var stopBtn = FindViewById<Button>(Resource.Id.stopBtn);
            var fetchRelaysBtn = FindViewById<Button>(Resource.Id.fetchRelaysBtn);
            
            // New views
            var ttsSwitch = FindViewById<Switch>(Resource.Id.ttsSwitch);
            var ttsSettingsContainer = FindViewById<LinearLayout>(Resource.Id.ttsSettingsContainer); // Added container
            var ttsAdvancedToggleBtn = FindViewById<Button>(Resource.Id.ttsAdvancedToggleBtn);
            var ttsAdvancedSettingsContainer = FindViewById<LinearLayout>(Resource.Id.ttsAdvancedSettingsContainer);
            var musicSwitch = FindViewById<Switch>(Resource.Id.musicStatusSwitch);
            var autoStopSwitch = FindViewById<Switch>(Resource.Id.autoStopSwitch);
            var skipContentWarningSwitch = FindViewById<Switch>(Resource.Id.skipContentWarningSwitch);
            var speakReactionSwitch = FindViewById<Switch>(Resource.Id.speakReactionSwitch);
            var testPostBtn = FindViewById<Button>(Resource.Id.testPostBtn);
            var grantBtn = FindViewById<Button>(Resource.Id.grantListenerBtn);
            var offTimerSwitch = FindViewById<Switch>(Resource.Id.offTimerSwitch);
            var offTimerMinutesEdit = FindViewById<EditText>(Resource.Id.offTimerMinutesEdit);
            var offTimerDisableOnEndSwitch = FindViewById<Switch>(Resource.Id.offTimerDisableOnEndSwitch);
            
            _lastContentView = FindViewById<TextView>(Resource.Id.lastContentText);
            _musicDebugText = FindViewById<TextView>(Resource.Id.musicStatusDebugText);
            _offTimerCountdownView = FindViewById<TextView>(Resource.Id.offTimerCountdownText);
            var followStatusText = FindViewById<TextView>(Resource.Id.followStatusText);
            var muteStatusText = FindViewById<TextView>(Resource.Id.muteStatusText);
            var mutedWordsStatusText = FindViewById<TextView>(Resource.Id.mutedWordsStatusText);
            var truncateEdit = FindViewById<EditText>(Resource.Id.truncateEdit);
            // optional ellipsis field (may be absent in some layouts)
            var truncateEllipsis = FindViewById<EditText>(Resource.Id.truncateEllipsisEdit);
            _truncateEllipsisField = truncateEllipsis;
            try
            {
                var npubErrId = Resources.GetIdentifier("npubErrorText", "id", PackageName);
                if (npubErrId != 0) npubError = FindViewById<TextView>(npubErrId);
            }
            catch { }

            // Ensure required views are present to satisfy nullability and avoid runtime NREs
            if (relayEdit == null || npubEdit == null || allowOthersSwitch == null ||
                voiceFollowedSpinner == null || voiceOtherSpinner == null || refreshVoicesBtn == null ||
                startBtn == null || stopBtn == null || _lastContentView == null || followStatusText == null ||
                muteStatusText == null ||
                truncateEdit == null || voiceLangSpinner == null)
            {
                // Critical layout elements missing; bail out
                try { Toast.MakeText(this, "UI initialization failed", ToastLength.Short).Show(); } catch { }
                return;
            }

            // From this point locals are known to be non-null — create non-nullable aliases to inform the compiler
            var relay = (EditText)relayEdit!;
            var npub = (EditText)npubEdit!;
            var npubLayout = FindViewById<Google.Android.Material.TextField.TextInputLayout>(Resource.Id.npubInputLayout);
            var nsec = (EditText?)nsecEdit;
            // keep reference for updating from incoming intents
            _npubEdit_field = npub;
            var allowOthers = (Switch)allowOthersSwitch!;
            var voiceFollowed = (Spinner)voiceFollowedSpinner!;
            var voiceOther = (Spinner)voiceOtherSpinner!;
            var refreshVoices = (Button)refreshVoicesBtn!;
            var voiceLang = (Spinner)voiceLangSpinner!;
            var speechSeek = (SeekBar?)speechRateSeekBar;
            var speechVal = (TextView?)speechRateValue;
            var start = (Button)startBtn!;
            var stop = (Button)stopBtn!;
            var lastContent = (TextView)_lastContentView!;
            var followStatus = (TextView)followStatusText!;
            var muteStatus = (TextView)muteStatusText!;
            var truncate = (EditText)truncateEdit!;
            // If ellipsis EditText exists, populate from prefs and wire saving on focus loss
            try
            {
                if (truncateEllipsis != null)
                {
                    try
                    {
                        var prefss = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var ell = prefss?.GetString(PREF_TRUNCATE_ELLIPSIS, " ...") ?? " ...";
                        truncateEllipsis.Text = ell;
                    }
                    catch { }
                    truncateEllipsis.FocusChange += (s, e) =>
                    {
                        if (!e.HasFocus)
                        {
                            try
                            {
                                var val = truncateEllipsis.Text ?? string.Empty;
                                var prefs2 = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                                var edit2 = prefs2?.Edit();
                                if (edit2 != null) { edit2.PutString(PREF_TRUNCATE_ELLIPSIS, val); edit2.Apply(); }
                            }
                            catch { }
                        }
                    };
                }
            }
            catch { }

            // helper to set Enabled + visual appearance
            void SetControlEnabled(View? v, bool enabled)
            {
                if (v == null) return;
                try
                {
                    v.Enabled = enabled;
                    v.Alpha = enabled ? 1.0f : 0.45f;
                    if (v is EditText et)
                    {
                        try { et.Focusable = enabled; } catch { }
                        try { et.FocusableInTouchMode = enabled; } catch { }
                        et.Clickable = enabled;
                        try { et.SetTextColor(enabled ? DialogHelper.OnSurfaceColor(this) : DialogHelper.OnSurfaceVariantColor(this)); } catch { }
                    }
                }
                catch { }
            }

            // Helper to validate npub input format
            bool IsNpubValid(string? input)
            {
                if (string.IsNullOrWhiteSpace(input)) return false;
                var s = input.Trim();

                // Accept only exact npub1... token or exact 64-hex string
                try
                {
                    var m = CreateNpubPlainRegex().Match(s);
                    if (m.Success && m.Index == 0 && m.Length == s.Length)
                    {
                        // Typical npub bech32 length for 32-byte payload + 6 checksum: hrp(4) + '1' + 58 = 63
                        if (s.Length == 63) return true;
                        return false;
                    }
                }
                catch { }

                try { if (CreateHex64Regex().IsMatch(s)) return true; } catch { }

                return false;
            }

            bool IsNsecValid()
            {
                if (nsec == null) return false;
                var t = nsec.Text?.Trim() ?? "";
                if (!t.StartsWith("nsec1")) return false;
                try
                {
                    var (hrp, data) = NostrKeyDecoder.Bech32Decode(t);
                    return hrp == "nsec" && data != null;
                }
                catch { return false; }
            }

            // restore saved relay + npub + nsec
            string savedEllipsis = " ...";
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                relay.Text = prefs.GetString(PREF_RELAY, "wss://relay-jp.nostr.wirednet.jp/");
                npub.Text = prefs.GetString(PREF_NPUB, string.Empty);
                if (npubLayout != null && !string.IsNullOrEmpty(npub.Text))
                {
                    UserProfileLoader.LoadAvatar(this, npubLayout, npub.Text, relay.Text);
                }
                if (nsec != null) nsec.Text = SecurePreferences.GetNsec(this);
                var savedLen = prefs.GetInt(PREF_TRUNCATE_LEN, CONTENT_TRUNCATE_LENGTH);
                truncate.Text = savedLen.ToString();
                
                allowOthers.Checked = prefs.GetBoolean(PREF_ALLOW_OTHERS, false);
                if (speakPetSwitch != null) speakPetSwitch.Checked = prefs.GetBoolean(PREF_SPEAK_PETNAME, false);
                if (musicSwitch != null) musicSwitch.Checked = prefs.GetBoolean(PREF_MUSIC_STATUS, false);
                if (autoStopSwitch != null) autoStopSwitch.Checked = prefs.GetBoolean(PREF_AUTO_STOP, true);
                if (_musicDebugText != null) _musicDebugText.Visibility = (musicSwitch != null && musicSwitch.Checked) ? ViewStates.Visible : ViewStates.Gone;
                if (ttsSwitch != null) ttsSwitch.Checked = prefs.GetBoolean(PREF_ENABLE_TTS, true);

                if (offTimerSwitch != null) offTimerSwitch.Checked = prefs.GetBoolean(PREF_OFF_TIMER_ENABLED, false);
                if (offTimerMinutesEdit != null)
                {
                    offTimerMinutesEdit.Text = prefs.GetInt(PREF_OFF_TIMER_MINUTES, 60).ToString();
                    offTimerMinutesEdit.Enabled = offTimerSwitch?.Checked ?? false;
                }
                if (offTimerDisableOnEndSwitch != null)
                {
                    offTimerDisableOnEndSwitch.Checked = prefs.GetBoolean(PREF_OFF_TIMER_DISABLE_ON_END, false);
                    offTimerDisableOnEndSwitch.Enabled = offTimerSwitch?.Checked ?? false;
                }
                
                // restore speech rate (0.50..1.50) -> progress (0..200)
                if (speechSeek != null)
                {
                   var savedRate = prefs.GetFloat("pref_speech_rate", 1.0f);
                   var p = (int)((savedRate - 0.5f) * 200f);
                   if (p < 0) p = 0; if (p > 200) p = 200;
                   speechSeek.Progress = p;
                   if (speechVal != null) speechVal.Text = string.Format("{0:0.00}x", savedRate);
                }

                // Initialize container visibility
                if (ttsSwitch != null)
                {
                    var isTtsEnabled = ttsSwitch.Checked;
                    if (ttsSettingsContainer != null) ttsSettingsContainer.Visibility = isTtsEnabled ? ViewStates.Visible : ViewStates.Gone;
                    if (autoStopSwitch != null) autoStopSwitch.Visibility = isTtsEnabled ? ViewStates.Visible : ViewStates.Gone;
                }
            }
            catch
            {
                try
                {
                    // Fallback: prompt for relay + npub to recover from broken state
                    relay.Text = "wss://relay-jp.nostr.wirednet.jp/";
                    npub.Text = string.Empty;
                    nsec.Text = string.Empty;
                    truncate.Text = CONTENT_TRUNCATE_LENGTH.ToString();
                }
                catch { }
            }
            // Debug: show saved language preference at startup
            try
            {
                var prefsDbg = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var savedLangDbg = prefsDbg?.GetString(PREF_VOICE_LANG, null) ?? "(none)";
                Android.Util.Log.Info("nokandro", $"OnCreate: saved PREF_VOICE_LANG={savedLangDbg}");
                try { Toast.MakeText(this, $"Saved lang: {savedLangDbg}", ToastLength.Short).Show(); } catch { }
            }
            catch { }

            // Update start button enabled state based on npub validity (and service running state)
            try
            {
                var npubText = npub.Text ?? string.Empty;
                var canStart = !NostrService.IsRunning && IsNpubValid(npubText);
                SetControlEnabled(start, canStart);
            }
            catch { }

            // React to changes in npub field and enable/disable Start accordingly
            npub.TextChanged += (s, e) =>
            {
                try
                {
                    var txt = npub.Text ?? string.Empty;
                    var canStartNow = !NostrService.IsRunning && IsNpubValid(txt);
                    SetControlEnabled(start, canStartNow);
                    // show inline validation when user types invalid non-empty value
                    try
                    {
                        if (!string.IsNullOrEmpty(txt) && !IsNpubValid(txt))
                        {
                            if (npubError != null) { npubError.Text = "Invalid npub format"; npubError.Visibility = ViewStates.Visible; }
                        }
                        else
                        {
                            npubError?.Visibility = ViewStates.Gone;
                        }
                    }
                    catch { }

                    // Load user avatar icon from kind 0
                    if (npubLayout != null)
                    {
                        if (IsNpubValid(txt))
                        {
                            UserProfileLoader.LoadAvatar(this, npubLayout, txt, relay.Text);
                        }
                        else if (string.IsNullOrEmpty(txt))
                        {
                            UserProfileLoader.LoadAvatar(this, npubLayout, null, null);
                        }
                    }
                }
                catch { }
            };
            
            // Handle nsec changes
            if (nsec != null)
            {
                 nsec.TextChanged += (s, e) => 
                 {
                     try
                     {
                         // Update musicSwitch enabled state
                         SetControlEnabled(musicSwitch, !NostrService.IsRunning && IsNsecValid());

                         UpdateNsecBunkerHints();

                         var t = nsec.Text?.Trim() ?? "";
                         if (t.StartsWith("nsec1"))
                         {
                             var (hrp, data) = NostrKeyDecoder.Bech32Decode(t);
                             if (hrp == "nsec" && data != null)
                             {
                                 var priv = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                                 if (priv != null && priv.Length == 32)
                                 {
                                     var pub = NostrCrypto.GetPublicKey(priv);
                                     var pub5 = NostrKeyDecoder.ConvertBits(pub, 8, 5, true);
                                     var npubStr = NostrKeyDecoder.Bech32Encode("npub", pub5);
                                     RunOnUiThread(() => npub.Text = npubStr);
                                     
                                     // Save nsec
                                     SecurePreferences.SaveNsec(this, t);
                                 }
                             }
                         }
                     }
                     catch {}
                 };
            }

            // save allowOthers when toggled
            allowOthers.CheckedChange += (s, e) =>
            {
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    var edit = prefs?.Edit();
                    if (edit != null)
                    {
                        edit.PutBoolean(PREF_ALLOW_OTHERS, allowOthers.Checked);
                        edit.Apply();
                    }
                }
                catch { }
            };

            // save speakPetname preference
            if (speakPetSwitch != null)
            {
                speakPetSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_SPEAK_PETNAME, e.IsChecked);
                            edit.Apply();
                        }
                    }
                    catch { }
                };
            }
            
            // save TTS preference and toggle container visibility
            if (ttsSwitch != null)
            {
                ttsSwitch.CheckedChange += (s, e) =>
                {
                     try
                     {
                         var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                         var edit = prefs?.Edit();
                         if (edit != null)
                         {
                             edit.PutBoolean(PREF_ENABLE_TTS, e.IsChecked);
                             edit.Apply();
                         }
                         
                         if (ttsSettingsContainer != null)
                         {
                             ttsSettingsContainer.Visibility = e.IsChecked ? ViewStates.Visible : ViewStates.Gone;
                         }
                         if (autoStopSwitch != null)
                         {
                             autoStopSwitch.Visibility = e.IsChecked ? ViewStates.Visible : ViewStates.Gone;
                         }
                     }
                     catch { }
                };
            }

            if (ttsAdvancedToggleBtn != null && ttsAdvancedSettingsContainer != null)
            {
                ttsAdvancedToggleBtn.Click += (s, e) =>
                {
                    if (ttsAdvancedSettingsContainer.Visibility == ViewStates.Gone)
                    {
                        ttsAdvancedSettingsContainer.Visibility = ViewStates.Visible;
                        ttsAdvancedToggleBtn.Text = "Hide Advanced Settings ▲";
                    }
                    else
                    {
                        ttsAdvancedSettingsContainer.Visibility = ViewStates.Gone;
                        ttsAdvancedToggleBtn.Text = "Show Advanced Settings ▼";
                    }
                };
            }

            // save skipContentWarning preference
            if (skipContentWarningSwitch != null)
            {
                // load initial value
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    skipContentWarningSwitch.Checked = prefs?.GetBoolean(PREF_SKIP_CW, false) ?? false;
                }
                catch { }

                skipContentWarningSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_SKIP_CW, e.IsChecked);
                            edit.Apply();
                        }
                    }
                    catch { }
                };
            }

            // save speakReaction preference
            if (speakReactionSwitch != null)
            {
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    speakReactionSwitch.Checked = prefs?.GetBoolean(PREF_SPEAK_REACTION, true) ?? true;
                }
                catch { }

                speakReactionSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_SPEAK_REACTION, e.IsChecked);
                            edit.Apply();
                        }
                    }
                    catch { }
                };
            }

            // music switch logic
            if (musicSwitch != null)
            {
                void CheckListenerPerm()
                {
                    try
                    {
                        if (musicSwitch.Checked)
                        {
                            var enabledListeners = Android.Provider.Settings.Secure.GetString(ContentResolver, "enabled_notification_listeners");
                            var hasPerm = !string.IsNullOrEmpty(enabledListeners) && enabledListeners.Contains(PackageName);
                            if (grantBtn != null) grantBtn.Visibility = hasPerm ? ViewStates.Gone : ViewStates.Visible;
                            // Show auth button if enabled
                            // if (testPostBtn != null) testPostBtn.Visibility = ViewStates.Visible;
                        }
                        else
                        {
                            if (grantBtn != null) grantBtn.Visibility = ViewStates.Gone;
                            // if (testPostBtn != null) testPostBtn.Visibility = ViewStates.Gone;
                        }
                    }
                    catch { }
                }

                musicSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_MUSIC_STATUS, musicSwitch.Checked);
                            edit.Apply();
                        }
                        if (_musicDebugText != null) _musicDebugText.Visibility = musicSwitch.Checked ? ViewStates.Visible : ViewStates.Gone;
                        CheckListenerPerm();

                        // Notify running service
                        var intent = new Intent("nokandro.ACTION_SET_MUSIC_STATUS");
                        intent.PutExtra("enabled", musicSwitch.Checked);
                        LocalBroadcast.SendBroadcast(this, intent);
                    }
                    catch { }
                };
                
                // Initial check
                CheckListenerPerm();
            }

            // Amber logic removed

            // save autoStop preference
            if (autoStopSwitch != null)
            {
                autoStopSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_AUTO_STOP, e.IsChecked);
                            edit.Apply();
                        }
                    }
                    catch { }
                };
            }

            // off-timer switch + minutes
            if (offTimerSwitch != null)
            {
                offTimerSwitch.CheckedChange += (s, e) =>
                {
                    if (_isUpdatingOffTimerUi) return;
                    try
                    {
                        SetControlEnabled(offTimerMinutesEdit, !NostrService.IsRunning && e.IsChecked);
                        SetControlEnabled(offTimerDisableOnEndSwitch, e.IsChecked);
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        var val = int.TryParse(offTimerMinutesEdit?.Text, out var v) ? v : (prefs?.GetInt(PREF_OFF_TIMER_MINUTES, 60) ?? 60);
                        if (val < 1) val = 1;
                        if (edit != null)
                        {
                            edit.PutBoolean(PREF_OFF_TIMER_ENABLED, e.IsChecked);
                            edit.PutInt(PREF_OFF_TIMER_MINUTES, val);
                            edit.Apply();
                        }

                        if (NostrService.IsRunning)
                        {
                            var timerIntent = new Intent(this, typeof(NostrService));
                            timerIntent.SetAction(NostrService.ACTION_SET_OFF_TIMER);
                            timerIntent.PutExtra("enabled", e.IsChecked);
                            timerIntent.PutExtra("minutes", val);
                            timerIntent.PutExtra("disableOnEnd", offTimerDisableOnEndSwitch?.Checked ?? false);
                            StartService(timerIntent);

                            if (e.IsChecked)
                            {
                                var endTime = DateTime.UtcNow.AddMinutes(val);
                                SaveCountdownEndTime(endTime);
                                StartCountdown(endTime);
                            }
                            else
                            {
                                StopCountdown();
                                ClearCountdownEndTime();
                            }
                        }
                    }
                    catch { }
                };
            }
            if (offTimerDisableOnEndSwitch != null)
            {
                offTimerDisableOnEndSwitch.CheckedChange += (s, e) =>
                {
                    if (_isUpdatingOffTimerUi) return;
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null) { edit.PutBoolean(PREF_OFF_TIMER_DISABLE_ON_END, e.IsChecked); edit.Apply(); }
                    }
                    catch { }
                };
            }

            var widgetOpenInBrowserSwitch = FindViewById<Switch>(Resource.Id.widgetOpenInBrowserSwitch);
            var widgetClientUrlEdit = FindViewById<EditText>(Resource.Id.widgetClientUrlEdit);
            if (widgetOpenInBrowserSwitch != null)
            {
                widgetOpenInBrowserSwitch.Checked = _settingsRepo.WidgetOpenInBrowser;
                widgetOpenInBrowserSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        _settingsRepo.WidgetOpenInBrowser = e.IsChecked;
                        LiveNoteWidget.UpdateAllWidgets(this);
                    }
                    catch { }
                };
            }
            if (widgetClientUrlEdit != null)
            {
                widgetClientUrlEdit.Text = _settingsRepo.WidgetClientUrl;
                widgetClientUrlEdit.AfterTextChanged += (s, e) =>
                {
                    try
                    {
                        _settingsRepo.WidgetClientUrl = widgetClientUrlEdit.Text?.Trim() ?? "";
                    }
                    catch { }
                };
                widgetClientUrlEdit.FocusChange += (s, e) =>
                {
                    if (!e.HasFocus)
                    {
                        try
                        {
                            var normalized = _settingsRepo.WidgetClientUrl;
                            if (!string.Equals(widgetClientUrlEdit.Text, normalized, StringComparison.Ordinal))
                                widgetClientUrlEdit.Text = normalized;
                            LiveNoteWidget.UpdateAllWidgets(this);
                        }
                        catch { }
                    }
                };
                widgetClientUrlEdit.EditorAction += (s, e) =>
                {
                    if (e.ActionId == Android.Views.InputMethods.ImeAction.Done
                        || e.ActionId == Android.Views.InputMethods.ImeAction.Go)
                    {
                        try
                        {
                            var normalized = _settingsRepo.WidgetClientUrl;
                            if (!string.Equals(widgetClientUrlEdit.Text, normalized, StringComparison.Ordinal))
                                widgetClientUrlEdit.Text = normalized;
                            LiveNoteWidget.UpdateAllWidgets(this);
                        }
                        catch { }
                    }
                };
            }
            if (offTimerMinutesEdit != null)
            {
                offTimerMinutesEdit.FocusChange += (s, e) =>
                {
                    if (!e.HasFocus)
                    {
                        try
                        {
                            var val = int.TryParse(offTimerMinutesEdit.Text, out var v) ? v : 60;
                            if (val < 1) { val = 1; offTimerMinutesEdit.Text = val.ToString(); }
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var edit = prefs?.Edit();
                            if (edit != null) { edit.PutInt(PREF_OFF_TIMER_MINUTES, val); edit.Apply(); }
                        }
                        catch { }
                    }
                };
            }

            // Test Post Button logic
            if (testPostBtn != null)
            {
                testPostBtn.Click += (s, e) =>
                {
                   if (!NostrService.IsRunning)
                   {
                        Toast.MakeText(this, "Start service first", ToastLength.Short).Show();
                        return;
                   }
                   var intent = new Intent("nokandro.ACTION_TEST_POST");
                   LocalBroadcast.SendBroadcast(this, intent);
                };
            }

            if (grantBtn != null)
            {
                grantBtn.Click += (s, e) =>
                {
                    try
                    {
                        var intent = new Intent("android.settings.ACTION_NOTIFICATION_LISTENER_SETTINGS");
                        StartActivity(intent);
                    }
                    catch { try { Toast.MakeText(this, "Could not open settings", ToastLength.Short).Show(); } catch { } }
                };
            }

            // --- NIP-46 Bunker ---
            var bunkerSwitch = FindViewById<Switch>(Resource.Id.bunkerSwitch);
            var bunkerContainer = FindViewById<LinearLayout>(Resource.Id.bunkerContainer);
            var bunkerRelayEdit = FindViewById<EditText>(Resource.Id.bunkerRelayEdit);
            var bunkerAutoStartSwitch = FindViewById<Switch>(Resource.Id.bunkerAutoStartSwitch);
            var bunkerUriText = FindViewById<TextView>(Resource.Id.bunkerUriText);
            var bunkerCopyBtn = FindViewById<Button>(Resource.Id.bunkerCopyBtn);
            var bunkerShowQrBtn = FindViewById<Button>(Resource.Id.bunkerShowQrBtn);
            var bunkerResetSecretBtn = FindViewById<Button>(Resource.Id.bunkerResetSecretBtn);
            _bunkerStatusContainer = FindViewById<LinearLayout>(Resource.Id.bunkerStatusContainer);
            _bunkerStatusDot = FindViewById<View>(Resource.Id.bunkerStatusDot);
            _bunkerStatusText = FindViewById<TextView>(Resource.Id.bunkerStatusText);
            _bunkerBatteryOptBtn = FindViewById<Button>(Resource.Id.bunkerBatteryOptBtn);

            if (_bunkerStatusContainer != null)
            {
                _bunkerStatusContainer.Clickable = true;
                _bunkerStatusContainer.Focusable = true;
                _bunkerStatusContainer.Click += (s, e) =>
                {
                    ShowLogHistoryDialog("Bunker Log History", BunkerService.GetBunkerLogs, BunkerService.ClearBunkerLogs);
                };
            }

            // restore bunker relays from prefs
            if (bunkerRelayEdit != null)
            {
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    bunkerRelayEdit.Text = prefs?.GetString(PREF_BUNKER_RELAY, SettingsRepository.DEFAULT_BUNKER_RELAYS) ?? SettingsRepository.DEFAULT_BUNKER_RELAYS;
                }
                catch { bunkerRelayEdit.Text = SettingsRepository.DEFAULT_BUNKER_RELAYS; }

                bunkerRelayEdit.FocusChange += (s, e) =>
                {
                    if (!e.HasFocus)
                    {
                        try
                        {
                            var val = bunkerRelayEdit.Text?.Trim();
                            if (string.IsNullOrWhiteSpace(val))
                                val = SettingsRepository.DEFAULT_BUNKER_RELAYS;
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var edit = prefs?.Edit();
                            if (edit != null) { edit.PutString(PREF_BUNKER_RELAY, val); edit.Apply(); }
                        }
                        catch { }
                    }
                };
            }

            // Register bunker service broadcasts
            _bunkerReceiver = new BroadcastReceiver();
            _bunkerReceiver.Receive += (ctx, intent) =>
            {
                if (intent.Action == "nokandro.ACTION_BUNKER_STARTED" || intent.Action == "nokandro.ACTION_BUNKER_URI_CHANGED")
                {
                    var uri = intent.GetStringExtra("bunkerUri") ?? "";

                    // Persist the secret so the bunker URI survives restarts
                    try
                    {
                        var u = new Uri(uri);
                        var qs = System.Web.HttpUtility.ParseQueryString(u.Query);
                        var sec = qs["secret"];
                        if (!string.IsNullOrEmpty(sec))
                        {
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var edit = prefs?.Edit();
                            if (edit != null) { edit.PutString(PREF_BUNKER_SECRET, sec); edit.Apply(); }
                        }
                    }
                    catch { }

                    RunOnUiThread(() =>
                    {
                        if (bunkerUriText != null) bunkerUriText.Text = uri;
                        if (intent.Action == "nokandro.ACTION_BUNKER_STARTED")
                            UpdateBunkerStatusDisplay("Bunker: starting...", false, isStarting: true);
                        UpdateNostrConnectUIState(true);
                        UpdateBatteryOptimizationButton();
                    });
                    if (intent.Action == "nokandro.ACTION_BUNKER_STARTED")
                    {
                        try { _bunkerController.UpdateStartedState(true); } catch { }
                        try
                        {
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var edit = prefs?.Edit();
                            if (edit != null) { edit.PutBoolean(PREF_BUNKER_ENABLED, true); edit.Apply(); }
                        }
                        catch { }
                        try
                        {
                            RestoreNostrConnectClients(nsec);
                        }
                        catch { }
                    }
                    return;
                }
                else if (intent.Action == "nokandro.ACTION_BUNKER_LOG")
                {
                    var msg = intent.GetStringExtra("message") ?? "";
                    var isRun = msg.Contains("running", StringComparison.OrdinalIgnoreCase) || msg.Contains("waiting", StringComparison.OrdinalIgnoreCase);
                    var isStart = msg.Contains("starting", StringComparison.OrdinalIgnoreCase) || msg.Contains("connecting", StringComparison.OrdinalIgnoreCase);
                    UpdateBunkerStatusDisplay("Bunker: " + msg, isRun, isStart);
                }
                else if (intent.Action == "nokandro.ACTION_BUNKER_STOPPED")
                {
                    try { _bunkerController.UpdateStartedState(false); } catch { }
                    RunOnUiThread(() =>
                    {
                        UpdateBunkerStatusDisplay("Bunker: stopped", false);
                        if (bunkerUriText != null) bunkerUriText.Text = "";
                        // sync switch state
                        try { if (bunkerSwitch != null && bunkerSwitch.Checked) bunkerSwitch.Checked = false; } catch { }
                        // re-enable relay edit
                        try { if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = true; bunkerRelayEdit.Alpha = 1.0f; } } catch { }
                        UpdateNostrConnectUIState(false);
                        UpdateBatteryOptimizationButton();
                    });
                    // Persist desired bunker disabled state
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null) { edit.PutBoolean(PREF_BUNKER_ENABLED, false); edit.Apply(); }
                    }
                    catch { }
                }
                else if (intent.Action == "nokandro.ACTION_BUNKER_CLIENT_AUTHORIZED"
                    || intent.Action == "nokandro.ACTION_BUNKER_CLIENTS_CHANGED"
                    || intent.Action == "nokandro.ACTION_BUNKER_CLIENT_RECONNECTED"
                    || intent.Action == "nokandro.ACTION_BUNKER_CLIENT_ACTIVITY")
                {
                    try
                    {
                        RunOnUiThread(() =>
                        {
                            RefreshBunkerAuthorizedList();
                            if (_lastNcPubkeys != null && _lastNcUris != null)
                                RefreshNostrConnectClientList(_lastNcPubkeys, _lastNcUris);
                        });
                    }
                    catch { }
                }
                else if (intent.Action == Nip55LogStore.ACTION_NIP55_LOG)
                {
                    try { RunOnUiThread(() => UpdateNip55LogSummary()); } catch { }
                }
                else if (intent.Action == Nip07PermissionStore.ACTION_NIP07_PERMISSIONS_CHANGED)
                {
                    try { RunOnUiThread(() => RefreshNip07PermissionList()); } catch { }
                }

            };
            try
            {
                var bunkerFilter = new IntentFilter();
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_STARTED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_URI_CHANGED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_LOG");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_STOPPED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_CLIENT_AUTHORIZED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_CLIENTS_CHANGED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_CLIENT_RECONNECTED");
                bunkerFilter.AddAction("nokandro.ACTION_BUNKER_CLIENT_ACTIVITY");
                bunkerFilter.AddAction(Nip55LogStore.ACTION_NIP55_LOG);
                bunkerFilter.AddAction(Nip07PermissionStore.ACTION_NIP07_PERMISSIONS_CHANGED);
                LocalBroadcast.RegisterReceiver(_bunkerReceiver, bunkerFilter);
            }
            catch { }

            // Populate authorized clients list UI
            try { RefreshBunkerAuthorizedList(); } catch { }

            var bunkerStore = new BunkerClientStore(this);

            if (bunkerAutoStartSwitch != null)
            {
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    bunkerAutoStartSwitch.Checked = prefs?.GetBoolean(PREF_BUNKER_AUTOSTART_BOOT, false) ?? false;
                }
                catch { }

                bunkerAutoStartSwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null) { edit.PutBoolean(PREF_BUNKER_AUTOSTART_BOOT, e.IsChecked); edit.Apply(); }
                    }
                    catch { }
                };
            }

            var nip46ConfirmSensitiveSwitch = FindViewById<Switch>(Resource.Id.nip46ConfirmSensitiveSwitch);
            if (nip46ConfirmSensitiveSwitch != null)
            {
                try { nip46ConfirmSensitiveSwitch.Checked = _settingsRepo.Nip46ConfirmSensitiveKinds; } catch { }
                nip46ConfirmSensitiveSwitch.CheckedChange += (s, e) =>
                {
                    try { _settingsRepo.Nip46ConfirmSensitiveKinds = e.IsChecked; } catch { }
                };
            }

            var nip46SeparateSignerKeySwitch = FindViewById<Switch>(Resource.Id.nip46SeparateSignerKeySwitch);
            if (nip46SeparateSignerKeySwitch != null)
            {
                try { nip46SeparateSignerKeySwitch.Checked = _settingsRepo.Nip46SeparateSignerKey; } catch { }
                nip46SeparateSignerKeySwitch.CheckedChange += (s, e) =>
                {
                    try
                    {
                        if (_settingsRepo.Nip46SeparateSignerKey == e.IsChecked) return;
                        _settingsRepo.Nip46SeparateSignerKey = e.IsChecked;
                        if (BunkerService.IsBunkerActive && IsNsecValid())
                        {
                            StartBunkerService(bunkerRelayEdit, nsec);
                        }
                    }
                    catch { }
                };
            }

            if (_bunkerBatteryOptBtn != null)
            {
                UpdateBatteryOptimizationButton();
                _bunkerBatteryOptBtn.Click += (s, e) => RequestIgnoreBatteryOptimizations();
            }


            if (bunkerSwitch != null)
            {
                 // Restore switch state from running service (use IsBunkerActive to distinguish from nostrconnect-only)
                 try
                 {
                     var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                     var wantBunker = prefs?.GetBoolean(PREF_BUNKER_ENABLED, false) ?? false;
                     bunkerSwitch.Checked = BunkerService.IsBunkerActive || wantBunker;
                 }
                 catch
                 {
                     if (BunkerService.IsBunkerActive) bunkerSwitch.Checked = true;
                 }
                // Disable relay edit while bunker is running
                try { if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = !BunkerService.IsBunkerActive; bunkerRelayEdit.Alpha = BunkerService.IsBunkerActive ? 0.45f : 1.0f; } } catch { }

                var suppressBunkerSwitchEvent = false;

                void ApplyBunkerSwitchState(bool isChecked)
                {
                    if (bunkerContainer != null)
                        bunkerContainer.Visibility = isChecked ? ViewStates.Visible : ViewStates.Gone;

                    // Enable/disable relay edit based on bunker state
                    try { if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = !isChecked; bunkerRelayEdit.Alpha = isChecked ? 0.45f : 1.0f; } } catch { }

                    // Persist user's bunker switch preference
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null) { edit.PutBoolean(PREF_BUNKER_ENABLED, isChecked); edit.Apply(); }
                    }
                    catch { }

                    UpdateNostrConnectUIState(isChecked);

                    if (isChecked && !BunkerService.IsBunkerActive)
                    {
                        StartBunkerService(bunkerRelayEdit, nsec);
                        MaybePromptBatteryOptimization();
                    }
                    else if (!isChecked && BunkerService.IsBunkerActive)
                    {
                        StopBunkerService();
                    }
                }

                bunkerSwitch.CheckedChange += (s, e) =>
                {
                    if (suppressBunkerSwitchEvent) return;

                    if (e.IsChecked && !BunkerService.IsBunkerActive)
                    {
                        try
                        {
                            var pairedBunkerClients = bunkerStore.GetBunkerAuthorized(this);
                            var lastActiveRaw = _settingsRepo.LastActiveBunkerRelays;
                            if (pairedBunkerClients.Count > 0 && !string.IsNullOrWhiteSpace(lastActiveRaw))
                            {
                                var prevRelays = SettingsRepository.ParseRelayList(lastActiveRaw);
                                var nextRaw = bunkerRelayEdit?.Text?.Trim();
                                if (string.IsNullOrWhiteSpace(nextRaw))
                                    nextRaw = SettingsRepository.DEFAULT_BUNKER_RELAYS;
                                var nextRelays = SettingsRepository.ParseRelayList(nextRaw);
                                if (nextRelays.Length == 0)
                                    nextRelays = SettingsRepository.ParseRelayList(SettingsRepository.DEFAULT_BUNKER_RELAYS);

                                if (!SettingsRepository.HasRelayOverlap(prevRelays, nextRelays))
                                {
                                    void RevertSwitch()
                                    {
                                        suppressBunkerSwitchEvent = true;
                                        try
                                        {
                                            bunkerSwitch.Checked = false;
                                            if (bunkerContainer != null) bunkerContainer.Visibility = ViewStates.Gone;
                                            if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = true; bunkerRelayEdit.Alpha = 1.0f; }
                                        }
                                        finally
                                        {
                                            suppressBunkerSwitchEvent = false;
                                        }
                                    }

                                    var warnDialog = DialogHelper.CreateBuilder(this)
                                        .SetTitle("Bunker relays replaced")
                                        .SetMessage("None of the previous Bunker relays remain in the new list.\nExisting bunker:// clients will need to reconnect using the updated bunker:// URI.\n\nStart Bunker with the new relays?")
                                        .SetPositiveButton("Start", (ds, de) => ApplyBunkerSwitchState(true))
                                        .SetNegativeButton("Cancel", (ds, de) => RevertSwitch())
                                        .Create();
                                    warnDialog.CancelEvent += (ds, de) => RevertSwitch();
                                    warnDialog.Show();
                                    DialogHelper.ApplyThemeColors(warnDialog, this);
                                    return;
                                }
                            }
                        }
                        catch { }
                    }

                    ApplyBunkerSwitchState(e.IsChecked);
                };
                // Restore user's desired bunker state (attempt start if user had enabled it)
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    var want = prefs?.GetBoolean(PREF_BUNKER_ENABLED, false) ?? false;
                    UpdateNostrConnectUIState(BunkerService.IsBunkerActive || want);
                    var autoStart = want || (nsec != null && IsNsecValid() && !string.IsNullOrWhiteSpace(bunkerRelayEdit?.Text));
                    if (autoStart && !BunkerService.IsBunkerActive)
                    {
                        // Start explicitly so startup does not depend on the switch event order.
                        StartBunkerService(bunkerRelayEdit, nsec);
                        if (bunkerSwitch != null)
                        {
                            suppressBunkerSwitchEvent = true;
                            try
                            {
                                bunkerSwitch.Checked = true;
                                if (bunkerContainer != null) bunkerContainer.Visibility = ViewStates.Visible;
                                if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = false; bunkerRelayEdit.Alpha = 0.45f; }
                            }
                            finally
                            {
                                suppressBunkerSwitchEvent = false;
                            }
                        }

                        if (!BunkerService.IsBunkerActive)
                        {
                            var retrySwitch = bunkerSwitch;
                            var retryRelay = bunkerRelayEdit;
                            var retryNsec = nsec;
                            retrySwitch?.PostDelayed(new Java.Lang.Runnable(() =>
                            {
                                try
                                {
                                    if (!BunkerService.IsBunkerActive)
                                        StartBunkerService(retryRelay, retryNsec);
                                }
                                catch { }
                            }), 1500);
                        }
                    }
                }
                catch { }
            }

            if (bunkerCopyBtn != null)
            {
                bunkerCopyBtn.Click += (s, e) =>
                {
                    try
                    {
                        // 現在のBunkerインスタンスのURIをコピー
                        var uri = BunkerService.CurrentBunkerInstance?.BunkerUri;
                        if (string.IsNullOrEmpty(uri)) return;
                        var cm = (Android.Content.ClipboardManager?)GetSystemService(ClipboardService);
                        if (cm != null) cm.PrimaryClip = Android.Content.ClipData.NewPlainText("bunker", uri);
                        Toast.MakeText(this, "Copied", ToastLength.Short)?.Show();
                    }
                    catch { }
                };
            }

            if (bunkerShowQrBtn != null)
            {
                bunkerShowQrBtn.Click += (s, e) =>
                {
                    try
                    {
                        var uri = BunkerService.CurrentBunkerInstance?.BunkerUri ?? BunkerService.LastBunkerUri;
                        if (string.IsNullOrEmpty(uri))
                        {
                            Toast.MakeText(this, "Bunker is not running", ToastLength.Short)?.Show();
                            return;
                        }
                        ShowBunkerQrDialog(uri);
                    }
                    catch (Exception ex)
                    {
                        Toast.MakeText(this, "QR error: " + ex.Message, ToastLength.Short)?.Show();
                    }
                };
            }

            if (bunkerResetSecretBtn != null)
            {
                bunkerResetSecretBtn.Click += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var saved = prefs?.GetString(PREF_BUNKER_SECRET, null);
                        if (string.IsNullOrEmpty(saved))
                        {
                            Toast.MakeText(this, "No saved secret", ToastLength.Short)?.Show();
                            return;
                        }

                        var resetDialog = DialogHelper.CreateBuilder(this)
                             .SetTitle("Reset Bunker Secret")
                             .SetMessage("Reset the bunker secret and remove all paired clients?\nThe bunker will stop. After you turn it on again, share the new bunker URI with every client.")
                             .SetPositiveButton("Reset", (sender, args) =>
                             {
                                 try
                                 {
                                     var edit = prefs?.Edit();
                                     if (edit != null) { edit.Remove(PREF_BUNKER_SECRET); edit.Apply(); }
                                     try { new BunkerClientStore(this).ClearAllPairings(); } catch { }

                                     try { RefreshBunkerAuthorizedList(); } catch { }

                                     // Stop bunker and uncheck switch so next start uses new secret
                                     if (BunkerService.IsRunning) StopBunkerService();
                                     try { if (bunkerSwitch != null && bunkerSwitch.Checked) bunkerSwitch.Checked = false; } catch { }
                                     Toast.MakeText(this, "Secret deleted", ToastLength.Short)?.Show();
                                 }
                                 catch { }
                             })
                             .SetNegativeButton("Cancel", (sender, args) => { })
                             .Create();

                        resetDialog.Show();
                        DialogHelper.ApplyThemeColors(resetDialog, this);
                    }
                    catch { }
                };
            }

            // --- nostrconnect:// ---
            var ncSwitchRelaysEdit = FindViewById<EditText>(Resource.Id.ncSwitchRelaysEdit);
            if (ncSwitchRelaysEdit != null)
            {
                ncSwitchRelaysEdit.Text = _settingsRepo.NostrConnectSwitchRelays;
                ncSwitchRelaysEdit.FocusChange += (s, e) =>
                {
                    if (!e.HasFocus)
                    {
                        try
                        {
                            var prevRelays = SettingsRepository.ParseRelayList(_settingsRepo.NostrConnectSwitchRelays);
                            var val = ncSwitchRelaysEdit.Text?.Trim();
                            if (string.IsNullOrWhiteSpace(val))
                            {
                                val = SettingsRepository.DEFAULT_NOSTRCONNECT_SWITCH_RELAYS;
                                ncSwitchRelaysEdit.Text = val;
                            }
                            var nextRelays = SettingsRepository.ParseRelayList(val);
                            if (nextRelays.Length == 0)
                            {
                                val = SettingsRepository.DEFAULT_NOSTRCONNECT_SWITCH_RELAYS;
                                ncSwitchRelaysEdit.Text = val;
                                nextRelays = SettingsRepository.ParseRelayList(val);
                            }

                            var changed = !SettingsRepository.AreRelayListsEqual(prevRelays, nextRelays);
                            _settingsRepo.NostrConnectSwitchRelays = val;
                            if (changed)
                            {
                                BunkerService.UpdateActiveNostrConnectSwitchRelays(nextRelays);
                                Toast.MakeText(this, "Switch relays saved (applies to new connections)", ToastLength.Short)?.Show();
                            }
                        }
                        catch { }
                    }
                };
            }

            ncUriEdit = FindViewById<EditText>(Resource.Id.ncUriEdit);
            var ncConnectBtn = FindViewById<Button>(Resource.Id.ncConnectBtn);
            _ncStatusContainer = FindViewById<LinearLayout>(Resource.Id.ncStatusContainer);
            _ncStatusDot = FindViewById<View>(Resource.Id.ncStatusDot);
            _ncStatusText = FindViewById<TextView>(Resource.Id.ncStatusText);
            _ncClientList = FindViewById<LinearLayout>(Resource.Id.ncClientList);
            _nip55LogContainer = FindViewById<LinearLayout>(Resource.Id.nip55LogContainer);
            _nip55LogDot = FindViewById<View>(Resource.Id.nip55LogDot);
            _nip55LogText = FindViewById<TextView>(Resource.Id.nip55LogText);
            _nip55ClientList = FindViewById<LinearLayout>(Resource.Id.nip55ClientList);
            try { RefreshNip55PermissionList(); } catch { }
            try { UpdateNip55LogSummary(); } catch { }

            _nip07ClientList = FindViewById<LinearLayout>(Resource.Id.nip07ClientList);
            var openBrowserFromSignerBtn = FindViewById<Button>(Resource.Id.openBrowserFromSignerBtn);
            if (openBrowserFromSignerBtn != null)
            {
                openBrowserFromSignerBtn.Click += (s, e) =>
                {
                    try { StartActivity(new Intent(this, typeof(BrowserActivity))); } catch { }
                };
            }
            try { RefreshNip07PermissionList(); } catch { }

            if (_nip55LogContainer != null)
            {
                _nip55LogContainer.Clickable = true;
                _nip55LogContainer.Focusable = true;
                _nip55LogContainer.Click += (s, e) =>
                {
                    ShowLogHistoryDialog(
                        "NIP-55 Signer Log History",
                        () => Nip55LogStore.GetLogs(this),
                        () =>
                        {
                            Nip55LogStore.Clear(this);
                            UpdateNip55LogSummary();
                        });
                };
            }

            if (_ncStatusContainer != null)
            {
                _ncStatusContainer.Clickable = true;
                _ncStatusContainer.Focusable = true;
                _ncStatusContainer.Click += (s, e) =>
                {
                    ShowLogHistoryDialog("NostrConnect Log History", BunkerService.GetNcLogs, BunkerService.ClearNcLogs);
                };
            }

            if (ncConnectBtn != null)
            {
                ncConnectBtn.Click += (s, e) =>
                {
                    var uriText = ncUriEdit?.Text?.Trim() ?? "";
                    if (!NostrConnectUri.TryParse(uriText, out var parsed) || parsed == null)
                    {
                        Toast.MakeText(this, "Invalid nostrconnect:// URI (relay and secret required)", ToastLength.Short)?.Show();
                        return;
                    }
                    StartNostrConnectSession(parsed.RawUri, nsec);
                    if (ncUriEdit != null) ncUriEdit.Text = "";
                };
            }

            // QR code scanning via Google Code Scanner
            var ncScanQrBtn = FindViewById<Button>(Resource.Id.ncScanQrBtn);
            if (ncScanQrBtn != null)
            {
                ncScanQrBtn.Click += (s, e) =>
                {
                    try
                    {
                        var options = new Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScannerOptions.Builder()
                            .SetBarcodeFormats(Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode.FormatQrCode)
                            .Build();
                        var scanner = Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScanning.GetClient(this, options);
                        scanner.StartScan()
                            .AddOnSuccessListener(new QrScanSuccessListener(barcode =>
                            {
                                var rawValue = barcode.RawValue;
                                if (string.IsNullOrEmpty(rawValue)) return;
                                RunOnUiThread(() =>
                                {
                                    if (ncUriEdit != null) ncUriEdit.Text = rawValue;
                                    PromptNostrConnectIfValid(rawValue, nsec);
                                });
                            }))
                            .AddOnFailureListener(new QrScanFailureListener(ex =>
                            {
                                RunOnUiThread(() =>
                                {
                                    // Ignore user cancellation; only show error for unexpected failures
                                    try
                                    {
                                        var msg = ex?.Message ?? "";
                                        if (msg.Contains("cancel", StringComparison.OrdinalIgnoreCase)) return;
                                        if (ex is Xamarin.Google.MLKit.Common.MlKitException) return;
                                    }
                                    catch { }
                                    Toast.MakeText(this, "Scan cancelled or failed", ToastLength.Short)?.Show();
                                });
                            }));
                    }
                    catch (Exception ex)
                    {
                        Toast.MakeText(this, "Scanner error: " + ex.Message, ToastLength.Short)?.Show();
                    }
                };
            }

            // Register nostrconnect broadcast receiver
            _ncReceiver = new BroadcastReceiver();
            _ncReceiver.Receive += (ctx, intent) =>
            {
                if (intent.Action == "nokandro.ACTION_NC_LIST")
                {
                    var pubkeys = intent.GetStringArrayExtra("pubkeys") ?? [];
                    var uris = intent.GetStringArrayExtra("uris") ?? [];
                    RunOnUiThread(() => RefreshNostrConnectClientList(pubkeys, uris));
                }
                else if (intent.Action == "nokandro.ACTION_NC_LOG")
                {
                    var msg = intent.GetStringExtra("message") ?? "";
                    var pk = intent.GetStringExtra("clientPubkey") ?? "";
                    var label = pk.Length >= 12 ? pk[..12] + "..." : pk;
                    RunOnUiThread(() =>
                    {
                        if (_ncStatusText != null)
                            _ncStatusText.Text = $"[{label}] {msg}";
                    });
                }
                else if (intent.Action == "nokandro.ACTION_NC_CLIENT_ACTIVITY")
                {
                    RunOnUiThread(() =>
                    {
                        RefreshNostrConnectClientList(_lastNcPubkeys ?? [], _lastNcUris ?? []);
                        RefreshBunkerAuthorizedList();
                    });
                }
            };
            try
            {
                var ncFilter = new IntentFilter();
                ncFilter.AddAction("nokandro.ACTION_NC_LIST");
                ncFilter.AddAction("nokandro.ACTION_NC_LOG");
                ncFilter.AddAction("nokandro.ACTION_NC_CLIENT_ACTIVITY");
                LocalBroadcast.RegisterReceiver(_ncReceiver, ncFilter);
            }
            catch { }

            // Restore persisted nostrconnect clients and show them in the list
            RestoreNostrConnectClients(nsec);

            if (!string.IsNullOrEmpty(_pendingNostrConnectDeepLinkUri))
            {
                var pendingUri = _pendingNostrConnectDeepLinkUri;
                _pendingNostrConnectDeepLinkUri = null;
                PromptNostrConnectIfValid(pendingUri, nsec);
            }

            UpdateNsecBunkerHints();

            // save truncate length when edit loses focus
            if (truncate != null)
            {
                truncate.FocusChange += (s, e) =>
                {
                    if (!e.HasFocus)
                    {
                        try
                        {
                            var val = int.Parse(truncate.Text ?? string.Empty);
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var edit = prefs?.Edit();
                            if (edit != null)
                            {
                                edit.PutInt(PREF_TRUNCATE_LEN, val);
                                edit.Apply();
                            }
                        }
                        catch { }
                    }
                };
            }

            // Populate voices initially (async) with language spinner
            _ = PopulateVoicesAsync(voiceLang, voiceFollowed, voiceOther, true);

            refreshVoices.Click += async (s, e) => await PopulateVoicesAsync(voiceLang, voiceFollowed, voiceOther, true);

            // When language selection changes, repopulate voices filtered by language (do not rebuild language list)
            voiceLang.ItemSelected += (s, e) =>
            {
                try
                {
                    if (_langPopulating) return;
                    // Determine selected code if available (use _availableLangCodes which stores primary codes)
                    var pos = voiceLang.SelectedItemPosition;
                    string? selCode = null;
                    try
                    {
                        // Prefer mapping stored in Spinner.Tag (set when adapter was created)
                        var tagStr = voiceLang.Tag?.ToString();
                        if (!string.IsNullOrEmpty(tagStr))
                        {
                            var parts = tagStr.Split('\u001F');
                            if (pos >= 0 && pos < parts.Length) selCode = parts[pos];
                        }
                        if (string.IsNullOrEmpty(selCode) && pos >= 0 && pos < _availableLangCodes.Count) selCode = _availableLangCodes[pos];
                    }
                    catch { }
                    // fallback: if codes not available, try to map label back to code by searching languageLabels via PopulateVoices path (best-effort)
                    if (string.IsNullOrEmpty(selCode)) selCode = voiceLang.SelectedItem?.ToString();
                    if (string.IsNullOrEmpty(selCode)) return;
                    if (selCode == _lastSelectedLangCode) return;
                    _lastSelectedLangCode = selCode;

                    // Persist language selection immediately
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null) { edit.PutString(PREF_VOICE_LANG, _lastSelectedLangCode); edit.Apply(); }
                    }
                    catch { }

                    // Rebuild language mappings and refresh voice lists so filtering uses up-to-date language->voice mapping.
                    // Persist selection already done above; calling with refreshLanguages=true will restore selection from prefs.
                    _ = PopulateVoicesAsync(voiceLang, voiceFollowed, voiceOther, true);
                }
                catch { }
            };

            // Save preference when spinner selection changes
            voiceFollowed.ItemSelected += (s, e) =>
            {
                var selected = voiceFollowed.SelectedItem?.ToString() ?? string.Empty;
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var edit = prefs?.Edit();
                if (edit != null)
                {
                    edit.PutString(PREF_VOICE_FOLLOWED, selected);
                    edit.Apply();
                }
            };

            voiceOther.ItemSelected += (s, e) =>
            {
                var selected = voiceOther.SelectedItem?.ToString() ?? string.Empty;
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var edit = prefs?.Edit();
                if (edit != null)
                {
                    edit.PutString(PREF_VOICE_OTHER, selected);
                    edit.Apply();
                }
            };

            if (fetchRelaysBtn != null)
            {
                fetchRelaysBtn.Click += async (s, e) => await FetchRelayListAsync(relay, npub);
            }

            // set initial start/stop button state from service flag and npub validity
            try
            {
                setControlEnabled(start, !NostrService.IsRunning && IsNpubValid(npub.Text));
                setControlEnabled(stop, NostrService.IsRunning);
                // disable all settings if service already running
                setControlEnabled(relay, !NostrService.IsRunning);
                try { setControlEnabled(fetchRelaysBtn, !NostrService.IsRunning); } catch { }
                setControlEnabled(npub, !NostrService.IsRunning);
                if (nsec != null) setControlEnabled(nsec, !NostrService.IsRunning);
                setControlEnabled(truncate, !NostrService.IsRunning);
                try { setControlEnabled(truncateEllipsis, !NostrService.IsRunning); } catch { }
                setControlEnabled(allowOthers, !NostrService.IsRunning);
                setControlEnabled(speakPetSwitch, !NostrService.IsRunning);
                setControlEnabled(voiceFollowed, !NostrService.IsRunning);
                setControlEnabled(voiceOther, !NostrService.IsRunning);
                setControlEnabled(refreshVoices, !NostrService.IsRunning);
                setControlEnabled(voiceLang, !NostrService.IsRunning);
                try { setControlEnabled(musicSwitch, !NostrService.IsRunning && IsNsecValid()); } catch { }
                try { setControlEnabled(ttsSwitch, !NostrService.IsRunning); } catch { }
                try { setControlEnabled(skipContentWarningSwitch, !NostrService.IsRunning); } catch { }
                try { setControlEnabled(speakReactionSwitch, !NostrService.IsRunning); } catch { }
                try { setControlEnabled(autoStopSwitch, !NostrService.IsRunning); } catch { }
                try { setControlEnabled(offTimerSwitch, true); } catch { }
                try { setControlEnabled(offTimerMinutesEdit, !NostrService.IsRunning && (offTimerSwitch?.Checked ?? false)); } catch { }
                try { setControlEnabled(offTimerDisableOnEndSwitch, offTimerSwitch?.Checked ?? false); } catch { }
                try { UpdateServiceStatusFooter(); } catch { }
            }
            catch { }

            start.Click += (s, e) =>
            {
                // validate npub before attempting to start
                try
                {
                    if (!IsNpubValid(npub.Text))
                    {
                        try { Toast.MakeText(this, "Invalid npub format", ToastLength.Short).Show(); } catch { }
                        if (npubError != null) { npubError.Text = "Invalid npub format"; npubError.Visibility = ViewStates.Visible; }
                        return;
                    }
                }
                catch { }

                // Check for notification listener permission if Now Playing is enabled
                try
                {
                    if (musicSwitch != null && musicSwitch.Checked)
                    {
                        var enabledListeners = Android.Provider.Settings.Secure.GetString(ContentResolver, "enabled_notification_listeners");
                        var hasPerm = !string.IsNullOrEmpty(enabledListeners) && (enabledListeners?.Contains(PackageName) ?? false);
                        if (!hasPerm)
                        {
                            try
                            {
                                var dlg = DialogHelper.CreateBuilder(this)
                                    .SetTitle("Permission Required")
                                    .SetMessage("To use Now Playing, you must grant the Notification Listener permission.")
                                    .SetPositiveButton("Grant", (sender, args) =>
                                    {
                                        try
                                        {
                                            var intent = new Intent("android.settings.ACTION_NOTIFICATION_LISTENER_SETTINGS");
                                            StartActivity(intent);
                                        }
                                        catch { try { Toast.MakeText(this, "Could not open settings", ToastLength.Short).Show(); } catch { } }
                                    })
                                    .SetNegativeButton("Cancel", (sender, args) => { })
                                    .Show();
                                DialogHelper.ApplyThemeColors(dlg, this);
                            }
                            catch { }
                            return;
                        }
                    }
                }
                catch { }

                var intent = new Intent(this, typeof(NostrService));
                var truncateLen = CONTENT_TRUNCATE_LENGTH;
                try { truncateLen = int.Parse(truncate.Text ?? string.Empty); } catch { }

                intent.PutExtra("relay", relay.Text ?? "wss://relay-jp.nostr.wirednet.jp/");
                intent.PutExtra("npub", npub.Text ?? string.Empty);
                if (nsec != null) intent.PutExtra("nsec", nsec.Text ?? string.Empty);

                intent.PutExtra("allowOthers", allowOthers.Checked);
                intent.PutExtra("enableTts", ttsSwitch?.Checked ?? true);
                intent.PutExtra("skipContentWarning", skipContentWarningSwitch?.Checked ?? false);
                intent.PutExtra("speakReaction", speakReactionSwitch?.Checked ?? true);
                intent.PutExtra("autoStop", autoStopSwitch?.Checked ?? true);
                intent.PutExtra("truncateLen", truncateLen);
                // include user-configured ellipsis for truncation
                try
                {
                    string ell = " ...";
                    try { ell = _truncateEllipsisField?.Text ?? GetSharedPreferences(PREFS_NAME, FileCreationMode.Private)?.GetString(PREF_TRUNCATE_ELLIPSIS, ell) ?? ell; } catch { ell = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private)?.GetString(PREF_TRUNCATE_ELLIPSIS, " ...") ?? " ..."; }
                    intent.PutExtra("truncateEllipsis", ell);
                }
                catch { intent.PutExtra("truncateEllipsis", " ..."); }
                var followedVoice = voiceFollowed.SelectedItem?.ToString() ?? string.Empty;
                var otherVoice = voiceOther.SelectedItem?.ToString() ?? string.Empty;
                intent.PutExtra("voiceFollowed", followedVoice);
                intent.PutExtra("voiceOther", otherVoice);
                // include speech rate (float)
                // map SeekBar progress (0..200) to speech rate range 0.50..1.50
                var speechRate = 0.5f + ((speechSeek != null ? (float)speechSeek.Progress : 100f) / 200.0f);
                intent.PutExtra("speechRate", speechRate);
                // pass speakPetname preference to service so it consistently uses the UI setting
                try { intent.PutExtra("speakPetname", speakPetSwitch == null || speakPetSwitch.Checked); } catch { }
                // pass music status preference
                try { intent.PutExtra("enableMusicStatus", musicSwitch != null && musicSwitch.Checked); } catch { }
                // pass off-timer (0 = disabled)
                try
                {
                    var offEnabled = offTimerSwitch?.Checked ?? false;
                    var offMins = int.TryParse(offTimerMinutesEdit?.Text, out var v) ? v : 60;
                    if (offMins < 1) offMins = 1;
                    intent.PutExtra("offTimerMinutes", offEnabled ? offMins : 0);
                    intent.PutExtra("offTimerDisableOnEnd", offTimerDisableOnEndSwitch?.Checked ?? false);
                }
                catch { intent.PutExtra("offTimerMinutes", 0); intent.PutExtra("offTimerDisableOnEnd", false); }

                // Reset UI status to not loaded; service will broadcast updates when lists are loaded
                try { followStatus.Text = "Follow list: not loaded"; } catch { }
                try { muteStatus.Text = "Public mute: not loaded"; } catch { }
                try { lastContent.Text = "(no note yet)"; } catch { }

                // persist selections
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var edit = prefs?.Edit();
                if (edit != null)
                {
                    edit.PutString(PREF_VOICE_FOLLOWED, followedVoice);
                    edit.PutString(PREF_VOICE_OTHER, otherVoice);
                    edit.PutString(PREF_RELAY, relay.Text ?? "wss://relay-jp.nostr.wirednet.jp/");
                    edit.PutString(PREF_NPUB, npub.Text ?? string.Empty);
                    var nsecToSave = nsec?.Text?.Trim() ?? string.Empty;
                    if (nsecToSave.StartsWith("nsec1", StringComparison.Ordinal))
                        SecurePreferences.SaveNsec(this, nsecToSave);
                    edit.PutInt(PREF_TRUNCATE_LEN, truncateLen);
                    edit.PutBoolean(PREF_ALLOW_OTHERS, allowOthers.Checked);
                    edit.PutBoolean(PREF_SPEAK_REACTION, speakReactionSwitch?.Checked ?? true);
                    // persist speech rate as mapped value (0.50..1.50)
                    try { edit.PutFloat("pref_speech_rate", speechRate); } catch { }
                    // persist selected language
                    try { edit.PutString(PREF_VOICE_LANG, _lastSelectedLangCode ?? voiceLang.SelectedItem?.ToString() ?? "Any"); } catch { }
                    edit.Apply();
                }

                // Use StartService; the service will call StartForeground
                StartService(intent);
                // start countdown display if off-timer is active
                try
                {
                    var offEnabled2 = offTimerSwitch?.Checked ?? false;
                    var offMins2 = int.TryParse(offTimerMinutesEdit?.Text, out var ov) ? ov : 60;
                    if (offMins2 < 1) offMins2 = 1;
                    if (offEnabled2 && offMins2 > 0)
                    {
                        var endTime = DateTime.UtcNow.AddMinutes(offMins2);
                        SaveCountdownEndTime(endTime);
                        StartCountdown(endTime);
                    }
                    else
                    {
                        StopCountdown();
                        ClearCountdownEndTime();
                    }
                }
                catch { }
                // update UI state
                try { SetControlEnabled(start, false); SetControlEnabled(stop, true); } catch { }
                // disable inputs during run
                SetControlEnabled(relay, false);
                try { SetControlEnabled(fetchRelaysBtn, false); } catch { }
                SetControlEnabled(npub, false);
                if (nsec != null) SetControlEnabled(nsec, false);
                SetControlEnabled(truncate, false);
                try { SetControlEnabled(truncateEllipsis, false); } catch { }
                SetControlEnabled(allowOthers, false);
                SetControlEnabled(speakPetSwitch, false);
                SetControlEnabled(voiceFollowed, false);
                SetControlEnabled(voiceOther, false);
                SetControlEnabled(refreshVoices, false);
                SetControlEnabled(voiceLang, false);
                try { SetControlEnabled(musicSwitch, false); } catch { }
                try { SetControlEnabled(ttsSwitch, false); } catch { }
                try { SetControlEnabled(skipContentWarningSwitch, false); } catch { }
                try { SetControlEnabled(speakReactionSwitch, false); } catch { }
                try { SetControlEnabled(autoStopSwitch, false); } catch { }
                try { SetControlEnabled(offTimerSwitch, true); } catch { }
                try { SetControlEnabled(offTimerMinutesEdit, false); } catch { }
                try { SetControlEnabled(offTimerDisableOnEndSwitch, offTimerSwitch?.Checked ?? false); } catch { }
                try { UpdateServiceStatusFooter(); } catch { }
            };

            stop.Click += (s, e) =>
            {
                var intent = new Intent(this, typeof(NostrService));
                intent.SetAction("STOP");
                StartService(intent);
                try { SetControlEnabled(stop, false); } catch { }
                try { UpdateServiceStatusFooter(); } catch { }
            };

            // register for service start/stop broadcasts to update button state
            try
            {
                _serviceStateReceiver = new BroadcastReceiver();
                _serviceStateReceiver.Receive += (ctx, intent) =>
                {
                    if (intent == null) return;
                    if (intent.Action == "nokandro.ACTION_SERVICE_STARTED")
                    {
                        RunOnUiThread(() =>
                        {
                            try { SetControlEnabled(start, false); SetControlEnabled(stop, true); } catch { }
                            try { SetControlEnabled(relay, false); } catch { }
                            try { SetControlEnabled(fetchRelaysBtn, false); } catch { }
                            try { SetControlEnabled(npub, false); } catch { }
                            if (nsec != null) try { SetControlEnabled(nsec, false); } catch { }
                            try { SetControlEnabled(truncate, false); } catch { }
                            try { SetControlEnabled(truncateEllipsis, false); } catch { }
                            try { SetControlEnabled(allowOthers, false); } catch { }
                            try { SetControlEnabled(speakPetSwitch, false); } catch { }
                            try { SetControlEnabled(voiceFollowed, false); } catch { }
                            try { SetControlEnabled(voiceOther, false); } catch { }
                            try { SetControlEnabled(ttsSwitch, false); } catch { }
                            try { SetControlEnabled(skipContentWarningSwitch, false); } catch { }
                            try { SetControlEnabled(speakReactionSwitch, false); } catch { }
                            try { SetControlEnabled(autoStopSwitch, false); } catch { }
                            try { SetControlEnabled(offTimerSwitch, true); } catch { }
                            try { SetControlEnabled(offTimerMinutesEdit, false); } catch { }
                            try { SetControlEnabled(offTimerDisableOnEndSwitch, offTimerSwitch?.Checked ?? false); } catch { }
                            try { UpdateServiceStatusFooter(); } catch { }
                        });
                        // Start countdown if off-timer was set (e.g. via Tasker or Widget)
                        try
                        {
                            var rPrefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            var endTicks = rPrefs?.GetLong(PREF_OFF_TIMER_END_TICKS, 0L) ?? 0L;
                            if (endTicks > 0)
                            {
                                var endTime = new DateTime(endTicks, DateTimeKind.Utc);
                                if (endTime > DateTime.UtcNow)
                                    StartCountdown(endTime);
                            }
                        }
                        catch { }
                    }
                    else if (intent.Action == NostrService.ACTION_OFF_TIMER_CHANGED)
                    {
                        RunOnUiThread(() =>
                        {
                            try
                            {
                                var rPrefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                                var isOn = NostrService.IsRunning
                                    ? NostrService.IsOffTimerActive
                                    : (rPrefs?.GetBoolean(PREF_OFF_TIMER_ENABLED, false) ?? false);
                                _isUpdatingOffTimerUi = true;
                                try
                                {
                                    if (offTimerSwitch != null) offTimerSwitch.Checked = isOn;
                                }
                                finally
                                {
                                    _isUpdatingOffTimerUi = false;
                                }
                                SetControlEnabled(offTimerSwitch, true);
                                SetControlEnabled(offTimerMinutesEdit, !NostrService.IsRunning && isOn);
                                SetControlEnabled(offTimerDisableOnEndSwitch, isOn);

                                var endTicks = rPrefs?.GetLong(PREF_OFF_TIMER_END_TICKS, 0L) ?? 0L;
                                if (NostrService.IsRunning && isOn && endTicks > 0)
                                {
                                    var endTime = new DateTime(endTicks, DateTimeKind.Utc);
                                    if (endTime > DateTime.UtcNow)
                                        StartCountdown(endTime);
                                    else
                                        StopCountdown();
                                }
                                else
                                {
                                    StopCountdown();
                                }
                            }
                            catch { }
                        });
                    }
                    else if (intent.Action == "nokandro.ACTION_SERVICE_STOPPED")
                    {
                        StopCountdown();
                        ClearCountdownEndTime();
                        RunOnUiThread(() =>
                        {
                            try
                            {
                                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                                _isUpdatingOffTimerUi = true;
                                try
                                {
                                    if (offTimerSwitch != null) offTimerSwitch.Checked = prefs?.GetBoolean(PREF_OFF_TIMER_ENABLED, false) ?? false;
                                    if (offTimerMinutesEdit != null) offTimerMinutesEdit.Text = (prefs?.GetInt(PREF_OFF_TIMER_MINUTES, 60) ?? 60).ToString();
                                    if (offTimerDisableOnEndSwitch != null) offTimerDisableOnEndSwitch.Checked = prefs?.GetBoolean(PREF_OFF_TIMER_DISABLE_ON_END, false) ?? false;
                                }
                                finally
                                {
                                    _isUpdatingOffTimerUi = false;
                                }
                            }
                            catch { }

                            try { SetControlEnabled(start, !NostrService.IsRunning && IsNpubValid(npub.Text)); SetControlEnabled(stop, false); } catch { }
                            try { SetControlEnabled(relay, true); } catch { }
                            try { SetControlEnabled(fetchRelaysBtn, true); } catch { }
                            try { SetControlEnabled(npub, true); } catch { }
                            if (nsec != null) try { SetControlEnabled(nsec, true); } catch { }
                            try { SetControlEnabled(truncate, true); } catch { }
                            try { SetControlEnabled(truncateEllipsis, true); } catch { }
                            try { SetControlEnabled(allowOthers, true); } catch { }
                            try { SetControlEnabled(speakPetSwitch, true); } catch { }
                            try { SetControlEnabled(voiceFollowed, true); } catch { }
                            try { SetControlEnabled(voiceOther, true); } catch { }
                            try { SetControlEnabled(refreshVoices, true); } catch { }
                            try { SetControlEnabled(ttsSwitch, true); } catch { }
                            try { SetControlEnabled(skipContentWarningSwitch, true); } catch { }
                            try { SetControlEnabled(speakReactionSwitch, true); } catch { }
                            try { SetControlEnabled(autoStopSwitch, true); } catch { }
                            try { SetControlEnabled(offTimerSwitch, true); } catch { }
                            try { SetControlEnabled(offTimerMinutesEdit, offTimerSwitch?.Checked ?? false); } catch { }
                            try { SetControlEnabled(offTimerDisableOnEndSwitch, offTimerSwitch?.Checked ?? false); } catch { }
                            try { UpdateServiceStatusFooter(); } catch { }
                            // speechSeek remains enabled
                        });
                    }
                };
                var svcFilter = new IntentFilter();
                svcFilter.AddAction("nokandro.ACTION_SERVICE_STARTED");
                svcFilter.AddAction("nokandro.ACTION_SERVICE_STOPPED");
                svcFilter.AddAction(NostrService.ACTION_OFF_TIMER_CHANGED);
                LocalBroadcast.RegisterReceiver(_serviceStateReceiver, svcFilter);
            }
            catch { }

            // Handle SeekBar changes
            if (speechSeek != null)
            {
                speechSeek.ProgressChanged += (s, e) =>
                {
                    var p = speechSeek.Progress;
                    // map progress to 0.50..1.50
                    var r = 0.5f + p / 200.0f;
                    speechVal?.Text = string.Format("{0:0.00}x", r);
                };

                speechSeek.StopTrackingTouch += (s, e) =>
                {
                    try
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var edit = prefs?.Edit();
                        if (edit != null)
                        {
                            // save mapped speech rate (0.50..1.50)
                            edit.PutFloat("pref_speech_rate", 0.5f + speechSeek.Progress / 200.0f);
                            edit.Apply();
                        }
                    }
                    catch { }

                    // notify service in-process to update speech rate immediately
                    try
                    {
                        var intent = new Intent("nokandro.ACTION_SET_SPEECH_RATE");
                        intent.PutExtra("speechRate", 0.5f + speechSeek.Progress / 200.0f);
                        LocalBroadcast.SendBroadcast(this, intent);
                    }
                    catch { }
                };
            }

            // register receiver
            _receiver = new BroadcastReceiver();
            _receiver.Receive += (ctx, intent) =>
            {
                if (intent.Action == "nokandro.ACTION_MEDIA_STATUS")
                {
                    var artist = intent.GetStringExtra("artist") ?? "";
                    var title = intent.GetStringExtra("title") ?? "";
                    var playing = intent.GetBooleanExtra("playing", false);
                    _lastMusicInfo = playing ? $"Music: {title} - {artist}" : "Music: (paused)";
                    RunOnUiThread(() => { if (_musicDebugText != null) _musicDebugText.Text = _lastMusicInfo; });
                    return;
                }

                if (intent.Action == "nokandro.ACTION_MUSIC_POST_STATUS")
                {
                    var status = intent.GetStringExtra("status") ?? "";
                    RunOnUiThread(() => 
                    { 
                        if (_musicDebugText != null) 
                        {
                            var current = _musicDebugText.Text ?? "";
                            if (!current.Contains("Status:")) current = _lastMusicInfo;
                            // If current already has Status line, replace it
                            var idx = current.IndexOf("\nStatus:");
                            if (idx >= 0) current = current.Substring(0, idx);
                            
                            _musicDebugText.Text = current + "\nStatus: " + status;
                        }
                    });
                    return;
                }

                if (intent.Action == "nokandro.ACTION_FOLLOW_UPDATE")
                {
                    var loaded = intent.GetBooleanExtra("followLoaded", false);
                    var count = intent.GetIntExtra("followCount", 0);
                    var text = loaded ? $"Follow list: loaded ({count})" : "Follow list: not loaded";
                    RunOnUiThread(() => { followStatus.Text = text; });
                    return;
                }

                if (intent.Action == "nokandro.ACTION_MUTE_UPDATE")
                {
                    var loaded = intent.GetBooleanExtra("muteLoaded", false);
                    var count = intent.GetIntExtra("muteCount", 0);
                    var text = loaded ? $"Muted user: loaded ({count})" : "Muted user: not loaded";
                    RunOnUiThread(() => { muteStatus.Text = text; });
                    return;
                }

                    if (intent.Action == "nokandro.ACTION_MUTED_WORDS_UPDATE")
                    {
                        var loaded = intent.GetBooleanExtra("mutedWordsLoaded", false);
                        var count = intent.GetIntExtra("mutedWordsCount", 0);
                        var text = loaded ? $"Muted words: loaded ({count})" : "Muted words: not loaded";
                        RunOnUiThread(() => { if (mutedWordsStatusText != null) mutedWordsStatusText.Text = text; });
                        return;
                    }

                var text2 = intent.GetStringExtra("content") ?? string.Empty;
                var kind = intent.GetIntExtra("kind", 1);
                var isFollowed = intent.GetBooleanExtra("isFollowed", false);
                var pet = intent.GetStringExtra("petname");
                var displayText = ShortenUrls(text2, kind);
                var prefix = isFollowed ? "* " : "- ";
                RunOnUiThread(() =>
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(pet)) lastContent.Text = prefix + pet + " " + displayText;
                        else lastContent.Text = prefix + displayText;
                    }
                    catch { }
                });
            };
            var filter = new IntentFilter();
            filter.AddAction(ACTION_LAST_CONTENT);
            filter.AddAction("nokandro.ACTION_FOLLOW_UPDATE");
            filter.AddAction("nokandro.ACTION_MUTE_UPDATE");
            filter.AddAction("nokandro.ACTION_MUTED_WORDS_UPDATE");
            filter.AddAction("nokandro.ACTION_MEDIA_STATUS");
            filter.AddAction("nokandro.ACTION_MUSIC_POST_STATUS");
            LocalBroadcast.RegisterReceiver(_receiver, filter);
#pragma warning restore CS8600,CS8601,CS8602
        }

        protected override void OnPause()
        {
            IsInForeground = false;
            base.OnPause();
            try { _countdownTimer?.Dispose(); _countdownTimer = null; } catch { }
            try
            {
                // Save current state to preferences to prevent data loss when Activity is recreated
                // (e.g. going to Settings to allow restricted notification listener permissions)
                var relay = FindViewById<EditText>(Resource.Id.relayEdit);
                var npub = FindViewById<EditText>(Resource.Id.npubEdit);
                var nsec = FindViewById<EditText>(Resource.Id.nsecEdit);

                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var edit = prefs?.Edit();
                if (edit != null)
                {
                    if (relay != null) edit.PutString(PREF_RELAY, relay.Text ?? string.Empty);
                    if (npub != null) edit.PutString(PREF_NPUB, npub.Text ?? string.Empty);
                    var widgetUrlEdit = FindViewById<EditText>(Resource.Id.widgetClientUrlEdit);
                    if (widgetUrlEdit != null)
                    {
                        var prevWidgetUrl = _settingsRepo.WidgetClientUrl;
                        var nextWidgetUrl = widgetUrlEdit.Text?.Trim() ?? "";
                        edit.PutString(SettingsRepository.PREF_WIDGET_CLIENT_URL, nextWidgetUrl);
                        if (!string.Equals(prevWidgetUrl, string.IsNullOrWhiteSpace(nextWidgetUrl) ? SettingsRepository.DEFAULT_WIDGET_CLIENT_URL : nextWidgetUrl, StringComparison.Ordinal))
                        {
                            try { LiveNoteWidget.UpdateAllWidgets(this); } catch { }
                        }
                    }
                    // Only persist nsec when the field still has a valid key — never wipe storage with "".
                    var nsecText = nsec?.Text?.Trim() ?? string.Empty;
                    if (nsecText.StartsWith("nsec1", StringComparison.Ordinal))
                        SecurePreferences.SaveNsec(this, nsecText);
                    edit.Apply();
                }
            }
            catch { }
        }

        protected override void OnResume()
        {
            base.OnResume();
            IsInForeground = true;
            try
            {
                // Sync UI state
                var start = FindViewById<Button>(Resource.Id.startBtn);
                var stop = FindViewById<Button>(Resource.Id.stopBtn);
                var relay = FindViewById<EditText>(Resource.Id.relayEdit);
                var fetchRelaysBtn = FindViewById<Button>(Resource.Id.fetchRelaysBtn);
                var npub = FindViewById<EditText>(Resource.Id.npubEdit);
                var nsec = FindViewById<EditText>(Resource.Id.nsecEdit);
                var truncate = FindViewById<EditText>(Resource.Id.truncateEdit);
                var truncateEllipsis = FindViewById<EditText>(Resource.Id.truncateEllipsisEdit);
                var allowOthers = FindViewById<Switch>(Resource.Id.allowOthersSwitch);
                var speakPetSwitch = FindViewById<Switch>(Resources.GetIdentifier("speakPetnameSwitch", "id", PackageName));
                var voiceFollowed = FindViewById<Spinner>(Resource.Id.voiceFollowedSpinner);
                var voiceOther = FindViewById<Spinner>(Resource.Id.voiceOtherSpinner);
                var refreshVoices = FindViewById<Button>(Resource.Id.refreshVoicesBtn);
                var musicSwitch = FindViewById<Switch>(Resource.Id.musicStatusSwitch);
                var ttsSwitch = FindViewById<Switch>(Resource.Id.ttsSwitch);
                var skipContentWarningSwitch = FindViewById<Switch>(Resource.Id.skipContentWarningSwitch);
                var speakReactionSwitch = FindViewById<Switch>(Resource.Id.speakReactionSwitch);
                var voiceLang = FindViewById<Spinner>(Resource.Id.voiceLangSpinner);
                var autoStopSwitch = FindViewById<Switch>(Resource.Id.autoStopSwitch);
                var offTimerSwitch = FindViewById<Switch>(Resource.Id.offTimerSwitch);
                var offTimerMinutesEdit = FindViewById<EditText>(Resource.Id.offTimerMinutesEdit);
                var offTimerDisableOnEndSwitch = FindViewById<Switch>(Resource.Id.offTimerDisableOnEndSwitch);

            // Helper to set Enabled + visual appearance
            void SetControlEnabled(View? v, bool enabled)
            {
                if (v == null) return;
                try
                {
                    v.Enabled = enabled;
                    v.Alpha = enabled ? 1.0f : 0.45f;
                    if (v is EditText et)
                    {
                        try { et.Focusable = enabled; } catch { }
                        try { et.FocusableInTouchMode = enabled; } catch { }
                        et.Clickable = enabled;
                        try { et.SetTextColor(enabled ? DialogHelper.OnSurfaceColor(this) : DialogHelper.OnSurfaceVariantColor(this)); } catch { }
                    }
                }
                catch { }
            }

            // Helper to validate npub input format
            bool IsNpubValid(string? input)
            {
                if (string.IsNullOrWhiteSpace(input)) return false;
                var s = input.Trim();

                // Accept only exact npub1... token or exact 64-hex string
                try
                {
                    var m = CreateNpubPlainRegex().Match(s);
                    if (m.Success && m.Index == 0 && m.Length == s.Length)
                    {
                        // Typical npub bech32 length for 32-byte payload + 6 checksum: hrp(4) + '1' + 58 = 63
                        if (s.Length == 63) return true;
                        return false;
                    }
                }
                catch { }

                try { if (CreateHex64Regex().IsMatch(s)) return true; } catch { }

                return false;
            }

            bool IsNsecValid()
            {
                if (nsec == null) return false;
                var t = nsec.Text?.Trim() ?? "";
                if (!t.StartsWith("nsec1")) return false;
                try
                {
                    var (hrp, data) = NostrKeyDecoder.Bech32Decode(t);
                    return hrp == "nsec" && data != null;
                }
                catch { return false; }
            }

            if (start != null && stop != null)
            {
                bool running = NostrService.IsRunning;
                try { SetControlEnabled(start, !running && IsNpubValid(npub?.Text)); } catch {}
                try { SetControlEnabled(stop, running); } catch {}
                try { SetControlEnabled(relay, !running); } catch { }
                try { SetControlEnabled(fetchRelaysBtn, !running); } catch { }
                try { SetControlEnabled(npub, !running); } catch { }
                if (nsec != null) try { SetControlEnabled(nsec, !running); } catch { }
                try { SetControlEnabled(truncate, !running); } catch { }
                try { SetControlEnabled(truncateEllipsis, !running); } catch { }
                try { SetControlEnabled(allowOthers, !running); } catch { }
                try { SetControlEnabled(speakPetSwitch, !running); } catch { }
                try { SetControlEnabled(voiceFollowed, !running); } catch { }
                try { SetControlEnabled(voiceOther, !running); } catch { }
                try { SetControlEnabled(refreshVoices, !running); } catch { }
                try { SetControlEnabled(voiceLang, !running); } catch { }
                try { SetControlEnabled(musicSwitch, !running && IsNsecValid()); } catch { }
                try { SetControlEnabled(ttsSwitch, !running); } catch { }
                try { SetControlEnabled(skipContentWarningSwitch, !running); } catch { }
                try { SetControlEnabled(speakReactionSwitch, !running); } catch { }
                try { SetControlEnabled(autoStopSwitch, !running); } catch { }
                try
                {
                    var rPrefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    var offOn = running
                        ? NostrService.IsOffTimerActive
                        : (rPrefs?.GetBoolean(PREF_OFF_TIMER_ENABLED, false) ?? false);
                    _isUpdatingOffTimerUi = true;
                    try
                    {
                        if (offTimerSwitch != null) offTimerSwitch.Checked = offOn;
                    }
                    finally
                    {
                        _isUpdatingOffTimerUi = false;
                    }
                    SetControlEnabled(offTimerSwitch, true);
                    SetControlEnabled(offTimerMinutesEdit, !running && offOn);
                    SetControlEnabled(offTimerDisableOnEndSwitch, offOn);
                }
                catch { }
                try { UpdateServiceStatusFooter(); } catch { }
            }

            UpdateNsecBunkerHints();

                // Request current list status from service (to recover from activity restart)
                var listReq = new Intent("nokandro.ACTION_REQUEST_LIST_STATUS");
                LocalBroadcast.SendBroadcast(this, listReq);

                // Update UI based on current permissions and settings
                var grantBtn = FindViewById<Button>(Resource.Id.grantListenerBtn);
                var testPostBtn = FindViewById<Button>(Resource.Id.testPostBtn);

                if (musicSwitch != null)
                {
                    if (musicSwitch.Checked)
                    {
                        var enabledListeners = Android.Provider.Settings.Secure.GetString(ContentResolver, "enabled_notification_listeners");
                        var hasPerm = !string.IsNullOrEmpty(enabledListeners) && (enabledListeners?.Contains(PackageName) ?? false);
                        if (grantBtn != null) grantBtn.Visibility = hasPerm ? ViewStates.Gone : ViewStates.Visible;
                    }
                    else
                    {
                        if (grantBtn != null) grantBtn.Visibility = ViewStates.Gone;
                    }
                }
                // Resume or stop countdown based on current off-timer state
                if (NostrService.IsRunning && NostrService.IsOffTimerActive)
                {
                    try
                    {
                        var rPrefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var endTicks = rPrefs?.GetLong(PREF_OFF_TIMER_END_TICKS, 0L) ?? 0L;
                        if (endTicks > 0)
                        {
                            var endTime = new DateTime(endTicks, DateTimeKind.Utc);
                            if (endTime > DateTime.UtcNow)
                                StartCountdown(endTime);
                            else
                                StopCountdown();
                        }
                        else
                        {
                            StopCountdown();
                        }
                    }
                    catch { }
                }
                else
                {
                    StopCountdown();
                }

                // Sync bunker switch with service state
                try
                {
                    var bunkerSwitch = FindViewById<Switch>(Resource.Id.bunkerSwitch);
                    var bunkerContainer = FindViewById<LinearLayout>(Resource.Id.bunkerContainer);
                    var bunkerRelayEdit = FindViewById<EditText>(Resource.Id.bunkerRelayEdit);
                    if (bunkerSwitch != null)
                    {
                        var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                        var wantBunker = prefs?.GetBoolean(PREF_BUNKER_ENABLED, false) ?? false;
                        var bunkerActive = BunkerService.IsBunkerActive;
                        var desiredChecked = bunkerActive || wantBunker;
                        if (bunkerSwitch.Checked != desiredChecked)
                            bunkerSwitch.Checked = desiredChecked;
                        if (bunkerContainer != null)
                            bunkerContainer.Visibility = desiredChecked ? ViewStates.Visible : ViewStates.Gone;
                        // Sync relay edit enabled state
                        if (bunkerRelayEdit != null) { bunkerRelayEdit.Enabled = !desiredChecked; bunkerRelayEdit.Alpha = desiredChecked ? 0.45f : 1.0f; }
                        // Restore bunker URI and status from running service
                        if (bunkerActive)
                        {
                            var bunkerUriText = FindViewById<TextView>(Resource.Id.bunkerUriText);
                            if (bunkerUriText != null && !string.IsNullOrEmpty(BunkerService.LastBunkerUri))
                                bunkerUriText.Text = BunkerService.LastBunkerUri;
                            UpdateBunkerStatusDisplay("Bunker: running", true);
                        }
                        else if (wantBunker)
                        {
                            UpdateBunkerStatusDisplay("Bunker: starting...", false, isStarting: true);
                            if (nsec != null && IsNsecValid())
                            {
                                StartBunkerService(bunkerRelayEdit, nsec);
                            }
                        }
                        UpdateNostrConnectUIState(desiredChecked || BunkerService.NostrConnectSessionCount > 0);
                        UpdateBatteryOptimizationButton();
                    }
                    RestoreNostrConnectClients(nsec);
                }
                catch { }
                try { RefreshNip55PermissionList(); } catch { }
                try { UpdateNip55LogSummary(); } catch { }
                try { RefreshNip07PermissionList(); } catch { }
                try
                {
                    var sensitiveSw = FindViewById<Switch>(Resource.Id.nip46ConfirmSensitiveSwitch);
                    if (sensitiveSw != null) sensitiveSw.Checked = _settingsRepo.Nip46ConfirmSensitiveKinds;
                    var separateSw = FindViewById<Switch>(Resource.Id.nip46SeparateSignerKeySwitch);
                    if (separateSw != null) separateSw.Checked = _settingsRepo.Nip46SeparateSignerKey;
                }
                catch { }
                try { HandleCustomIntent(Intent); } catch { }
            }
            catch { }
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            try
            {
                HandleCustomIntent(intent);
            }
            catch { }
        }

        private void HandleCustomIntent(Intent? intent)
        {
            if (intent == null) return;

            // nostrconnect_uriがあればBunker/Signerタブを表示してncUriEditに貼り付ける
            var ncUri = intent.GetStringExtra("nostrconnect_uri");
            if (!string.IsNullOrEmpty(ncUri))
            {
                SwitchToTab(1);
                var ncUriEditLocal = FindViewById<EditText>(Resource.Id.ncUriEdit);
                if (ncUriEditLocal != null)
                    ncUriEditLocal.Text = ncUri;

                var nsecEdit = FindViewById<EditText>(Resource.Id.nsecEdit);
                RunOnUiThread(() => PromptNostrConnectIfValid(ncUri, nsecEdit));
            }
            var openTab = intent.GetStringExtra("openTab");
            if (openTab == "bunker" || openTab == "signer")
                SwitchToTab(1);
            else if (openTab == "main")
                SwitchToTab(0);

            var action = intent.GetStringExtra("action");
            if (action == "pin_live_note")
            {
                TryPinWidget(typeof(LiveNoteWidget));
            }
            else if (action == "pin_post_widget")
            {
                TryPinWidget(typeof(PostWidget));
            }
            else if (action == "pin_timeline")
            {
                TryPinWidget(typeof(TimelineWidget));
            }
            else if (action == "pin_browser_widget")
            {
                TryPinWidget(typeof(BrowserWidget));
            }

            if (intent.GetBooleanExtra(AppUpdateNotifier.ExtraOpenUpdateDialog, false))
            {
                AppUpdateNotifier.CancelNotification(this);
                var cached = AppUpdater.LatestUpdateInfo;
                if (cached != null && cached.HasUpdate)
                {
                    AppUpdater.ShowUpdateDialog(this, cached);
                }
                else
                {
                    _ = CheckForUpdateAsync(_versionTextView, _currentVersionName, showDialogIfAvailable: true);
                }
            }
        }

        private void TryPinWidget(Type widgetType)
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var appWidgetManager = Android.Appwidget.AppWidgetManager.GetInstance(this);
                if (appWidgetManager != null && appWidgetManager.IsRequestPinAppWidgetSupported)
                {
                    var myProvider = new ComponentName(this, Java.Lang.Class.FromType(widgetType));
                    appWidgetManager.RequestPinAppWidget(myProvider, null, null);
                }
            }
        }

        private void UpdateServiceStatusFooter(string? overrideDetail = null)
        {
            try
            {
                var statusDot = FindViewById<View>(Resource.Id.serviceStatusDot);
                var statusText = FindViewById<TextView>(Resource.Id.serviceStatusText);
                var detailText = FindViewById<TextView>(Resource.Id.serviceStatusDetailText);
                if (statusDot == null || statusText == null) return;

                bool running = NostrService.IsRunning;
                bool isDark = false;
                try
                {
                    isDark = (Resources?.Configuration?.UiMode & Android.Content.Res.UiMode.NightMask) == Android.Content.Res.UiMode.NightYes;
                }
                catch { }

                if (running)
                {
                    statusDot.SetBackgroundResource(Resource.Drawable.bg_online_dot);
                    statusText.Text = "Service: Running";
                    statusText.SetTextColor(isDark ? Android.Graphics.Color.ParseColor("#81C784") : Android.Graphics.Color.ParseColor("#2E7D32"));

                    if (detailText != null)
                    {
                        detailText.Text = !string.IsNullOrEmpty(overrideDetail) ? overrideDetail : "Listening";
                    }
                }
                else
                {
                    statusDot.SetBackgroundResource(Resource.Drawable.bg_stopped_dot);
                    statusText.Text = "Service: Stopped";
                    try { statusText.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }

                    if (detailText != null)
                    {
                        detailText.Text = !string.IsNullOrEmpty(overrideDetail) ? overrideDetail : "Ready";
                    }
                }
            }
            catch { }
        }

        private void StartCountdown(DateTime endTimeUtc)
        {
            _countdownTimer?.Dispose();
            _countdownTimer = null;
            RunOnUiThread(() => { if (_offTimerCountdownView != null) _offTimerCountdownView.Visibility = ViewStates.Visible; });
            _countdownTimer = new System.Threading.Timer(_ =>
            {
                var remaining = endTimeUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    _countdownTimer?.Dispose();
                    _countdownTimer = null;
                    RunOnUiThread(() =>
                    {
                        if (_offTimerCountdownView != null) _offTimerCountdownView.Visibility = ViewStates.Gone;
                        UpdateServiceStatusFooter();
                    });
                    return;
                }
                var h = (int)remaining.TotalHours;
                var text = $"{h:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}";
                RunOnUiThread(() =>
                {
                    if (_offTimerCountdownView != null) _offTimerCountdownView.Text = text;
                    UpdateServiceStatusFooter($"Timer: {text}");
                });
            }, null, 0, 1000);
        }

        private void StopCountdown()
        {
            _countdownTimer?.Dispose();
            _countdownTimer = null;
            RunOnUiThread(() =>
            {
                if (_offTimerCountdownView != null) _offTimerCountdownView.Visibility = ViewStates.Gone;
                UpdateServiceStatusFooter();
            });
        }

        private void SaveCountdownEndTime(DateTime endTimeUtc)
        {
            try
            {
                var p = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private)?.Edit();
                if (p != null) { p.PutLong(PREF_OFF_TIMER_END_TICKS, endTimeUtc.Ticks); p.Apply(); }
            }
            catch { }
        }

        private void ClearCountdownEndTime()
        {
            try
            {
                var p = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private)?.Edit();
                if (p != null) { p.Remove(PREF_OFF_TIMER_END_TICKS); p.Apply(); }
            }
            catch { }
        }

        private static bool IsNsecValid(EditText? nsecEdit)
        {
            if (nsecEdit == null) return false;
            var t = nsecEdit.Text?.Trim() ?? "";
            if (!t.StartsWith("nsec1")) return false;
            try
            {
                var (hrp, data) = NostrKeyDecoder.Bech32Decode(t);
                return hrp == "nsec" && data != null;
            }
            catch { return false; }
        }

        private void UpdateNsecBunkerHints()
        {
            try
            {
                var nsec = FindViewById<EditText>(Resource.Id.nsecEdit);
                var banner = FindViewById<TextView>(Resource.Id.bunkerNsecBanner);
                if (banner != null)
                    banner.Visibility = IsNsecValid(nsec) ? ViewStates.Gone : ViewStates.Visible;
            }
            catch { }
        }

        private void StartBunkerService(EditText? bunkerRelayEdit, EditText? nsec)
        {
            try
            {
                var nsecText = nsec?.Text?.Trim() ?? "";
                if (!nsecText.StartsWith("nsec1"))
                {
                    Toast.MakeText(this, "nsec required for bunker", ToastLength.Short)?.Show();
                    return;
                }

                var (hrp, data) = NostrKeyDecoder.Bech32Decode(nsecText);
                if (hrp != "nsec" || data == null)
                {
                    Toast.MakeText(this, "Invalid nsec", ToastLength.Short)?.Show();
                    return;
                }

                var privKey = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                if (privKey == null || privKey.Length != 32)
                {
                    Toast.MakeText(this, "Invalid nsec", ToastLength.Short)?.Show();
                    return;
                }

                var nsecHex = BitConverter.ToString(privKey).Replace("-", "").ToLowerInvariant();

                var relayUrl = bunkerRelayEdit?.Text?.Trim();
                if (!string.IsNullOrEmpty(relayUrl))
                {
                    _settingsRepo.BunkerRelay = relayUrl;
                }

                _bunkerController.StartBunker(nsecHex);
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, "Bunker error: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private void StopBunkerService()
        {
            try
            {
                _bunkerController.StopBunker();
            }
            catch { }
        }

        private bool IsIgnoringBatteryOptimizations()
        {
            try
            {
                if (Build.VERSION.SdkInt < BuildVersionCodes.M) return true;
                var pm = GetSystemService(PowerService) as PowerManager;
                return pm?.IsIgnoringBatteryOptimizations(PackageName) == true;
            }
            catch
            {
                return false;
            }
        }

        private void UpdateBatteryOptimizationButton()
        {
            try
            {
                if (_bunkerBatteryOptBtn == null) return;
                var excluded = IsIgnoringBatteryOptimizations();
                _bunkerBatteryOptBtn.Text = excluded ? "Battery optimization: excluded" : "Exclude from battery optimization";
                _bunkerBatteryOptBtn.Enabled = !excluded;
            }
            catch { }
        }

        private void RequestIgnoreBatteryOptimizations()
        {
            try
            {
                if (IsIgnoringBatteryOptimizations())
                {
                    UpdateBatteryOptimizationButton();
                    return;
                }

                if (Build.VERSION.SdkInt < BuildVersionCodes.M) return;

                var intent = new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(Android.Net.Uri.Parse("package:" + PackageName));
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                try
                {
                    StartActivity(new Intent(Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings));
                }
                catch
                {
                    Toast.MakeText(this, "Cannot open battery settings: " + ex.Message, ToastLength.Short)?.Show();
                }
            }
        }

        private void MaybePromptBatteryOptimization()
        {
            try
            {
                if (IsIgnoringBatteryOptimizations()) return;
                if (_settingsRepo.BunkerBatteryPromptShown) return;

                _settingsRepo.BunkerBatteryPromptShown = true;
                var bDlg = DialogHelper.CreateBuilder(this)
                    .SetTitle("Keep Bunker running")
                    .SetMessage("Android may stop Bunker after the app sits unused. Exclude nokandro from battery optimization so the signer stays connected.")
                    .SetPositiveButton("Exclude", (s, e) => RequestIgnoreBatteryOptimizations())
                    .SetNegativeButton("Later", (s, e) => { })
                    .Show();
                DialogHelper.ApplyThemeColors(bDlg, this);
            }
            catch { }
        }

        private void ShowLogHistoryDialog(string title, Func<IReadOnlyList<string>> getLogs, Action clearLogs)
        {
            var logs = getLogs();
            var density = Resources?.DisplayMetrics?.Density ?? 1.0f;

            var scrollView = new ScrollView(this)
            {
                LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            };
            var padH = (int)(16 * density);
            var padV = (int)(10 * density);
            scrollView.SetPadding(padH, padV, padH, padV);

            var tv = new TextView(this)
            {
                TextSize = 11.5f,
                LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            };
            try { tv.SetTextIsSelectable(true); } catch { }
            tv.SetTypeface(Android.Graphics.Typeface.Monospace, Android.Graphics.TypefaceStyle.Normal);
            try { tv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }

            if (logs.Count == 0)
            {
                tv.Text = "No logs recorded yet.";
                try { tv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            }
            else
            {
                tv.Text = string.Join("\n", logs);
            }
            scrollView.AddView(tv);

            scrollView.Post(() => scrollView.FullScroll(Android.Views.FocusSearchDirection.Down));

            var dialog = DialogHelper.CreateBuilder(this)
                .SetTitle(title)
                .SetView(scrollView)
                .SetPositiveButton("Copy", (s, e) =>
                {
                    var textToCopy = logs.Count == 0 ? "" : string.Join("\n", logs);
                    if (!string.IsNullOrEmpty(textToCopy))
                    {
                        var clipboard = (Android.Content.ClipboardManager?)GetSystemService(ClipboardService);
                        if (clipboard != null)
                            clipboard.PrimaryClip = Android.Content.ClipData.NewPlainText(title, textToCopy);
                        Toast.MakeText(this, "Logs copied to clipboard", ToastLength.Short)?.Show();
                    }
                })
                .SetNeutralButton("Clear", (s, e) =>
                {
                    clearLogs();
                    Toast.MakeText(this, "Logs cleared", ToastLength.Short)?.Show();
                })
                .SetNegativeButton("Close", (s, e) => { })
                .Create();

            dialog.Show();
            DialogHelper.ApplyThemeColors(dialog, this);
        }

        private void ShowBunkerQrDialog(string bunkerUri)
        {
            var density = Resources?.DisplayMetrics?.Density ?? 2.0f;
            var qrSizePx = (int)(260 * density);
            var qrBitmap = QrCodeGenerator.RenderBitmap(bunkerUri, qrSizePx, quietZoneModules: 4);
            if (qrBitmap == null)
            {
                Toast.MakeText(this, "Failed to generate QR code", ToastLength.Short)?.Show();
                return;
            }

            var container = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            };
            container.SetGravity(GravityFlags.CenterHorizontal);
            var padH = (int)(20 * density);
            var padV = (int)(16 * density);
            container.SetPadding(padH, padV, padH, (int)(8 * density));

            // Keep solid white backdrop even in dark theme so scanners can reliably read the QR code
            var qrFrame = new FrameLayout(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            };
            var frameBg = new Android.Graphics.Drawables.GradientDrawable();
            frameBg.SetColor(Android.Graphics.Color.White);
            frameBg.SetCornerRadius(12 * density);
            qrFrame.Background = frameBg;
            var framePad = (int)(8 * density);
            qrFrame.SetPadding(framePad, framePad, framePad, framePad);

            var imageView = new ImageView(this)
            {
                LayoutParameters = new FrameLayout.LayoutParams(qrSizePx, qrSizePx)
            };
            imageView.SetScaleType(ImageView.ScaleType.FitCenter);
            var drawable = new Android.Graphics.Drawables.BitmapDrawable(Resources, qrBitmap);
            drawable.SetFilterBitmap(false);
            imageView.SetImageDrawable(drawable);
            qrFrame.AddView(imageView);
            container.AddView(qrFrame);

            var hintTv = new TextView(this)
            {
                Text = "Scan this QR code from a NIP-46 client.\nThe secret rotates automatically after each new pairing.",
                TextSize = 12f,
                Gravity = GravityFlags.CenterHorizontal
            };
            var hintLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            hintLp.TopMargin = (int)(12 * density);
            hintTv.LayoutParameters = hintLp;
            try { hintTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            container.AddView(hintTv);

            var dialog = DialogHelper.CreateBuilder(this)
                .SetTitle("Bunker URI QR Code")
                .SetView(container)
                .SetPositiveButton("Copy URI", (s, e) =>
                {
                    try
                    {
                        var cm = (Android.Content.ClipboardManager?)GetSystemService(ClipboardService);
                        if (cm != null)
                            cm.PrimaryClip = Android.Content.ClipData.NewPlainText("bunker", bunkerUri);
                        Toast.MakeText(this, "Copied", ToastLength.Short)?.Show();
                    }
                    catch { }
                })
                .SetNegativeButton("Close", (s, e) => { })
                .Create();

            dialog.DismissEvent += (s, e) =>
            {
                try
                {
                    imageView.SetImageDrawable(null);
                    if (!qrBitmap.IsRecycled) qrBitmap.Recycle();
                }
                catch { }
            };

            dialog.Show();
            DialogHelper.ApplyThemeColors(dialog, this);
        }

        private void UpdateNip55LogSummary()
        {
            if (_nip55LogText == null) return;
            try
            {
                var logs = Nip55LogStore.GetLogs(this);
                if (logs.Count == 0)
                {
                    _nip55LogText.Text = "NIP-55 logs: no activity yet";
                    try { _nip55LogDot?.SetBackgroundResource(Resource.Drawable.bg_stopped_dot); } catch { }
                }
                else
                {
                    var latest = logs[^1];
                    _nip55LogText.Text = $"NIP-55 logs ({logs.Count}): {latest}";
                    try { _nip55LogDot?.SetBackgroundResource(Resource.Drawable.bg_online_dot); } catch { }
                }
            }
            catch { }
        }

        private string ResolveBunkerClientDisplayName(string pk, BunkerClientStore store)
        {
            var name = store.GetName(pk);
            if (!string.IsNullOrEmpty(name)) return name;
            var ncCustomNames = LoadNcClientNames();
            if (ncCustomNames.TryGetValue(pk, out var custom) && !string.IsNullOrEmpty(custom)) return custom;
            var ncMetadataNames = LoadNcMetadataNamesByPubkey();
            if (ncMetadataNames.TryGetValue(pk, out var meta) && !string.IsNullOrEmpty(meta)) return meta;
            return "";
        }

        private string? FindUriForPubkey(string pk)
        {
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var raw = prefs?.GetString(PREF_NC_CLIENTS, "") ?? "";
                foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (NostrConnectUri.TryParse(line, out var parsed) && parsed != null)
                    {
                        if (string.Equals(parsed.ClientPubkey, pk, StringComparison.OrdinalIgnoreCase))
                            return line;
                    }
                }
            }
            catch { }
            return null;
        }

        private void RefreshBunkerAuthorizedList()
        {
            try
            {
                var bunkerContainer = FindViewById<LinearLayout>(Resource.Id.bunkerContainer);
                if (bunkerContainer == null) return;

                Android.Views.View? existing = null;
                for (int i = 0; i < bunkerContainer.ChildCount; i++)
                {
                    var child = bunkerContainer.GetChildAt(i);
                    if (child != null && string.Equals(child.Tag?.ToString(), "bunkerAuthorizedList", StringComparison.Ordinal)) { existing = child; break; }
                }
                if (existing != null) bunkerContainer.RemoveView(existing);

                var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
                list.Tag = "bunkerAuthorizedList";

                var store = new BunkerClientStore(this);
                var items = BunkerService.GetAuthorizedBunkerClientPubkeys(this).ToList();

                if (items.Count == 0)
                {
                    var emptyTv = new TextView(this);
                    emptyTv.Text = "No authorized clients";
                    emptyTv.SetPadding(8, 8, 8, 8);
                    list.AddView(emptyTv);
                }
                else
                {
                    var authHeader = new TextView(this) { Text = "Authorized clients" };
                    authHeader.SetPadding(8, 12, 8, 4);
                    authHeader.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
                    list.AddView(authHeader);

                    var avatarColors = new[]
                    {
                        "#E91E63", "#9C27B0", "#673AB7", "#3F51B5",
                        "#2196F3", "#009688", "#4CAF50", "#FF9800"
                    };

                    var sortedItems = items.Distinct()
                        .OrderBy(pk => ResolveBunkerClientDisplayName(pk, store), StringComparer.CurrentCultureIgnoreCase)
                        .ThenByDescending(pk => store.GetActivity(pk).lastUsedAt)
                        .ThenByDescending(pk => store.GetActivity(pk).createdAt)
                        .ToList();

                    foreach (var pk in sortedItems)
                    {
                        var row = LayoutInflater.From(this)!.Inflate(Resource.Layout.list_item_client, list, false);

                        var shortPk = $"{pk[..Math.Min(12, pk.Length)]}...";
                        var displayName = ResolveBunkerClientDisplayName(pk, store);
                        var labelText = !string.IsNullOrEmpty(displayName) ? displayName : shortPk;

                        // Avatar & Icon
                        var avatarTv = row.FindViewById<TextView>(Resource.Id.clientAvatarText);
                        var avatarImg = row.FindViewById<ImageView>(Resource.Id.clientAvatarImage);
                        if (avatarTv != null)
                        {
                            var initialText = !string.IsNullOrEmpty(labelText) ? labelText[..1].ToUpperInvariant() : "?";
                            avatarTv.Text = initialText;

                            var hash = Math.Abs(((displayName ?? "") + pk).GetHashCode());
                            var color = Android.Graphics.Color.ParseColor(avatarColors[hash % avatarColors.Length]);
                            var avatarBg = new Android.Graphics.Drawables.GradientDrawable();
                            avatarBg.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
                            avatarBg.SetColor(color);
                            avatarTv.Background = avatarBg;
                        }

                        if (avatarImg != null && avatarTv != null)
                        {
                            var matchedUri = FindUriForPubkey(pk);
                            var (clientUrl, clientImage) = store.GetClientMetadata(pk);
                            ClientIconLoader.LoadIcon(this, avatarImg, avatarTv, matchedUri, displayName, clientImage, clientUrl);
                        }

                        var tv = row.FindViewById<TextView>(Resource.Id.clientNameText);
                        if (tv != null)
                        {
                            tv.Text = labelText;
                        }

                        var subTv = row.FindViewById<TextView>(Resource.Id.clientSubText);
                        if (subTv != null)
                        {
                            var formattedPk = pk.Length >= 16 ? pk[..8] + "..." + pk[^6..] : pk;
                            subTv.Text = $"Authorized • {formattedPk}";
                        }

                        var actTv = row.FindViewById<TextView>(Resource.Id.clientActivityText);
                        if (actTv != null)
                        {
                            var activity = store.GetActivity(pk);
                            if (activity.lastUsedAt > 0)
                            {
                                var rel = BunkerClientStore.FormatRelativeTime(activity.lastUsedAt);
                                var method = !string.IsNullOrEmpty(activity.lastMethod) ? $" • {activity.lastMethod}" : "";
                                actTv.Text = $"Last active: {rel}{method}";

                                var diff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - activity.lastUsedAt;
                                if (diff < 3600)
                                    actTv.SetTextColor(new Android.Graphics.Color(0x4C, 0xAF, 0x50));
                                else
                                    actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                            }
                            else if (activity.createdAt > 0)
                            {
                                var rel = BunkerClientStore.FormatRelativeTime(activity.createdAt);
                                actTv.Text = $"Never active • Paired {rel}";
                                actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                            }
                            else
                            {
                                actTv.Text = "Never active";
                                actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                            }
                        }

                        var permsTv = row.FindViewById<TextView>(Resource.Id.clientPermsText);
                        if (permsTv != null)
                        {
                            permsTv.Text = FormatClientRowPermissionsSummary(store, pk);
                        }

                        var infoLayout = row.FindViewById<LinearLayout>(Resource.Id.clientInfoLayout);
                        if (infoLayout != null)
                        {
                            infoLayout.Clickable = true;
                            infoLayout.Focusable = true;
                            var clientPk = pk;
                            var currentName = displayName;
                            infoLayout.Click += (s, e) => ShowNip46ClientDetailsDialog(clientPk, currentName, isNostrConnect: false);
                        }

                        var btn = row.FindViewById<View>(Resource.Id.clientRemoveBtn);
                        if (btn != null)
                        {
                            btn.Click += (s, e) =>
                            {
                                var shortName = !string.IsNullOrEmpty(displayName) ? displayName : shortPk;
                                var removeDialog = DialogHelper.CreateBuilder(this)
                                    .SetTitle("Remove client")
                                    .SetMessage($"Remove authorized client\n{shortName}?\nThe bunker URI secret will change (shown URI and copy update). Other paired clients can reconnect without the new URI.")
                                    .SetPositiveButton("Remove", (sender, args) =>
                                    {
                                        try
                                        {
                                            var intent = new Intent(this, typeof(BunkerService));
                                            intent.SetAction("nokandro.ACTION_BUNKER_REVOKE_CLIENT");
                                            intent.PutExtra("clientPubkey", pk);
                                            StartService(intent);
                                            RefreshBunkerAuthorizedList();
                                        }
                                        catch { }
                                    })
                                    .SetNegativeButton("Cancel", (sender, args) => { })
                                    .Create();
                                removeDialog.Show();
                                DialogHelper.ApplyThemeColors(removeDialog, this);
                            };
                        }

                        list.AddView(row);
                    }
                }

                bunkerContainer.AddView(list);
            }
            catch { }
        }

        private void PromptNostrConnectIfValid(string uriText, EditText? nsecEdit)
        {
            if (!NostrConnectUri.TryParse(uriText, out var parsed) || parsed == null)
            {
                Toast.MakeText(this, "Invalid nostrconnect:// URI (relay and secret required)", ToastLength.Short)?.Show();
                return;
            }

            var shortPk = $"{parsed.ClientPubkey[..12]}...";
            var displayName = parsed.GetClientName();
            var relayPreview = parsed.Relays.Length > 0 ? parsed.Relays[0] : "";
            if (relayPreview.Length > 56)
                relayPreview = relayPreview[..56] + "...";

            var permsSummary = Nip46Permissions.FormatCompactSummary(parsed.Perms);
            var message = string.IsNullOrEmpty(displayName)
                ? $"Client: {shortPk}\nRelay: {relayPreview}\n{permsSummary}\n\nConnect this app as a remote signer?"
                : $"Client: {displayName}\n({shortPk})\nRelay: {relayPreview}\n{permsSummary}\n\nConnect this app as a remote signer?";

            var dialog = DialogHelper.CreateBuilder(this)
                .SetTitle("NostrConnect request")
                .SetMessage(message)
                .SetPositiveButton("Connect", (sender, args) =>
                {
                    StartNostrConnectSession(parsed.RawUri, nsecEdit);
                    var edit = FindViewById<EditText>(Resource.Id.ncUriEdit);
                    if (edit != null) edit.Text = "";
                })
                .SetNegativeButton("Cancel", (sender, args) => { })
                .Create();

            dialog.Show();
            DialogHelper.ApplyThemeColors(dialog, this);
        }

        private void StartNostrConnectSession(string connectUri, EditText? nsec, bool preAuthenticated = false)
        {
            try
            {
                var nsecText = nsec?.Text?.Trim() ?? "";
                if (!nsecText.StartsWith("nsec1"))
                {
                    Toast.MakeText(this, "nsec required for nostrconnect", ToastLength.Short)?.Show();
                    return;
                }

                var (hrp, data) = NostrKeyDecoder.Bech32Decode(nsecText);
                if (hrp != "nsec" || data == null)
                {
                    Toast.MakeText(this, "Invalid nsec", ToastLength.Short)?.Show();
                    return;
                }

                var privKey = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                if (privKey == null || privKey.Length != 32)
                {
                    Toast.MakeText(this, "Invalid nsec", ToastLength.Short)?.Show();
                    return;
                }

                var nsecHex = BitConverter.ToString(privKey).Replace("-", "").ToLowerInvariant();

                if (NostrConnectUri.TryParse(connectUri, out var parsed) && parsed != null)
                {
                    SignerApprovalNotifier.CancelNostrConnectNotification(this, parsed.ClientPubkey);
                }

                SignerApprovalNotifier.StartAndPersistNostrConnectSession(this, connectUri, nsecHex, preAuthenticated);
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, "NostrConnect error: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private void StopNostrConnectSession(string clientPubkey)
        {
            try
            {
                var intent = new Intent(this, typeof(BunkerService));
                intent.SetAction("STOP_NOSTRCONNECT");
                intent.PutExtra("clientPubkey", clientPubkey);
                StartService(intent);

                // Remove from persisted list
                RemovePersistedNostrConnectClient(clientPubkey);
            }
            catch { }
        }

        private void PersistNostrConnectClient(string uri)
        {
            SignerApprovalNotifier.PersistNostrConnectClient(this, uri);
        }

        private void RemovePersistedNostrConnectClient(string clientPubkey)
        {
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var existing = prefs?.GetString(PREF_NC_CLIENTS, "") ?? "";
                if (string.IsNullOrEmpty(existing)) return;

                var list = new List<string>(existing.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                list.RemoveAll(u =>
                {
                    if (NostrConnectUri.TryParse(u, out var p) && p != null)
                        return p.ClientPubkey == clientPubkey;
                    return false;
                });

                var edit = prefs?.Edit();
                if (edit != null) { edit.PutString(PREF_NC_CLIENTS, string.Join('\n', list)); edit.Apply(); }
            }
            catch { }
        }

        private void UpdateBunkerStatusDisplay(string text, bool isRunning, bool isStarting = false)
        {
            RunOnUiThread(() =>
            {
                if (_bunkerStatusText != null)
                {
                    _bunkerStatusText.Text = text;
                    if (isRunning)
                    {
                        _bunkerStatusText.SetTextColor(new Android.Graphics.Color(0x4C, 0xAF, 0x50));
                        _bunkerStatusDot?.SetBackgroundResource(Resource.Drawable.bg_online_dot);
                    }
                    else if (isStarting)
                    {
                        var primaryColor = DialogHelper.PrimaryColor(this);
                        _bunkerStatusText.SetTextColor(primaryColor);
                        _bunkerStatusDot?.SetBackgroundResource(Resource.Drawable.bg_online_dot);
                    }
                    else
                    {
                        var variantColor = DialogHelper.OnSurfaceVariantColor(this);
                        _bunkerStatusText.SetTextColor(variantColor);
                        _bunkerStatusDot?.SetBackgroundResource(Resource.Drawable.bg_stopped_dot);
                    }
                }
            });
        }

        private void UpdateNcStatusDisplay(string text, bool hasSessions)
        {
            RunOnUiThread(() =>
            {
                if (_ncStatusText != null)
                {
                    _ncStatusText.Text = text;
                    if (hasSessions)
                    {
                        _ncStatusText.SetTextColor(new Android.Graphics.Color(0x4C, 0xAF, 0x50));
                        _ncStatusDot?.SetBackgroundResource(Resource.Drawable.bg_online_dot);
                    }
                    else
                    {
                        var variantColor = DialogHelper.OnSurfaceVariantColor(this);
                        _ncStatusText.SetTextColor(variantColor);
                        _ncStatusDot?.SetBackgroundResource(Resource.Drawable.bg_stopped_dot);
                    }
                }
            });
        }

        private void UpdateNostrConnectUIState(bool bunkerEnabled)
        {
            var ncSwitchRelaysEdit = FindViewById<EditText>(Resource.Id.ncSwitchRelaysEdit);
            var ncUriEdit = FindViewById<EditText>(Resource.Id.ncUriEdit);
            var ncConnectBtn = FindViewById<Button>(Resource.Id.ncConnectBtn);
            var ncScanQrBtn = FindViewById<Button>(Resource.Id.ncScanQrBtn);
            var ncDisabledHint = FindViewById<TextView>(Resource.Id.ncDisabledHint);
            var ncStatusText = FindViewById<TextView>(Resource.Id.ncStatusText);

            setControlEnabled(ncSwitchRelaysEdit, bunkerEnabled);
            setControlEnabled(ncUriEdit, bunkerEnabled);
            setControlEnabled(ncConnectBtn, bunkerEnabled);
            setControlEnabled(ncScanQrBtn, bunkerEnabled);

            if (ncDisabledHint != null)
            {
                ncDisabledHint.Visibility = bunkerEnabled ? ViewStates.Gone : ViewStates.Visible;
            }

            if (_ncStatusContainer != null)
            {
                _ncStatusContainer.Visibility = bunkerEnabled ? ViewStates.Visible : ViewStates.Gone;
            }
            else if (ncStatusText != null)
            {
                ncStatusText.Visibility = bunkerEnabled ? ViewStates.Visible : ViewStates.Gone;
            }
        }

        private void RestoreNostrConnectClients(EditText? nsec)
        {
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var existing = prefs?.GetString(PREF_NC_CLIENTS, "") ?? "";
                if (string.IsNullOrEmpty(existing)) return;

                var list = existing.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                // Build display data for immediate UI update
                var pubkeys = new List<string>();
                var uris = new List<string>();

                foreach (var uri in list)
                {
                    if (NostrConnectUri.TryParse(uri, out var parsed) && parsed != null)
                    {
                        pubkeys.Add(parsed.ClientPubkey);
                        uris.Add(uri);

                        // Start session if not already running
                        var activePks = BunkerService.GetActiveClientPubkeys();
                        if (!activePks.Contains(parsed.ClientPubkey))
                            StartNostrConnectSession(uri, nsec, preAuthenticated: true);
                    }
                }

                RefreshNostrConnectClientList([.. pubkeys], [.. uris]);
            }
            catch { }
        }

        private static View CreateEmptyStateView(Android.Content.Context context, string title, string subtitle, int iconResId, float density)
        {
            var container = new LinearLayout(context)
            {
                Orientation = Orientation.Vertical
            };
            container.SetGravity(GravityFlags.CenterHorizontal);
            container.SetPadding((int)(16 * density), (int)(18 * density), (int)(16 * density), (int)(18 * density));

            if (iconResId != 0)
            {
                var icon = new ImageView(context);
                icon.SetImageResource(iconResId);
                var iconSize = (int)(28 * density);
                var lp = new LinearLayout.LayoutParams(iconSize, iconSize)
                {
                    BottomMargin = (int)(6 * density)
                };
                icon.LayoutParameters = lp;
                try { icon.SetColorFilter(Android.Graphics.Color.ParseColor("#888888")); } catch { }
                container.AddView(icon);
            }

            var titleTv = new TextView(context)
            {
                Text = title,
                TextSize = 13.5f,
                Gravity = GravityFlags.CenterHorizontal
            };
            titleTv.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            try { titleTv.SetTextColor(DialogHelper.OnSurfaceColor(context)); } catch { }
            container.AddView(titleTv);

            if (!string.IsNullOrEmpty(subtitle))
            {
                var subTv = new TextView(context)
                {
                    Text = subtitle,
                    TextSize = 11.5f,
                    Gravity = GravityFlags.CenterHorizontal
                };
                var subLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = (int)(3 * density)
                };
                subTv.LayoutParameters = subLp;
                try { subTv.SetTextColor(Android.Graphics.Color.ParseColor("#888888")); } catch { }
                container.AddView(subTv);
            }

            return container;
        }

        private static View CreateStatusBadge(Android.Content.Context context, bool isGranted, float density)
        {
            var badge = new TextView(context)
            {
                Text = isGranted ? "Allowed" : "Rejected",
                TextSize = 10f
            };
            badge.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            badge.SetPadding((int)(7 * density), (int)(2.5f * density), (int)(7 * density), (int)(2.5f * density));

            var bg = new Android.Graphics.Drawables.GradientDrawable();
            bg.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
            bg.SetCornerRadius(4f * density);

            bool isDark = false;
            try
            {
                isDark = (context.Resources?.Configuration?.UiMode & Android.Content.Res.UiMode.NightMask) == Android.Content.Res.UiMode.NightYes;
            }
            catch { }

            if (isGranted)
            {
                bg.SetColor(Android.Graphics.Color.Argb(isDark ? 50 : 35, 76, 175, 80));
                badge.SetTextColor(isDark ? Android.Graphics.Color.ParseColor("#81C784") : Android.Graphics.Color.ParseColor("#2E7D32"));
            }
            else
            {
                bg.SetColor(Android.Graphics.Color.Argb(isDark ? 50 : 35, 244, 67, 54));
                badge.SetTextColor(isDark ? Android.Graphics.Color.ParseColor("#E57373") : Android.Graphics.Color.ParseColor("#C62828"));
            }

            badge.Background = bg;
            return badge;
        }

        private static string FormatNip55PermissionLabel(string requestType, int? kind)
        {
            if (requestType == "sign_event" && kind.HasValue)
            {
                var kindDesc = kind.Value switch
                {
                    0 => "Profile",
                    1 => "Note",
                    3 => "Follows",
                    4 => "Direct Message (legacy)",
                    6 => "Repost",
                    7 => "Reaction",
                    42 => "Channel Message",
                    10002 => "Relay List",
                    _ => null
                };
                return kindDesc != null
                    ? $"Sign Event (kind {kind.Value}: {kindDesc})"
                    : $"Sign Event (kind {kind.Value})";
            }

            return requestType switch
            {
                "get_public_key" => "Get Public Key",
                "nip04_encrypt" => "NIP-04 Encrypt",
                "nip04_decrypt" => "NIP-04 Decrypt",
                "nip44_encrypt" => "NIP-44 Encrypt",
                "nip44_decrypt" => "NIP-44 Decrypt",
                "decrypt_zap_event" => "Decrypt Zap Event",
                _ => requestType
            };
        }

        private void RefreshNostrConnectClientList(string[] pubkeys, string[] uris)
        {
            _lastNcPubkeys = pubkeys;
            _lastNcUris = uris;

            if (_ncClientList == null) return;
            _ncClientList.RemoveAllViews();

            var density = Resources?.DisplayMetrics?.Density ?? 1.0f;

            if (pubkeys.Length == 0)
            {
                UpdateNcStatusDisplay("nostrconnect: no sessions", false);
                _ncClientList.AddView(CreateEmptyStateView(
                    this,
                    "No Connected Clients",
                    "Connect web clients or apps via NostrConnect (NIP-46)",
                    Android.Resource.Drawable.IcMenuShare,
                    density));
                return;
            }

            UpdateNcStatusDisplay($"nostrconnect: {pubkeys.Length} session(s)", true);

            // Add active sessions header label
            var activeHeader = new TextView(this) { Text = "Active sessions" };
            activeHeader.SetPadding(8, 8, 8, 4);
            activeHeader.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
            try { activeHeader.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
            _ncClientList.AddView(activeHeader);

            // Load custom names
            var customNames = LoadNcClientNames();

            // Build client list with resolved display names
            var clientItems = new List<(string pk, string uri, string displayName, string labelText)>();
            for (int i = 0; i < pubkeys.Length; i++)
            {
                var pk = pubkeys[i];
                var uri = i < uris.Length ? uris[i] : "";

                customNames.TryGetValue(pk, out var customName);
                string? metadataName = null;
                if (NostrConnectUri.TryParse(uri, out var parsed) && parsed != null)
                    metadataName = parsed.GetClientName();

                var displayName = !string.IsNullOrEmpty(customName)
                    ? customName
                    : !string.IsNullOrEmpty(metadataName)
                        ? metadataName
                        : null;

                var labelText = !string.IsNullOrEmpty(displayName)
                    ? displayName
                    : $"{pk[..Math.Min(12, pk.Length)]}...";

                clientItems.Add((pk, uri, displayName ?? "", labelText));
            }

            var store = new BunkerClientStore(this);

            // Sort by display name (A -> Z), then by last active desc, then paired date desc
            clientItems.Sort((a, b) =>
            {
                var comp = string.Compare(a.displayName, b.displayName, StringComparison.CurrentCultureIgnoreCase);
                if (comp != 0) return comp;
                var actA = store.GetActivity(a.pk);
                var actB = store.GetActivity(b.pk);
                if (actA.lastUsedAt != actB.lastUsedAt)
                    return actB.lastUsedAt.CompareTo(actA.lastUsedAt);
                return actB.createdAt.CompareTo(actA.createdAt);
            });

            var avatarColors = new[]
            {
                "#E91E63", "#9C27B0", "#673AB7", "#3F51B5",
                "#2196F3", "#009688", "#4CAF50", "#FF9800"
            };

            foreach (var item in clientItems)
            {
                var clientPk = item.pk;
                var currentName = item.displayName;
                var labelText = item.labelText;

                var row = LayoutInflater.From(this)!.Inflate(Resource.Layout.list_item_client, _ncClientList, false);

                // Avatar
                var avatarTv = row.FindViewById<TextView>(Resource.Id.clientAvatarText);
                var avatarImg = row.FindViewById<ImageView>(Resource.Id.clientAvatarImage);
                if (avatarTv != null)
                {
                    var initialText = !string.IsNullOrEmpty(labelText) ? labelText[..1].ToUpperInvariant() : "?";
                    avatarTv.Text = initialText;

                    var hash = Math.Abs((currentName + clientPk).GetHashCode());
                    var color = Android.Graphics.Color.ParseColor(avatarColors[hash % avatarColors.Length]);
                    var avatarBg = new Android.Graphics.Drawables.GradientDrawable();
                    avatarBg.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
                    avatarBg.SetColor(color);
                    avatarTv.Background = avatarBg;
                }

                if (avatarImg != null && avatarTv != null)
                {
                    ClientIconLoader.LoadIcon(this, avatarImg, avatarTv, item.uri, item.displayName);
                }

                // Name & SubText
                var label = row.FindViewById<TextView>(Resource.Id.clientNameText);
                if (label != null)
                {
                    label.Text = labelText;
                }

                var subText = row.FindViewById<TextView>(Resource.Id.clientSubText);
                if (subText != null)
                {
                    var shortPk = clientPk.Length >= 16 ? clientPk[..8] + "..." + clientPk[^6..] : clientPk;
                    subText.Text = $"Active • {shortPk}";
                }

                var actTv = row.FindViewById<TextView>(Resource.Id.clientActivityText);
                if (actTv != null)
                {
                    var activity = store.GetActivity(clientPk);
                    if (activity.lastUsedAt > 0)
                    {
                        var rel = BunkerClientStore.FormatRelativeTime(activity.lastUsedAt);
                        var method = !string.IsNullOrEmpty(activity.lastMethod) ? $" • {activity.lastMethod}" : "";
                        actTv.Text = $"Last active: {rel}{method}";

                        var diff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - activity.lastUsedAt;
                        if (diff < 3600)
                            actTv.SetTextColor(new Android.Graphics.Color(0x4C, 0xAF, 0x50));
                        else
                            actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                    }
                    else if (activity.createdAt > 0)
                    {
                        var rel = BunkerClientStore.FormatRelativeTime(activity.createdAt);
                        actTv.Text = $"Never active • Paired {rel}";
                        actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                    }
                    else
                    {
                        actTv.Text = "Never active";
                        actTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                    }
                }

                var permsTv = row.FindViewById<TextView>(Resource.Id.clientPermsText);
                if (permsTv != null)
                {
                    permsTv.Text = FormatClientRowPermissionsSummary(store, clientPk);
                }

                var infoLayout = row.FindViewById<LinearLayout>(Resource.Id.clientInfoLayout);
                if (infoLayout != null)
                {
                    infoLayout.Clickable = true;
                    infoLayout.Focusable = true;
                    infoLayout.Click += (s, e) => ShowNip46ClientDetailsDialog(clientPk, currentName, isNostrConnect: true);
                }

                var removeBtn = row.FindViewById<View>(Resource.Id.clientRemoveBtn);
                if (removeBtn != null)
                {
                    removeBtn.Click += (s, e) =>
                    {
                        var name = GetNcClientDisplayName(clientPk);
                        var removeDialog = DialogHelper.CreateBuilder(this)
                            .SetTitle("Remove client")
                            .SetMessage($"Disconnect and remove {name}?")
                            .SetPositiveButton("Remove", (sender, args) =>
                            {
                                RemoveNcClientName(clientPk);
                                StopNostrConnectSession(clientPk);
                                store.Revoke(clientPk);
                            })
                            .SetNegativeButton("Cancel", (sender, args) => { })
                            .Create();

                        removeDialog.Show();
                        DialogHelper.ApplyThemeColors(removeDialog, this);
                    };
                }

                _ncClientList.AddView(row);
            }
        }

        private static int GetNip55PermissionSortOrder(string requestType)
        {
            return requestType switch
            {
                "get_public_key" => 1,
                "sign_event" => 2,
                "nip04_encrypt" => 3,
                "nip04_decrypt" => 4,
                "nip44_encrypt" => 5,
                "nip44_decrypt" => 6,
                "decrypt_zap_event" => 7,
                _ => 99
            };
        }

        private void RefreshNip55PermissionList()
        {
            if (_nip55ClientList == null) return;
            _nip55ClientList.RemoveAllViews();

            var permissions = Nip55PermissionStore.GetAllPermissions(this);
            var density = Resources?.DisplayMetrics?.Density ?? 1.0f;

            if (permissions.Count == 0)
            {
                _nip55ClientList.AddView(CreateEmptyStateView(
                    this,
                    "No Signer Permissions",
                    "Permissions granted to apps via NIP-55 will appear here",
                    Android.Resource.Drawable.IcSecure,
                    density));
                return;
            }

            var appGroups = permissions
                .GroupBy(p => p.PackageName)
                .Select(g =>
                {
                    var pkg = g.Key;
                    string appLabel = pkg;
                    Android.Graphics.Drawables.Drawable? appIcon = null;
                    try
                    {
                        var pm = PackageManager;
                        var info = pm?.GetApplicationInfo(pkg, 0);
                        if (info != null && pm != null)
                        {
                            appLabel = pm.GetApplicationLabel(info) ?? pkg;
                            appIcon = pm.GetApplicationIcon(info);
                        }
                    }
                    catch { }

                    var sortedPerms = g
                        .OrderBy(p => GetNip55PermissionSortOrder(p.RequestType))
                        .ThenBy(p => p.EventKind ?? -1)
                        .ToList();

                    return new
                    {
                        PackageName = pkg,
                        AppLabel = appLabel,
                        AppIcon = appIcon,
                        Permissions = sortedPerms
                    };
                })
                .OrderBy(a => a.AppLabel, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(a => a.PackageName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var padH = (int)(12 * density);
            var padV = (int)(10 * density);

            foreach (var appGroup in appGroups)
            {
                var pkg = appGroup.PackageName;
                var appLabel = appGroup.AppLabel;
                var appIcon = appGroup.AppIcon;

                var cardLayout = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical
                };
                cardLayout.SetBackgroundResource(Resource.Drawable.bg_code_box);
                var cardLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = (int)(6 * density)
                };
                cardLayout.LayoutParameters = cardLp;

                // Header
                var headerLayout = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                    Clickable = true,
                    Focusable = true
                };
                headerLayout.SetGravity(GravityFlags.CenterVertical);
                headerLayout.SetPadding(padH, padV, padH, padV);

                var typedValue = new Android.Util.TypedValue();
                if (Theme?.ResolveAttribute(Android.Resource.Attribute.SelectableItemBackground, typedValue, true) ?? false)
                {
                    headerLayout.SetBackgroundResource(typedValue.ResourceId);
                }

                // App icon
                var iconView = new ImageView(this);
                var iconSize = (int)(28 * density);
                var iconLp = new LinearLayout.LayoutParams(iconSize, iconSize)
                {
                    RightMargin = (int)(10 * density)
                };
                iconView.LayoutParameters = iconLp;
                if (appIcon != null)
                {
                    iconView.SetImageDrawable(appIcon);
                }
                else
                {
                    iconView.SetImageResource(Android.Resource.Drawable.SymDefAppIcon);
                }
                headerLayout.AddView(iconView);

                // Title + Subtitle
                var titleLayout = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical
                };
                var titleLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);
                titleLayout.LayoutParameters = titleLp;

                var nameTv = new TextView(this)
                {
                    Text = appLabel,
                    TextSize = 14f,
                    Ellipsize = Android.Text.TextUtils.TruncateAt.End
                };
                nameTv.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
                try { nameTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                titleLayout.AddView(nameTv);

                var count = appGroup.Permissions.Count;
                var subTv = new TextView(this)
                {
                    Text = $"{pkg} • {count} permission{(count > 1 ? "s" : "")}",
                    TextSize = 11f,
                    Ellipsize = Android.Text.TextUtils.TruncateAt.End
                };
                try { subTv.SetTextColor(Android.Graphics.Color.ParseColor("#888888")); } catch { }
                titleLayout.AddView(subTv);

                headerLayout.AddView(titleLayout);

                // Clear all button for this package
                var clearBtn = new Button(this, null, Android.Resource.Attribute.BorderlessButtonStyle)
                {
                    Text = "Clear",
                    TextSize = 11f
                };
                clearBtn.SetTextColor(Android.Graphics.Color.ParseColor("#FF5252"));
                clearBtn.SetPadding((int)(6 * density), 0, (int)(6 * density), 0);
                clearBtn.Click += (s, e) =>
                {
                    var confirmDialog = DialogHelper.CreateBuilder(this)
                        .SetTitle("Remove permissions")
                        .SetMessage($"Remove all saved permissions for\n{appLabel}?")
                        .SetPositiveButton("Remove", (sender, args) =>
                        {
                            try
                            {
                                Nip55PermissionStore.DeleteAllPermissionsForPackage(this, pkg);
                                _expandedNip55Apps.Remove(pkg);
                                RefreshNip55PermissionList();
                            }
                            catch { }
                        })
                        .SetNegativeButton("Cancel", (sender, args) => { })
                        .Create();

                    confirmDialog.Show();
                    DialogHelper.ApplyThemeColors(confirmDialog, this);
                };
                headerLayout.AddView(clearBtn);

                // Arrow indicator
                var arrowTv = new TextView(this)
                {
                    TextSize = 12f
                };
                arrowTv.SetPadding((int)(4 * density), 0, (int)(2 * density), 0);
                try { arrowTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                headerLayout.AddView(arrowTv);

                // Children layout (permissions list)
                var childrenLayout = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical
                };
                childrenLayout.SetPadding((int)(38 * density), 0, padH, (int)(8 * density));

                var isExpanded = _expandedNip55Apps.Contains(pkg);
                childrenLayout.Visibility = isExpanded ? ViewStates.Visible : ViewStates.Gone;
                arrowTv.Text = isExpanded ? "▲" : "▼";

                headerLayout.Click += (s, e) =>
                {
                    if (_expandedNip55Apps.Contains(pkg))
                    {
                        _expandedNip55Apps.Remove(pkg);
                        childrenLayout.Visibility = ViewStates.Gone;
                        arrowTv.Text = "▼";
                    }
                    else
                    {
                        _expandedNip55Apps.Add(pkg);
                        childrenLayout.Visibility = ViewStates.Visible;
                        arrowTv.Text = "▲";
                    }
                };

                // Populate permission rows
                for (int permIdx = 0; permIdx < appGroup.Permissions.Count; permIdx++)
                {
                    var perm = appGroup.Permissions[permIdx];

                    // Subtle divider line between permissions
                    if (permIdx > 0)
                    {
                        var divider = new View(this);
                        var divLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(1 * density))
                        {
                            TopMargin = (int)(2 * density),
                            BottomMargin = (int)(2 * density)
                        };
                        divider.LayoutParameters = divLp;
                        divider.SetBackgroundColor(Android.Graphics.Color.Argb(20, 128, 128, 128));
                        childrenLayout.AddView(divider);
                    }

                    var itemRow = new LinearLayout(this)
                    {
                        Orientation = Orientation.Horizontal
                    };
                    itemRow.SetGravity(GravityFlags.CenterVertical);
                    itemRow.SetPadding(0, (int)(4 * density), 0, (int)(4 * density));

                    var itemTextLayout = new LinearLayout(this)
                    {
                        Orientation = Orientation.Vertical
                    };
                    var itemTextLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);
                    itemTextLayout.LayoutParameters = itemTextLp;

                    var typeText = FormatNip55PermissionLabel(perm.RequestType, perm.EventKind);

                    var permTv = new TextView(this)
                    {
                        Text = typeText,
                        TextSize = 12.5f
                    };
                    try { permTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                    itemTextLayout.AddView(permTv);

                    itemRow.AddView(itemTextLayout);

                    // Status badge (Allowed / Rejected)
                    var statusBadge = CreateStatusBadge(this, perm.IsGranted, density);
                    var badgeLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                    {
                        RightMargin = (int)(6 * density)
                    };
                    statusBadge.LayoutParameters = badgeLp;
                    itemRow.AddView(statusBadge);

                    var itemRemoveBtn = new ImageButton(this)
                    {
                        ContentDescription = "Remove permission"
                    };
                    var btnSize = (int)(32 * density);
                    var btnLp = new LinearLayout.LayoutParams(btnSize, btnSize);
                    itemRemoveBtn.LayoutParameters = btnLp;
                    itemRemoveBtn.SetPadding((int)(5 * density), (int)(5 * density), (int)(5 * density), (int)(5 * density));
                    itemRemoveBtn.SetImageResource(Resource.Drawable.ic_delete);
                    try
                    {
                        var grayColor = new Android.Graphics.Color(AndroidX.Core.Content.ContextCompat.GetColor(this, Resource.Color.on_surface_variant));
                        itemRemoveBtn.SetColorFilter(grayColor);
                    }
                    catch
                    {
                        itemRemoveBtn.SetColorFilter(Android.Graphics.Color.ParseColor("#8B8592"));
                    }

                    var typedVal = new Android.Util.TypedValue();
                    if (Theme?.ResolveAttribute(Android.Resource.Attribute.SelectableItemBackgroundBorderless, typedVal, true) ?? false)
                    {
                        itemRemoveBtn.SetBackgroundResource(typedVal.ResourceId);
                    }
                    else
                    {
                        itemRemoveBtn.SetBackgroundColor(Android.Graphics.Color.Transparent);
                    }

                    itemRemoveBtn.Click += (s, e) =>
                    {
                        var confirmDialog = DialogHelper.CreateBuilder(this)
                            .SetTitle("Remove permission")
                            .SetMessage($"Remove permission:\n{typeText}\nfor {appLabel}?")
                            .SetPositiveButton("Remove", (sender, args) =>
                            {
                                try
                                {
                                    Nip55PermissionStore.DeletePermission(this, perm.RawKey);
                                    RefreshNip55PermissionList();
                                }
                                catch { }
                            })
                            .SetNegativeButton("Cancel", (sender, args) => { })
                            .Create();

                        confirmDialog.Show();
                        DialogHelper.ApplyThemeColors(confirmDialog, this);
                    };
                    itemRow.AddView(itemRemoveBtn);

                    childrenLayout.AddView(itemRow);
                }

                cardLayout.AddView(headerLayout);
                cardLayout.AddView(childrenLayout);
                _nip55ClientList.AddView(cardLayout);
            }
        }

        private void RefreshNip07PermissionList()
        {
            if (_nip07ClientList == null) return;
            _nip07ClientList.RemoveAllViews();

            var permissions = Nip07PermissionStore.GetAllPermissions(this);
            var density = Resources?.DisplayMetrics?.Density ?? 1.0f;

            if (permissions.Count == 0)
            {
                _nip07ClientList.AddView(CreateEmptyStateView(
                    this,
                    "No Browser Permissions",
                    "Permissions granted to sites in the NIP-07 browser will appear here",
                    Android.Resource.Drawable.IcSecure,
                    density));
                return;
            }

            var originGroups = permissions
                .GroupBy(p => p.Origin, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Origin = g.Key,
                    Host = Nip07PermissionStore.FormatDisplayHost(g.Key),
                    Permissions = g
                        .OrderBy(p => Nip07PermissionStore.GetSortOrder(p.Method))
                        .ThenBy(p => p.EventKind ?? -1)
                        .ToList()
                })
                .OrderBy(a => a.Host, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var padH = (int)(12 * density);
            var padV = (int)(10 * density);

            foreach (var group in originGroups)
            {
                var origin = group.Origin;
                var host = group.Host;

                var cardLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
                cardLayout.SetBackgroundResource(Resource.Drawable.bg_code_box);
                cardLayout.LayoutParameters = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = (int)(6 * density)
                };

                var headerLayout = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                    Clickable = true,
                    Focusable = true
                };
                headerLayout.SetGravity(GravityFlags.CenterVertical);
                headerLayout.SetPadding(padH, padV, padH, padV);

                var typedValue = new Android.Util.TypedValue();
                if (Theme?.ResolveAttribute(Android.Resource.Attribute.SelectableItemBackground, typedValue, true) ?? false)
                    headerLayout.SetBackgroundResource(typedValue.ResourceId);

                // Circular favicon + fallback initial
                var iconFrame = new FrameLayout(this);
                var iconSize = (int)(28 * density);
                iconFrame.LayoutParameters = new LinearLayout.LayoutParams(iconSize, iconSize)
                {
                    RightMargin = (int)(10 * density)
                };

                var fallbackTv = new TextView(this)
                {
                    Text = string.IsNullOrEmpty(host) ? "N" : host[..1].ToUpperInvariant(),
                    TextSize = 12f,
                    Gravity = GravityFlags.Center
                };
                fallbackTv.SetBackgroundResource(Resource.Drawable.bg_avatar_circle);
                fallbackTv.SetTextColor(DialogHelper.OnPrimaryColor(this));
                fallbackTv.LayoutParameters = new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent);

                var iconView = new ImageView(this) { Visibility = ViewStates.Gone };
                iconView.SetScaleType(ImageView.ScaleType.CenterCrop);
                iconView.LayoutParameters = new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent);

                iconFrame.AddView(fallbackTv);
                iconFrame.AddView(iconView);
                headerLayout.AddView(iconFrame);
                ClientIconLoader.LoadIcon(this, iconView, fallbackTv, null, host, null, origin);

                var titleLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
                titleLayout.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);

                var nameTv = new TextView(this)
                {
                    Text = host,
                    TextSize = 14f,
                    Ellipsize = Android.Text.TextUtils.TruncateAt.End
                };
                nameTv.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
                try { nameTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                titleLayout.AddView(nameTv);

                var count = group.Permissions.Count;
                var subTv = new TextView(this)
                {
                    Text = $"{origin} • {count} permission{(count > 1 ? "s" : "")}",
                    TextSize = 11f,
                    Ellipsize = Android.Text.TextUtils.TruncateAt.End
                };
                try { subTv.SetTextColor(Android.Graphics.Color.ParseColor("#888888")); } catch { }
                titleLayout.AddView(subTv);

                headerLayout.AddView(titleLayout);

                var clearBtn = new Button(this, null, Android.Resource.Attribute.BorderlessButtonStyle)
                {
                    Text = "Revoke all",
                    TextSize = 11f
                };
                clearBtn.SetTextColor(Android.Graphics.Color.ParseColor("#FF5252"));
                clearBtn.SetPadding((int)(6 * density), 0, (int)(6 * density), 0);
                clearBtn.Click += (s, e) =>
                {
                    var confirmDialog = DialogHelper.CreateBuilder(this)
                        .SetTitle("Revoke permissions")
                        .SetMessage($"Remove all saved NIP-07 permissions for\n{host}?")
                        .SetPositiveButton("Revoke", (sender, args) =>
                        {
                            try
                            {
                                Nip07PermissionStore.DeleteAllPermissionsForOrigin(this, origin);
                                _expandedNip07Origins.Remove(origin);
                                RefreshNip07PermissionList();
                            }
                            catch { }
                        })
                        .SetNegativeButton("Cancel", (sender, args) => { })
                        .Create();
                    confirmDialog.Show();
                    DialogHelper.ApplyThemeColors(confirmDialog, this);
                };
                headerLayout.AddView(clearBtn);

                var arrowTv = new TextView(this) { TextSize = 12f };
                arrowTv.SetPadding((int)(4 * density), 0, (int)(2 * density), 0);
                try { arrowTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                headerLayout.AddView(arrowTv);

                var childrenLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
                childrenLayout.SetPadding((int)(38 * density), 0, padH, (int)(8 * density));

                var isExpanded = _expandedNip07Origins.Contains(origin);
                childrenLayout.Visibility = isExpanded ? ViewStates.Visible : ViewStates.Gone;
                arrowTv.Text = isExpanded ? "▲" : "▼";

                headerLayout.Click += (s, e) =>
                {
                    if (_expandedNip07Origins.Contains(origin))
                    {
                        _expandedNip07Origins.Remove(origin);
                        childrenLayout.Visibility = ViewStates.Gone;
                        arrowTv.Text = "▼";
                    }
                    else
                    {
                        _expandedNip07Origins.Add(origin);
                        childrenLayout.Visibility = ViewStates.Visible;
                        arrowTv.Text = "▲";
                    }
                };

                for (int permIdx = 0; permIdx < group.Permissions.Count; permIdx++)
                {
                    var perm = group.Permissions[permIdx];
                    if (permIdx > 0)
                    {
                        var divider = new View(this);
                        divider.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(1 * density))
                        {
                            TopMargin = (int)(2 * density),
                            BottomMargin = (int)(2 * density)
                        };
                        divider.SetBackgroundColor(Android.Graphics.Color.Argb(20, 128, 128, 128));
                        childrenLayout.AddView(divider);
                    }

                    var itemRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                    itemRow.SetGravity(GravityFlags.CenterVertical);
                    itemRow.SetPadding(0, (int)(4 * density), 0, (int)(4 * density));

                    var typeText = Nip07PermissionStore.FormatMethodLabel(perm.Method, perm.EventKind);
                    var permTv = new TextView(this)
                    {
                        Text = typeText,
                        TextSize = 12.5f
                    };
                    permTv.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);
                    try { permTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                    itemRow.AddView(permTv);

                    var statusBadge = CreateStatusBadge(this, perm.IsGranted, density);
                    statusBadge.LayoutParameters = new LinearLayout.LayoutParams(
                        ViewGroup.LayoutParams.WrapContent,
                        ViewGroup.LayoutParams.WrapContent)
                    {
                        RightMargin = (int)(6 * density)
                    };
                    itemRow.AddView(statusBadge);

                    var itemRemoveBtn = new ImageButton(this)
                    {
                        ContentDescription = "Remove permission"
                    };
                    var btnSize = (int)(32 * density);
                    itemRemoveBtn.LayoutParameters = new LinearLayout.LayoutParams(btnSize, btnSize);
                    itemRemoveBtn.SetPadding((int)(5 * density), (int)(5 * density), (int)(5 * density), (int)(5 * density));
                    itemRemoveBtn.SetImageResource(Resource.Drawable.ic_delete);
                    try
                    {
                        var grayColor = new Android.Graphics.Color(AndroidX.Core.Content.ContextCompat.GetColor(this, Resource.Color.on_surface_variant));
                        itemRemoveBtn.SetColorFilter(grayColor);
                    }
                    catch { }

                    var typedVal = new Android.Util.TypedValue();
                    if (Theme?.ResolveAttribute(Android.Resource.Attribute.SelectableItemBackgroundBorderless, typedVal, true) ?? false)
                        itemRemoveBtn.SetBackgroundResource(typedVal.ResourceId);
                    else
                        itemRemoveBtn.SetBackgroundColor(Android.Graphics.Color.Transparent);

                    itemRemoveBtn.Click += (s, e) =>
                    {
                        var confirmDialog = DialogHelper.CreateBuilder(this)
                            .SetTitle("Remove permission")
                            .SetMessage($"Remove permission:\n{typeText}\nfor {host}?")
                            .SetPositiveButton("Remove", (sender, args) =>
                            {
                                try
                                {
                                    Nip07PermissionStore.DeletePermission(this, perm.RawKey);
                                    RefreshNip07PermissionList();
                                }
                                catch { }
                            })
                            .SetNegativeButton("Cancel", (sender, args) => { })
                            .Create();
                        confirmDialog.Show();
                        DialogHelper.ApplyThemeColors(confirmDialog, this);
                    };
                    itemRow.AddView(itemRemoveBtn);

                    childrenLayout.AddView(itemRow);
                }

                cardLayout.AddView(headerLayout);
                cardLayout.AddView(childrenLayout);
                _nip07ClientList.AddView(cardLayout);
            }
        }

        private static string FormatClientRowPermissionsSummary(BunkerClientStore store, string clientPubkey)
        {
            var summary = Nip46Permissions.FormatCompactSummary(store.GetPermsString(clientPubkey));
            var alwaysAllowed = store.GetAlwaysAllowedSensitiveKinds(clientPubkey);
            if (alwaysAllowed.Count > 0)
            {
                var kindsText = string.Join(",", alwaysAllowed.OrderBy(k => k).Select(k => $"k{k}"));
                summary += $" • Auto: {kindsText}";
            }
            return summary;
        }

        private void ShowNip46ClientDetailsDialog(string clientPubkey, string currentName, bool isNostrConnect)
        {
            var store = new BunkerClientStore(this);
            var density = Resources?.DisplayMetrics?.Density ?? 2.0f;
            var padH = (int)(18 * density);
            var padV = (int)(10 * density);

            var scroll = new ScrollView(this)
            {
                LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            };

            var root = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            };
            root.SetPadding(padH, padV, padH, (int)(4 * density));
            scroll.AddView(root);

            // Client name section
            var nameLabel = new TextView(this) { Text = "Client name", TextSize = 12f };
            nameLabel.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            try { nameLabel.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(nameLabel);

            var input = new EditText(this)
            {
                Text = currentName,
                Hint = "Client name"
            };
            input.SetSingleLine(true);
            try { input.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
            root.AddView(input);

            // Connection metadata
            var shortPk = clientPubkey.Length >= 20
                ? clientPubkey[..10] + "..." + clientPubkey[^8..]
                : clientPubkey;
            var infoSb = new StringBuilder();
            infoSb.AppendLine($"Type: {(isNostrConnect ? "nostrconnect://" : "bunker://")}");
            infoSb.Append($"Pubkey: {shortPk}");
            if (isNostrConnect)
            {
                var switchedRelays = store.GetSwitchedRelays(clientPubkey);
                if (switchedRelays != null && switchedRelays.Length > 0)
                {
                    infoSb.AppendLine();
                    infoSb.Append($"Switched relays: {string.Join(", ", switchedRelays)}");
                }
            }
            var infoTv = new TextView(this)
            {
                Text = infoSb.ToString(),
                TextSize = 11.5f
            };
            var infoLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(6 * density)
            };
            infoTv.LayoutParameters = infoLp;
            try { infoTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(infoTv);

            // NIP-46 granted permissions section
            var permsHeader = new TextView(this) { Text = "Granted NIP-46 permissions", TextSize = 12f };
            permsHeader.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            var permsHeaderLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(14 * density),
                BottomMargin = (int)(4 * density)
            };
            permsHeader.LayoutParameters = permsHeaderLp;
            try { permsHeader.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(permsHeader);

            var permsLines = Nip46Permissions.FormatDetailedLines(store.GetPermsString(clientPubkey));
            var permsBox = new TextView(this)
            {
                Text = string.Join("\n", permsLines.Select(l => $"• {l}")),
                TextSize = 12.5f
            };
            permsBox.SetBackgroundResource(Resource.Drawable.bg_code_box);
            var boxPad = (int)(10 * density);
            permsBox.SetPadding(boxPad, boxPad, boxPad, boxPad);
            try { permsBox.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
            root.AddView(permsBox);

            // Sensitive kinds always-allow toggles
            var sensitiveHeader = new TextView(this) { Text = "Sensitive kinds auto-approve", TextSize = 12f };
            sensitiveHeader.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            var sensitiveHeaderLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(14 * density),
                BottomMargin = (int)(2 * density)
            };
            sensitiveHeader.LayoutParameters = sensitiveHeaderLp;
            try { sensitiveHeader.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(sensitiveHeader);

            var guardEnabled = _settingsRepo.Nip46ConfirmSensitiveKinds;
            var sensitiveHint = new TextView(this)
            {
                Text = guardEnabled
                    ? "Checked kinds are signed automatically for this client. Unchecked kinds ask for confirmation."
                    : "Global sensitive kind confirmation is currently OFF (all kinds are signed automatically).",
                TextSize = 11f
            };
            var hintLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = (int)(4 * density)
            };
            sensitiveHint.LayoutParameters = hintLp;
            try { sensitiveHint.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(sensitiveHint);

            var alwaysAllowed = store.GetAlwaysAllowedSensitiveKinds(clientPubkey);
            var kindCheckBoxes = new Dictionary<int, CheckBox>();
            foreach (var kind in Nip46SensitiveKindGuard.SensitiveKinds)
            {
                var cb = new CheckBox(this)
                {
                    Text = $"Always allow {Nip46SensitiveKindGuard.FormatKindTitle(kind)}",
                    Checked = alwaysAllowed.Contains(kind)
                };
                try { cb.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
                kindCheckBoxes[kind] = cb;
                root.AddView(cb);
            }

            var detailsDialog = DialogHelper.CreateBuilder(this)
                .SetTitle("Client details")
                .SetView(scroll)
                .SetPositiveButton("Save", (sender, args) =>
                {
                    var name = input.Text?.Trim() ?? "";
                    SaveNcClientName(clientPubkey, name);
                    try { store.SetName(clientPubkey, string.IsNullOrEmpty(name) ? null : name); } catch { }

                    var selectedKinds = kindCheckBoxes
                        .Where(kv => kv.Value.Checked)
                        .Select(kv => kv.Key)
                        .ToList();
                    try { store.SetAlwaysAllowedSensitiveKinds(clientPubkey, selectedKinds); } catch { }

                    RefreshNostrConnectClientList(_lastNcPubkeys ?? [], _lastNcUris ?? []);
                    RefreshBunkerAuthorizedList();
                })
                .SetNegativeButton("Cancel", (sender, args) => { })
                .Create();

            detailsDialog.Show();
            DialogHelper.ApplyThemeColors(detailsDialog, this);
        }

        private string GetNcClientDisplayName(string clientPubkey)
        {
            var names = LoadNcClientNames();
            if (names.TryGetValue(clientPubkey, out var custom) && !string.IsNullOrEmpty(custom))
                return $"{custom} ({clientPubkey[..Math.Min(12, clientPubkey.Length)]}...)";
            return $"{clientPubkey[..Math.Min(12, clientPubkey.Length)]}...";
        }

        private Dictionary<string, string> LoadNcMetadataNamesByPubkey()
        {
            var result = new Dictionary<string, string>();
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var existing = prefs?.GetString(PREF_NC_CLIENTS, "") ?? "";
                if (string.IsNullOrEmpty(existing)) return result;

                foreach (var uri in existing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (NostrConnectUri.TryParse(uri, out var parsed) && parsed != null)
                    {
                        var name = parsed.GetClientName();
                        if (!string.IsNullOrEmpty(name))
                            result[parsed.ClientPubkey] = name;
                    }
                }
            }
            catch { }
            return result;
        }

        private Dictionary<string, string> LoadNcClientNames()
        {
            var result = new Dictionary<string, string>();
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var raw = prefs?.GetString(PREF_NC_NAMES, "") ?? "";
                if (string.IsNullOrEmpty(raw)) return result;
                // Simple format: pubkey=name lines
                foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eqIdx = line.IndexOf('=');
                    if (eqIdx > 0)
                        result[line[..eqIdx]] = line[(eqIdx + 1)..];
                }
            }
            catch { }
            return result;
        }

        private void SaveNcClientName(string clientPubkey, string name)
        {
            try
            {
                var names = LoadNcClientNames();
                if (string.IsNullOrEmpty(name))
                    names.Remove(clientPubkey);
                else
                    names[clientPubkey] = name;
                PersistNcClientNames(names);
            }
            catch { }
        }

        private void RemoveNcClientName(string clientPubkey)
        {
            try
            {
                var names = LoadNcClientNames();
                if (names.Remove(clientPubkey))
                    PersistNcClientNames(names);
            }
            catch { }
        }

        private void PersistNcClientNames(Dictionary<string, string> names)
        {
            var sb = new StringBuilder();
            foreach (var kvp in names)
            {
                if (!string.IsNullOrEmpty(kvp.Value))
                    sb.Append(kvp.Key).Append('=').Append(kvp.Value).Append('\n');
            }
            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
            var edit = prefs?.Edit();
            if (edit != null) { edit.PutString(PREF_NC_NAMES, sb.ToString()); edit.Apply(); }
        }



        private string ShortenUrls(string input, int kind = 1)
        {
            int len = CONTENT_TRUNCATE_LENGTH;
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                len = prefs?.GetInt(PREF_TRUNCATE_LEN, CONTENT_TRUNCATE_LENGTH) ?? len;
            }
            catch { }

            string ellipsis = " ...";
            try
            {
                var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                ellipsis = prefs?.GetString(PREF_TRUNCATE_ELLIPSIS, ellipsis) ?? ellipsis;
            }
            catch { }

            return NostrContentFormatter.FormatForAppDisplay(
                input,
                kind,
                pub => PetnameStore.TryGet(this, pub),
                len,
                ellipsis);
        }

        private async Task PopulateVoicesAsync(Spinner langSpinner, Spinner followedSpinner, Spinner otherSpinner, bool refreshLanguages = true)
        {
            _langPopulating = true;
            // Debug: show entering populate
            try
            {
                var prefsDbg = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var saved = prefsDbg?.GetString(PREF_VOICE_LANG, null) ?? "(none)";
                Android.Util.Log.Info("nokandro", $"PopulateVoicesAsync start: refreshLanguages={refreshLanguages} savedPref={saved} lastSelected={_lastSelectedLangCode}");
            }
            catch { }
            List<string> voices = ["default"];
            // parallel lists: codes (e.g., "ja-JP","ja") and labels (e.g., "Japanese (Japan)")
            var languageCodes = new List<string>() { "Any" };
            var languageLabels = new List<string>() { "Any" };
            TextToSpeech? tts = null;
            List<Android.Speech.Tts.Voice>? initialVoiceObjs = null;

            try
            {
                tts = new TextToSpeech(this, null);

                // Wait until voices are available (polling), timeout after 8 seconds
                var timeout = 8000;
                var waited = 0;
                while ((tts == null || tts.Voices == null || tts.Voices.Count == 0) && waited < timeout)
                {
                    await Task.Delay(200);
                    waited += 200;
                }

                // Build a non-nullable list of voice names and languages
                initialVoiceObjs = tts?.Voices?.Where(v => v != null).ToList();
                if ((initialVoiceObjs == null || initialVoiceObjs.Count == 0))
                {
                    try
                    {
                        // Fallback: try a fresh TextToSpeech instance in case the first wasn't ready
                        var ttsFallback = new TextToSpeech(this, null);
                        try { initialVoiceObjs = ttsFallback?.Voices?.Where(v => v != null).ToList(); } catch { }
                        try { ttsFallback?.Shutdown(); } catch { }
                    }
                    catch { }
                }
                if (initialVoiceObjs == null || initialVoiceObjs.Count == 0)
                {
                    try { Android.Util.Log.Info("nokandro", "No TTS voices available after polling."); } catch { }
                }
                if (initialVoiceObjs != null && initialVoiceObjs.Count > 0)
                {
                    var nameList = new List<string>();
                    // Collect primary language codes (e.g., "ja", "en") to collapse regional variants
                    var primarySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var v in initialVoiceObjs)
                    {
                        try
                        {
                            var name = v?.Name ?? string.Empty;
                            if (!string.IsNullOrEmpty(name) && !nameList.Contains(name)) nameList.Add(name);

                            try
                            {
                                var loc = v.Locale?.ToString() ?? string.Empty; // may be like "ja_JP" or "ja"
                                if (!string.IsNullOrEmpty(loc))
                                {
                                    var fmt = loc.Replace('_', '-');
                                    var primary = fmt.Split('-')[0];
                                    if (!string.IsNullOrEmpty(primary)) primarySet.Add(primary);
                                }
                            }
                            catch { }
                        }
                        catch { }
                    }

                    if (nameList.Count > 0) voices = nameList;
                    if (primarySet.Count > 0)
                    {
                        // build languageCodes/labels from primary language codes (sorted)
                        var sortedPrimary = primarySet.OrderBy(s => s).ToList();
                        foreach (var code in sortedPrimary)
                        {
                            languageCodes.Add(code);
                            var label = code;
                            try
                            {
                                try { var culture = new System.Globalization.CultureInfo(code); label = culture.EnglishName; }
                                catch { label = code; }
                            }
                            catch { label = code; }
                            languageLabels.Add(label);
                        }
                        try { Android.Util.Log.Info("nokandro", $"Found languages: codes={string.Join(',', languageCodes)} labels={string.Join(',', languageLabels)}"); } catch { }
                    }
                }

                if (voices.Count == 0) voices = ["default"];
            }
            catch
            {
                voices = ["default"];
                languageCodes = ["Any"];
                languageLabels = ["Any"];
            }
            finally
            {
                try { tts?.Shutdown(); } catch { }
            }

            // If requested, update language spinner adapter and available codes
            if (refreshLanguages)
            {
                // remember available codes for selection handler
                _availableLangCodes = languageCodes;

                // capture previous requested code (prefer last saved preference)
                string? prevCode = _lastSelectedLangCode;
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    if (string.IsNullOrEmpty(prevCode)) prevCode = prefs?.GetString(PREF_VOICE_LANG, null);
                }
                catch { }

                // set language spinner adapter using labels and restore selection on UI thread
                var langAdapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, languageLabels);
                langAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
                // restore previous selection by matching code; on first launch default to device language (or "Any")
                static string NormalizeIsoLangCode(string? raw)
                {
                    var code = (raw ?? string.Empty).Replace('_', '-').Split('-')[0].ToLowerInvariant();
                    return code switch
                    {
                        "iw" => "he",
                        "in" => "id",
                        "ji" => "yi",
                        _ => code
                    };
                }

                int sel = 0;
                try
                {
                    if (!string.IsNullOrEmpty(prevCode))
                    {
                        var idx = languageCodes.FindIndex(c => string.Equals(c, prevCode, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0) sel = idx;
                        else
                        {
                            var normalizedPrev = NormalizeIsoLangCode(prevCode);
                            var normIdx = !string.IsNullOrEmpty(normalizedPrev)
                                ? languageCodes.FindIndex(c => string.Equals(NormalizeIsoLangCode(c), normalizedPrev, StringComparison.OrdinalIgnoreCase))
                                : -1;
                            if (normIdx >= 0) sel = normIdx;
                            else
                            {
                                var lblIdx = languageLabels.FindIndex(l => string.Equals(l, prevCode, StringComparison.OrdinalIgnoreCase));
                                if (lblIdx >= 0) sel = lblIdx;
                            }
                        }
                    }
                    else
                    {
                        var rawLang = Java.Util.Locale.Default?.Language;
                        if (string.IsNullOrWhiteSpace(rawLang))
                            rawLang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                        var normalizedLang = NormalizeIsoLangCode(rawLang);
                        if (!string.IsNullOrEmpty(normalizedLang))
                        {
                            var devIdx = languageCodes.FindIndex(c => string.Equals(NormalizeIsoLangCode(c), normalizedLang, StringComparison.OrdinalIgnoreCase));
                            if (devIdx >= 0) sel = devIdx;
                        }
                    }
                }
                catch { sel = 0; }

                var resolvedLang = (sel >= 0 && sel < languageCodes.Count) ? languageCodes[sel] : "Any";
                _lastSelectedLangCode = resolvedLang;

                RunOnUiThread(() =>
                {
                    try { langSpinner.Adapter = langAdapter; } catch { }
                    try { if (sel >= 0 && sel < languageLabels.Count) langSpinner.SetSelection(sel); } catch { }
                    try { _lastSelectedLangCode = _availableLangCodes.ElementAtOrDefault(langSpinner.SelectedItemPosition) ?? resolvedLang; } catch { _lastSelectedLangCode = resolvedLang; }
                    try { langSpinner.Tag = string.Join("\u001F", _availableLangCodes); } catch { }
                });
            }
            else
            {
                // Keep existing _availableLangCodes and _lastSelectedLangCode; ensure selectedLang reflects current selection
                try { if (_availableLangCodes == null || _availableLangCodes.Count == 0) _availableLangCodes = ["Any"]; } catch { }
            }

            // Now filter voices by selected language code
            var selectedLang = _lastSelectedLangCode ?? "Any";
            try { Android.Util.Log.Info("nokandro", $"Filtering using selectedLang={selectedLang}"); } catch { }
            List<string> finalVoices = [];
            if (selectedLang == "Any") finalVoices.AddRange(voices);
            else
            {
                // Normalize selected primary language (e.g., "ja-JP" -> "ja")
                var selectedPrimary = selectedLang.Split('-')[0].ToLowerInvariant();
                // prepare culture names for matching (English and native)
                string selectedEnglishName = string.Empty;
                string selectedNativeName = string.Empty;
                try
                {
                    var ci = new System.Globalization.CultureInfo(selectedPrimary);
                    selectedEnglishName = (ci.EnglishName ?? string.Empty).ToLowerInvariant();
                    selectedNativeName = (ci.NativeName ?? string.Empty).ToLowerInvariant();
                }
                catch { }

                // Re-query voices to get Locale info for filtering
                var set = new HashSet<string>();
                // Prefer the initial voice list we collected earlier (it succeeded to build language list)
                var voiceListToInspect = initialVoiceObjs;
                // If not available, try to use the original tts instance if still present
                if ((voiceListToInspect == null || voiceListToInspect.Count == 0) && tts != null)
                {
                    try { voiceListToInspect = tts.Voices?.Where(v => v != null).ToList(); } catch { }
                }
                // Final fallback: try creating a fresh TTS and polling briefly
                if (voiceListToInspect == null || voiceListToInspect.Count == 0)
                {
                    try
                    {
                        var ttsFb = new TextToSpeech(this, null);
                        var waitedFb = 0;
                        var timeoutFb = 4000;
                        while ((ttsFb == null || ttsFb.Voices == null || ttsFb.Voices.Count == 0) && waitedFb < timeoutFb)
                        {
                            await Task.Delay(200);
                            waitedFb += 200;
                        }
                        try { voiceListToInspect = ttsFb?.Voices?.Where(v => v != null).ToList(); } catch { }
                        try { ttsFb?.Shutdown(); } catch { }
                    }
                    catch { }
                }

                if (voiceListToInspect == null || voiceListToInspect.Count == 0)
                {
                    try { Android.Util.Log.Info("nokandro", "No voice list available for inspection"); } catch { }
                }
                else
                {
                    foreach (var v in voiceListToInspect)
                    {
                        try
                        {
                            var name = v?.Name ?? string.Empty;
                            var nameLower = (name ?? string.Empty).ToLowerInvariant();
                            var loc = v.Locale?.ToString() ?? string.Empty;
                            var fmt = loc.Replace('_', '-');
                            var voicePrimary = (fmt.Split('-')[0] ?? string.Empty).ToLowerInvariant();
                            if (!string.IsNullOrEmpty(name))
                            {
                                try
                                {
                                    if (!string.IsNullOrEmpty(voicePrimary) && string.Equals(voicePrimary, selectedPrimary, StringComparison.OrdinalIgnoreCase))
                                    {
                                        set.Add(name);
                                    }
                                    else if (!string.IsNullOrEmpty(fmt) && fmt.StartsWith(selectedPrimary, StringComparison.OrdinalIgnoreCase))
                                    {
                                        set.Add(name);
                                    }
                                }
                                catch { }
                            }
                        }
                        catch { }
                    }

                    if (set.Count > 0)
                    {
                        finalVoices.AddRange(set);
                        try { Android.Util.Log.Info("nokandro", $"Matching voice names: {string.Join(',', set)}"); } catch { }
                    }
                }

                try { Android.Util.Log.Info("nokandro", $"Filtered voices count={finalVoices.Count}"); } catch { }
            }
            // Sort voice names for predictable UI order
            try
            {
                finalVoices = [.. finalVoices.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)];
            }
            catch
            {
                try { finalVoices.Sort(StringComparer.OrdinalIgnoreCase); } catch { }
            }

            var adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, finalVoices);
            adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            // Set adapters and selections on UI thread
            RunOnUiThread(() =>
            {
                try { followedSpinner.Adapter = adapter; } catch { }
                try { otherSpinner.Adapter = adapter; } catch { }
                // restore saved selections if present
                try
                {
                    var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                    var savedFollowed = prefs?.GetString(PREF_VOICE_FOLLOWED, null);
                    var savedOther = prefs?.GetString(PREF_VOICE_OTHER, null);
                    if (!string.IsNullOrEmpty(savedFollowed))
                    {
                        var idx = finalVoices.IndexOf(savedFollowed);
                        if (idx >= 0) followedSpinner.SetSelection(idx);
                    }
                    if (!string.IsNullOrEmpty(savedOther))
                    {
                        var idx = finalVoices.IndexOf(savedOther);
                        if (idx >= 0) otherSpinner.SetSelection(idx);
                    }
                }
                catch { }
            });
            // Debug: if no voices and not Any, show toast
            try
            {
                if (selectedLang != "Any" && finalVoices.Count == 0)
                {
                    RunOnUiThread(() => { try { Toast.MakeText(this, "No voices for selected language", ToastLength.Short).Show(); } catch { } });
                    try { Android.Util.Log.Info("nokandro", "No voices for selected language"); } catch { }
                }
            }
            catch { }
            _langPopulating = false;
        }

        private async Task FetchRelayListAsync(EditText relayEdit, EditText npubEdit)
        {
            var npub = npubEdit.Text?.Trim();
            if (string.IsNullOrEmpty(npub))
            {
                Toast.MakeText(this, "Enter npub first", ToastLength.Short).Show();
                return;
            }
            
            string? pubkeyHex = null;
            if (CreateHex64Regex().IsMatch(npub)) pubkeyHex = npub.ToLowerInvariant();
            else 
            {
                try
                {
                   var (hrp, data) = NostrKeyDecoder.Bech32Decode(npub);
                   if (hrp == "npub" && data != null)
                   {
                       var bytes = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                       if (bytes != null && bytes.Length == 32)
                       {
                           pubkeyHex = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                       }
                   }
                }
                catch {}
            }
            
            if (string.IsNullOrEmpty(pubkeyHex))
            {
                Toast.MakeText(this, "Invalid npub", ToastLength.Short).Show();
                return;
            }

            var dialog = new Android.App.ProgressDialog(this);
            dialog.SetMessage("Fetching relay list...");
            dialog.SetCancelable(false);
            dialog.Show();

            var currentRelay = relayEdit.Text?.Trim();
            var relaysToTry = new List<string>();
            if (!string.IsNullOrEmpty(currentRelay)) relaysToTry.Add(currentRelay);
            relaysToTry.Add("wss://directory.yabu.me");
            relaysToTry.Add("wss://purplepag.es");
            relaysToTry.Add("wss://nos.lol");
            relaysToTry.Add("wss://relay-jp.nostr.wirednet.jp/");
            relaysToTry.Add("wss://relay.damus.io");
            var uniqueRelays = relaysToTry.Distinct().ToList();

            HashSet<string> foundRelays = new HashSet<string>();

            await Task.Run(async () =>
            {
                foreach (var relayUrl in uniqueRelays)
                {
                    if (string.IsNullOrEmpty(relayUrl) || (!relayUrl.StartsWith("wss://") && !relayUrl.StartsWith("ws://"))) continue;

                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        using var ws = new ClientWebSocket();
                        await ws.ConnectAsync(new Uri(relayUrl), cts.Token);
                        
                        var subId = "relaylist" + new Random().Next(1000);
                        var req = $"[\"REQ\",\"{subId}\",{{\"kinds\":[10002],\"authors\":[\"{pubkeyHex}\"],\"limit\":1}}]";
                        var bytes = Encoding.UTF8.GetBytes(req);
                        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);

                        var buffer = new byte[8192];
                        using var ms = new MemoryStream();
                        while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (result.Count > 0) ms.Write(buffer, 0, result.Count);
                            if (!result.EndOfMessage) continue;

                            var msg = ms.Length > 0 ? Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length) : string.Empty;
                            ms.SetLength(0);

                            if (msg.Contains("EOSE")) break;
                            if (msg.Contains("EVENT"))
                            {
                                try
                                {
                                    using var doc = JsonDocument.Parse(msg);
                                    var root = doc.RootElement;
                                    if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() >= 3 && root[0].GetString() == "EVENT")
                                    {
                                        var ev = root[2];
                                        if (ev.TryGetProperty("kind", out var k) && k.GetInt32() == 10002)
                                        {
                                            if (ev.TryGetProperty("tags", out var tags))
                                            {
                                                foreach (var tag in tags.EnumerateArray())
                                                {
                                                    if (tag.GetArrayLength() >= 2 && tag[0].GetString() == "r")
                                                    {
                                                        var r = tag[1].GetString();
                                                        if (!string.IsNullOrEmpty(r)) foundRelays.Add(r);
                                                    }
                                                }
                                            }
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                        if (foundRelays.Count > 0) break;
                    }
                    catch (Exception ex) 
                    { 
                         Android.Util.Log.Warn("nokandro", $"Fetch relay list failed on {relayUrl}: {ex.Message}");
                    }
                }
            });
            
            
            try { RunOnUiThread(() => dialog.Dismiss()); } catch {}

            if (foundRelays.Count == 0)
            {
                RunOnUiThread(() => Toast.MakeText(this, "No relay list found (kind 10002)", ToastLength.Short).Show());
                return;
            }

            var list = foundRelays.OrderBy(x => x).ToArray();
            RunOnUiThread(() =>
            {
                var relayDialog = DialogHelper.CreateBuilder(this)
                    .SetTitle("Select Relay")
                    .SetItems(list, (s, e) =>
                    {
                        var selected = list[e.Which];
                        relayEdit.Text = selected;
                        try
                        {
                            var prefs = GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                            prefs?.Edit()?.PutString(PREF_RELAY, selected)?.Apply();
                        } catch {}
                    })
                    .Show();
                DialogHelper.ApplyThemeColors(relayDialog, this);
            });
        }

        private async Task CheckForUpdateAsync(TextView? verTv, string currentVer, bool showDialogIfAvailable = false)
        {
            try
            {
                var info = await AppUpdater.CheckForUpdateAsync(currentVer).ConfigureAwait(false);
                if (info != null && info.HasUpdate)
                {
                    RunOnUiThread(() =>
                    {
                        try
                        {
                            if (verTv != null)
                            {
                                verTv.Text = $"{currentVer} -> {info.LatestVersion}";
                                verTv.SetTextColor(new Android.Graphics.Color(GetColor(Resource.Color.update_available)));
                                verTv.SetTypeface(verTv.Typeface, Android.Graphics.TypefaceStyle.Bold);
                            }
                            if (showDialogIfAvailable)
                            {
                                AppUpdater.ShowUpdateDialog(this, info);
                            }
                        }
                        catch { }
                    });
                }
                else if (info != null)
                {
                    AppUpdateNotifier.CancelNotification(this);
                }
            }
            catch { }
        }

        private static bool IsNewer(string current, string latest)
        {
             var v1 = ParseVersion(current);
             var v2 = ParseVersion(latest);
             return v2 > v1;
        }

        private static Version ParseVersion(string v)
        {
            var s = v.TrimStart('v', 'V');
            if (Version.TryParse(s, out var ver)) return ver;
            return new Version(0,0,0);
        }

        // TabLayout listener helper
        sealed class SimpleTabSelectedListener : Java.Lang.Object, TabLayout.IOnTabSelectedListener
        {
            private readonly Action<TabLayout.Tab?> _onSelected;
            public SimpleTabSelectedListener(Action<TabLayout.Tab?> onSelected) => _onSelected = onSelected;
            public void OnTabSelected(TabLayout.Tab? tab) => _onSelected(tab);
            public void OnTabUnselected(TabLayout.Tab? tab) { }
            public void OnTabReselected(TabLayout.Tab? tab) { }
        }

        // SimpleGestureListener for swipe gestures
        sealed class SimpleGestureListener : GestureDetector.SimpleOnGestureListener
        {
            private readonly Action _onSwipeLeft;
            private readonly Action _onSwipeRight;
            private readonly int _swipeThreshold;
            private readonly int _swipeVelocityThreshold;

            public SimpleGestureListener(Action onSwipeLeft, Action onSwipeRight, int swipeThreshold, int swipeVelocityThreshold)
            {
                _onSwipeLeft = onSwipeLeft;
                _onSwipeRight = onSwipeRight;
                _swipeThreshold = swipeThreshold;
                _swipeVelocityThreshold = swipeVelocityThreshold;
            }

            public override bool OnFling(MotionEvent? e1, MotionEvent? e2, float velocityX, float velocityY)
            {
                if (e1 == null || e2 == null) return false;

                float diffY = e2.RawY - e1.RawY;
                float diffX = e2.RawX - e1.RawX;

                // Horizontal movement must be larger than vertical movement, and meet thresholds
                if (Math.Abs(diffX) > Math.Abs(diffY) * 1.5)
                {
                    if (Math.Abs(diffX) > _swipeThreshold && Math.Abs(velocityX) > _swipeVelocityThreshold)
                    {
                        if (diffX > 0)
                        {
                            _onSwipeRight(); // Swipe right -> Go to left tab (Main)
                        }
                        else
                        {
                            _onSwipeLeft(); // Swipe left -> Go to right tab (Bunker)
                        }
                        return true;
                    }
                }
                return false;
            }
        }

        public override bool DispatchTouchEvent(MotionEvent? ev)
        {
            if (ev != null)
            {
                if (ev.Action == MotionEventActions.Down)
                {
                    _isSwipeIgnored = CheckIfSwipeShouldBeIgnored(ev);
                }

                if (!_isSwipeIgnored && _gestureDetector != null && _gestureDetector.OnTouchEvent(ev))
                {
                    // Swiped successfully, consume touch event
                    return true;
                }
            }
            return base.DispatchTouchEvent(ev);
        }

        private bool CheckIfSwipeShouldBeIgnored(MotionEvent ev)
        {
            int[] ignoreViewIds =
            [
                Resource.Id.relayEdit,
                Resource.Id.nsecEdit,
                Resource.Id.npubEdit,
                Resource.Id.truncateEdit,
                Resource.Id.truncateEllipsisEdit,
                Resource.Id.offTimerMinutesEdit,
                Resource.Id.bunkerRelayEdit,
                Resource.Id.ncSwitchRelaysEdit,
                Resource.Id.ncUriEdit,
                Resource.Id.speechRateSeekBar,
                Resource.Id.voiceLangSpinner,
                Resource.Id.voiceFollowedSpinner,
                Resource.Id.voiceOtherSpinner
            ];

            foreach (int id in ignoreViewIds)
            {
                var view = FindViewById<View>(id);
                if (view != null && view.Visibility == ViewStates.Visible)
                {
                    int[] location = new int[2];
                    view.GetLocationOnScreen(location);
                    int x = (int)ev.RawX;
                    int y = (int)ev.RawY;
                    if (x >= location[0] && x <= location[0] + view.Width &&
                        y >= location[1] && y <= location[1] + view.Height)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // local broadcast receiver wrapper
        class BroadcastReceiver : Android.Content.BroadcastReceiver
        {
            public event Action<Context, Intent> Receive = delegate { };
            public override void OnReceive(Context? context, Intent? intent)
            {
                if (context == null || intent == null) return;
                Receive(context, intent);
            }
        }

        // Google Code Scanner listener helpers
        class QrScanSuccessListener : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener
        {
            private readonly Action<Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode> _action;
            public QrScanSuccessListener(Action<Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode> action) => _action = action;
            public void OnSuccess(Java.Lang.Object? result)
            {
                if (result is Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode barcode) _action(barcode);
            }
        }

        class QrScanFailureListener : Java.Lang.Object, Android.Gms.Tasks.IOnFailureListener
        {
            private readonly Action<Java.Lang.Exception> _action;
            public QrScanFailureListener(Action<Java.Lang.Exception> action) => _action = action;
            public void OnFailure(Java.Lang.Exception e) => _action(e);
        }

        [GeneratedRegex("npub1[0-9a-zA-Z]+", RegexOptions.IgnoreCase, "ja-JP")]
        private static partial Regex CreateNpubPlainRegex();
        [GeneratedRegex("^[0-9a-fA-F]{64}$")]
        private static partial Regex CreateHex64Regex();
    }
}
