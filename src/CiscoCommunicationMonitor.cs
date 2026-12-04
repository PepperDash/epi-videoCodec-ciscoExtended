using System;
using Crestron.SimplSharp;
using PepperDash.Core;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec
{
    /// <summary>
    /// The codec's communication monitor, which can also be held in error (#115, #116). The base monitor
    /// counts any received text as a good reply, and at a serial login prompt the codec echoes
    /// whatever is typed, so the device stayed IsOk with no session. While held, the monitor sends no
    /// polls, ignores received text and stays InError.
    /// </summary>
    public class CiscoCommunicationMonitor : GenericCommunicationMonitor
    {
        // Hold, release and the re-assert below all take this lock, so a release can't race them.
        private readonly object _holdLock = new object();

        public CiscoCommunicationMonitor(IKeyed parent, IBasicCommunication client, long pollTime,
            long warningTime, long errorTime, Action pollAction)
            : base(parent, client, pollTime, warningTime, errorTime, pollAction)
        {
            StatusChange += KeepErrorWhileHeld;
        }

        /// <summary>True while <see cref="HoldInError"/> is in effect.</summary>
        public bool IsHeld { get; private set; }

        /// <summary>Stops polling and reports InError until <see cref="ReleaseHold"/>.</summary>
        public void HoldInError()
        {
            lock (_holdLock)
            {
                if (IsHeld)
                    return;

                IsHeld = true;
                Stop();
                Status = MonitorStatus.InError;
            }
        }

        /// <summary>Resumes polling; the next reply sets the status again.</summary>
        public void ReleaseHold()
        {
            lock (_holdLock)
            {
                if (!IsHeld)
                    return;

                IsHeld = false;
                Status = MonitorStatus.StatusUnknown;
                Start();
            }
        }

        /// <inheritdoc />
        public override void Start()
        {
            lock (_holdLock)
            {
                // Activation or a reconnect must not restart polling into a login prompt.
                if (IsHeld)
                    return;

                base.Start();
            }
        }

        // Stop() unsubscribes the base receive handler, but can't cancel a receive event already in
        // flight. That handler (private in Essentials) sets IsOk, and with polling stopped nothing
        // would ever set InError again. So while held, any other status is put back to InError. The
        // handler resets the error timers after setting IsOk; if they fire later, their warning or
        // error status comes through here too and ends as InError.
        // This handler is the first StatusChange subscriber. Setting Status inside it would raise
        // InError to the other subscribers before they see the outer IsOk, and subscribers that read
        // the event argument (Fusion) would end on IsOk. So the re-assert runs after the event has
        // finished, and every subscriber sees IsOk then InError.
        private void KeepErrorWhileHeld(object sender, MonitorStatusChangeEventArgs e)
        {
            if (e.Status == MonitorStatus.InError || !IsHeld)
                return;

            CrestronInvoke.BeginInvoke(_ =>
            {
                lock (_holdLock)
                {
                    if (!IsHeld)
                        return;

                    StopErrorTimers();
                    Status = MonitorStatus.InError;
                }
            });
        }
    }
}
