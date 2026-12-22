using Android.Content;
using Android.Net;

namespace nokandro
{
    /// <summary>
    /// Monitors Android default network transitions (e.g. Wi-Fi &lt;-&gt; cellular or recovery after offline)
    /// and notifies callers so WebSocket connections can reconnect immediately instead of waiting on timeouts.
    /// </summary>
    public sealed class NetworkChangeMonitor : IDisposable
    {
        private const long DebounceMs = 1500;

        private readonly Context _context;
        private readonly Action _onNetworkChanged;
        private readonly string _tag;
        private readonly object _lock = new();
        private ConnectivityManager? _connectivityManager;
        private Callback? _callback;
        private bool _disposed;

        public NetworkChangeMonitor(Context context, Action onNetworkChanged, string tag = "NetworkChangeMonitor")
        {
            _context = context.ApplicationContext ?? context;
            _onNetworkChanged = onNetworkChanged;
            _tag = tag;
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed || _callback != null) return;
                try
                {
                    var cm = _context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
                    if (cm == null) return;
                    var cb = new Callback(this);
                    cm.RegisterDefaultNetworkCallback(cb);
                    _connectivityManager = cm;
                    _callback = cb;
                    AppLog.D(_tag, "NetworkChangeMonitor registered");
                }
                catch (Exception ex)
                {
                    AppLog.W(_tag, $"NetworkChangeMonitor registration failed: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            ConnectivityManager? cm;
            Callback? cb;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                cm = _connectivityManager;
                cb = _callback;
                _connectivityManager = null;
                _callback = null;
            }

            if (cb != null)
            {
                try { cm?.UnregisterNetworkCallback(cb); } catch { }
                try { cb.Dispose(); } catch { }
            }
        }

        private sealed class Callback(NetworkChangeMonitor owner) : ConnectivityManager.NetworkCallback
        {
            private readonly object _stateLock = new();
            private bool _hasSeenInitialNetwork;
            private long _lastNetworkHandle;
            private bool _wasLost;
            private long _lastTriggerTick;

            public override void OnAvailable(Network network)
            {
                bool shouldTrigger = false;
                long handle = 0;
                try { handle = network.NetworkHandle; } catch { }

                lock (_stateLock)
                {
                    if (!_hasSeenInitialNetwork)
                    {
                        _hasSeenInitialNetwork = true;
                        _lastNetworkHandle = handle;
                        _wasLost = false;
                        return;
                    }

                    if (_wasLost || handle != _lastNetworkHandle)
                    {
                        _lastNetworkHandle = handle;
                        _wasLost = false;
                        var nowTick = Environment.TickCount64;
                        if (nowTick - _lastTriggerTick >= DebounceMs)
                        {
                            _lastTriggerTick = nowTick;
                            shouldTrigger = true;
                        }
                    }
                }

                if (shouldTrigger)
                {
                    AppLog.D(owner._tag, $"Default network changed/restored (handle={handle}) — triggering immediate reconnect");
                    Task.Run(() =>
                    {
                        try { owner._onNetworkChanged(); } catch { }
                    });
                }
            }

            public override void OnLost(Network network)
            {
                long handle = 0;
                try { handle = network.NetworkHandle; } catch { }

                lock (_stateLock)
                {
                    if (_hasSeenInitialNetwork && handle == _lastNetworkHandle)
                    {
                        _wasLost = true;
                    }
                }
            }
        }
    }
}
