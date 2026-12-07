using System;
using Crestron.SimplSharp.CrestronSockets;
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
        // Hold, release, the gated input below and the re-assert all take this lock.
        private readonly object _holdLock = new object();

        public CiscoCommunicationMonitor(IKeyed parent, IBasicCommunication client, long pollTime,
            long warningTime, long errorTime, Action pollAction)
            : base(parent, GatedInput.For(client), pollTime, warningTime, errorTime, pollAction)
        {
            ((GatedInput)Client).Owner = this;
            StatusChange += KeepErrorWhileHeld;
        }

        // Moves KeepErrorWhileHeld to the end of the StatusChange subscribers (see the handler).
        private void SubscribeLast()
        {
            StatusChange -= KeepErrorWhileHeld;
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

                // Taking the lock waits for any receive the gate is delivering, including the IsOk
                // it publishes to every StatusChange subscriber. After this point the gate drops
                // input, so no IsOk can follow the InError below.
                SubscribeLast();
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

        // Received text and socket changes reach the base monitor (whose handlers are private in
        // Essentials and set IsOk / StatusUnknown) only through GatedInput, under the hold lock, so
        // they can't publish a status after a hold has started. The only other source of a status
        // during a hold is an error timer or poll already running when Stop() was called; their
        // warning or error status comes through here and ends as InError. While held this handler is
        // the last subscriber (HoldInError moves it there), so every other subscriber sees that status
        // first and then InError, set synchronously on the same thread.
        private void KeepErrorWhileHeld(object sender, MonitorStatusChangeEventArgs e)
        {
            if (e.Status == MonitorStatus.InError)
                return;

            lock (_holdLock)
            {
                if (!IsHeld)
                    return;

                StopErrorTimers();
                Status = MonitorStatus.InError;
            }
        }

        // Forwards the connection's input to the base monitor while no hold is in effect. Each event
        // is raised under the hold lock, after checking the hold, so a hold either waits for the
        // event (and the status it publishes) to finish or makes the gate drop it. Everything else
        // passes straight through to the real connection.
        private class GatedInput : IBasicCommunication
        {
            protected readonly IBasicCommunication Inner;
            internal CiscoCommunicationMonitor Owner;

            public static GatedInput For(IBasicCommunication client)
            {
                var socket = client as ISocketStatus;
                return socket != null ? new GatedSocketInput(socket) : new GatedInput(client);
            }

            protected GatedInput(IBasicCommunication inner)
            {
                Inner = inner;
                inner.TextReceived += (s, e) => Forward(() =>
                {
                    var handler = TextReceived;
                    if (handler != null) handler(this, e);
                });
                inner.BytesReceived += (s, e) => Forward(() =>
                {
                    var handler = BytesReceived;
                    if (handler != null) handler(this, e);
                });
            }

            protected void Forward(Action raise)
            {
                var owner = Owner;
                if (owner == null)
                {
                    raise();
                    return;
                }

                lock (owner._holdLock)
                {
                    if (owner.IsHeld)
                        return;

                    raise();
                }
            }

            public event EventHandler<GenericCommMethodReceiveTextArgs> TextReceived;
            public event EventHandler<GenericCommMethodReceiveBytesArgs> BytesReceived;

            public string Key { get { return Inner.Key; } }
            public bool IsConnected { get { return Inner.IsConnected; } }
            public void Connect() { Inner.Connect(); }
            public void Disconnect() { Inner.Disconnect(); }
            public void SendText(string text) { Inner.SendText(text); }
            public void SendBytes(byte[] bytes) { Inner.SendBytes(bytes); }
        }

        private sealed class GatedSocketInput : GatedInput, ISocketStatus
        {
            public GatedSocketInput(ISocketStatus inner) : base(inner)
            {
                inner.ConnectionChange += (s, e) => Forward(() =>
                {
                    var handler = ConnectionChange;
                    if (handler != null) handler(this, e);
                });
            }

            public event EventHandler<GenericSocketStatusChageEventArgs> ConnectionChange;

            public SocketStatus ClientStatus { get { return ((ISocketStatus)Inner).ClientStatus; } }
        }
    }
}
