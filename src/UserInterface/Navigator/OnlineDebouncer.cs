#nullable enable
using System;
using System.Threading;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator
{
    /// <summary>
    /// Publishes an online state that doesn't flap. Going <b>online</b> is published at once; going <b>offline</b> is
    /// published only if it holds for <c>offlineDelay</c>, counted from the first moment it looked offline. A change
    /// back to online within that time is never published at all. This keeps a brief offline reading (for example
    /// while a touch panel is switched between modes, when the codec's status may pass through other values) from
    /// being reported, while a real loss of the panel still is, a little later.
    /// Has no Crestron dependencies, so the test project compiles and tests it directly. Thread-safe.
    /// </summary>
    public sealed class OnlineDebouncer : IDisposable
    {
        /// <summary>Starts a one-shot timer that calls <paramref name="callback"/> after <paramref name="delay"/>.</summary>
        public delegate IDisposable StartTimer(TimeSpan delay, Action callback);

        private readonly object _sync = new object();
        private readonly TimeSpan _offlineDelay;
        private readonly Action<bool> _changed;
        private readonly StartTimer _startTimer;

        private bool _published;
        private bool _latest;
        private IDisposable? _pending;
        private long _generation;
        private bool _disposed;

        /// <param name="offlineDelay">How long an offline reading must hold before it is published. Zero or less
        /// publishes it at once.</param>
        /// <param name="changed">Called with the new state when the published state changes, on the thread that
        /// changed it (the caller of <see cref="Update"/> or a timer thread), outside the lock. An exception it throws
        /// is swallowed.</param>
        /// <param name="startTimer">Starts the one-shot timer. Defaults to <see cref="System.Threading.Timer"/>.</param>
        public OnlineDebouncer(TimeSpan offlineDelay, Action<bool> changed, StartTimer? startTimer = null)
        {
            _offlineDelay = offlineDelay;
            _changed = changed ?? throw new ArgumentNullException(nameof(changed));
            _startTimer = startTimer ?? DefaultTimer;
        }

        /// <summary>The state to report. Offline until the first online reading.</summary>
        public bool Value
        {
            get { lock (_sync) return _published; }
        }

        /// <summary>True while an offline reading is waiting out its delay.</summary>
        public bool IsWaitingToGoOffline
        {
            get { lock (_sync) return _pending != null; }
        }

        /// <summary>
        /// Records the latest reading. Going online is published at once. Going offline starts the wait (once: a second
        /// offline reading does not restart it), and it is published only if the reading is still offline when the wait
        /// ends.
        /// </summary>
        public void Update(bool online)
        {
            bool? publish = null;
            lock (_sync)
            {
                if (_disposed)
                    return;

                _latest = online;

                if (online == _published)
                {
                    // Back to what is published (or never left it): nothing is waiting any more.
                    CancelPendingLocked();
                    return;
                }

                if (online)
                {
                    CancelPendingLocked();
                    _published = true;
                    publish = true;
                }
                else if (_pending == null)
                {
                    if (_offlineDelay <= TimeSpan.Zero)
                    {
                        _published = false;
                        publish = false;
                    }
                    else
                    {
                        var generation = ++_generation;
                        _pending = _startTimer(_offlineDelay, () => OfflineDelayElapsed(generation));
                    }
                }
            }

            if (publish.HasValue)
                Notify(publish.Value);
        }

        /// <summary>Stops a wait in progress, and stops publishing.</summary>
        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                CancelPendingLocked();
            }
        }

        private void OfflineDelayElapsed(long generation)
        {
            bool publish = false;
            lock (_sync)
            {
                // A timer that was cancelled or replaced while it was firing has an old generation.
                if (_disposed || generation != _generation || _pending == null)
                    return;

                _pending.Dispose();
                _pending = null;

                if (!_latest && _published)
                {
                    _published = false;
                    publish = true;
                }
            }

            if (publish)
                Notify(false);
        }

        private void CancelPendingLocked()
        {
            if (_pending == null)
                return;

            _generation++;
            _pending.Dispose();
            _pending = null;
        }

        private void Notify(bool online)
        {
            try
            {
                _changed(online);
            }
            catch (Exception)
            {
                // A subscriber that throws must not break the timer thread or the caller's update.
            }
        }

        private static IDisposable DefaultTimer(TimeSpan delay, Action callback) =>
            new Timer(_ => callback(), null, delay, Timeout.InfiniteTimeSpan);
    }
}
