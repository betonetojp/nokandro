using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Webkit;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using AndroidX.Core.Content.PM;
using AndroidX.Core.Graphics.Drawable;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Java.Interop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace nokandro
{
    [Activity(
        Label = "Browser",
        Exported = true,
        Theme = "@style/AppTheme",
        LaunchMode = LaunchMode.SingleTask,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode,
        WindowSoftInputMode = SoftInput.AdjustResize)]
    [IntentFilter(new[] { ActionOpenBrowser }, Categories = new[] { Intent.CategoryDefault })]
    public sealed class BrowserActivity : AppCompatActivity
    {
        public const string ActionOpenBrowser = "com.nokakoi.nokandro.ACTION_OPEN_BROWSER";
        public const string ExtraUrl = "extra_url";
        public const string ExtraStandalone = "extra_standalone";
        private const int FileChooserRequestCode = 4071;
        private const int MaxTabs = 10;
        private const int MaxDataDownloadBytes = 25 * 1024 * 1024;
        private const string DownloadJsObjectName = "__nokandroDownload";
        private const string DesktopUserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private sealed class BrowserTab
        {
            public int Id { get; }
            public WebView? WebView { get; set; }
            public Nip07Bridge? Bridge { get; set; }
            public Bitmap? CurrentFavicon { get; set; }
            public string? CurrentUrl { get; set; }
            public string? CurrentTitle { get; set; }
            public bool IsLoading { get; set; }
            public bool IsStandalone { get; set; }
            public bool IsShowingHome { get; set; } = true;
            public bool IsDesktopMode { get; set; }
            public int LastProgress { get; set; }
            public HashSet<string> ActiveNip07Origins { get; } = new(StringComparer.OrdinalIgnoreCase);

            public BrowserTab(int id) => Id = id;
        }

        private FrameLayout? _webViewContainer;
        private View? _homeView;
        private View? _urlEditOverlay;
        private EditText? _urlEditInput;
        private EditText? _homeUrlEdit;
        private LinearLayout? _bookmarksGrid;
        private LinearLayout? _recentHeaderRow;
        private LinearLayout? _recentList;
        private ProgressBar? _progressBar;
        private ImageButton? _btnBack;
        private ImageButton? _btnForward;
        private ImageButton? _btnReloadStop;
        private View? _btnTabs;
        private TextView? _txtTabCount;
        private ImageButton? _btnMenu;
        private View? _urlPillContainer;
        private ImageView? _urlLockIcon;
        private View? _urlNip07Dot;
        private TextView? _urlDomainText;
        private View? _homeNip07Dot;
        private TextView? _homeNip07Text;

        private readonly List<BrowserTab> _tabs = [];
        private int _activeTabIndex = -1;
        private int _nextTabId = 1;
        private BrowserTab? ActiveTab =>
            _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex] : null;

        private IValueCallback? _fileUploadCallback;
        private string _mobileUserAgent = "";
        private bool _isDestroyed;
        private bool _restoringTabs;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.activity_browser);

            BindViews();
            ResolveDefaultUserAgent();
            WireUiEvents();
            SetupBackNavigation();

            var restored = RestoreTabSession();
            var initialUrl = ExtractSafeIntentUrl(Intent);
            var isStandalone = Intent?.GetBooleanExtra(ExtraStandalone, false) == true && !string.IsNullOrEmpty(initialUrl);

            if (!string.IsNullOrEmpty(initialUrl))
            {
                if (!restored)
                {
                    var initialTab = CreateTab(select: true, isStandalone: isStandalone);
                    NavigateInTab(initialTab, initialUrl);
                }
                else
                {
                    OpenIntentUrl(initialUrl, isStandalone);
                }
            }
            else if (!restored)
            {
                var initialTab = CreateTab(select: true);
                ShowHomeInTab(initialTab);
            }
        }

        private bool RestoreTabSession()
        {
            var session = BrowserBookmarkStore.GetSavedTabSession(this);
            if (session?.Tabs == null || session.Tabs.Count == 0)
                return false;

            _restoringTabs = true;
            try
            {
                foreach (var saved in session.Tabs.Take(MaxTabs))
                {
                    var isHome = saved.IsShowingHome || string.IsNullOrWhiteSpace(saved.Url);
                    var tab = new BrowserTab(_nextTabId++)
                    {
                        CurrentUrl = isHome ? null : saved.Url,
                        CurrentTitle = isHome ? null : saved.Title,
                        IsShowingHome = isHome,
                        IsStandalone = saved.IsStandalone,
                        IsDesktopMode = saved.IsDesktopMode
                    };
                    _tabs.Add(tab);
                }

                if (_tabs.Count == 0)
                    return false;

                var targetIndex = Math.Clamp(session.ActiveIndex, 0, _tabs.Count - 1);
                _activeTabIndex = -1;
                SwitchToTab(targetIndex);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _restoringTabs = false;
            }
        }

        private void SaveTabSession()
        {
            if (_restoringTabs || _isDestroyed)
                return;

            try
            {
                var session = new BrowserBookmarkStore.SavedTabSession
                {
                    ActiveIndex = Math.Clamp(_activeTabIndex, 0, Math.Max(0, _tabs.Count - 1)),
                    Tabs = _tabs.Select(t => new BrowserBookmarkStore.SavedTabState
                    {
                        Url = t.IsShowingHome ? null : t.CurrentUrl,
                        Title = t.IsShowingHome ? null : t.CurrentTitle,
                        IsShowingHome = t.IsShowingHome || string.IsNullOrWhiteSpace(t.CurrentUrl),
                        IsStandalone = t.IsStandalone,
                        IsDesktopMode = t.IsDesktopMode
                    }).ToList()
                };
                BrowserBookmarkStore.SaveTabSession(this, session);
            }
            catch { }
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            Intent = intent;
            var url = ExtractSafeIntentUrl(intent);
            if (!string.IsNullOrEmpty(url))
            {
                var isStandalone = intent?.GetBooleanExtra(ExtraStandalone, false) == true;
                OpenIntentUrl(url, isStandalone);
            }
            else if (_tabs.Count == 0)
            {
                var tab = CreateTab(select: true);
                ShowHomeInTab(tab);
            }
        }

        private void OpenIntentUrl(string url, bool isStandalone)
        {
            var normUrl = BrowserBookmarkStore.NormalizeUrlForMatch(url);
            var origin = Nip07PermissionStore.NormalizeOrigin(url);

            var existingIndex = _tabs.FindIndex(t =>
            {
                if (t.IsShowingHome || string.IsNullOrEmpty(t.CurrentUrl)) return false;
                if (string.Equals(BrowserBookmarkStore.NormalizeUrlForMatch(t.CurrentUrl), normUrl, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (isStandalone && origin != null)
                    return string.Equals(Nip07PermissionStore.NormalizeOrigin(t.CurrentUrl), origin, StringComparison.OrdinalIgnoreCase);
                return false;
            });

            if (existingIndex >= 0)
            {
                SwitchToTab(existingIndex);
                return;
            }

            if (ActiveTab is { IsShowingHome: true } active)
            {
                active.IsStandalone = isStandalone;
                NavigateInTab(active, url);
                return;
            }

            OpenUrlInNewTab(url, isStandalone);
        }

        protected override void OnResume()
        {
            base.OnResume();
            var tab = ActiveTab;
            if (tab != null && !tab.IsShowingHome)
            {
                try { tab.WebView?.OnResume(); } catch { }
            }
            UpdateNip07StatusIndicators();
            if (tab?.IsShowingHome == true)
                RefreshHomeContent();
        }

        protected override void OnPause()
        {
            SaveTabSession();
            try { ActiveTab?.WebView?.OnPause(); } catch { }
            try { CookieManager.Instance?.Flush(); } catch { }
            base.OnPause();
        }

        protected override void OnDestroy()
        {
            _isDestroyed = true;
            try
            {
                _fileUploadCallback?.OnReceiveValue(null);
                _fileUploadCallback = null;
            }
            catch { }

            foreach (var tab in _tabs.ToList())
            {
                DisposeTab(tab);
            }
            _tabs.Clear();
            _activeTabIndex = -1;
            base.OnDestroy();
        }

        private void BindViews()
        {
            _webViewContainer = FindViewById<FrameLayout>(Resource.Id.browserWebViewContainer);
            _homeView = FindViewById<View>(Resource.Id.browserHomeView);
            _urlEditOverlay = FindViewById<View>(Resource.Id.urlEditOverlay);
            _urlEditInput = FindViewById<EditText>(Resource.Id.urlEditInput);
            _homeUrlEdit = FindViewById<EditText>(Resource.Id.homeUrlEdit);
            _bookmarksGrid = FindViewById<LinearLayout>(Resource.Id.bookmarksGrid);
            _recentHeaderRow = FindViewById<LinearLayout>(Resource.Id.recentHeaderRow);
            _recentList = FindViewById<LinearLayout>(Resource.Id.recentList);
            _progressBar = FindViewById<ProgressBar>(Resource.Id.browserProgressBar);
            _btnBack = FindViewById<ImageButton>(Resource.Id.btnBack);
            _btnForward = FindViewById<ImageButton>(Resource.Id.btnForward);
            _btnReloadStop = FindViewById<ImageButton>(Resource.Id.btnReloadStop);
            _btnTabs = FindViewById<View>(Resource.Id.btnTabs);
            _txtTabCount = FindViewById<TextView>(Resource.Id.txtTabCount);
            _btnMenu = FindViewById<ImageButton>(Resource.Id.btnMenu);
            _urlPillContainer = FindViewById<View>(Resource.Id.urlPillContainer);
            _urlLockIcon = FindViewById<ImageView>(Resource.Id.urlLockIcon);
            _urlNip07Dot = FindViewById<View>(Resource.Id.urlNip07Dot);
            _urlDomainText = FindViewById<TextView>(Resource.Id.urlDomainText);
            _homeNip07Dot = FindViewById<View>(Resource.Id.homeNip07Dot);
            _homeNip07Text = FindViewById<TextView>(Resource.Id.homeNip07Text);
        }

        private void ResolveDefaultUserAgent()
        {
            try
            {
                var defaultUa = WebSettings.GetDefaultUserAgent(this) ?? "";
                _mobileUserAgent = defaultUa.Replace("; wv", "", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                _mobileUserAgent = "";
            }
        }

        private WebView EnsureTabWebView(BrowserTab tab)
        {
            if (tab.WebView != null)
                return tab.WebView;

            var webView = new WebView(this)
            {
                LayoutParameters = new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent),
                Visibility = ViewStates.Gone
            };

            var settings = webView.Settings;
            settings.JavaScriptEnabled = true;
            settings.DomStorageEnabled = true;
            settings.DatabaseEnabled = true;
            settings.LoadWithOverviewMode = true;
            settings.UseWideViewPort = true;
            settings.BuiltInZoomControls = true;
            settings.DisplayZoomControls = false;
            settings.MediaPlaybackRequiresUserGesture = false;
            settings.MixedContentMode = MixedContentHandling.CompatibilityMode;
            settings.JavaScriptCanOpenWindowsAutomatically = false;
            settings.SetSupportMultipleWindows(false);

            if (string.IsNullOrEmpty(_mobileUserAgent))
            {
                var defaultUa = settings.UserAgentString ?? "";
                _mobileUserAgent = defaultUa.Replace("; wv", "", StringComparison.OrdinalIgnoreCase);
            }
            settings.UserAgentString = tab.IsDesktopMode ? DesktopUserAgent : _mobileUserAgent;

            try
            {
                var cookieMgr = CookieManager.Instance;
                cookieMgr?.SetAcceptCookie(true);
                cookieMgr?.SetAcceptThirdPartyCookies(webView, true);
            }
            catch { }

            try { webView.AddJavascriptInterface(new DownloadJsInterface(this), DownloadJsObjectName); } catch { }
            webView.SetDownloadListener(new BrowserDownloadListener(this, tab));

            var bridge = new Nip07Bridge(
                this,
                webView,
                ShowApprovalBottomSheetAsync,
                origin =>
                {
                    tab.ActiveNip07Origins.Add(origin);
                    if (ReferenceEquals(tab, ActiveTab))
                        RunOnUiThread(UpdateNip07StatusIndicators);
                });
            // Must attach before any LoadUrl call so document-start script runs before page scripts.
            bridge.Attach();

            webView.SetWebViewClient(new BrowserWebViewClient(this, tab));
            webView.SetWebChromeClient(new BrowserWebChromeClient(this, tab));

            tab.WebView = webView;
            tab.Bridge = bridge;
            _webViewContainer?.AddView(webView);
            return webView;
        }

        private BrowserTab CreateTab(bool select = true, bool isStandalone = false)
        {
            if (_tabs.Count >= MaxTabs)
            {
                Toast.MakeText(this, $"Maximum {MaxTabs} tabs open", ToastLength.Short)?.Show();
                return ActiveTab ?? _tabs[^1];
            }

            var tab = new BrowserTab(_nextTabId++)
            {
                IsStandalone = isStandalone,
                IsShowingHome = true
            };
            _tabs.Add(tab);
            UpdateTabCountBadge();

            if (select)
                SwitchToTab(_tabs.Count - 1);
            else
                SaveTabSession();

            return tab;
        }

        private void SwitchToTab(int index)
        {
            if (index < 0 || index >= _tabs.Count) return;

            var prev = ActiveTab;
            var next = _tabs[index];
            if (prev != null && !ReferenceEquals(prev, next))
            {
                try { prev.WebView?.OnPause(); } catch { }
                if (prev.WebView != null)
                    prev.WebView.Visibility = ViewStates.Gone;
            }

            _activeTabIndex = index;

            foreach (var t in _tabs)
            {
                if (!ReferenceEquals(t, next) && t.WebView != null)
                    t.WebView.Visibility = ViewStates.Gone;
            }

            SyncUiToActiveTab();
            UpdateTabCountBadge();
            SaveTabSession();
        }

        private void OpenUrlInNewTab(string url, bool isStandalone = false)
        {
            if (_tabs.Count >= MaxTabs)
            {
                Toast.MakeText(this, $"Maximum {MaxTabs} tabs open", ToastLength.Short)?.Show();
                var current = ActiveTab ?? _tabs[^1];
                NavigateInTab(current, url);
                return;
            }

            var tab = CreateTab(select: true, isStandalone: isStandalone);
            NavigateInTab(tab, url);
        }

        private void CloseTab(int index)
        {
            if (index < 0 || index >= _tabs.Count) return;
            var tab = _tabs[index];
            var wasActive = index == _activeTabIndex;

            _tabs.RemoveAt(index);
            DisposeTab(tab);

            if (_tabs.Count == 0)
            {
                _activeTabIndex = -1;
                var fresh = CreateTab(select: true);
                ShowHomeInTab(fresh);
                return;
            }

            if (wasActive)
            {
                var newIndex = Math.Min(index, _tabs.Count - 1);
                _activeTabIndex = -1;
                SwitchToTab(newIndex);
            }
            else if (index < _activeTabIndex)
            {
                _activeTabIndex--;
                UpdateTabCountBadge();
            }
            else
            {
                UpdateTabCountBadge();
            }
            SaveTabSession();
        }

        private void CloseAllTabs()
        {
            foreach (var tab in _tabs.ToList())
                DisposeTab(tab);
            _tabs.Clear();
            _activeTabIndex = -1;

            var fresh = CreateTab(select: true);
            ShowHomeInTab(fresh);
            SaveTabSession();
        }

        private static void DisposeTab(BrowserTab tab)
        {
            try { tab.Bridge?.Dispose(); } catch { }
            tab.Bridge = null;
            try
            {
                if (tab.WebView != null)
                {
                    tab.WebView.StopLoading();
                    (tab.WebView.Parent as ViewGroup)?.RemoveView(tab.WebView);
                    tab.WebView.Destroy();
                    tab.WebView = null;
                }
            }
            catch { }
        }

        private void SyncUiToActiveTab()
        {
            var tab = ActiveTab;
            if (tab == null) return;

            if (tab.IsShowingHome)
            {
                try { tab.WebView?.OnPause(); } catch { }
                if (tab.WebView != null) tab.WebView.Visibility = ViewStates.Gone;
                if (_webViewContainer != null) _webViewContainer.Visibility = ViewStates.Gone;
                if (_homeView != null) _homeView.Visibility = ViewStates.Visible;
                if (_progressBar != null) _progressBar.Visibility = ViewStates.Invisible;
                if (_urlDomainText != null) _urlDomainText.Text = "Search or URL";
                if (_urlLockIcon != null)
                {
                    _urlLockIcon.Alpha = 0.45f;
                    try { _urlLockIcon.SetColorFilter(new Color(ContextCompat.GetColor(this, Resource.Color.on_surface_variant))); } catch { }
                }
                if (_btnReloadStop != null) _btnReloadStop.Visibility = ViewStates.Gone;
                UpdateNavButtons();
                UpdateNip07StatusIndicators();
                RefreshHomeContent();
            }
            else
            {
                var needsInitialLoad = tab.WebView == null && !string.IsNullOrEmpty(tab.CurrentUrl);
                var wv = EnsureTabWebView(tab);
                if (_homeView != null) _homeView.Visibility = ViewStates.Gone;
                if (_webViewContainer != null) _webViewContainer.Visibility = ViewStates.Visible;
                wv.Visibility = ViewStates.Visible;
                try { wv.OnResume(); } catch { }

                if (needsInitialLoad)
                {
                    tab.IsLoading = true;
                    tab.LastProgress = 0;
                    wv.LoadUrl(tab.CurrentUrl!);
                }

                if (_btnReloadStop != null)
                {
                    _btnReloadStop.Visibility = ViewStates.Visible;
                    _btnReloadStop.SetImageResource(tab.IsLoading ? Resource.Drawable.ic_browser_close : Resource.Drawable.ic_browser_refresh);
                }
                if (_progressBar != null)
                {
                    _progressBar.Progress = tab.LastProgress;
                    _progressBar.Visibility = tab.IsLoading && tab.LastProgress < 100 ? ViewStates.Visible : ViewStates.Invisible;
                }

                UpdateUrlBarDisplay(tab.CurrentUrl);
                UpdateNavButtons();
                UpdateNip07StatusIndicators();
            }
        }

        private void UpdateTabCountBadge()
        {
            if (_txtTabCount == null) return;
            var count = Math.Max(1, _tabs.Count);
            _txtTabCount.Text = count > 99 ? "∞" : count.ToString();
        }

        private void WireUiEvents()
        {
            if (_btnBack != null)
            {
                _btnBack.Click += (s, e) =>
                {
                    var tab = ActiveTab;
                    if (tab == null) return;
                    if (!tab.IsShowingHome && tab.WebView?.CanGoBack() == true)
                        tab.WebView.GoBack();
                    else if (!tab.IsShowingHome && !tab.IsStandalone)
                        ShowHomeInTab(tab);
                };
            }

            if (_btnForward != null)
            {
                _btnForward.Click += (s, e) =>
                {
                    var tab = ActiveTab;
                    if (tab?.WebView?.CanGoForward() == true)
                    {
                        if (tab.IsShowingHome)
                        {
                            tab.IsShowingHome = false;
                            SyncUiToActiveTab();
                        }
                        tab.WebView.GoForward();
                    }
                };
            }

            if (_btnReloadStop != null)
            {
                _btnReloadStop.Click += (s, e) =>
                {
                    var tab = ActiveTab;
                    if (tab == null || tab.IsShowingHome || tab.WebView == null) return;
                    if (tab.IsLoading)
                        tab.WebView.StopLoading();
                    else
                        tab.WebView.Reload();
                };
            }

            if (_btnTabs != null)
            {
                _btnTabs.Click += (s, e) => ShowTabsBottomSheet();
                _btnTabs.LongClick += (s, e) =>
                {
                    if (_tabs.Count < MaxTabs)
                    {
                        var tab = CreateTab(select: true);
                        ShowHomeInTab(tab);
                        Toast.MakeText(this, "New tab", ToastLength.Short)?.Show();
                    }
                    else
                    {
                        Toast.MakeText(this, $"Maximum {MaxTabs} tabs open", ToastLength.Short)?.Show();
                    }
                };
            }

            if (_btnMenu != null)
            {
                _btnMenu.Click += (s, e) => ShowBrowserMenuSheet();
            }

            if (_urlPillContainer != null)
            {
                _urlPillContainer.Click += (s, e) => OpenUrlEditOverlay();
                _urlPillContainer.LongClick += (s, e) =>
                {
                    var tab = ActiveTab;
                    if (tab != null && !tab.IsShowingHome && !string.IsNullOrEmpty(tab.CurrentUrl))
                        ShowSitePermissionsDialog(tab.CurrentUrl);
                };
            }

            if (_urlLockIcon != null)
            {
                _urlLockIcon.Click += (s, e) =>
                {
                    var tab = ActiveTab;
                    if (tab != null && !tab.IsShowingHome && !string.IsNullOrEmpty(tab.CurrentUrl))
                        ShowSitePermissionsDialog(tab.CurrentUrl);
                };
            }

            var urlEditClearBtn = FindViewById<ImageButton>(Resource.Id.urlEditClearBtn);
            if (urlEditClearBtn != null)
                urlEditClearBtn.Click += (s, e) => { if (_urlEditInput != null) _urlEditInput.Text = ""; };

            var urlEditCloseBtn = FindViewById<ImageButton>(Resource.Id.urlEditCloseBtn);
            if (urlEditCloseBtn != null)
                urlEditCloseBtn.Click += (s, e) => CloseUrlEditOverlay();

            if (_urlEditOverlay != null)
            {
                _urlEditOverlay.Click += (s, e) => CloseUrlEditOverlay();
            }

            if (_urlEditInput != null)
            {
                _urlEditInput.EditorAction += (s, e) =>
                {
                    if (e.ActionId == ImeAction.Go || e.ActionId == ImeAction.Done || e.ActionId == ImeAction.Search)
                    {
                        var text = _urlEditInput.Text;
                        CloseUrlEditOverlay();
                        NavigateFromUserInput(text);
                        e.Handled = true;
                    }
                };
            }

            var homeGoBtn = FindViewById<MaterialButton>(Resource.Id.homeUrlGoBtn);
            if (homeGoBtn != null)
                homeGoBtn.Click += (s, e) => NavigateFromUserInput(_homeUrlEdit?.Text);

            if (_homeUrlEdit != null)
            {
                _homeUrlEdit.EditorAction += (s, e) =>
                {
                    if (e.ActionId == ImeAction.Go || e.ActionId == ImeAction.Done || e.ActionId == ImeAction.Search)
                    {
                        NavigateFromUserInput(_homeUrlEdit.Text);
                        HideKeyboard(_homeUrlEdit);
                        e.Handled = true;
                    }
                };
            }

            var clearRecentBtn = FindViewById<MaterialButton>(Resource.Id.clearRecentBtn);
            if (clearRecentBtn != null)
            {
                clearRecentBtn.Click += (s, e) =>
                {
                    BrowserBookmarkStore.ClearHistory(this);
                    RefreshHomeContent();
                };
            }
        }

        private void SetupBackNavigation()
        {
            OnBackPressedDispatcher.AddCallback(this, new BrowserBackCallback(this));
        }

        private void HandleBackPressed()
        {
            if (_urlEditOverlay?.Visibility == ViewStates.Visible)
            {
                CloseUrlEditOverlay();
                return;
            }
            var tab = ActiveTab;
            if (tab != null && !tab.IsShowingHome && tab.WebView?.CanGoBack() == true)
            {
                tab.WebView.GoBack();
                return;
            }
            if (tab != null && !tab.IsShowingHome && !tab.IsStandalone)
            {
                ShowHomeInTab(tab);
                return;
            }
            Finish();
        }

        private void OpenUrlEditOverlay()
        {
            if (_urlEditOverlay == null || _urlEditInput == null) return;
            var tab = ActiveTab;
            _urlEditOverlay.Visibility = ViewStates.Visible;
            _urlEditInput.Text = tab == null || tab.IsShowingHome ? "" : (tab.CurrentUrl ?? "");
            _urlEditInput.RequestFocus();
            _urlEditInput.SelectAll();
            ShowKeyboard(_urlEditInput);
        }

        private void CloseUrlEditOverlay()
        {
            if (_urlEditOverlay == null) return;
            _urlEditOverlay.Visibility = ViewStates.Gone;
            if (_urlEditInput != null)
                HideKeyboard(_urlEditInput);
        }

        private void ShowHomeInTab(BrowserTab tab)
        {
            tab.IsShowingHome = true;
            if (ReferenceEquals(tab, ActiveTab))
                SyncUiToActiveTab();
            SaveTabSession();
        }

        private void NavigateFromUserInput(string? raw)
        {
            var normalized = NormalizeUserUrl(raw);
            if (normalized == null)
            {
                Toast.MakeText(this, "Enter a valid http(s) URL", ToastLength.Short)?.Show();
                return;
            }
            var tab = ActiveTab ?? CreateTab(select: true);
            NavigateInTab(tab, normalized);
        }

        private void NavigateInTab(BrowserTab tab, string url)
        {
            var wv = EnsureTabWebView(tab);
            tab.CurrentUrl = url;
            tab.CurrentTitle = null;
            tab.CurrentFavicon = null;
            tab.IsShowingHome = false;
            tab.IsLoading = true;
            tab.LastProgress = 0;

            if (ReferenceEquals(tab, ActiveTab))
                SyncUiToActiveTab();

            SaveTabSession();
            wv.LoadUrl(url);
        }

        private void UpdateUrlBarDisplay(string? url)
        {
            if (_urlDomainText != null)
            {
                _urlDomainText.Text = string.IsNullOrWhiteSpace(url)
                    ? "Search or URL"
                    : Nip07PermissionStore.FormatDisplayHost(url);
            }

            if (_urlLockIcon != null)
            {
                var isHttps = url != null && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                _urlLockIcon.Alpha = isHttps ? 1.0f : 0.45f;
                try
                {
                    var colorRes = isHttps ? Resource.Color.primary : Resource.Color.on_surface_variant;
                    _urlLockIcon.SetColorFilter(new Color(ContextCompat.GetColor(this, colorRes)));
                }
                catch { }
            }
        }

        private void UpdateNavButtons()
        {
            var tab = ActiveTab;
            var canBack = tab != null && !tab.IsShowingHome && ((tab.WebView?.CanGoBack() ?? false) || !tab.IsStandalone);
            var canForward = tab?.WebView?.CanGoForward() ?? false;
            if (_btnBack != null)
            {
                _btnBack.Enabled = canBack;
                _btnBack.Alpha = canBack ? 1.0f : 0.32f;
            }
            if (_btnForward != null)
            {
                _btnForward.Enabled = canForward;
                _btnForward.Alpha = canForward ? 1.0f : 0.32f;
            }
        }

        private void UpdateNip07StatusIndicators()
        {
            var hasKey = NostrSignerOperations.TryLoadPrivateKey(this, out _, out _);

            if (_homeNip07Dot != null && _homeNip07Text != null)
            {
                _homeNip07Dot.SetBackgroundResource(hasKey ? Resource.Drawable.bg_online_dot : Resource.Drawable.bg_stopped_dot);
                _homeNip07Text.Text = hasKey ? "NIP-07 Ready" : "No nsec";
            }

            if (_urlNip07Dot != null)
            {
                var tab = ActiveTab;
                var origin = tab == null || tab.IsShowingHome ? null : Nip07PermissionStore.NormalizeOrigin(tab.CurrentUrl);
                var originAuthorized = origin != null && tab != null
                    && (tab.ActiveNip07Origins.Contains(origin) || Nip07PermissionStore.HasAnyGrantForOrigin(this, origin));
                _urlNip07Dot.SetBackgroundResource(
                    originAuthorized && hasKey ? Resource.Drawable.bg_online_dot : Resource.Drawable.bg_stopped_dot);
            }
        }

        private void RefreshHomeContent()
        {
            var density = Resources?.DisplayMetrics?.Density ?? 1.0f;

            // Bookmarks 4-column tile grid
            if (_bookmarksGrid != null)
            {
                _bookmarksGrid.RemoveAllViews();
                var bookmarks = BrowserBookmarkStore.GetBookmarks(this);
                if (bookmarks.Count == 0)
                {
                    var empty = new TextView(this)
                    {
                        Text = "No bookmarks yet. Open a site and tap the menu to bookmark it.",
                        TextSize = 12.5f
                    };
                    empty.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                    empty.SetPadding(0, (int)(8 * density), 0, (int)(8 * density));
                    _bookmarksGrid.AddView(empty);
                }
                else
                {
                    const int columns = 4;
                    LinearLayout? row = null;
                    for (int i = 0; i < bookmarks.Count; i++)
                    {
                        if (i % columns == 0)
                        {
                            row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                            row.LayoutParameters = new LinearLayout.LayoutParams(
                                ViewGroup.LayoutParams.MatchParent,
                                ViewGroup.LayoutParams.WrapContent)
                            {
                                BottomMargin = (int)(10 * density)
                            };
                            _bookmarksGrid.AddView(row);
                        }

                        var item = bookmarks[i];
                        var tile = CreateBookmarkTile(item, density);
                        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                        if (i % columns > 0) lp.LeftMargin = (int)(6 * density);
                        tile.LayoutParameters = lp;
                        row?.AddView(tile);
                    }

                    // Fill trailing slots so tiles keep uniform width
                    var rem = bookmarks.Count % columns;
                    if (rem > 0 && row != null)
                    {
                        for (int k = rem; k < columns; k++)
                        {
                            var spacer = new View(this);
                            var spLp = new LinearLayout.LayoutParams(0, 1, 1f) { LeftMargin = (int)(6 * density) };
                            spacer.LayoutParameters = spLp;
                            row.AddView(spacer);
                        }
                    }
                }
            }

            // Recent history list
            if (_recentList != null && _recentHeaderRow != null)
            {
                _recentList.RemoveAllViews();
                var history = BrowserBookmarkStore.GetHistory(this);
                _recentHeaderRow.Visibility = history.Count > 0 ? ViewStates.Visible : ViewStates.Gone;

                foreach (var h in history.Take(10))
                {
                    var rowView = CreateHistoryRow(h, density);
                    _recentList.AddView(rowView);
                }
            }
        }

        private View CreateBookmarkTile(BrowserBookmarkStore.BookmarkItem item, float density)
        {
            var tile = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Clickable = true,
                Focusable = true
            };
            tile.SetGravity(GravityFlags.CenterHorizontal);
            tile.SetBackgroundResource(Resource.Drawable.bg_section_card);
            var pad = (int)(10 * density);
            tile.SetPadding((int)(4 * density), pad, (int)(4 * density), (int)(8 * density));

            var iconFrame = new FrameLayout(this);
            var iconSize = (int)(40 * density);
            iconFrame.LayoutParameters = new LinearLayout.LayoutParams(iconSize, iconSize)
            {
                BottomMargin = (int)(6 * density)
            };

            var initial = string.IsNullOrWhiteSpace(item.Title) ? "N" : item.Title.Trim()[..1].ToUpperInvariant();
            var fallbackTv = new TextView(this)
            {
                Text = initial,
                TextSize = 16f,
                Gravity = GravityFlags.Center
            };
            fallbackTv.SetBackgroundResource(Resource.Drawable.bg_avatar_circle);
            fallbackTv.SetTextColor(DialogHelper.OnPrimaryColor(this));
            fallbackTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            fallbackTv.LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent);

            var iconIv = new ImageView(this) { Visibility = ViewStates.Gone };
            iconIv.SetScaleType(ImageView.ScaleType.CenterCrop);
            iconIv.LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent);

            iconFrame.AddView(fallbackTv);
            iconFrame.AddView(iconIv);
            tile.AddView(iconFrame);

            ClientIconLoader.LoadIcon(this, iconIv, fallbackTv, null, item.Title, null, item.Url);

            var label = new TextView(this)
            {
                Text = item.Title,
                TextSize = 11.5f,
                Gravity = GravityFlags.Center,
                Ellipsize = TextUtils.TruncateAt.End
            };
            label.SetSingleLine(true);
            label.SetTextColor(DialogHelper.OnSurfaceColor(this));
            tile.AddView(label);

            tile.Click += (s, e) =>
            {
                var tab = ActiveTab ?? CreateTab(select: true);
                NavigateInTab(tab, item.Url);
            };
            tile.LongClick += (s, e) =>
            {
                var dlg = DialogHelper.CreateBuilder(this)
                    .SetTitle(item.Title)
                    .SetMessage($"Remove bookmark?\n{item.Url}")
                    .SetPositiveButton("Remove", (_, _) =>
                    {
                        BrowserBookmarkStore.RemoveBookmark(this, item.Url);
                        RefreshHomeContent();
                    })
                    .SetNegativeButton("Cancel", (_, _) => { })
                    .Create();
                dlg.Show();
                DialogHelper.ApplyThemeColors(dlg, this);
            };

            return tile;
        }

        private View CreateHistoryRow(BrowserBookmarkStore.HistoryItem item, float density)
        {
            var row = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetBackgroundResource(Resource.Drawable.bg_code_box);
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = (int)(6 * density)
            };
            row.LayoutParameters = lp;
            row.SetPadding((int)(12 * density), (int)(9 * density), (int)(8 * density), (int)(9 * density));

            var iconFrame = new FrameLayout(this);
            var size = (int)(28 * density);
            iconFrame.LayoutParameters = new LinearLayout.LayoutParams(size, size)
            {
                RightMargin = (int)(10 * density)
            };

            var host = Nip07PermissionStore.FormatDisplayHost(item.Url);
            var fallbackTv = new TextView(this)
            {
                Text = string.IsNullOrEmpty(host) ? "N" : host[..1].ToUpperInvariant(),
                TextSize = 12f,
                Gravity = GravityFlags.Center
            };
            fallbackTv.SetBackgroundResource(Resource.Drawable.bg_avatar_circle);
            fallbackTv.SetTextColor(DialogHelper.OnPrimaryColor(this));
            fallbackTv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

            var iconIv = new ImageView(this) { Visibility = ViewStates.Gone };
            iconIv.SetScaleType(ImageView.ScaleType.CenterCrop);
            iconIv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

            iconFrame.AddView(fallbackTv);
            iconFrame.AddView(iconIv);
            row.AddView(iconFrame);
            ClientIconLoader.LoadIcon(this, iconIv, fallbackTv, null, item.Title, null, item.Url);

            var textCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            textCol.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

            var titleTv = new TextView(this)
            {
                Text = string.IsNullOrWhiteSpace(item.Title) ? host : item.Title,
                TextSize = 13.5f,
                Ellipsize = TextUtils.TruncateAt.End
            };
            titleTv.SetSingleLine(true);
            titleTv.SetTextColor(DialogHelper.OnSurfaceColor(this));
            textCol.AddView(titleTv);

            var urlTv = new TextView(this)
            {
                Text = host,
                TextSize = 11f,
                Ellipsize = TextUtils.TruncateAt.End
            };
            urlTv.SetSingleLine(true);
            urlTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
            textCol.AddView(urlTv);

            row.AddView(textCol);

            var removeBtn = new ImageButton(this)
            {
                ContentDescription = "Remove history item"
            };
            var btnSz = (int)(32 * density);
            removeBtn.LayoutParameters = new LinearLayout.LayoutParams(btnSz, btnSz);
            removeBtn.SetPadding((int)(8 * density), (int)(8 * density), (int)(8 * density), (int)(8 * density));
            removeBtn.SetImageResource(Resource.Drawable.ic_browser_close);
            removeBtn.SetColorFilter(DialogHelper.OnSurfaceVariantColor(this));
            removeBtn.SetBackgroundColor(Color.Transparent);
            removeBtn.Click += (s, e) =>
            {
                BrowserBookmarkStore.RemoveHistoryItem(this, item.Url);
                RefreshHomeContent();
            };
            row.AddView(removeBtn);

            row.Click += (s, e) =>
            {
                var tab = ActiveTab ?? CreateTab(select: true);
                NavigateInTab(tab, item.Url);
            };
            return row;
        }

        private void ShowTabsBottomSheet()
        {
            var sheet = new BottomSheetDialog(this);
            var view = LayoutInflater.From(this)?.Inflate(Resource.Layout.bottom_sheet_browser_tabs, null);
            if (view == null) return;
            sheet.SetContentView(view);
            MakeSheetBackgroundTransparent(sheet);

            var countTv = view.FindViewById<TextView>(Resource.Id.tabsCountText);
            var container = view.FindViewById<LinearLayout>(Resource.Id.tabsListContainer);
            var btnNew = view.FindViewById<MaterialButton>(Resource.Id.btnNewTab);
            var btnCloseAll = view.FindViewById<MaterialButton>(Resource.Id.btnCloseAllTabs);

            void Populate()
            {
                if (container == null) return;
                container.RemoveAllViews();
                if (countTv != null) countTv.Text = $"{_tabs.Count} / {MaxTabs}";

                var density = Resources?.DisplayMetrics?.Density ?? 1f;
                for (int i = 0; i < _tabs.Count; i++)
                {
                    var tabIndex = i;
                    var tab = _tabs[i];
                    var isActive = tabIndex == _activeTabIndex;

                    var row = new LinearLayout(this)
                    {
                        Orientation = Orientation.Horizontal,
                        Clickable = true,
                        Focusable = true
                    };
                    row.SetGravity(GravityFlags.CenterVertical);
                    row.SetBackgroundResource(isActive ? Resource.Drawable.bg_browser_tab_active : Resource.Drawable.bg_code_box);
                    row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                    {
                        BottomMargin = (int)(8 * density)
                    };
                    row.SetPadding((int)(12 * density), (int)(10 * density), (int)(6 * density), (int)(10 * density));

                    var iconFrame = new FrameLayout(this);
                    var iconSize = (int)(28 * density);
                    iconFrame.LayoutParameters = new LinearLayout.LayoutParams(iconSize, iconSize)
                    {
                        RightMargin = (int)(10 * density)
                    };

                    if (tab.IsShowingHome || string.IsNullOrEmpty(tab.CurrentUrl))
                    {
                        var homeIv = new ImageView(this);
                        homeIv.SetImageResource(Resource.Drawable.ic_globe);
                        homeIv.SetColorFilter(DialogHelper.PrimaryColor(this));
                        homeIv.SetPadding((int)(3 * density), (int)(3 * density), (int)(3 * density), (int)(3 * density));
                        homeIv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
                        iconFrame.AddView(homeIv);
                    }
                    else
                    {
                        var host = Nip07PermissionStore.FormatDisplayHost(tab.CurrentUrl);
                        var fallbackTv = new TextView(this)
                        {
                            Text = string.IsNullOrEmpty(host) ? "N" : host[..1].ToUpperInvariant(),
                            TextSize = 12f,
                            Gravity = GravityFlags.Center
                        };
                        fallbackTv.SetBackgroundResource(Resource.Drawable.bg_avatar_circle);
                        fallbackTv.SetTextColor(DialogHelper.OnPrimaryColor(this));
                        fallbackTv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

                        var iconIv = new ImageView(this) { Visibility = ViewStates.Gone };
                        iconIv.SetScaleType(ImageView.ScaleType.CenterCrop);
                        iconIv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

                        iconFrame.AddView(fallbackTv);
                        iconFrame.AddView(iconIv);

                        if (tab.CurrentFavicon != null && !tab.CurrentFavicon.IsRecycled)
                        {
                            iconIv.SetImageBitmap(tab.CurrentFavicon);
                            iconIv.Visibility = ViewStates.Visible;
                            fallbackTv.Visibility = ViewStates.Gone;
                        }
                        else
                        {
                            ClientIconLoader.LoadIcon(this, iconIv, fallbackTv, null, tab.CurrentTitle, null, tab.CurrentUrl);
                        }
                    }

                    row.AddView(iconFrame);

                    var textCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
                    textCol.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

                    var displayTitle = tab.IsShowingHome
                        ? "New Tab"
                        : (!string.IsNullOrWhiteSpace(tab.CurrentTitle)
                            ? tab.CurrentTitle
                            : Nip07PermissionStore.FormatDisplayHost(tab.CurrentUrl));
                    var displaySub = tab.IsShowingHome
                        ? "Bookmarks & History"
                        : Nip07PermissionStore.FormatDisplayHost(tab.CurrentUrl);

                    var titleTv = new TextView(this)
                    {
                        Text = displayTitle,
                        TextSize = 13.5f,
                        Ellipsize = TextUtils.TruncateAt.End
                    };
                    titleTv.SetSingleLine(true);
                    titleTv.SetTypeface(isActive ? Typeface.DefaultBold : Typeface.Default, isActive ? TypefaceStyle.Bold : TypefaceStyle.Normal);
                    titleTv.SetTextColor(DialogHelper.OnSurfaceColor(this));
                    textCol.AddView(titleTv);

                    var subTv = new TextView(this)
                    {
                        Text = displaySub,
                        TextSize = 11f,
                        Ellipsize = TextUtils.TruncateAt.End
                    };
                    subTv.SetSingleLine(true);
                    subTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
                    textCol.AddView(subTv);

                    row.AddView(textCol);

                    var closeBtn = new ImageButton(this)
                    {
                        ContentDescription = "Close tab"
                    };
                    var btnSz = (int)(36 * density);
                    closeBtn.LayoutParameters = new LinearLayout.LayoutParams(btnSz, btnSz);
                    closeBtn.SetPadding((int)(9 * density), (int)(9 * density), (int)(9 * density), (int)(9 * density));
                    closeBtn.SetImageResource(Resource.Drawable.ic_browser_close);
                    closeBtn.SetColorFilter(DialogHelper.OnSurfaceVariantColor(this));
                    closeBtn.SetBackgroundColor(Color.Transparent);
                    closeBtn.Click += (s, e) =>
                    {
                        CloseTab(tabIndex);
                        Populate();
                    };
                    row.AddView(closeBtn);

                    row.Click += (s, e) =>
                    {
                        sheet.Dismiss();
                        SwitchToTab(tabIndex);
                    };

                    container.AddView(row);
                }
            }

            if (btnNew != null)
            {
                btnNew.Enabled = _tabs.Count < MaxTabs;
                btnNew.Click += (s, e) =>
                {
                    sheet.Dismiss();
                    if (_tabs.Count < MaxTabs)
                    {
                        var newTab = CreateTab(select: true);
                        ShowHomeInTab(newTab);
                    }
                    else
                    {
                        Toast.MakeText(this, $"Maximum {MaxTabs} tabs open", ToastLength.Short)?.Show();
                    }
                };
            }

            if (btnCloseAll != null)
            {
                btnCloseAll.Click += (s, e) =>
                {
                    sheet.Dismiss();
                    CloseAllTabs();
                };
            }

            Populate();
            sheet.Show();
        }

        private void ShowBookmarksBottomSheet()
        {
            var sheet = new BottomSheetDialog(this);
            var view = LayoutInflater.From(this)?.Inflate(Resource.Layout.bottom_sheet_browser_list, null);
            if (view == null) return;
            sheet.SetContentView(view);
            MakeSheetBackgroundTransparent(sheet);

            var titleTv = view.FindViewById<TextView>(Resource.Id.browserListTitle);
            var actionBtn = view.FindViewById<MaterialButton>(Resource.Id.browserListActionBtn);
            var emptyTv = view.FindViewById<TextView>(Resource.Id.browserListEmptyText);
            var container = view.FindViewById<LinearLayout>(Resource.Id.browserListContainer);

            if (titleTv != null) titleTv.Text = "Bookmarks";

            void Populate()
            {
                if (container == null || emptyTv == null) return;
                container.RemoveAllViews();

                var active = ActiveTab;
                var canBookmarkCurrent = active != null
                    && !active.IsShowingHome
                    && !string.IsNullOrWhiteSpace(active.CurrentUrl)
                    && !BrowserBookmarkStore.IsBookmarked(this, active.CurrentUrl);

                if (actionBtn != null)
                {
                    actionBtn.Visibility = canBookmarkCurrent ? ViewStates.Visible : ViewStates.Gone;
                    actionBtn.Text = "Bookmark page";
                }

                var bookmarks = BrowserBookmarkStore.GetBookmarks(this);
                emptyTv.Visibility = bookmarks.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
                emptyTv.Text = "No bookmarks saved yet.";

                var density = Resources?.DisplayMetrics?.Density ?? 1f;
                foreach (var item in bookmarks)
                {
                    var rowView = CreateLibrarySheetRow(
                        item.Title,
                        item.Url,
                        density,
                        onOpen: () =>
                        {
                            sheet.Dismiss();
                            var tab = ActiveTab ?? CreateTab(select: true);
                            NavigateInTab(tab, item.Url);
                        },
                        onOpenNewTab: () =>
                        {
                            sheet.Dismiss();
                            OpenUrlInNewTab(item.Url);
                        },
                        onRemove: () =>
                        {
                            BrowserBookmarkStore.RemoveBookmark(this, item.Url);
                            if (ActiveTab?.IsShowingHome == true) RefreshHomeContent();
                            Populate();
                        });
                    container.AddView(rowView);
                }
            }

            if (actionBtn != null)
            {
                actionBtn.Click += (s, e) =>
                {
                    var active = ActiveTab;
                    if (active != null && !active.IsShowingHome && !string.IsNullOrWhiteSpace(active.CurrentUrl))
                    {
                        BrowserBookmarkStore.AddOrUpdateBookmark(this, active.CurrentTitle, active.CurrentUrl);
                        Toast.MakeText(this, "Bookmarked", ToastLength.Short)?.Show();
                        Populate();
                    }
                };
            }

            Populate();
            sheet.Show();
        }

        private void ShowHistoryBottomSheet()
        {
            var sheet = new BottomSheetDialog(this);
            var view = LayoutInflater.From(this)?.Inflate(Resource.Layout.bottom_sheet_browser_list, null);
            if (view == null) return;
            sheet.SetContentView(view);
            MakeSheetBackgroundTransparent(sheet);

            var titleTv = view.FindViewById<TextView>(Resource.Id.browserListTitle);
            var actionBtn = view.FindViewById<MaterialButton>(Resource.Id.browserListActionBtn);
            var emptyTv = view.FindViewById<TextView>(Resource.Id.browserListEmptyText);
            var container = view.FindViewById<LinearLayout>(Resource.Id.browserListContainer);

            if (titleTv != null) titleTv.Text = "History";

            void Populate()
            {
                if (container == null || emptyTv == null) return;
                container.RemoveAllViews();

                var history = BrowserBookmarkStore.GetHistory(this);
                if (actionBtn != null)
                {
                    actionBtn.Visibility = history.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
                    actionBtn.Text = "Clear";
                }

                emptyTv.Visibility = history.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
                emptyTv.Text = "No browsing history yet.";

                var density = Resources?.DisplayMetrics?.Density ?? 1f;
                foreach (var item in history)
                {
                    var rowView = CreateLibrarySheetRow(
                        item.Title,
                        item.Url,
                        density,
                        onOpen: () =>
                        {
                            sheet.Dismiss();
                            var tab = ActiveTab ?? CreateTab(select: true);
                            NavigateInTab(tab, item.Url);
                        },
                        onOpenNewTab: () =>
                        {
                            sheet.Dismiss();
                            OpenUrlInNewTab(item.Url);
                        },
                        onRemove: () =>
                        {
                            BrowserBookmarkStore.RemoveHistoryItem(this, item.Url);
                            if (ActiveTab?.IsShowingHome == true) RefreshHomeContent();
                            Populate();
                        });
                    container.AddView(rowView);
                }
            }

            if (actionBtn != null)
            {
                actionBtn.Click += (s, e) =>
                {
                    BrowserBookmarkStore.ClearHistory(this);
                    if (ActiveTab?.IsShowingHome == true) RefreshHomeContent();
                    Populate();
                };
            }

            Populate();
            sheet.Show();
        }

        private View CreateLibrarySheetRow(
            string title,
            string url,
            float density,
            Action onOpen,
            Action onOpenNewTab,
            Action onRemove)
        {
            var row = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetBackgroundResource(Resource.Drawable.bg_code_box);
            row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = (int)(6 * density)
            };
            row.SetPadding((int)(12 * density), (int)(9 * density), (int)(4 * density), (int)(9 * density));

            var iconFrame = new FrameLayout(this);
            var size = (int)(28 * density);
            iconFrame.LayoutParameters = new LinearLayout.LayoutParams(size, size)
            {
                RightMargin = (int)(10 * density)
            };

            var host = Nip07PermissionStore.FormatDisplayHost(url);
            var fallbackTv = new TextView(this)
            {
                Text = string.IsNullOrEmpty(host) ? "N" : host[..1].ToUpperInvariant(),
                TextSize = 12f,
                Gravity = GravityFlags.Center
            };
            fallbackTv.SetBackgroundResource(Resource.Drawable.bg_avatar_circle);
            fallbackTv.SetTextColor(DialogHelper.OnPrimaryColor(this));
            fallbackTv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

            var iconIv = new ImageView(this) { Visibility = ViewStates.Gone };
            iconIv.SetScaleType(ImageView.ScaleType.CenterCrop);
            iconIv.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);

            iconFrame.AddView(fallbackTv);
            iconFrame.AddView(iconIv);
            row.AddView(iconFrame);
            ClientIconLoader.LoadIcon(this, iconIv, fallbackTv, null, title, null, url);

            var textCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            textCol.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

            var titleTv = new TextView(this)
            {
                Text = string.IsNullOrWhiteSpace(title) ? host : title,
                TextSize = 13.5f,
                Ellipsize = TextUtils.TruncateAt.End
            };
            titleTv.SetSingleLine(true);
            titleTv.SetTextColor(DialogHelper.OnSurfaceColor(this));
            textCol.AddView(titleTv);

            var urlTv = new TextView(this)
            {
                Text = host,
                TextSize = 11f,
                Ellipsize = TextUtils.TruncateAt.End
            };
            urlTv.SetSingleLine(true);
            urlTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this));
            textCol.AddView(urlTv);

            row.AddView(textCol);

            var btnSz = (int)(34 * density);
            var openNewBtn = new ImageButton(this)
            {
                ContentDescription = "Open in new tab"
            };
            openNewBtn.LayoutParameters = new LinearLayout.LayoutParams(btnSz, btnSz);
            openNewBtn.SetPadding((int)(8 * density), (int)(8 * density), (int)(8 * density), (int)(8 * density));
            openNewBtn.SetImageResource(Resource.Drawable.ic_browser_plus);
            openNewBtn.SetColorFilter(DialogHelper.OnSurfaceVariantColor(this));
            openNewBtn.SetBackgroundColor(Color.Transparent);
            openNewBtn.Click += (s, e) => onOpenNewTab();
            row.AddView(openNewBtn);

            var removeBtn = new ImageButton(this)
            {
                ContentDescription = "Remove"
            };
            removeBtn.LayoutParameters = new LinearLayout.LayoutParams(btnSz, btnSz);
            removeBtn.SetPadding((int)(9 * density), (int)(9 * density), (int)(9 * density), (int)(9 * density));
            removeBtn.SetImageResource(Resource.Drawable.ic_browser_close);
            removeBtn.SetColorFilter(DialogHelper.OnSurfaceVariantColor(this));
            removeBtn.SetBackgroundColor(Color.Transparent);
            removeBtn.Click += (s, e) => onRemove();
            row.AddView(removeBtn);

            row.Click += (s, e) => onOpen();
            return row;
        }

        private Task<Nip07ApprovalDecision> ShowApprovalBottomSheetAsync(Nip07ApprovalRequest req, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<Nip07ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (_isDestroyed || IsFinishing)
            {
                tcs.TrySetResult(Nip07ApprovalDecision.Deny);
                return tcs.Task;
            }

            var reg = ct.Register(() => tcs.TrySetResult(Nip07ApprovalDecision.Deny));

            RunOnUiThread(() =>
            {
                if (_isDestroyed || IsFinishing)
                {
                    reg.Dispose();
                    tcs.TrySetResult(Nip07ApprovalDecision.Deny);
                    return;
                }

                try
                {
                    var sheet = new BottomSheetDialog(this);
                    var view = LayoutInflater.From(this)?.Inflate(Resource.Layout.bottom_sheet_nip07_approval, null);
                    if (view == null)
                    {
                        reg.Dispose();
                        tcs.TrySetResult(Nip07ApprovalDecision.Deny);
                        return;
                    }
                    sheet.SetContentView(view);
                    MakeSheetBackgroundTransparent(sheet);

                    var host = Nip07PermissionStore.FormatDisplayHost(req.Origin);
                    var iconIv = view.FindViewById<ImageView>(Resource.Id.nip07SheetIcon);
                    var fallbackTv = view.FindViewById<TextView>(Resource.Id.nip07SheetFallbackIcon);
                    if (fallbackTv != null)
                        fallbackTv.Text = string.IsNullOrEmpty(host) ? "N" : host[..1].ToUpperInvariant();
                    if (iconIv != null && fallbackTv != null)
                        ClientIconLoader.LoadIcon(this, iconIv, fallbackTv, null, host, null, req.Origin);

                    var originTv = view.FindViewById<TextView>(Resource.Id.nip07SheetOrigin);
                    if (originTv != null) originTv.Text = host;

                    var methodChip = view.FindViewById<TextView>(Resource.Id.nip07SheetMethodChip);
                    if (methodChip != null)
                    {
                        methodChip.Text = req.Method == "signEvent" && req.EventKind.HasValue
                            ? $"kind {req.EventKind.Value}"
                            : req.Method;
                    }

                    var subtitleTv = view.FindViewById<TextView>(Resource.Id.nip07SheetSubtitle);
                    if (subtitleTv != null)
                        subtitleTv.Text = Nip07PermissionStore.FormatMethodLabel(req.Method, req.EventKind);

                    var isSensitive = req.Method == "signEvent"
                        && req.EventKind.HasValue
                        && Nip46SensitiveKindGuard.IsSensitiveKind(req.EventKind.Value);
                    var warningBanner = view.FindViewById<View>(Resource.Id.nip07WarningBanner);
                    if (warningBanner != null)
                        warningBanner.Visibility = isSensitive ? ViewStates.Visible : ViewStates.Gone;

                    var previewTv = view.FindViewById<TextView>(Resource.Id.nip07SheetPreview);
                    if (previewTv != null)
                        previewTv.Text = req.PayloadPreview ?? "";

                    var toggleRawBtn = view.FindViewById<MaterialButton>(Resource.Id.nip07ToggleRawBtn);
                    var rawScroll = view.FindViewById<View>(Resource.Id.nip07RawJsonScroll);
                    var rawText = view.FindViewById<TextView>(Resource.Id.nip07RawJsonText);
                    if (!string.IsNullOrWhiteSpace(req.RawPayloadJson) && toggleRawBtn != null && rawScroll != null && rawText != null)
                    {
                        toggleRawBtn.Visibility = ViewStates.Visible;
                        rawText.Text = req.RawPayloadJson;
                        toggleRawBtn.Click += (s, e) =>
                        {
                            var show = rawScroll.Visibility != ViewStates.Visible;
                            rawScroll.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
                            toggleRawBtn.Text = show ? "Hide raw JSON" : "Show raw JSON";
                        };
                    }

                    var btnAlwaysAllow = view.FindViewById<MaterialButton>(Resource.Id.nip07BtnAlwaysAllow);
                    if (btnAlwaysAllow != null)
                    {
                        btnAlwaysAllow.Text = req.Method == "signEvent" && req.EventKind.HasValue
                            ? $"Always allow kind {req.EventKind.Value} on this site"
                            : $"Always allow {req.Method} on this site";
                    }

                    void Resolve(Nip07ApprovalDecision decision)
                    {
                        if (tcs.TrySetResult(decision))
                        {
                            try { sheet.Dismiss(); } catch { }
                        }
                    }

                    view.FindViewById<MaterialButton>(Resource.Id.nip07BtnAllowOnce)?.SetOnClickListener(new ClickListener(() => Resolve(Nip07ApprovalDecision.AllowOnce)));
                    view.FindViewById<MaterialButton>(Resource.Id.nip07BtnAlwaysAllow)?.SetOnClickListener(new ClickListener(() => Resolve(Nip07ApprovalDecision.AlwaysAllow)));
                    view.FindViewById<MaterialButton>(Resource.Id.nip07BtnDeny)?.SetOnClickListener(new ClickListener(() => Resolve(Nip07ApprovalDecision.Deny)));
                    view.FindViewById<MaterialButton>(Resource.Id.nip07BtnAlwaysDeny)?.SetOnClickListener(new ClickListener(() => Resolve(Nip07ApprovalDecision.AlwaysDeny)));

                    sheet.SetOnDismissListener(new DismissListener(() =>
                    {
                        reg.Dispose();
                        tcs.TrySetResult(Nip07ApprovalDecision.Deny);
                    }));

                    sheet.Show();
                }
                catch
                {
                    reg.Dispose();
                    tcs.TrySetResult(Nip07ApprovalDecision.Deny);
                }
            });

            return tcs.Task;
        }

        private void ShowBrowserMenuSheet()
        {
            var sheet = new BottomSheetDialog(this);
            var view = LayoutInflater.From(this)?.Inflate(Resource.Layout.bottom_sheet_browser_menu, null);
            if (view == null) return;
            sheet.SetContentView(view);
            MakeSheetBackgroundTransparent(sheet);

            var active = ActiveTab;
            var hasPage = active != null && !active.IsShowingHome && !string.IsNullOrEmpty(active.CurrentUrl);
            var currentUrl = active?.CurrentUrl;
            var currentTitle = active?.CurrentTitle;

            var quickRow = view.FindViewById<View>(Resource.Id.menuQuickActionsRow);
            if (quickRow != null) quickRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;

            var goHomeRow = view.FindViewById<View>(Resource.Id.menuGoHome);
            if (goHomeRow != null)
            {
                goHomeRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;
                goHomeRow.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    if (ActiveTab != null) ShowHomeInTab(ActiveTab);
                }));
            }

            view.FindViewById<View>(Resource.Id.menuNewTab)?.SetOnClickListener(new ClickListener(() =>
            {
                sheet.Dismiss();
                if (_tabs.Count < MaxTabs)
                {
                    var tab = CreateTab(select: true);
                    ShowHomeInTab(tab);
                }
                else
                {
                    Toast.MakeText(this, $"Maximum {MaxTabs} tabs open", ToastLength.Short)?.Show();
                }
            }));

            var bmBadge = view.FindViewById<TextView>(Resource.Id.menuBookmarksBadge);
            if (bmBadge != null) bmBadge.Text = BrowserBookmarkStore.GetBookmarks(this).Count.ToString();
            view.FindViewById<View>(Resource.Id.menuBookmarks)?.SetOnClickListener(new ClickListener(() =>
            {
                sheet.Dismiss();
                ShowBookmarksBottomSheet();
            }));

            var histBadge = view.FindViewById<TextView>(Resource.Id.menuHistoryBadge);
            if (histBadge != null) histBadge.Text = BrowserBookmarkStore.GetHistory(this).Count.ToString();
            view.FindViewById<View>(Resource.Id.menuHistory)?.SetOnClickListener(new ClickListener(() =>
            {
                sheet.Dismiss();
                ShowHistoryBottomSheet();
            }));

            var addShortcutRow = view.FindViewById<View>(Resource.Id.menuAddShortcut);
            if (addShortcutRow != null)
            {
                addShortcutRow.Visibility = ViewStates.Visible;
                addShortcutRow.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    if (hasPage && !string.IsNullOrEmpty(currentUrl))
                        PromptPinShortcut(currentUrl, currentTitle, active?.CurrentFavicon);
                    else
                        PromptPinBrowserHomeShortcut();
                }));
            }

            var permsRow = view.FindViewById<View>(Resource.Id.menuSitePermissions);
            if (permsRow != null) permsRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;

            if (hasPage && currentUrl != null)
            {
                var isBookmarked = BrowserBookmarkStore.IsBookmarked(this, currentUrl);
                var bmIcon = view.FindViewById<ImageView>(Resource.Id.menuQuickBookmarkIcon);
                var bmText = view.FindViewById<TextView>(Resource.Id.menuQuickBookmarkText);
                if (bmIcon != null)
                {
                    bmIcon.SetImageResource(isBookmarked ? Resource.Drawable.ic_star_filled : Resource.Drawable.ic_star_outline);
                    try
                    {
                        var colorRes = isBookmarked ? Resource.Color.primary : Resource.Color.on_surface;
                        bmIcon.SetColorFilter(new Color(ContextCompat.GetColor(this, colorRes)));
                    }
                    catch { }
                }
                if (bmText != null) bmText.Text = isBookmarked ? "Saved" : "Bookmark";

                var permCount = Nip07PermissionStore.GetPermissionsForOrigin(this, currentUrl).Count;
                var badge = view.FindViewById<TextView>(Resource.Id.menuSitePermissionsBadge);
                if (badge != null) badge.Text = permCount.ToString();

                view.FindViewById<View>(Resource.Id.menuQuickReload)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    ActiveTab?.WebView?.Reload();
                }));

                view.FindViewById<View>(Resource.Id.menuQuickBookmark)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    if (BrowserBookmarkStore.IsBookmarked(this, currentUrl))
                    {
                        BrowserBookmarkStore.RemoveBookmark(this, currentUrl);
                        Toast.MakeText(this, "Bookmark removed", ToastLength.Short)?.Show();
                    }
                    else
                    {
                        BrowserBookmarkStore.AddOrUpdateBookmark(this, currentTitle, currentUrl);
                        Toast.MakeText(this, "Bookmarked", ToastLength.Short)?.Show();
                    }
                }));

                view.FindViewById<View>(Resource.Id.menuQuickCopy)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    try
                    {
                        var cm = GetSystemService(ClipboardService) as Android.Content.ClipboardManager;
                        if (cm != null)
                        {
                            cm.PrimaryClip = ClipData.NewPlainText("URL", currentUrl);
                            Toast.MakeText(this, "URL copied", ToastLength.Short)?.Show();
                        }
                    }
                    catch { }
                }));

                view.FindViewById<View>(Resource.Id.menuQuickExternal)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    OpenExternally(currentUrl);
                }));

                permsRow?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    ShowSitePermissionsDialog(currentUrl);
                }));
            }

            var desktopRow = view.FindViewById<View>(Resource.Id.menuDesktopRow);
            if (desktopRow != null)
                desktopRow.Visibility = hasPage && active != null ? ViewStates.Visible : ViewStates.Gone;

            var desktopSw = view.FindViewById<Switch>(Resource.Id.menuDesktopSwitch);
            if (desktopSw != null && hasPage && active != null)
            {
                desktopSw.Checked = active.IsDesktopMode;
                desktopSw.CheckedChange += (s, e) =>
                {
                    active.IsDesktopMode = e.IsChecked;
                    SaveTabSession();
                    if (active.WebView != null)
                    {
                        active.WebView.Settings.UserAgentString = active.IsDesktopMode ? DesktopUserAgent : _mobileUserAgent;
                        if (!active.IsShowingHome) active.WebView.Reload();
                    }
                };
            }

            var clearSiteRow = view.FindViewById<View>(Resource.Id.menuClearSiteData);
            var clearSiteText = view.FindViewById<TextView>(Resource.Id.menuClearSiteDataText);
            var siteOrigin = hasPage ? Nip07PermissionStore.NormalizeOrigin(currentUrl) : null;
            if (clearSiteRow != null)
            {
                var canClearSite = active != null && currentUrl != null && siteOrigin != null;
                clearSiteRow.Visibility = canClearSite ? ViewStates.Visible : ViewStates.Gone;
                if (canClearSite && clearSiteText != null)
                    clearSiteText.Text = $"Clear site data ({Nip07PermissionStore.FormatDisplayHost(currentUrl)})";
                if (canClearSite)
                {
                    clearSiteRow.SetOnClickListener(new ClickListener(() =>
                    {
                        sheet.Dismiss();
                        ConfirmClearSiteData(active!, currentUrl!);
                    }));
                }
            }

            view.FindViewById<View>(Resource.Id.menuClearData)?.SetOnClickListener(new ClickListener(() =>
            {
                sheet.Dismiss();
                ConfirmClearBrowsingData();
            }));

            view.FindViewById<View>(Resource.Id.menuCloseBrowser)?.SetOnClickListener(new ClickListener(() =>
            {
                sheet.Dismiss();
                Finish();
            }));

            sheet.Show();
        }

        private void PromptPinBrowserHomeShortcut()
        {
            var input = new EditText(this)
            {
                Text = "Browser",
                Hint = "Shortcut name"
            };
            input.SetSingleLine(true);
            var pad = (int)(16 * (Resources?.DisplayMetrics?.Density ?? 1f));
            var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
            container.SetPadding(pad, pad / 2, pad, 0);
            container.AddView(input);

            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle("Add to Home screen")
                .SetView(container)
                .SetPositiveButton("Add", (_, _) =>
                {
                    var label = string.IsNullOrWhiteSpace(input.Text) ? "Browser" : input.Text.Trim();
                    try
                    {
                        var launchIntent = new Intent(this, typeof(BrowserActivity));
                        launchIntent.SetAction(ActionOpenBrowser);
                        launchIntent.AddFlags(Android.Content.ActivityFlags.NewTask | Android.Content.ActivityFlags.SingleTop);

                        var shortcut = new ShortcutInfoCompat.Builder(this, "nip07_browser_home")
                            .SetShortLabel(label)
                            .SetLongLabel(label)
                            .SetIcon(IconCompat.CreateWithResource(this, Resource.Drawable.ic_browser_shortcut))
                            .SetIntent(launchIntent)
                            .Build();

                        var pinned = ShortcutManagerCompat.RequestPinShortcut(this, shortcut, null);
                        Toast.MakeText(
                            this,
                            pinned ? "Shortcut requested" : "Launcher does not support pinned shortcuts",
                            ToastLength.Short)?.Show();
                    }
                    catch (Exception ex)
                    {
                        Toast.MakeText(this, "Failed to create shortcut: " + ex.Message, ToastLength.Short)?.Show();
                    }
                })
                .SetNegativeButton("Cancel", (_, _) => { })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private void PromptPinShortcut(string url, string? pageTitle, Bitmap? favicon)
        {
            var host = Nip07PermissionStore.FormatDisplayHost(url);
            var defaultLabel = string.IsNullOrWhiteSpace(pageTitle) ? host : pageTitle.Trim();
            if (defaultLabel.Length > 24) defaultLabel = defaultLabel[..24];

            var input = new EditText(this)
            {
                Text = defaultLabel,
                Hint = "Shortcut name"
            };
            input.SetSingleLine(true);
            var pad = (int)(16 * (Resources?.DisplayMetrics?.Density ?? 1f));
            var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
            container.SetPadding(pad, pad / 2, pad, 0);
            container.AddView(input);

            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle("Add to Home screen")
                .SetView(container)
                .SetPositiveButton("Add", (_, _) =>
                {
                    var label = string.IsNullOrWhiteSpace(input.Text) ? host : input.Text.Trim();
                    _ = PinShortcutAsync(url, label, favicon);
                })
                .SetNegativeButton("Cancel", (_, _) => { })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private async Task PinShortcutAsync(string url, string label, Bitmap? currentFavicon)
        {
            try
            {
                Bitmap? bmp = null;
                if (currentFavicon != null && !currentFavicon.IsRecycled
                    && currentFavicon.Width >= 32 && currentFavicon.Height >= 32)
                {
                    bmp = currentFavicon;
                }
                else
                {
                    bmp = await ClientIconLoader.FetchIconBitmapAsync(this, url).ConfigureAwait(false);
                }

                RunOnUiThread(() =>
                {
                    try
                    {
                        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(url));
                        var id = "nip07_" + Nip46Json.BytesToHex(hashBytes)[..16];

                        var launchIntent = new Intent(this, typeof(BrowserActivity));
                        launchIntent.SetAction(Intent.ActionView);
                        launchIntent.SetData(Android.Net.Uri.Parse(url));
                        launchIntent.PutExtra(ExtraUrl, url);
                        launchIntent.PutExtra(ExtraStandalone, true);
                        launchIntent.AddFlags(Android.Content.ActivityFlags.NewTask | Android.Content.ActivityFlags.ClearTop);

                        var icon = bmp != null && !bmp.IsRecycled
                            ? IconCompat.CreateWithBitmap(bmp)
                            : IconCompat.CreateWithResource(this, Resource.Mipmap.ic_launcher);

                        var shortcut = new ShortcutInfoCompat.Builder(this, id)
                            .SetShortLabel(label)
                            .SetLongLabel(label)
                            .SetIcon(icon)
                            .SetIntent(launchIntent)
                            .Build();

                        var pinned = ShortcutManagerCompat.RequestPinShortcut(this, shortcut, null);
                        Toast.MakeText(
                            this,
                            pinned ? "Shortcut requested" : "Launcher does not support pinned shortcuts",
                            ToastLength.Short)?.Show();
                    }
                    catch (Exception ex)
                    {
                        Toast.MakeText(this, "Failed to create shortcut: " + ex.Message, ToastLength.Short)?.Show();
                    }
                });
            }
            catch (Exception ex)
            {
                RunOnUiThread(() =>
                    Toast.MakeText(this, "Failed to create shortcut: " + ex.Message, ToastLength.Short)?.Show());
            }
        }

        private void ShowSitePermissionsDialog(string url)
        {
            var origin = Nip07PermissionStore.NormalizeOrigin(url);
            var host = Nip07PermissionStore.FormatDisplayHost(url);
            if (origin == null)
            {
                Toast.MakeText(this, "NIP-07 is only available on https:// sites", ToastLength.Short)?.Show();
                return;
            }

            var perms = Nip07PermissionStore.GetPermissionsForOrigin(this, origin);
            if (perms.Count == 0)
            {
                var emptyDlg = DialogHelper.CreateBuilder(this)
                    .SetTitle(host)
                    .SetMessage("No saved NIP-07 permissions for this site.")
                    .SetPositiveButton("OK", (_, _) => { })
                    .Create();
                emptyDlg.Show();
                DialogHelper.ApplyThemeColors(emptyDlg, this);
                return;
            }

            var density = Resources?.DisplayMetrics?.Density ?? 1f;
            var listLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var pad = (int)(16 * density);
            listLayout.SetPadding(pad, (int)(8 * density), pad, 0);

            AndroidX.AppCompat.App.AlertDialog? dlg = null;

            foreach (var perm in perms)
            {
                var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(0, (int)(6 * density), 0, (int)(6 * density));

                var statusLabel = perm.IsGranted ? "Allowed" : "Denied";
                var tv = new TextView(this)
                {
                    Text = $"{Nip07PermissionStore.FormatMethodLabel(perm.Method, perm.EventKind)} ({statusLabel})",
                    TextSize = 13f
                };
                tv.SetTextColor(DialogHelper.OnSurfaceColor(this));
                tv.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                row.AddView(tv);

                var delBtn = new ImageButton(this);
                var sz = (int)(32 * density);
                delBtn.LayoutParameters = new LinearLayout.LayoutParams(sz, sz);
                delBtn.SetImageResource(Resource.Drawable.ic_delete);
                delBtn.SetColorFilter(DialogHelper.OnSurfaceVariantColor(this));
                delBtn.SetBackgroundColor(Color.Transparent);
                delBtn.Click += (s, e) =>
                {
                    Nip07PermissionStore.DeletePermission(this, perm.RawKey);
                    dlg?.Dismiss();
                    UpdateNip07StatusIndicators();
                    ShowSitePermissionsDialog(url);
                };
                row.AddView(delBtn);

                listLayout.AddView(row);
            }

            dlg = DialogHelper.CreateBuilder(this)
                .SetTitle($"{host} • NIP-07")
                .SetView(listLayout)
                .SetPositiveButton("Close", (_, _) => { })
                .SetNegativeButton("Revoke all", (_, _) =>
                {
                    Nip07PermissionStore.DeleteAllPermissionsForOrigin(this, origin);
                    foreach (var t in _tabs)
                        t.ActiveNip07Origins.Remove(origin);
                    UpdateNip07StatusIndicators();
                    Toast.MakeText(this, $"Revoked permissions for {host}", ToastLength.Short)?.Show();
                })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private void ConfirmClearSiteData(BrowserTab tab, string url)
        {
            var origin = Nip07PermissionStore.NormalizeOrigin(url);
            var host = Nip07PermissionStore.FormatDisplayHost(url);
            if (origin == null) return;

            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle($"Clear site data ({host})")
                .SetMessage($"Clear site storage (localStorage / IndexedDB / Cache Storage), cookies, and this tab's history for {host}?\n\nOther sites, bookmarks, and NIP-07 permissions will be kept. (Note: HttpOnly cookies and shared HTTP cache can only be removed with \"Clear all browsing data\".)")
                .SetPositiveButton("Clear", (_, _) =>
                {
                    try
                    {
                        WebStorage.Instance?.DeleteOrigin(origin);
                        ExpireCookiesForUrl(url);
                        tab.WebView?.ClearHistory();

                        if (tab.WebView != null)
                        {
                            const string clearJs = """
(() => {
  try { localStorage.clear(); } catch (_) {}
  try { sessionStorage.clear(); } catch (_) {}
  try {
    document.cookie.split(';').forEach(c => {
      const name = c.split('=')[0].trim();
      if (name) {
        document.cookie = name + '=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/';
      }
    });
  } catch (_) {}
  try {
    if (window.caches && caches.keys) {
      caches.keys().then(keys => keys.forEach(k => caches.delete(k)));
    }
  } catch (_) {}
  return 'ok';
})();
""";
                            tab.WebView.EvaluateJavascript(clearJs, new ValueCallback(() =>
                            {
                                try { tab.WebView?.Reload(); } catch { }
                                Toast.MakeText(this, $"Cleared site data for {host}", ToastLength.Short)?.Show();
                            }));
                        }
                        else
                        {
                            Toast.MakeText(this, $"Cleared site data for {host}", ToastLength.Short)?.Show();
                        }
                    }
                    catch { }
                })
                .SetNegativeButton("Cancel", (_, _) => { })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private static void ExpireCookiesForUrl(string url)
        {
            try
            {
                var cookieMgr = CookieManager.Instance;
                var rawCookies = cookieMgr?.GetCookie(url);
                if (cookieMgr != null && !string.IsNullOrWhiteSpace(rawCookies))
                {
                    foreach (var part in rawCookies.Split(';'))
                    {
                        var eq = part.IndexOf('=');
                        var name = (eq >= 0 ? part[..eq] : part).Trim();
                        if (!string.IsNullOrEmpty(name))
                            cookieMgr.SetCookie(url, $"{name}=; Max-Age=0; path=/");
                    }
                    cookieMgr.Flush();
                }
            }
            catch { }
        }

        private void ConfirmClearBrowsingData()
        {
            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle("Clear all browsing data")
                .SetMessage("Clear cookies, cache, site storage, and recent history? Saved bookmarks and NIP-07 permissions will be kept.")
                .SetPositiveButton("Clear", (_, _) =>
                {
                    try
                    {
                        CookieManager.Instance?.RemoveAllCookies(null);
                        CookieManager.Instance?.Flush();
                        WebStorage.Instance?.DeleteAllData();
                        foreach (var t in _tabs)
                        {
                            try { t.WebView?.ClearCache(true); } catch { }
                            try { t.WebView?.ClearHistory(); } catch { }
                        }
                        BrowserBookmarkStore.ClearHistory(this);
                        if (ActiveTab?.IsShowingHome == true) RefreshHomeContent();
                        Toast.MakeText(this, "Browsing data cleared", ToastLength.Short)?.Show();
                    }
                    catch { }
                })
                .SetNegativeButton("Cancel", (_, _) => { })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private void OpenExternally(string url)
        {
            try
            {
                var intent = new Intent(Intent.ActionView, Android.Net.Uri.Parse(url));
                StartActivity(intent);
            }
            catch
            {
                Toast.MakeText(this, "No app available to open this link", ToastLength.Short)?.Show();
            }
        }

        private static string? ExtractSafeIntentUrl(Intent? intent)
        {
            var raw = intent?.GetStringExtra(ExtraUrl) ?? intent?.DataString;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
            {
                return raw;
            }
            return null;
        }

        private static string? NormalizeUserUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();
            if (!s.Contains("://", StringComparison.Ordinal))
                s = "https://" + s;

            if (Uri.TryCreate(s, UriKind.Absolute, out var uri)
                && (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
            {
                return uri.ToString();
            }
            return null;
        }

        private static void MakeSheetBackgroundTransparent(BottomSheetDialog sheet)
        {
            try
            {
                sheet.SetOnShowListener(new ShowListener(() =>
                {
                    try
                    {
                        var bottomSheet = sheet.FindViewById<View>(Resource.Id.design_bottom_sheet);
                        bottomSheet?.SetBackgroundColor(Color.Transparent);
                    }
                    catch { }
                }));
            }
            catch { }
        }

        private void ShowKeyboard(View view)
        {
            try
            {
                var imm = (InputMethodManager?)GetSystemService(InputMethodService);
                imm?.ShowSoftInput(view, ShowFlags.Implicit);
            }
            catch { }
        }

        private void HideKeyboard(View view)
        {
            try
            {
                var imm = (InputMethodManager?)GetSystemService(InputMethodService);
                imm?.HideSoftInputFromWindow(view.WindowToken, 0);
            }
            catch { }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode == FileChooserRequestCode)
            {
                var callback = _fileUploadCallback;
                _fileUploadCallback = null;
                if (callback == null) return;

                try
                {
                    if (resultCode == Result.Ok && data != null)
                    {
                        if (data.ClipData != null && data.ClipData.ItemCount > 0)
                        {
                            var uris = new List<Android.Net.Uri>();
                            for (int i = 0; i < data.ClipData.ItemCount; i++)
                            {
                                var u = data.ClipData.GetItemAt(i)?.Uri;
                                if (u != null) uris.Add(u);
                            }
                            callback.OnReceiveValue(uris.Count > 0 ? uris.ToArray() : null);
                            return;
                        }
                        if (data.Data != null)
                        {
                            callback.OnReceiveValue(new Android.Net.Uri[] { data.Data });
                            return;
                        }
                    }
                }
                catch { }
                callback.OnReceiveValue(null);
            }
        }

        private sealed class BrowserBackCallback : OnBackPressedCallback
        {
            private readonly BrowserActivity _activity;
            public BrowserBackCallback(BrowserActivity activity) : base(true) => _activity = activity;
            public override void HandleOnBackPressed() => _activity.HandleBackPressed();
        }

        private sealed class ClickListener : Java.Lang.Object, View.IOnClickListener
        {
            private readonly Action _action;
            public ClickListener(Action action) => _action = action;
            public void OnClick(View? v) => _action();
        }

        private sealed class DismissListener : Java.Lang.Object, IDialogInterfaceOnDismissListener
        {
            private readonly Action _action;
            public DismissListener(Action action) => _action = action;
            public void OnDismiss(IDialogInterface? dialog) => _action();
        }

        private sealed class ShowListener : Java.Lang.Object, IDialogInterfaceOnShowListener
        {
            private readonly Action _action;
            public ShowListener(Action action) => _action = action;
            public void OnShow(IDialogInterface? dialog) => _action();
        }

        private sealed class BrowserWebViewClient : WebViewClient
        {
            private readonly BrowserActivity _activity;
            private readonly BrowserTab _tab;

            public BrowserWebViewClient(BrowserActivity activity, BrowserTab tab)
            {
                _activity = activity;
                _tab = tab;
            }

            public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
            {
                var uri = request?.Url;
                if (uri == null) return false;
                var scheme = uri.Scheme?.ToLowerInvariant() ?? "";

                if (scheme is "http" or "https")
                    return false;

                if (scheme is "javascript" or "file" or "content")
                    return true;

                try
                {
                    if (scheme == "intent")
                    {
                        var parsed = Intent.ParseUri(uri.ToString(), IntentUriType.Scheme);
                        if (parsed != null)
                        {
                            _activity.StartActivity(parsed);
                            return true;
                        }
                    }
                    else if (scheme is "lightning" or "nostr" or "mailto" or "tel" or "bitcoin")
                    {
                        _activity.StartActivity(new Intent(Intent.ActionView, uri));
                        return true;
                    }
                }
                catch
                {
                    Toast.MakeText(_activity, $"No app found for {scheme}: link", ToastLength.Short)?.Show();
                }
                return true;
            }

            public override void OnPageStarted(WebView? view, string? url, Bitmap? favicon)
            {
                base.OnPageStarted(view, url, favicon);
                _tab.IsLoading = true;
                _tab.CurrentUrl = url;
                _tab.Bridge?.InjectFallbackIfNeeded();

                if (ReferenceEquals(_tab, _activity.ActiveTab))
                {
                    _activity.UpdateUrlBarDisplay(url);
                    _activity.UpdateNip07StatusIndicators();
                    _activity.UpdateNavButtons();
                    if (_activity._btnReloadStop != null)
                        _activity._btnReloadStop.SetImageResource(Resource.Drawable.ic_browser_close);
                    if (_activity._progressBar != null && !_tab.IsShowingHome)
                        _activity._progressBar.Visibility = ViewStates.Visible;
                }
            }

            public override void OnPageFinished(WebView? view, string? url)
            {
                base.OnPageFinished(view, url);
                _tab.IsLoading = false;
                _tab.LastProgress = 100;
                if (!string.IsNullOrEmpty(url))
                {
                    _tab.CurrentUrl = url;
                    BrowserBookmarkStore.RecordVisit(_activity, view?.Title, url);
                }
                _tab.CurrentTitle = view?.Title;
                _tab.Bridge?.InjectFallbackIfNeeded();
                _activity.SaveTabSession();

                if (ReferenceEquals(_tab, _activity.ActiveTab))
                {
                    _activity.UpdateUrlBarDisplay(_tab.CurrentUrl);
                    _activity.UpdateNip07StatusIndicators();
                    _activity.UpdateNavButtons();
                    if (_activity._btnReloadStop != null)
                        _activity._btnReloadStop.SetImageResource(Resource.Drawable.ic_browser_refresh);
                    if (_activity._progressBar != null)
                        _activity._progressBar.Visibility = ViewStates.Invisible;
                }
            }

            public override void DoUpdateVisitedHistory(WebView? view, string? url, bool isReload)
            {
                base.DoUpdateVisitedHistory(view, url, isReload);
                if (!string.IsNullOrEmpty(url) && !isReload)
                {
                    _tab.CurrentUrl = url;
                    _activity.SaveTabSession();
                    if (ReferenceEquals(_tab, _activity.ActiveTab))
                    {
                        _activity.UpdateUrlBarDisplay(url);
                        _activity.UpdateNip07StatusIndicators();
                    }
                }
                if (ReferenceEquals(_tab, _activity.ActiveTab))
                    _activity.UpdateNavButtons();
            }
        }

        private sealed class BrowserWebChromeClient : WebChromeClient
        {
            private readonly BrowserActivity _activity;
            private readonly BrowserTab _tab;

            public BrowserWebChromeClient(BrowserActivity activity, BrowserTab tab)
            {
                _activity = activity;
                _tab = tab;
            }

            public override void OnProgressChanged(WebView? view, int newProgress)
            {
                base.OnProgressChanged(view, newProgress);
                _tab.LastProgress = newProgress;
                if (!ReferenceEquals(_tab, _activity.ActiveTab) || _activity._progressBar == null || _tab.IsShowingHome)
                    return;
                _activity._progressBar.Progress = newProgress;
                _activity._progressBar.Visibility = newProgress >= 100 ? ViewStates.Invisible : ViewStates.Visible;
            }

            public override void OnReceivedTitle(WebView? view, string? title)
            {
                base.OnReceivedTitle(view, title);
                _tab.CurrentTitle = title;
                if (!string.IsNullOrWhiteSpace(_tab.CurrentUrl) && !string.IsNullOrWhiteSpace(title))
                {
                    BrowserBookmarkStore.RecordVisit(_activity, title, _tab.CurrentUrl);
                    _activity.SaveTabSession();
                }
            }

            public override void OnReceivedIcon(WebView? view, Bitmap? icon)
            {
                base.OnReceivedIcon(view, icon);
                if (icon != null && !icon.IsRecycled)
                {
                    _tab.CurrentFavicon = icon;
                    ClientIconLoader.CacheWebViewIcon(_activity, view?.Url ?? _tab.CurrentUrl, icon);
                }
            }

            public override bool OnShowFileChooser(WebView? webView, IValueCallback? filePathCallback, FileChooserParams? fileChooserParams)
            {
                if (_activity._fileUploadCallback != null)
                {
                    try { _activity._fileUploadCallback.OnReceiveValue(null); } catch { }
                    _activity._fileUploadCallback = null;
                }
                _activity._fileUploadCallback = filePathCallback;

                try
                {
                    var intent = new Intent(Intent.ActionGetContent);
                    intent.AddCategory(Intent.CategoryOpenable);
                    var acceptTypes = fileChooserParams?.GetAcceptTypes();
                    if (acceptTypes != null && acceptTypes.Length == 1 && !string.IsNullOrWhiteSpace(acceptTypes[0]))
                    {
                        var t = acceptTypes[0].Trim();
                        intent.SetType(t.Contains('/') ? t : "*/*");
                    }
                    else
                    {
                        intent.SetType("*/*");
                    }
                    if (fileChooserParams?.Mode == ChromeFileChooserMode.OpenMultiple)
                        intent.PutExtra(Intent.ExtraAllowMultiple, true);

                    _activity.StartActivityForResult(Intent.CreateChooser(intent, "Choose file"), FileChooserRequestCode);
                    return true;
                }
                catch
                {
                    _activity._fileUploadCallback?.OnReceiveValue(null);
                    _activity._fileUploadCallback = null;
                    return false;
                }
            }

            public override bool OnJsAlert(WebView? view, string? url, string? message, JsResult? result)
            {
                var dlg = DialogHelper.CreateBuilder(_activity)
                    .SetTitle(Nip07PermissionStore.FormatDisplayHost(url))
                    .SetMessage(message ?? "")
                    .SetPositiveButton("OK", (_, _) => result?.Confirm())
                    .SetOnCancelListener(new CancelListener(() => result?.Cancel()))
                    .Create();
                dlg.Show();
                DialogHelper.ApplyThemeColors(dlg, _activity);
                return true;
            }

            public override bool OnJsConfirm(WebView? view, string? url, string? message, JsResult? result)
            {
                var dlg = DialogHelper.CreateBuilder(_activity)
                    .SetTitle(Nip07PermissionStore.FormatDisplayHost(url))
                    .SetMessage(message ?? "")
                    .SetPositiveButton("OK", (_, _) => result?.Confirm())
                    .SetNegativeButton("Cancel", (_, _) => result?.Cancel())
                    .SetOnCancelListener(new CancelListener(() => result?.Cancel()))
                    .Create();
                dlg.Show();
                DialogHelper.ApplyThemeColors(dlg, _activity);
                return true;
            }

            public override bool OnJsPrompt(WebView? view, string? url, string? message, string? defaultValue, JsPromptResult? result)
            {
                var input = new EditText(_activity) { Text = defaultValue ?? "" };
                var pad = (int)(16 * (_activity.Resources?.DisplayMetrics?.Density ?? 1f));
                var box = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
                box.SetPadding(pad, pad / 2, pad, 0);
                box.AddView(input);

                var dlg = DialogHelper.CreateBuilder(_activity)
                    .SetTitle(Nip07PermissionStore.FormatDisplayHost(url))
                    .SetMessage(message ?? "")
                    .SetView(box)
                    .SetPositiveButton("OK", (_, _) => result?.Confirm(input.Text ?? ""))
                    .SetNegativeButton("Cancel", (_, _) => result?.Cancel())
                    .SetOnCancelListener(new CancelListener(() => result?.Cancel()))
                    .Create();
                dlg.Show();
                DialogHelper.ApplyThemeColors(dlg, _activity);
                return true;
            }
        }

        private void EnqueueHttpDownload(string url, string? userAgent, string? contentDisposition, string? mimeType)
        {
            try
            {
                var fileName = SanitizeFileName(URLUtil.GuessFileName(url, contentDisposition, mimeType), mimeType);
                var req = new DownloadManager.Request(Android.Net.Uri.Parse(url));
                req.SetTitle(fileName);
                req.SetDescription(Nip07PermissionStore.FormatDisplayHost(url));
                req.SetNotificationVisibility(DownloadVisibility.VisibleNotifyCompleted);
                if (!string.IsNullOrWhiteSpace(mimeType))
                    req.SetMimeType(mimeType);

                try
                {
                    var cookies = CookieManager.Instance?.GetCookie(url);
                    if (!string.IsNullOrWhiteSpace(cookies))
                        req.AddRequestHeader("Cookie", cookies);
                }
                catch { }
                if (!string.IsNullOrWhiteSpace(userAgent))
                {
                    try { req.AddRequestHeader("User-Agent", userAgent); } catch { }
                }

                req.SetDestinationInExternalPublicDir(Android.OS.Environment.DirectoryDownloads, fileName);

                var dm = GetSystemService(DownloadService) as DownloadManager;
                if (dm == null)
                {
                    OpenExternally(url);
                    return;
                }

                dm.Enqueue(req);
                Toast.MakeText(this, $"Downloading {fileName}…", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                AppLog.W("BrowserDownload", "DownloadManager failed, opening externally: " + ex.Message);
                OpenExternally(url);
            }
        }

        private void SaveDataUrlToDownloads(string dataUrl, string? suggestedName, string? fallbackMimeType)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var commaIdx = dataUrl.IndexOf(',');
                    if (commaIdx < 5)
                    {
                        RunOnUiThread(() => Toast.MakeText(this, "Download failed: invalid data URL", ToastLength.Short)?.Show());
                        return;
                    }

                    var header = dataUrl[5..commaIdx];
                    var payload = dataUrl[(commaIdx + 1)..];
                    var isBase64 = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
                    if (isBase64)
                        header = header[..^7];

                    var mimePart = header.Split(';')[0].Trim();
                    var mimeType = !string.IsNullOrWhiteSpace(mimePart)
                        ? mimePart
                        : (!string.IsNullOrWhiteSpace(fallbackMimeType) ? fallbackMimeType : "application/octet-stream");

                    byte[] bytes;
                    if (isBase64)
                    {
                        if (payload.Length > (long)(MaxDataDownloadBytes * 1.4))
                        {
                            RunOnUiThread(() => Toast.MakeText(this, "Download too large (max 25 MB)", ToastLength.Short)?.Show());
                            return;
                        }
                        bytes = Convert.FromBase64String(payload);
                    }
                    else
                    {
                        bytes = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
                    }

                    if (bytes.Length > MaxDataDownloadBytes)
                    {
                        RunOnUiThread(() => Toast.MakeText(this, "Download too large (max 25 MB)", ToastLength.Short)?.Show());
                        return;
                    }

                    var fileName = SanitizeFileName(suggestedName, mimeType);
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                    {
#pragma warning disable CA1416
                        var resolver = ContentResolver;
                        if (resolver == null) return;
                        var values = new ContentValues();
                        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
                        values.Put(MediaStore.IMediaColumns.MimeType, mimeType);
                        values.Put(MediaStore.IMediaColumns.RelativePath, Android.OS.Environment.DirectoryDownloads);
                        values.Put(MediaStore.IMediaColumns.IsPending, 1);

                        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values);
                        if (uri == null) throw new InvalidOperationException("MediaStore insert returned null");

                        using (var outStream = resolver.OpenOutputStream(uri))
                        {
                            if (outStream == null) throw new InvalidOperationException("Could not open output stream");
                            outStream.Write(bytes, 0, bytes.Length);
                            outStream.Flush();
                        }

                        values.Clear();
                        values.Put(MediaStore.IMediaColumns.IsPending, 0);
                        resolver.Update(uri, values, null, null);
#pragma warning restore CA1416
                    }
                    else
                    {
                        var dir = GetExternalFilesDir(Android.OS.Environment.DirectoryDownloads);
                        if (dir == null) throw new InvalidOperationException("Downloads directory unavailable");
                        if (!dir.Exists()) dir.Mkdirs();
                        var outPath = System.IO.Path.Combine(dir.AbsolutePath, fileName);
                        System.IO.File.WriteAllBytes(outPath, bytes);
                    }

                    RunOnUiThread(() => Toast.MakeText(this, $"Saved {fileName} to Downloads", ToastLength.Short)?.Show());
                }
                catch (Exception ex)
                {
                    AppLog.W("BrowserDownload", "SaveDataUrl failed: " + ex.Message);
                    RunOnUiThread(() => Toast.MakeText(this, "Download failed: " + ex.Message, ToastLength.Short)?.Show());
                }
            });
        }

        private static string SanitizeFileName(string? rawName, string? mimeType)
        {
            var name = (rawName ?? "").Trim();
            foreach (var ch in System.IO.Path.GetInvalidFileNameChars())
                name = name.Replace(ch, '_');
            name = name.Replace('/', '_').Replace('\\', '_').Trim('.');

            if (string.IsNullOrWhiteSpace(name))
                name = "download_" + DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");

            if (!name.Contains('.') && !string.IsNullOrWhiteSpace(mimeType))
            {
                try
                {
                    var ext = MimeTypeMap.Singleton?.GetExtensionFromMimeType(mimeType);
                    if (!string.IsNullOrWhiteSpace(ext))
                        name += "." + ext;
                }
                catch { }
            }
            return name;
        }

        private sealed class ValueCallback : Java.Lang.Object, IValueCallback
        {
            private readonly Action _onDone;
            public ValueCallback(Action onDone) => _onDone = onDone;
            public void OnReceiveValue(Java.Lang.Object? value) => _onDone();
        }

        internal sealed class DownloadJsInterface : Java.Lang.Object
        {
            private readonly BrowserActivity _activity;
            public DownloadJsInterface(BrowserActivity activity) => _activity = activity;

            [JavascriptInterface]
            [Export("saveDataUrl")]
            public void SaveDataUrl(string? dataUrl, string? fileName, string? mimeType)
            {
                if (string.IsNullOrWhiteSpace(dataUrl)) return;
                _activity.SaveDataUrlToDownloads(dataUrl, fileName, mimeType);
            }

            [JavascriptInterface]
            [Export("onDownloadError")]
            public void OnDownloadError(string? message)
            {
                _activity.RunOnUiThread(() =>
                    Toast.MakeText(_activity, "Download failed: " + (message ?? "unknown error"), ToastLength.Short)?.Show());
            }
        }

        private sealed class BrowserDownloadListener : Java.Lang.Object, IDownloadListener
        {
            private readonly BrowserActivity _activity;
            private readonly BrowserTab _tab;

            public BrowserDownloadListener(BrowserActivity activity, BrowserTab tab)
            {
                _activity = activity;
                _tab = tab;
            }

            public void OnDownloadStart(string? url, string? userAgent, string? contentDisposition, string? mimetype, long contentLength)
            {
                if (string.IsNullOrWhiteSpace(url)) return;

                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    _activity.EnqueueHttpDownload(url, userAgent, contentDisposition, mimetype);
                    return;
                }

                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var name = URLUtil.GuessFileName(url, contentDisposition, mimetype);
                    _activity.SaveDataUrlToDownloads(url, name, mimetype);
                    return;
                }

                if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                {
                    var wv = _tab.WebView;
                    if (wv == null) return;
                    var guessedName = URLUtil.GuessFileName(url, contentDisposition, mimetype);
                    var jsUrl = Nip46Json.EscapeJsonString(url);
                    var jsName = Nip46Json.EscapeJsonString(guessedName ?? "");
                    var jsMime = Nip46Json.EscapeJsonString(mimetype ?? "");
                    var js = $$"""
(() => {
  const blobUrl = {{jsUrl}};
  const fileName = {{jsName}};
  const fallbackMime = {{jsMime}};
  fetch(blobUrl)
    .then(res => res.blob())
    .then(blob => {
      if (blob.size > 26214400) {
        window.{{DownloadJsObjectName}}?.onDownloadError('File too large (max 25 MB)');
        return;
      }
      const reader = new FileReader();
      reader.onloadend = () => {
        window.{{DownloadJsObjectName}}?.saveDataUrl(String(reader.result || ''), fileName, blob.type || fallbackMime);
      };
      reader.onerror = () => {
        window.{{DownloadJsObjectName}}?.onDownloadError('Failed to read blob');
      };
      reader.readAsDataURL(blob);
    })
    .catch(err => {
      window.{{DownloadJsObjectName}}?.onDownloadError(String(err && err.message ? err.message : err));
    });
})();
""";
                    wv.EvaluateJavascript(js, null);
                    return;
                }

                _activity.OpenExternally(url);
            }
        }

        private sealed class CancelListener : Java.Lang.Object, IDialogInterfaceOnCancelListener
        {
            private readonly Action _action;
            public CancelListener(Action action) => _action = action;
            public void OnCancel(IDialogInterface? dialog) => _action();
        }
    }
}
