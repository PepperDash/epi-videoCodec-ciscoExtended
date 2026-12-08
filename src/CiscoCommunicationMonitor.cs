using System;
using System.Threading;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec
{
    /// <summary>
    /// The codec's communication monitor, which can also be held in error (#115, #116). The base monitor
    /// counts any received text as a good reply, and at a serial login prompt the codec echoes
    /// whatever is typed, so the device stayed IsOk with no session. While held, the monitor sends no
    /// polls, ignores received text and stays InError.
    /// </summary>
    /// <remarks>
    /// Polls, received text, socket changes and the warning and error timers work as in Essentials'
    /// GenericCommunicationMonitor, but the monitor runs them itself: that class sets its status from
    /// private handlers and timers, so a hold couldn't stop a status that was already being delivered.
    /// Here every status is set and delivered under one lock, after checking the hold, so once
    /// <see cref="HoldInError"/> has run no subscriber can receive anything but InError until
    /// <see cref="ReleaseHold"/>.
    /// </remarks>
    public class CiscoCommunicationMonitor : StatusMonitorBase
    {
        private readonly object _lock = new object();
        private readonly IBasicCommunication _client;
        private readonly Action _pollAction;
        private readonly long _pollTime;
        private readonly long _warningTime;
        private readonly long _errorTime;

        private bool _running;
        private Timer _pollTimer;
        private Timer _warningTimer;
        private Timer _errorTimer;

        // A timer callback acts only if its token is still current: stopping or resetting a timer
        // replaces the token, so a callback already on its way when that happened does nothing.
        private object _pollToken;
        private object _errorTimersToken;

        public CiscoCommunicationMonitor(IKeyed parent, IBasicCommunication client, long pollTime,
            long warningTime, long errorTime, Action pollAction)
            : base(parent, warningTime, errorTime)
        {
            if (pollTime > warningTime || pollTime > errorTime)
                throw new ArgumentException("pollTime must be less than warning or errorTime");

            _client = client;
            _pollTime = pollTime;
            _warningTime = warningTime;
            _errorTime = errorTime;
            _pollAction = pollAction;

            // Received text is subscribed in Start, not here (see StartMonitoring).
            var socket = client as ISocketStatus;
            if (socket != null)
                socket.ConnectionChange += (s, e) => OnConnectionChange(e.Client.IsConnected);
        }

        /// <summary>The connection being monitored.</summary>
        public IBasicCommunication Client { get { return _client; } }

        /// <summary>True while <see cref="HoldInError"/> is in effect.</summary>
        public bool IsHeld { get; private set; }

        /// <summary>Stops polling and reports InError until <see cref="ReleaseHold"/>.</summary>
        public void HoldInError()
        {
            lock (_lock)
            {
                if (IsHeld)
                    return;

                // Any status being delivered holds this lock until every subscriber has it, so the
                // InError below is the last status anyone sees.
                IsHeld = true;
                StopMonitoring();
                Status = MonitorStatus.InError;
            }
        }

        /// <summary>Resumes polling; the next reply sets the status again.</summary>
        public void ReleaseHold()
        {
            lock (_lock)
            {
                if (!IsHeld)
                    return;

                IsHeld = false;
                Status = MonitorStatus.StatusUnknown;
                StartMonitoring();
            }
        }

        /// <inheritdoc />
        public override void Start()
        {
            lock (_lock)
            {
                // Activation or a reconnect must not restart polling into a login prompt.
                if (IsHeld)
                    return;

                StartMonitoring();
            }
        }

        /// <inheritdoc />
        public override void Stop()
        {
            lock (_lock)
                StopMonitoring();
        }

        // Callers hold _lock.
        private void StartMonitoring()
        {
            _running = true;

            // As in Essentials, the receive handler is added at Start, so it follows the codec's own
            // handlers, which are wired in its constructor. The serial-login detector must see a
            // login prompt and close the transmit gate before this handler can publish IsOk, whose
            // subscribers may queue a command that the codec would take as a username. Removing it
            // first keeps one subscription across restarts.
            _client.TextReceived -= OnTextReceived;
            _client.TextReceived += OnTextReceived;

            if (_pollTimer != null)
                return;

            var token = new object();
            _pollToken = token;
            _pollTimer = new Timer(_ => Poll(token), null, 0, _pollTime);
        }

        // Callers hold _lock.
        private void StopMonitoring()
        {
            _running = false;
            _client.TextReceived -= OnTextReceived;
            StopWarningAndErrorTimers();

            _pollToken = null;
            if (_pollTimer != null)
            {
                _pollTimer.Dispose();
                _pollTimer = null;
            }
        }

        private void Poll(object token)
        {
            lock (_lock)
            {
                if (token != _pollToken || IsHeld)
                    return;

                if (_warningTimer == null)
                    StartWarningAndErrorTimers();
            }

            // Outside the lock: the poll action takes the codec's send lock.
            if (_client.IsConnected)
            {
                if (_pollAction != null)
                    _pollAction();
            }
            else
            {
                this.LogVerbose("Comm not connected");
            }
        }

        private void OnTextReceived(object sender, GenericCommMethodReceiveTextArgs e)
        {
            lock (_lock)
            {
                if (!_running || IsHeld)
                    return;

                Status = MonitorStatus.IsOk;
                if (_warningTimer != null)
                    StartWarningAndErrorTimers();
            }
        }

        private void OnConnectionChange(bool connected)
        {
            lock (_lock)
            {
                if (IsHeld)
                    return;

                if (!connected)
                {
                    // Stop polling and report the device offline at once.
                    StopMonitoring();
                    Status = MonitorStatus.InError;
                }
                else
                {
                    // Polling sets IsOk again when the device replies.
                    Status = MonitorStatus.StatusUnknown;
                    StartMonitoring();
                }
            }
        }

        // Callers hold _lock. Starts the timers, or starts them again from now if they are running.
        private void StartWarningAndErrorTimers()
        {
            StopWarningAndErrorTimers();

            var token = new object();
            _errorTimersToken = token;
            _warningTimer = new Timer(_ => OnTimer(token, MonitorStatus.InWarning), null, _warningTime, Timeout.Infinite);
            _errorTimer = new Timer(_ => OnTimer(token, MonitorStatus.InError), null, _errorTime, Timeout.Infinite);
        }

        // Callers hold _lock.
        private void StopWarningAndErrorTimers()
        {
            _errorTimersToken = null;
            if (_warningTimer != null)
            {
                _warningTimer.Dispose();
                _warningTimer = null;
            }
            if (_errorTimer != null)
            {
                _errorTimer.Dispose();
                _errorTimer = null;
            }
        }

        private void OnTimer(object token, MonitorStatus status)
        {
            lock (_lock)
            {
                if (token != _errorTimersToken || IsHeld)
                    return;

                // Once the error timer has fired, a warning callback that runs late must not
                // replace InError. The timers stay in place, so polls don't restart them; the next
                // received text starts them again with a new token.
                if (status == MonitorStatus.InError)
                    _errorTimersToken = null;

                Status = status;
            }
        }
    }
}
