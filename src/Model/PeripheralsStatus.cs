using System.Collections.Generic;
using Newtonsoft.Json;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec
{
    // Status Peripherals, modelled in its own file (like RoomPresetsChange.cs) so the test project can compile it and
    // populate it through the real StateModelContractResolver with captures from a codec.
    public partial class CiscoCodecStatus
    {
        /// <summary>
        /// One text value of a peripheral as the codec's JSON mode prints it: <c>{"Value": "..."}</c>.
        /// </summary>
        public class PeripheralValue
        {
            public string Value { get; set; }
        }

        /// <summary>
        /// A device under <c>Status Peripherals ConnectedDevice</c>, such as a Room Navigator.
        /// </summary>
        /// <remarks>
        /// <para>The item has two ids that differ only in case: <c>"id"</c> (the codec's item number, a plain string,
        /// <c>"1001"</c>) and <c>"ID"</c> (the device's own id, a MAC address, as <c>{"Value": "..."}</c>). The state
        /// model merges a list by the item's <c>id</c> (see <see cref="StateModelContractResolver"/>) and finds it by a
        /// property whose JSON name is "id" ignoring case, so both are declared: Newtonsoft prefers the exact-case match,
        /// so the item merges by <c>id</c> and the MAC is never mistaken for it. Declaring only one of them would make the
        /// list merge by the wrong key.</para>
        /// <para>Feedback carries only what changed (<c>{"id":"1001","Status":{"Value":"LostConnection"}}</c>), and a
        /// device the codec drops arrives as a ghost (<c>{"ghost":"True","id":"1001"}</c>).</para>
        /// </remarks>
        public class ConnectedDevice
        {
            /// <summary>The codec's item id, which partial updates and ghosts name.</summary>
            [JsonProperty("id")]
            public string ConnectedDeviceItemId { get; set; }

            /// <summary>The device's own id: a MAC address for a Room Navigator.</summary>
            [JsonProperty("ID")]
            public PeripheralValue ConnectedDeviceId { get; set; }

            public PeripheralValue Name { get; set; }

            /// <summary>For example <c>TouchPanel</c>; <c>PersistentWebApp</c> while a Navigator is switched to that mode.</summary>
            public PeripheralValue Type { get; set; }

            /// <summary>For example <c>Connected</c> or <c>LostConnection</c>.</summary>
            public PeripheralValue Status { get; set; }

            /// <summary>What a touch panel is for: <c>Controller</c> or <c>Scheduler</c>. Reported after the item first appears.</summary>
            public PeripheralValue Role { get; set; }

            public PeripheralValue Location { get; set; }

            public PeripheralValue Model { get; set; }

            public PeripheralValue SerialNumber { get; set; }

            public PeripheralValue NetworkAddress { get; set; }

            public PeripheralValue HardwareInfo { get; set; }

            public PeripheralValue SoftwareInfo { get; set; }

            public PeripheralValue UpgradeStatus { get; set; }
        }

        public class Peripherals
        {
            [JsonProperty("ConnectedDevice")]
            public List<ConnectedDevice> ConnectedDevices { get; set; }

            public Peripherals()
            {
                ConnectedDevices = new List<ConnectedDevice>();
            }
        }
    }
}
