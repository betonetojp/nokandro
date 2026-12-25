using System;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace nokandro
{
    [BroadcastReceiver(Label = "Nostr Live Note", Exported = true)]
    [IntentFilter(new string[] {
        "android.appwidget.action.APPWIDGET_UPDATE",
        "nokandro.ACTION_UPDATE_LIVE_NOTE",
        "nokandro.ACTION_UPDATE_WIDGET",
        "nokandro.ACTION_TOGGLE_TTS",
        "nokandro.ACTION_TOGGLE_OFF_TIMER",
        "nokandro.ACTION_REACT_STAR",
        "nokandro.ACTION_PREV_NOTE",
        "nokandro.ACTION_NEXT_NOTE",
        "nokandro.ACTION_FIRST_NOTE",
        "nokandro.ACTION_LAST_NOTE",
        "nokandro.ACTION_NOOP",
        "nokandro.ACTION_TOGGLE_SERVICE"
    })]
    [MetaData("android.appwidget.provider", Resource = "@xml/widget_live_note_info")]
    public class LiveNoteWidget : AppWidgetProvider
    {
        public const string ACTION_UPDATE_LIVE_NOTE = "nokandro.ACTION_UPDATE_LIVE_NOTE";
        public const string ACTION_UPDATE_WIDGET = "nokandro.ACTION_UPDATE_WIDGET";
        public const string ACTION_TOGGLE_TTS = "nokandro.ACTION_TOGGLE_TTS";
        public const string ACTION_TOGGLE_OFF_TIMER = "nokandro.ACTION_TOGGLE_OFF_TIMER";
        public const string ACTION_REACT_STAR = "nokandro.ACTION_REACT_STAR";
        public const string ACTION_PREV_NOTE = "nokandro.ACTION_PREV_NOTE";
        public const string ACTION_NEXT_NOTE = "nokandro.ACTION_NEXT_NOTE";
        public const string ACTION_FIRST_NOTE = "nokandro.ACTION_FIRST_NOTE";
        public const string ACTION_LAST_NOTE = "nokandro.ACTION_LAST_NOTE";
        public const string ACTION_NOOP = "nokandro.ACTION_NOOP";
        public const string ACTION_TOGGLE_SERVICE = "nokandro.ACTION_TOGGLE_SERVICE";

        public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
        {
            if (context == null || appWidgetManager == null || appWidgetIds == null) return;
            UpdateAllWidgets(context, appWidgetManager, appWidgetIds);
        }

        public override void OnReceive(Context? context, Intent? intent)
        {
            base.OnReceive(context, intent);
            if (context == null || intent == null) return;

            var action = intent.Action;
            if (string.IsNullOrEmpty(action)) return;

            var mgr = AppWidgetManager.GetInstance(context);
            var ids = mgr?.GetAppWidgetIds(new ComponentName(context, Java.Lang.Class.FromType(typeof(LiveNoteWidget))));
            if (mgr == null || ids == null || ids.Length == 0) return;

            if (ACTION_UPDATE_LIVE_NOTE.Equals(action) || ACTION_UPDATE_WIDGET.Equals(action) || Intent.ActionBootCompleted?.Equals(action) == true)
            {
                UpdateAllWidgets(context, mgr, ids);
            }
            else if (ACTION_PREV_NOTE.Equals(action))
            {
                LiveNoteStore.StepPrev(context);
                UpdateAllWidgets(context, mgr, ids);
            }
            else if (ACTION_NEXT_NOTE.Equals(action))
            {
                LiveNoteStore.StepNext(context);
                UpdateAllWidgets(context, mgr, ids);
            }
            else if (ACTION_FIRST_NOTE.Equals(action))
            {
                LiveNoteStore.StepFirst(context);
                UpdateAllWidgets(context, mgr, ids);
            }
            else if (ACTION_LAST_NOTE.Equals(action))
            {
                LiveNoteStore.StepLast(context);
                UpdateAllWidgets(context, mgr, ids);
            }
            else if (ACTION_NOOP.Equals(action))
            {
                // No-op: prevents launcher from launching main activity on background/bottom tap
                return;
            }
            else if (ACTION_REACT_STAR.Equals(action))
            {
                var eventId = intent.GetStringExtra("eventId");
                var authorPubkey = intent.GetStringExtra("authorPubkey");
                if (!string.IsNullOrEmpty(eventId) && !string.IsNullOrEmpty(authorPubkey))
                {
                    if (LiveNoteStore.IsReacted(context, eventId))
                    {
                        ShowToast(context, "Already reacted to this post");
                        return;
                    }

                    LiveNoteStore.MarkReacted(context, eventId);
                    UpdateAllWidgets(context, mgr, ids);
                    TimelineWidget.UpdateAllWidgets(context, notifyDataChanged: true);

                    Task.Run(async () =>
                    {
                        await SendReactionAsync(context, eventId, authorPubkey);
                    });
                }
            }
            else if (ACTION_TOGGLE_TTS.Equals(action))
            {
                if (NostrService.IsRunning)
                {
                    var ttsIntent = new Intent(context, typeof(NostrService));
                    ttsIntent.SetAction(NostrService.ACTION_TOGGLE_TTS);
                    context.StartService(ttsIntent);
                }
                else
                {
                    var p = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
                    var cur = p?.GetBoolean("pref_enable_tts", true) ?? true;
                    var ep = p?.Edit();
                    if (ep != null) { ep.PutBoolean("pref_enable_tts", !cur); ep.Apply(); }
                    UpdateAllWidgets(context, mgr, ids);
                }
            }
            else if (ACTION_TOGGLE_OFF_TIMER.Equals(action))
            {
                if (NostrService.IsRunning)
                {
                    var timerIntent = new Intent(context, typeof(NostrService));
                    timerIntent.SetAction(NostrService.ACTION_TOGGLE_OFF_TIMER);
                    context.StartService(timerIntent);
                }
                else
                {
                    var p = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
                    var cur = p?.GetBoolean("pref_off_timer_enabled", false) ?? false;
                    var ep = p?.Edit();
                    if (ep != null) { ep.PutBoolean("pref_off_timer_enabled", !cur); ep.Apply(); }
                    UpdateAllWidgets(context, mgr, ids);
                }
            }
            else if (ACTION_TOGGLE_SERVICE.Equals(action))
            {
                ToggleService(context);
                UpdateAllWidgets(context, mgr, ids);
            }
        }

        public static void UpdateAllWidgets(Context context)
        {
            try
            {
                var mgr = AppWidgetManager.GetInstance(context);
                var ids = mgr?.GetAppWidgetIds(new ComponentName(context, Java.Lang.Class.FromType(typeof(LiveNoteWidget))));
                if (mgr != null && ids != null && ids.Length > 0)
                {
                    UpdateAllWidgets(context, mgr, ids);
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("LiveNoteWidget", $"UpdateAllWidgets failed: {ex.Message}");
            }
        }

        private static void UpdateAllWidgets(Context context, AppWidgetManager appWidgetManager, int[] appWidgetIds)
        {
            var density = context.Resources?.DisplayMetrics?.Density ?? 2.0f;
            var prefs = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
            var relayUrl = prefs?.GetString("pref_relay", "wss://relay-jp.nostr.wirednet.jp/");

            var openInBrowser = true;
            var widgetClientUrl = SettingsRepository.DEFAULT_WIDGET_CLIENT_URL;
            try
            {
                var settings = new SettingsRepository(context);
                openInBrowser = settings.WidgetOpenInBrowser;
                widgetClientUrl = settings.WidgetClientUrl;
            }
            catch { }

            var currentPost = LiveNoteStore.GetCurrentPost(context);

            bool isTts = NostrService.IsRunning
                ? NostrService.IsTtsEnabled
                : (prefs?.GetBoolean("pref_enable_tts", true) ?? true);

            bool isOffTimer = NostrService.IsRunning
                ? NostrService.IsOffTimerActive
                : (prefs?.GetBoolean("pref_off_timer_enabled", false) ?? false);

            foreach (var widgetId in appWidgetIds)
            {
                var remoteViews = new RemoteViews(context.PackageName, Resource.Layout.widget_live_note);

                // 1. App branding & Service Toggle (Icon)
                var intentToggle = new Intent(context, typeof(LiveNoteWidget));
                intentToggle.SetAction(ACTION_TOGGLE_SERVICE);
                var pendingIntentToggle = PendingIntent.GetBroadcast(context, 10, intentToggle, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAppIcon, pendingIntentToggle);

                // Update Icon color based on whether service is running (post retrieval on/off)
                if (NostrService.IsRunning)
                {
                    remoteViews.SetImageViewResource(Resource.Id.liveNoteAppIcon, Resource.Mipmap.ic_launcher);
                }
                else
                {
                    var grayIcon = WidgetIconHelper.GetGrayscaleLauncherIcon(context);
                    if (grayIcon != null)
                    {
                        remoteViews.SetImageViewBitmap(Resource.Id.liveNoteAppIcon, grayIcon);
                    }
                    else
                    {
                        remoteViews.SetImageViewResource(Resource.Id.liveNoteAppIcon, Resource.Mipmap.ic_launcher);
                    }
                }

                // Title click opens Main App
                var intentApp = new Intent(context, typeof(MainActivity));
                intentApp.SetFlags(ActivityFlags.NewTask);
                var pendingIntentApp = PendingIntent.GetActivity(context, 11, intentApp, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAppTitle, pendingIntentApp);

                // TTS & Timer Toggle buttons beside app title (only visible while service is running)
                if (NostrService.IsRunning)
                {
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteTtsBtn, ViewStates.Visible);
                    remoteViews.SetTextViewText(Resource.Id.liveNoteTtsBtn, isTts ? "TTS" : "Muted");
                    try
                    {
                        var ttsColor = isTts
                            ? new Android.Graphics.Color(context.GetColor(Resource.Color.primary))
                            : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                        remoteViews.SetTextColor(Resource.Id.liveNoteTtsBtn, ttsColor);
                    }
                    catch { }

                    var intentTts = new Intent(context, typeof(LiveNoteWidget));
                    intentTts.SetAction(ACTION_TOGGLE_TTS);
                    var piTts = PendingIntent.GetBroadcast(context, 15, intentTts, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                    remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTtsBtn, piTts);

                    remoteViews.SetViewVisibility(Resource.Id.liveNoteTimerBtn, ViewStates.Visible);
                    remoteViews.SetTextViewText(Resource.Id.liveNoteTimerBtn, "Timer");
                    try
                    {
                        var timerColor = isOffTimer
                            ? new Android.Graphics.Color(context.GetColor(Resource.Color.primary))
                            : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                        remoteViews.SetTextColor(Resource.Id.liveNoteTimerBtn, timerColor);
                    }
                    catch { }

                    var intentTimer = new Intent(context, typeof(LiveNoteWidget));
                    intentTimer.SetAction(ACTION_TOGGLE_OFF_TIMER);
                    var piTimer = PendingIntent.GetBroadcast(context, 19, intentTimer, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                    remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTimerBtn, piTimer);
                }
                else
                {
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteTtsBtn, ViewStates.Gone);
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteTimerBtn, ViewStates.Gone);
                }

                // 2. Quick Post Launch
                var intentQuickPost = new Intent(context, typeof(QuickPostActivity));
                intentQuickPost.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask);
                var pendingIntentQuickPost = PendingIntent.GetActivity(context, 12, intentQuickPost, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteQuickPostBtn, pendingIntentQuickPost);

                // 3. Navigation Controls (« / ‹ / › / ») and Content Area Left/Right Touch Targets
                var intentFirst = new Intent(context, typeof(LiveNoteWidget));
                intentFirst.SetAction(ACTION_FIRST_NOTE);
                var piFirst = PendingIntent.GetBroadcast(context, 16, intentFirst, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteFirstBtn, piFirst);

                var intentPrev = new Intent(context, typeof(LiveNoteWidget));
                intentPrev.SetAction(ACTION_PREV_NOTE);
                var piPrev = PendingIntent.GetBroadcast(context, 13, intentPrev, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNotePrevBtn, piPrev);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTouchPrev, piPrev);

                var intentNext = new Intent(context, typeof(LiveNoteWidget));
                intentNext.SetAction(ACTION_NEXT_NOTE);
                var piNext = PendingIntent.GetBroadcast(context, 14, intentNext, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteNextBtn, piNext);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTouchNext, piNext);

                var intentLast = new Intent(context, typeof(LiveNoteWidget));
                intentLast.SetAction(ACTION_LAST_NOTE);
                var piLast = PendingIntent.GetBroadcast(context, 17, intentLast, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteLastBtn, piLast);

                // Prevent accidental launcher activation on bottom bar / timestamp / nav index tap
                var intentNoop = new Intent(context, typeof(LiveNoteWidget));
                intentNoop.SetAction(ACTION_NOOP);
                var piNoop = PendingIntent.GetBroadcast(context, 18, intentNoop, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteBottomBar, piNoop);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTimeContainer, piNoop);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteTime, piNoop);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteNavContainer, piNoop);
                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteNavIndex, piNoop);

                if (currentPost != null)
                {
                    // Avatar & Petname Pill composite
                    var avatarBmp = LiveNoteAvatarHelper.GetOrCreateAvatar(context, currentPost.Pubkey, currentPost.Petname, density);
                    if (avatarBmp != null)
                    {
                        remoteViews.SetImageViewBitmap(Resource.Id.liveNoteAvatar, avatarBmp);
                    }

                    // Avatar tap -> open author profile in nokakoi
                    var normPubkey = !string.IsNullOrEmpty(currentPost.Pubkey)
                        ? NostrKeyDecoder.NormalizeHexPubkey(currentPost.Pubkey)
                        : null;
                    if (!string.IsNullOrEmpty(normPubkey))
                    {
                        try
                        {
                            var npub = NostrKeyDecoder.EncodeHexToNpub(normPubkey);
                            if (!string.IsNullOrEmpty(npub))
                            {
                                var profileUrl = SettingsRepository.BuildWidgetLinkUrl(widgetClientUrl, npub);
                                var profileIntent = BrowserActivity.CreateOpenUrlIntent(context, profileUrl, openInBrowser, isStandalone: false);
                                var piProfile = PendingIntent.GetActivity(context, 300 + widgetId, profileIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAvatar, piProfile);
                            }
                            else
                            {
                                remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAvatar, piNoop);
                            }
                        }
                        catch
                        {
                            remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAvatar, piNoop);
                        }
                    }
                    else
                    {
                        remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAvatar, piNoop);
                    }

                    // Trigger avatar download in background if not yet cached
                    LiveNoteAvatarHelper.TriggerAvatarDownloadIfNeeded(context, currentPost.Pubkey, relayUrl, () =>
                    {
                        UpdateAllWidgets(context);
                    });

                    // Text & Navigation
                    var displayText = NostrContentFormatter.FormatForWidget(
                        currentPost.Content,
                        currentPost.Kind,
                        pub => PetnameStore.TryGet(context, pub));
                    remoteViews.SetTextViewText(Resource.Id.liveNoteText, displayText);
                    try
                    {
                        var textColor = NostrService.IsRunning
                            ? new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface))
                            : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                        remoteViews.SetTextColor(Resource.Id.liveNoteText, textColor);

                        var metaColor = new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                        remoteViews.SetTextColor(Resource.Id.liveNoteTime, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNoteNavIndex, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNoteFirstBtn, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNotePrevBtn, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNoteNextBtn, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNoteLastBtn, metaColor);
                        remoteViews.SetTextColor(Resource.Id.liveNoteQuickPostBtn, metaColor);
                    }
                    catch { }

                    var count = LiveNoteStore.Count;
                    var displayNum = count > 0 ? (count - LiveNoteStore.CurrentIndex) : 0;
                    remoteViews.SetTextViewText(Resource.Id.liveNoteNavIndex, $"{displayNum}/{count}");

                    // Relative timestamp
                    var elapsed = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - currentPost.CreatedAt;
                    var timeStr = elapsed < 60 ? "Just now" : elapsed < 3600 ? $"{elapsed / 60}m ago" : $"{elapsed / 3600}h ago";
                    remoteViews.SetTextViewText(Resource.Id.liveNoteTime, timeStr);

                    // Open in configured client/browser Button
                    var effectiveRelay = !string.IsNullOrWhiteSpace(currentPost.Relay) ? currentPost.Relay : relayUrl;
                    var postKind = currentPost.Kind > 0 ? currentPost.Kind : 1;
                    var bech32Ref = NostrKeyDecoder.EncodeNevent(currentPost.Id, effectiveRelay, currentPost.Pubkey, postKind)
                        ?? NostrKeyDecoder.EncodeHexToNote(currentPost.Id);

                    if (!string.IsNullOrEmpty(bech32Ref))
                    {
                        remoteViews.SetViewVisibility(Resource.Id.liveNoteOpenBtn, ViewStates.Visible);
                        try
                        {
                            var openColor = NostrService.IsRunning
                                ? new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface))
                                : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                            remoteViews.SetTextColor(Resource.Id.liveNoteOpenBtn, openColor);
                        }
                        catch { }

                        var openUrl = SettingsRepository.BuildWidgetLinkUrl(widgetClientUrl, bech32Ref);
                        var openIntent = BrowserActivity.CreateOpenUrlIntent(context, openUrl, openInBrowser, isStandalone: false);
                        var piOpen = PendingIntent.GetActivity(context, 200 + widgetId, openIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                        remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteOpenBtn, piOpen);
                    }
                    else
                    {
                        remoteViews.SetViewVisibility(Resource.Id.liveNoteOpenBtn, ViewStates.Gone);
                    }

                    // Star Reaction Button
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteStarBtn, ViewStates.Visible);
                    if (currentPost.IsReacted)
                    {
                        remoteViews.SetTextViewText(Resource.Id.liveNoteStarBtn, "★ Reacted");
                        try
                        {
                            var goldColor = new Android.Graphics.Color(context.GetColor(Resource.Color.update_available));
                            remoteViews.SetTextColor(Resource.Id.liveNoteStarBtn, goldColor);
                        }
                        catch { }
                    }
                    else
                    {
                        remoteViews.SetTextViewText(Resource.Id.liveNoteStarBtn, "☆ React");
                        try
                        {
                            var starColor = NostrService.IsRunning
                                ? new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface))
                                : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                            remoteViews.SetTextColor(Resource.Id.liveNoteStarBtn, starColor);
                        }
                        catch { }
                    }

                    var reactIntent = new Intent(context, typeof(LiveNoteWidget));
                    reactIntent.SetAction(ACTION_REACT_STAR);
                    reactIntent.PutExtra("eventId", currentPost.Id);
                    reactIntent.PutExtra("authorPubkey", currentPost.Pubkey);
                    var piReact = PendingIntent.GetBroadcast(context, 100 + widgetId, reactIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                    remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteStarBtn, piReact);
                }
                else
                {
                    // Placeholder state
                    remoteViews.SetImageViewResource(Resource.Id.liveNoteAvatar, Resource.Mipmap.ic_launcher);
                    remoteViews.SetOnClickPendingIntent(Resource.Id.liveNoteAvatar, piNoop);
                    remoteViews.SetTextViewText(Resource.Id.liveNoteText, NostrService.IsRunning ? "Listening for posts on Nostr..." : "nokandro service is stopped");
                    try
                    {
                        var textColor = NostrService.IsRunning
                            ? new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface))
                            : new Android.Graphics.Color(context.GetColor(Resource.Color.on_surface_variant));
                        remoteViews.SetTextColor(Resource.Id.liveNoteText, textColor);
                    }
                    catch { }
                    remoteViews.SetTextViewText(Resource.Id.liveNoteNavIndex, "");
                    remoteViews.SetTextViewText(Resource.Id.liveNoteTime, "");
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteOpenBtn, ViewStates.Gone);
                    remoteViews.SetViewVisibility(Resource.Id.liveNoteStarBtn, ViewStates.Gone);
                }

                appWidgetManager.UpdateAppWidget(widgetId, remoteViews);
            }
        }

        internal static void ToggleService(Context context)
        {
            if (NostrService.IsRunning)
            {
                var stopIntent = new Intent(context, typeof(NostrService));
                stopIntent.SetAction("STOP");
                context.StartService(stopIntent);
            }
            else
            {
                var startIntent = new Intent(context, typeof(NostrService));
                var prefs = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
                if (prefs != null)
                {
                    var relay = prefs.GetString("pref_relay", "wss://relay-jp.nostr.wirednet.jp/");
                    var npub = prefs.GetString("pref_npub", "");
                    var nsec = SecurePreferences.GetNsec(context);
                    var allowOthers = prefs.GetBoolean("pref_allow_others", false);
                    var voiceFollowed = prefs.GetString("pref_voice_followed", null);
                    var voiceOther = prefs.GetString("pref_voice_other", null);
                    var speechRate = prefs.GetFloat("pref_speech_rate", 1.0f);
                    var musicStatus = prefs.GetBoolean("pref_music_status", false);
                    var enableTts = prefs.GetBoolean("pref_enable_tts", true);
                    var autoStop = prefs.GetBoolean("pref_auto_stop", true);
                    var skipContentWarning = prefs.GetBoolean("pref_skip_cw", false);
                    var speakReaction = prefs.GetBoolean("pref_speak_reaction", true);
                    var speakPetname = prefs.GetBoolean("pref_speak_petname", false);
                    var truncateLen = prefs.GetInt("pref_truncate_len", 50);
                    var truncateEllipsis = prefs.GetString("pref_truncate_ellipsis", " ...");

                    startIntent.PutExtra("relay", relay);
                    startIntent.PutExtra("npub", npub);
                    startIntent.PutExtra("nsec", nsec);
                    startIntent.PutExtra("allowOthers", allowOthers);
                    startIntent.PutExtra("voiceFollowed", voiceFollowed);
                    startIntent.PutExtra("voiceOther", voiceOther);
                    startIntent.PutExtra("speechRate", speechRate);
                    startIntent.PutExtra("enableMusicStatus", musicStatus);
                    startIntent.PutExtra("enableTts", enableTts);
                    startIntent.PutExtra("autoStop", autoStop);
                    startIntent.PutExtra("skipContentWarning", skipContentWarning);
                    startIntent.PutExtra("speakReaction", speakReaction);
                    startIntent.PutExtra("speakPetname", speakPetname);
                    startIntent.PutExtra("truncateLen", truncateLen);
                    startIntent.PutExtra("truncateEllipsis", truncateEllipsis);

                    var offTimerEnabled = prefs.GetBoolean("pref_off_timer_enabled", false);
                    var offTimerMinutes = prefs.GetInt("pref_off_timer_minutes", 60);
                    startIntent.PutExtra("offTimerMinutes", offTimerEnabled ? offTimerMinutes : 0);
                    startIntent.PutExtra("offTimerDisableOnEnd", prefs.GetBoolean("pref_off_timer_disable_on_end", false));

                    if (!string.IsNullOrEmpty(npub) || !string.IsNullOrEmpty(nsec))
                    {
                        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                            context.StartForegroundService(startIntent);
                        else
                            context.StartService(startIntent);
                    }
                    else
                    {
                        Toast.MakeText(context, "Please configure in app first", ToastLength.Short)?.Show();
                        var appIntent = new Intent(context, typeof(MainActivity));
                        appIntent.SetFlags(ActivityFlags.NewTask);
                        context.StartActivity(appIntent);
                    }
                }
            }
        }

        internal static async Task SendReactionAsync(Context context, string eventId, string authorPubkey)
        {
            var nsec = SecurePreferences.GetNsec(context);
            if (string.IsNullOrEmpty(nsec))
            {
                ShowToast(context, "Please set nsec in nokandro first");
                return;
            }

            byte[]? privKey = null;
            try
            {
                var (hrp, data) = NostrKeyDecoder.Bech32Decode(nsec);
                if (hrp == "nsec" && data != null)
                {
                    privKey = NostrKeyDecoder.ConvertBits(data, 5, 8, false);
                }
            }
            catch { }

            if (privKey == null || privKey.Length != 32)
            {
                ShowToast(context, "Invalid nsec configuration");
                return;
            }

            var prefs = context.GetSharedPreferences("nokandro_prefs", FileCreationMode.Private);
            var relay = prefs?.GetString("pref_relay", "wss://relay-jp.nostr.wirednet.jp/");

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(relay ?? "wss://yabu.me"), cts.Token).ConfigureAwait(false);

                var pubkeyBytes = NostrCrypto.GetPublicKey(privKey);
                var pubkeyHex = BitConverter.ToString(pubkeyBytes).Replace("-", "").ToLowerInvariant();
                var createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                var contentJson = "\"+ \"".Trim(); // "+"
                contentJson = "\"+\"";
                var tagsJson = $"[[\"e\",\"{eventId}\"],[\"p\",\"{authorPubkey}\"],[\"k\",\"1\"]]";
                var rawEvent = $"[0,\"{pubkeyHex}\",{createdAt},7,{tagsJson},{contentJson}]";

                using var sha = SHA256.Create();
                var eventIdBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(rawEvent));
                var sigBytes = NostrCrypto.Sign(eventIdBytes, privKey);
                var idHex = BitConverter.ToString(eventIdBytes).Replace("-", "").ToLowerInvariant();
                var sigHex = BitConverter.ToString(sigBytes).Replace("-", "").ToLowerInvariant();

                var signedJson = $"{{\"kind\":7,\"created_at\":{createdAt},\"tags\":{tagsJson},\"content\":{contentJson},\"pubkey\":\"{pubkeyHex}\",\"id\":\"{idHex}\",\"sig\":\"{sigHex}\"}}";
                var msg = $"[\"EVENT\",{signedJson}]";

                await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg)), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);

                try
                {
                    var buffer = new byte[4096];
                    await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                }
                catch { }

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bye", cts.Token).ConfigureAwait(false);

                ShowToast(context, "Reacted (+)");
            }
            catch (Exception ex)
            {
                ShowToast(context, "Reaction failed: " + ex.Message);
            }
        }

        internal static void ShowToast(Context context, string message)
        {
            try
            {
                var mainHandler = new Handler(Looper.MainLooper!);
                mainHandler.Post(() =>
                {
                    Toast.MakeText(context, message, ToastLength.Short)?.Show();
                });
            }
            catch { }
        }
    }
}
