using Android.App;
using Android.Content;
using Android.OS;

namespace nokandro
{
    /// <summary>
    /// Separate-affinity trampoline for static app shortcuts so Android's
    /// FLAG_ACTIVITY_CLEAR_TASK never clears BrowserActivity's live task or tabs.
    /// </summary>
    [Activity(
        Exported = true,
        Theme = "@style/AppTheme.TranslucentDialog",
        TaskAffinity = "com.nokakoi.nokandro.shortcut_trampoline",
        ExcludeFromRecents = true,
        NoHistory = true)]
    [IntentFilter(new[] { ActionOpenBrowserShortcut }, Categories = new[] { Intent.CategoryDefault })]
    public sealed class BrowserShortcutActivity : Activity
    {
        public const string ActionOpenBrowserShortcut = "com.nokakoi.nokandro.ACTION_OPEN_BROWSER_SHORTCUT";

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            try
            {
                var launchIntent = new Intent(this, typeof(BrowserActivity));
                launchIntent.SetAction(BrowserActivity.ActionOpenBrowser);
                launchIntent.SetFlags(Android.Content.ActivityFlags.NewTask | Android.Content.ActivityFlags.SingleTop);
                StartActivity(launchIntent);
            }
            catch { }

            Finish();
#pragma warning disable CA1422
            OverridePendingTransition(0, 0);
#pragma warning restore CA1422
        }
    }
}
