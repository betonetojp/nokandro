using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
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
    public sealed class BrowserActivity : AppCompatActivity
    {
        public const string ExtraUrl = "extra_url";
        public const string ExtraStandalone = "extra_standalone";
        private const int FileChooserRequestCode = 4071;
        private const string DesktopUserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private WebView? _webView;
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
        private ImageButton? _btnHome;
        private ImageButton? _btnMenu;
        private View? _urlPillContainer;
        private ImageView? _urlLockIcon;
        private View? _urlNip07Dot;
        private TextView? _urlDomainText;
        private View? _homeNip07Dot;
        private TextView? _homeNip07Text;

        private Nip07Bridge? _nip07Bridge;
        private IValueCallback? _fileUploadCallback;
        private Bitmap? _currentFavicon;
        private string? _currentUrl;
        private string? _currentTitle;
        private string _mobileUserAgent = "";
        private bool _isLoading;
        private bool _isStandalone;
        private bool _showingHome = true;
        private bool _isDesktopMode;
        private bool _isDestroyed;
        private readonly HashSet<string> _activeNip07Origins = new(StringComparer.OrdinalIgnoreCase);

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.activity_browser);

            _isDesktopMode = BrowserBookmarkStore.IsDesktopMode(this);

            BindViews();
            ConfigureWebView();
            WireUiEvents();
            SetupBackNavigation();

            var initialUrl = ExtractSafeIntentUrl(Intent);
            _isStandalone = Intent?.GetBooleanExtra(ExtraStandalone, false) == true && !string.IsNullOrEmpty(initialUrl);

            if (!string.IsNullOrEmpty(initialUrl))
            {
                NavigateTo(initialUrl);
            }
            else
            {
                ShowHomeView();
            }
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            Intent = intent;
            var url = ExtractSafeIntentUrl(intent);
            if (!string.IsNullOrEmpty(url))
            {
                _isStandalone = intent?.GetBooleanExtra(ExtraStandalone, false) == true;
                NavigateTo(url);
            }
        }

        protected override void OnResume()
        {
            base.OnResume();
            try { _webView?.OnResume(); } catch { }
            UpdateNip07StatusIndicators();
            if (_showingHome)
                RefreshHomeContent();
        }

        protected override void OnPause()
        {
            try { _webView?.OnPause(); } catch { }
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
            try { _nip07Bridge?.Dispose(); } catch { }
            _nip07Bridge = null;
            try
            {
                if (_webView != null)
                {
                    _webView.StopLoading();
                    (_webView.Parent as ViewGroup)?.RemoveView(_webView);
                    _webView.Destroy();
                    _webView = null;
                }
            }
            catch { }
            base.OnDestroy();
        }

        private void BindViews()
        {
            _webView = FindViewById<WebView>(Resource.Id.browserWebView);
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
            _btnHome = FindViewById<ImageButton>(Resource.Id.btnHome);
            _btnMenu = FindViewById<ImageButton>(Resource.Id.btnMenu);
            _urlPillContainer = FindViewById<View>(Resource.Id.urlPillContainer);
            _urlLockIcon = FindViewById<ImageView>(Resource.Id.urlLockIcon);
            _urlNip07Dot = FindViewById<View>(Resource.Id.urlNip07Dot);
            _urlDomainText = FindViewById<TextView>(Resource.Id.urlDomainText);
            _homeNip07Dot = FindViewById<View>(Resource.Id.homeNip07Dot);
            _homeNip07Text = FindViewById<TextView>(Resource.Id.homeNip07Text);
        }

        private void ConfigureWebView()
        {
            if (_webView == null) return;

            var settings = _webView.Settings;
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

            var defaultUa = settings.UserAgentString ?? "";
            _mobileUserAgent = defaultUa.Replace("; wv", "", StringComparison.OrdinalIgnoreCase);
            settings.UserAgentString = _isDesktopMode ? DesktopUserAgent : _mobileUserAgent;

            try
            {
                var cookieMgr = CookieManager.Instance;
                cookieMgr?.SetAcceptCookie(true);
                cookieMgr?.SetAcceptThirdPartyCookies(_webView, true);
            }
            catch { }

            _nip07Bridge = new Nip07Bridge(
                this,
                _webView,
                ShowApprovalBottomSheetAsync,
                origin =>
                {
                    _activeNip07Origins.Add(origin);
                    RunOnUiThread(UpdateNip07StatusIndicators);
                });
            // Must attach before any LoadUrl call so document-start script runs before page scripts.
            _nip07Bridge.Attach();

            _webView.SetWebViewClient(new BrowserWebViewClient(this));
            _webView.SetWebChromeClient(new BrowserWebChromeClient(this));
        }

        private void WireUiEvents()
        {
            if (_btnBack != null)
            {
                _btnBack.Click += (s, e) =>
                {
                    if (_webView != null && !_showingHome && _webView.CanGoBack())
                        _webView.GoBack();
                    else if (!_showingHome && !_isStandalone)
                        ShowHomeView();
                };
            }

            if (_btnForward != null)
            {
                _btnForward.Click += (s, e) =>
                {
                    if (_webView != null && _webView.CanGoForward())
                    {
                        if (_showingHome) ShowWebView();
                        _webView.GoForward();
                    }
                };
            }

            if (_btnReloadStop != null)
            {
                _btnReloadStop.Click += (s, e) =>
                {
                    if (_showingHome || _webView == null) return;
                    if (_isLoading)
                        _webView.StopLoading();
                    else
                        _webView.Reload();
                };
            }

            if (_btnHome != null)
            {
                _btnHome.Click += (s, e) => ShowHomeView();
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
                    if (!_showingHome && !string.IsNullOrEmpty(_currentUrl))
                        ShowSitePermissionsDialog(_currentUrl);
                };
            }

            if (_urlLockIcon != null)
            {
                _urlLockIcon.Click += (s, e) =>
                {
                    if (!_showingHome && !string.IsNullOrEmpty(_currentUrl))
                        ShowSitePermissionsDialog(_currentUrl);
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
            if (!_showingHome && _webView != null && _webView.CanGoBack())
            {
                _webView.GoBack();
                return;
            }
            if (!_showingHome && !_isStandalone)
            {
                ShowHomeView();
                return;
            }
            Finish();
        }

        private void OpenUrlEditOverlay()
        {
            if (_urlEditOverlay == null || _urlEditInput == null) return;
            _urlEditOverlay.Visibility = ViewStates.Visible;
            _urlEditInput.Text = _showingHome ? "" : (_currentUrl ?? "");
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

        private void ShowHomeView()
        {
            _showingHome = true;
            if (_homeView != null) _homeView.Visibility = ViewStates.Visible;
            if (_webView != null) _webView.Visibility = ViewStates.Gone;
            if (_progressBar != null) _progressBar.Visibility = ViewStates.Invisible;
            if (_urlDomainText != null) _urlDomainText.Text = "Search or URL";
            if (_btnReloadStop != null) _btnReloadStop.Visibility = ViewStates.Gone;
            UpdateNavButtons();
            UpdateNip07StatusIndicators();
            RefreshHomeContent();
        }

        private void ShowWebView()
        {
            _showingHome = false;
            if (_homeView != null) _homeView.Visibility = ViewStates.Gone;
            if (_webView != null) _webView.Visibility = ViewStates.Visible;
            if (_btnReloadStop != null) _btnReloadStop.Visibility = ViewStates.Visible;
            UpdateNavButtons();
            UpdateNip07StatusIndicators();
        }

        private void NavigateFromUserInput(string? raw)
        {
            var normalized = NormalizeUserUrl(raw);
            if (normalized == null)
            {
                Toast.MakeText(this, "Enter a valid http(s) URL", ToastLength.Short)?.Show();
                return;
            }
            NavigateTo(normalized);
        }

        private void NavigateTo(string url)
        {
            if (_webView == null) return;
            _currentUrl = url;
            _currentTitle = null;
            _currentFavicon = null;
            UpdateUrlBarDisplay(url);
            ShowWebView();
            _webView.LoadUrl(url);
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
            var canBack = !_showingHome && ((_webView?.CanGoBack() ?? false) || !_isStandalone);
            var canForward = _webView?.CanGoForward() ?? false;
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
                var origin = _showingHome ? null : Nip07PermissionStore.NormalizeOrigin(_currentUrl);
                var originAuthorized = origin != null
                    && (_activeNip07Origins.Contains(origin) || Nip07PermissionStore.HasAnyGrantForOrigin(this, origin));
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
                        row!.AddView(tile);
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

            var iconIv = new ImageView(this)
            {
                Visibility = ViewStates.Gone
            };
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

            tile.Click += (s, e) => NavigateTo(item.Url);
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

            row.Click += (s, e) => NavigateTo(item.Url);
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
                    var view = LayoutInflater.From(this)!.Inflate(Resource.Layout.bottom_sheet_nip07_approval, null)!;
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
            var view = LayoutInflater.From(this)!.Inflate(Resource.Layout.bottom_sheet_browser_menu, null)!;
            sheet.SetContentView(view);
            MakeSheetBackgroundTransparent(sheet);

            var hasPage = !_showingHome && !string.IsNullOrEmpty(_currentUrl);
            var quickRow = view.FindViewById<View>(Resource.Id.menuQuickActionsRow);
            if (quickRow != null) quickRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;

            var addShortcutRow = view.FindViewById<View>(Resource.Id.menuAddShortcut);
            if (addShortcutRow != null) addShortcutRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;

            var permsRow = view.FindViewById<View>(Resource.Id.menuSitePermissions);
            if (permsRow != null) permsRow.Visibility = hasPage ? ViewStates.Visible : ViewStates.Gone;

            if (hasPage && _currentUrl != null)
            {
                var isBookmarked = BrowserBookmarkStore.IsBookmarked(this, _currentUrl);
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

                var permCount = Nip07PermissionStore.GetPermissionsForOrigin(this, _currentUrl).Count;
                var badge = view.FindViewById<TextView>(Resource.Id.menuSitePermissionsBadge);
                if (badge != null) badge.Text = permCount.ToString();

                view.FindViewById<View>(Resource.Id.menuQuickReload)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    _webView?.Reload();
                }));

                view.FindViewById<View>(Resource.Id.menuQuickBookmark)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    if (BrowserBookmarkStore.IsBookmarked(this, _currentUrl))
                    {
                        BrowserBookmarkStore.RemoveBookmark(this, _currentUrl);
                        Toast.MakeText(this, "Bookmark removed", ToastLength.Short)?.Show();
                    }
                    else
                    {
                        BrowserBookmarkStore.AddOrUpdateBookmark(this, _currentTitle, _currentUrl);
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
                            cm.PrimaryClip = ClipData.NewPlainText("URL", _currentUrl);
                            Toast.MakeText(this, "URL copied", ToastLength.Short)?.Show();
                        }
                    }
                    catch { }
                }));

                view.FindViewById<View>(Resource.Id.menuQuickExternal)?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    OpenExternally(_currentUrl);
                }));

                addShortcutRow?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    PromptPinShortcut(_currentUrl, _currentTitle);
                }));

                permsRow?.SetOnClickListener(new ClickListener(() =>
                {
                    sheet.Dismiss();
                    ShowSitePermissionsDialog(_currentUrl);
                }));
            }

            var desktopSw = view.FindViewById<Switch>(Resource.Id.menuDesktopSwitch);
            if (desktopSw != null)
            {
                desktopSw.Checked = _isDesktopMode;
                desktopSw.CheckedChange += (s, e) =>
                {
                    _isDesktopMode = e.IsChecked;
                    BrowserBookmarkStore.SetDesktopMode(this, _isDesktopMode);
                    if (_webView != null)
                    {
                        _webView.Settings.UserAgentString = _isDesktopMode ? DesktopUserAgent : _mobileUserAgent;
                        if (!_showingHome) _webView.Reload();
                    }
                };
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

        private void PromptPinShortcut(string url, string? pageTitle)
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
                    _ = PinShortcutAsync(url, label);
                })
                .SetNegativeButton("Cancel", (_, _) => { })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private async Task PinShortcutAsync(string url, string label)
        {
            try
            {
                Bitmap? bmp = null;
                if (_currentFavicon != null && !_currentFavicon.IsRecycled
                    && _currentFavicon.Width >= 32 && _currentFavicon.Height >= 32)
                {
                    bmp = _currentFavicon;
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
                    _activeNip07Origins.Remove(origin);
                    UpdateNip07StatusIndicators();
                    Toast.MakeText(this, $"Revoked permissions for {host}", ToastLength.Short)?.Show();
                })
                .Create();
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private void ConfirmClearBrowsingData()
        {
            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle("Clear browsing data")
                .SetMessage("Clear cookies, cache, site storage, and recent history? Saved bookmarks and NIP-07 permissions will be kept.")
                .SetPositiveButton("Clear", (_, _) =>
                {
                    try
                    {
                        CookieManager.Instance?.RemoveAllCookies(null);
                        CookieManager.Instance?.Flush();
                        WebStorage.Instance?.DeleteAllData();
                        _webView?.ClearCache(true);
                        _webView?.ClearHistory();
                        BrowserBookmarkStore.ClearHistory(this);
                        if (_showingHome) RefreshHomeContent();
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
            public BrowserWebViewClient(BrowserActivity activity) => _activity = activity;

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
                _activity._isLoading = true;
                _activity._currentUrl = url;
                _activity.UpdateUrlBarDisplay(url);
                _activity.UpdateNip07StatusIndicators();
                _activity.UpdateNavButtons();
                _activity._nip07Bridge?.InjectFallbackIfNeeded();
                if (_activity._btnReloadStop != null)
                    _activity._btnReloadStop.SetImageResource(Resource.Drawable.ic_browser_close);
                if (_activity._progressBar != null && !_activity._showingHome)
                    _activity._progressBar.Visibility = ViewStates.Visible;
            }

            public override void OnPageFinished(WebView? view, string? url)
            {
                base.OnPageFinished(view, url);
                _activity._isLoading = false;
                if (!string.IsNullOrEmpty(url))
                {
                    _activity._currentUrl = url;
                    _activity.UpdateUrlBarDisplay(url);
                    BrowserBookmarkStore.RecordVisit(_activity, view?.Title, url);
                }
                _activity._currentTitle = view?.Title;
                _activity.UpdateNip07StatusIndicators();
                _activity.UpdateNavButtons();
                _activity._nip07Bridge?.InjectFallbackIfNeeded();
                if (_activity._btnReloadStop != null)
                    _activity._btnReloadStop.SetImageResource(Resource.Drawable.ic_browser_refresh);
                if (_activity._progressBar != null)
                    _activity._progressBar.Visibility = ViewStates.Invisible;
            }

            public override void DoUpdateVisitedHistory(WebView? view, string? url, bool isReload)
            {
                base.DoUpdateVisitedHistory(view, url, isReload);
                if (!string.IsNullOrEmpty(url) && !isReload)
                {
                    _activity._currentUrl = url;
                    _activity.UpdateUrlBarDisplay(url);
                    _activity.UpdateNip07StatusIndicators();
                }
                _activity.UpdateNavButtons();
            }
        }

        private sealed class BrowserWebChromeClient : WebChromeClient
        {
            private readonly BrowserActivity _activity;
            public BrowserWebChromeClient(BrowserActivity activity) => _activity = activity;

            public override void OnProgressChanged(WebView? view, int newProgress)
            {
                base.OnProgressChanged(view, newProgress);
                if (_activity._progressBar == null || _activity._showingHome) return;
                _activity._progressBar.Progress = newProgress;
                _activity._progressBar.Visibility = newProgress >= 100 ? ViewStates.Invisible : ViewStates.Visible;
            }

            public override void OnReceivedTitle(WebView? view, string? title)
            {
                base.OnReceivedTitle(view, title);
                _activity._currentTitle = title;
                if (!string.IsNullOrWhiteSpace(_activity._currentUrl) && !string.IsNullOrWhiteSpace(title))
                {
                    BrowserBookmarkStore.RecordVisit(_activity, title, _activity._currentUrl);
                }
            }

            public override void OnReceivedIcon(WebView? view, Bitmap? icon)
            {
                base.OnReceivedIcon(view, icon);
                if (icon != null && !icon.IsRecycled)
                {
                    _activity._currentFavicon = icon;
                    ClientIconLoader.CacheWebViewIcon(_activity, view?.Url ?? _activity._currentUrl, icon);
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

        private sealed class CancelListener : Java.Lang.Object, IDialogInterfaceOnCancelListener
        {
            private readonly Action _action;
            public CancelListener(Action action) => _action = action;
            public void OnCancel(IDialogInterface? dialog) => _action();
        }
    }
}
