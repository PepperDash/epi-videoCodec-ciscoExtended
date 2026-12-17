using PepperDash.Core;
using PepperDash.Essentials.AppServer.Messengers;
using PepperDash.Essentials.Devices.Common.Codec;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Interfaces
{
    /// <summary>
    /// Handles /device/{key}/endAllCalls for the codec.
    /// </summary>
    /// <remarks>
    /// Essentials gives a video codec ICodecCallControlsMessenger instead of IHasDialerMessenger, and only
    /// IHasDialerMessenger registers /endAllCalls, so without this the action has no handler. This messenger
    /// registers only that action (no /fullStatus, no state) so it adds nothing to the codec's posted state.
    /// </remarks>
    public class EndAllCallsMessenger : MessengerBase
    {
        private readonly IHasDialer _dialer;

        public EndAllCallsMessenger(string key, string messagePath, IHasDialer device)
            : base(key, messagePath, device as Device)
        {
            _dialer = device;
        }

        protected override void RegisterActions()
        {
            if (_dialer == null)
            {
                return;
            }

            AddAction("/endAllCalls", (id, content) => _dialer.EndAllCalls());
        }
    }
}
