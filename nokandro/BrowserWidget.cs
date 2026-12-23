using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace nokandro
{
    [BroadcastReceiver(Label = "Nostr Browser", Exported = true)]
    [IntentFilter(new string[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
    [MetaData("android.appwidget.provider", Resource = "@xml/widget_browser_info")]
    public sealed class BrowserWidget : AppWidgetProvider
    {
        public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
        {
            if (context == null || appWidgetManager == null || appWidgetIds == null) return;
            foreach (var widgetId in appWidgetIds)
            {
                UpdateWidget(context, appWidgetManager, widgetId);
            }
        }

        public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? appWidgetManager, int appWidgetId, Bundle? newOptions)
        {
            base.OnAppWidgetOptionsChanged(context, appWidgetManager, appWidgetId, newOptions);
            if (context == null || appWidgetManager == null) return;
            UpdateWidget(context, appWidgetManager, appWidgetId, newOptions);
        }

        private static void UpdateWidget(Context context, AppWidgetManager appWidgetManager, int widgetId, Bundle? options = null)
        {
            try
            {
                var remoteViews = new RemoteViews(context.PackageName, Resource.Layout.widget_browser);

                var opts = options ?? appWidgetManager.GetAppWidgetOptions(widgetId);
                var minWidth = opts?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth, 0) ?? 0;
                var compact = minWidth > 0 && minWidth < 100;
                remoteViews.SetViewVisibility(Resource.Id.widgetBrowserLabel, compact ? ViewStates.Gone : ViewStates.Visible);

                var launchIntent = new Intent(context, typeof(BrowserActivity));
                launchIntent.SetAction(BrowserActivity.ActionOpenBrowser);
                launchIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
                var pendingIntent = PendingIntent.GetActivity(
                    context,
                    3071,
                    launchIntent,
                    PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                remoteViews.SetOnClickPendingIntent(Resource.Id.widgetBrowserRoot, pendingIntent);

                appWidgetManager.UpdateAppWidget(widgetId, remoteViews);
            }
            catch { }
        }
    }
}
