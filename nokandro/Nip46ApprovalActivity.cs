using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace nokandro
{
    [Activity(
        Label = "NIP-46 Approval",
        Exported = false,
        ExcludeFromRecents = true,
        TaskAffinity = "",
        LaunchMode = Android.Content.PM.LaunchMode.SingleTop,
        Theme = "@style/AppTheme.TranslucentDialog")]
    public sealed class Nip46ApprovalActivity : Activity
    {
        public const string ExtraRequestId = "nip46_request_id";

        private string? _requestId;
        private Nip46ApprovalRequest? _request;
        private Action<Nip46ApprovalDecision>? _resolvedHandler;
        private AndroidX.AppCompat.App.AlertDialog? _dialog;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            HandleIntent(Intent);
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            Intent = intent;
            HandleIntent(intent);
        }

        private void HandleIntent(Intent? intent)
        {
            CleanupCurrent();

            _requestId = intent?.GetStringExtra(ExtraRequestId);
            var req = Nip46SensitiveKindGuard.TryGetPending(_requestId);
            if (req == null)
            {
                try { Toast.MakeText(this, "Request already handled or expired", ToastLength.Short)?.Show(); } catch { }
                FinishQuietly();
                return;
            }

            _request = req;
            _resolvedHandler = _ =>
            {
                RunOnUiThread(() =>
                {
                    if (!IsFinishing && !IsDestroyed)
                        FinishQuietly();
                });
            };
            req.OnResolved += _resolvedHandler;

            ShowApprovalDialog(req);
        }

        private void ShowApprovalDialog(Nip46ApprovalRequest req)
        {
            var density = Resources?.DisplayMetrics?.Density ?? 2.0f;
            var padH = (int)(18 * density);
            var padV = (int)(12 * density);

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

            var shortPk = req.ClientPubkey.Length >= 16
                ? req.ClientPubkey[..8] + "..." + req.ClientPubkey[^6..]
                : req.ClientPubkey;

            var headerTv = new TextView(this)
            {
                Text = $"Client: {req.ClientDisplayName}\nPubkey: {shortPk}\nEvent: {Nip46SensitiveKindGuard.FormatKindTitle(req.Kind)}",
                TextSize = 13.5f
            };
            try { headerTv.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
            root.AddView(headerTv);

            // Highlighted preview box
            var previewBox = new TextView(this)
            {
                Text = req.PreviewSummary,
                TextSize = 13f
            };
            previewBox.SetTypeface(Android.Graphics.Typeface.DefaultBold, Android.Graphics.TypefaceStyle.Bold);
            previewBox.SetBackgroundResource(Resource.Drawable.bg_code_box);
            var boxPad = (int)(10 * density);
            previewBox.SetPadding(boxPad, boxPad, boxPad, boxPad);
            var previewLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(10 * density)
            };
            previewBox.LayoutParameters = previewLp;
            try
            {
                if (req.PreviewSummary.Contains("WARNING:", StringComparison.Ordinal))
                    previewBox.SetTextColor(Android.Graphics.Color.ParseColor("#E53935"));
                else
                    previewBox.SetTextColor(DialogHelper.OnSurfaceColor(this));
            }
            catch { }
            root.AddView(previewBox);

            // Raw JSON snippet
            var jsonSnippet = req.UnsignedEventJson.Length <= 420
                ? req.UnsignedEventJson
                : req.UnsignedEventJson[..420] + "…";
            var rawTv = new TextView(this)
            {
                Text = jsonSnippet,
                TextSize = 11f
            };
            rawTv.SetTypeface(Android.Graphics.Typeface.Monospace, Android.Graphics.TypefaceStyle.Normal);
            var rawLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(8 * density)
            };
            rawTv.LayoutParameters = rawLp;
            try { rawTv.SetTextColor(DialogHelper.OnSurfaceVariantColor(this)); } catch { }
            root.AddView(rawTv);

            var alwaysAllowCheck = new CheckBox(this)
            {
                Text = $"Always allow kind {req.Kind} for this client"
            };
            var checkLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(10 * density)
            };
            alwaysAllowCheck.LayoutParameters = checkLp;
            try { alwaysAllowCheck.SetTextColor(DialogHelper.OnSurfaceColor(this)); } catch { }
            root.AddView(alwaysAllowCheck);

            var dlg = DialogHelper.CreateBuilder(this)
                .SetTitle("Sensitive Sign Request")
                .SetIcon(Resource.Mipmap.ic_launcher)
                .SetView(scroll)
                .SetCancelable(true)
                .SetPositiveButton("Approve", (s, e) =>
                {
                    var decision = alwaysAllowCheck.Checked
                        ? Nip46ApprovalDecision.AlwaysAllow
                        : Nip46ApprovalDecision.ApproveOnce;
                    Nip46SensitiveKindGuard.Resolve(this, req.RequestId, decision);
                    FinishQuietly();
                })
                .SetNegativeButton("Deny", (s, e) =>
                {
                    Nip46SensitiveKindGuard.Resolve(this, req.RequestId, Nip46ApprovalDecision.Deny);
                    FinishQuietly();
                })
                .SetOnCancelListener(new DialogCancelListener(() =>
                {
                    // Dismissed via Back: keep notification active until user acts or request times out
                    FinishQuietly();
                }))
                .Create();

            _dialog = dlg;
            dlg.SetCanceledOnTouchOutside(false);
            dlg.Show();
            DialogHelper.ApplyThemeColors(dlg, this);
        }

        private void CleanupCurrent()
        {
            if (_request != null && _resolvedHandler != null)
            {
                try { _request.OnResolved -= _resolvedHandler; } catch { }
            }
            _request = null;
            _resolvedHandler = null;
            try { _dialog?.Dismiss(); } catch { }
            _dialog = null;
        }

        private void FinishQuietly()
        {
            CleanupCurrent();
            Finish();
#pragma warning disable CA1422
            try { OverridePendingTransition(0, 0); } catch { }
#pragma warning restore CA1422
        }

        protected override void OnDestroy()
        {
            CleanupCurrent();
            base.OnDestroy();
        }

        private sealed class DialogCancelListener(Action onCancel) : Java.Lang.Object, IDialogInterfaceOnCancelListener
        {
            public void OnCancel(IDialogInterface? dialog) => onCancel();
        }
    }

    [BroadcastReceiver(Exported = false)]
    public sealed class Nip46ApprovalActionReceiver : Android.Content.BroadcastReceiver
    {
        public const string ActionApproveOnce = "nokandro.ACTION_NIP46_APPROVE_ONCE";
        public const string ActionDeny = "nokandro.ACTION_NIP46_DENY";

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context == null || intent == null) return;
            var requestId = intent.GetStringExtra(Nip46ApprovalActivity.ExtraRequestId);
            if (string.IsNullOrEmpty(requestId)) return;

            if (intent.Action == ActionApproveOnce)
            {
                Nip46SensitiveKindGuard.Resolve(context, requestId, Nip46ApprovalDecision.ApproveOnce);
            }
            else if (intent.Action == ActionDeny)
            {
                Nip46SensitiveKindGuard.Resolve(context, requestId, Nip46ApprovalDecision.Deny);
            }
        }
    }
}
