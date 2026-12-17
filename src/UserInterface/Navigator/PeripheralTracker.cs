#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator
{
    /// <summary>
    /// One device the codec lists under <c>Status Peripherals ConnectedDevice</c>.
    /// </summary>
    public sealed class PeripheralInfo
    {
        public PeripheralInfo(string id, string? mac, string? type, string? status, string? name, string? role = null)
        {
            Id = id;
            Mac = mac;
            Type = type;
            Status = status;
            Name = name;
            Role = role;
        }

        /// <summary>The codec's id for the item, used to merge partial updates.</summary>
        public string Id { get; }

        /// <summary>The device's own id (a MAC address for a Navigator), when the codec reported it.</summary>
        public string? Mac { get; }

        /// <summary>For example <c>TouchPanel</c>, or <c>PersistentWebApp</c> while a Navigator is in that mode.</summary>
        public string? Type { get; }

        /// <summary>For example <c>Connected</c>.</summary>
        public string? Status { get; }

        public string? Name { get; }

        /// <summary>What a touch panel is for: <c>Controller</c> (a Navigator) or <c>Scheduler</c>. Not reported by every RoomOS version.</summary>
        public string? Role { get; }
    }

    /// <summary>
    /// Keeps the codec's list of connected peripherals from its status documents, and answers whether a touch
    /// panel (the Navigator) is connected. Fed the raw <c>Peripherals</c> JSON rather than the status model: the
    /// codec sends the whole list in a full status but only the changed fields of one item in feedback, so each
    /// document is merged into the list by item id, and a ghost item removes one. Reading the JSON directly also
    /// accepts both shapes the codec uses for a value (<c>{"Value":"x"}</c> and a plain string).
    /// Has no Crestron dependencies, so the test project compiles and tests it directly. Thread-safe.
    /// </summary>
    public sealed class PeripheralTracker
    {
        /// <summary>The <c>Type</c> the codec reports for a Navigator in its normal (Controller) mode.</summary>
        public const string TouchPanelType = "TouchPanel";

        /// <summary>
        /// The <c>Type</c> the codec reports for a Navigator in persistent web app mode. A mode switch changes the panel's
        /// type as well as its role, and the panel stays connected (seen on a Room Bar, RoomOS 26.8.1.6): switching in sends
        /// <c>Type: PersistentWebApp</c> then <c>Role: PersistentWebApp</c> about 50 ms apart, and switching back sends
        /// <c>Type: TouchPanel</c> then <c>Role: Controller</c>.
        /// </summary>
        public const string PersistentWebAppType = "PersistentWebApp";

        /// <summary>
        /// The types a Navigator has: TouchPanel, or PersistentWebApp while a PWA lockout has switched it. Other peripherals
        /// (cameras and so on) have other types.
        /// </summary>
        public static readonly IReadOnlyList<string> NavigatorTypes = new[] { TouchPanelType, PersistentWebAppType };

        /// <summary>True when <paramref name="type"/> is one a Navigator has (see <see cref="NavigatorTypes"/>).</summary>
        public static bool IsNavigatorType(string? type) =>
            NavigatorTypes.Any(t => string.Equals(type?.Trim(), t, StringComparison.OrdinalIgnoreCase));

        /// <summary>The <c>Status</c> the codec reports while a peripheral is connected.</summary>
        public const string ConnectedStatus = "Connected";

        /// <summary>The <c>Role</c> of a touch panel that controls the room: the Navigator in its normal mode.</summary>
        public const string ControllerRole = "Controller";

        /// <summary>
        /// The <c>Role</c> of a touch panel in persistent web app mode, which the PWA lockout switches the Navigator
        /// into. The codec's modes are exclusive: a panel in this mode is not in <see cref="ControllerRole"/>, though it
        /// is still the room's Navigator.
        /// </summary>
        public const string PersistentWebAppRole = "PersistentWebApp";

        /// <summary>The <c>Role</c> of a touch panel that only shows the room's schedule.</summary>
        public const string SchedulerRole = "Scheduler";

        /// <summary>The <c>Role</c> the codec reports before a panel has one (and what a missing role means).</summary>
        public const string NotSetRole = "NotSet";

        /// <summary>
        /// The roles a room's Navigator has: Controller, PersistentWebApp (during a PWA lockout) and NotSet (a panel
        /// that has just connected and has no role yet). The codec's other roles are a Scheduler and the camera roles
        /// (<c>CameraAuto</c>, <c>CameraManual</c>, <c>CameraSpeakerTrackPrimary</c>, <c>CameraSpeakerTrackSecondary</c>),
        /// which a touch panel does not have.
        /// </summary>
        public static readonly IReadOnlyList<string> NavigatorRoles =
            new[] { ControllerRole, PersistentWebAppRole, NotSetRole };

        private readonly object _sync = new object();
        private readonly Dictionary<string, Entry> _items = new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>
        /// Merges a <c>Peripherals</c> token (the value of the <c>Peripherals</c> key of a status document) into the
        /// list. Never throws: anything it can't read is ignored. Returns true when the list changed.
        /// </summary>
        public bool Apply(JToken? peripherals)
        {
            try
            {
                var devices = (peripherals as JObject)?.GetValue("ConnectedDevice", StringComparison.Ordinal);
                if (devices == null)
                    return false;

                var items = devices is JArray array ? array.ToList() : new List<JToken> { devices };

                lock (_sync)
                {
                    var before = Describe();
                    foreach (var item in items.OfType<JObject>())
                        ApplyItem(item);
                    return Describe() != before;
                }
            }
            catch (Exception)
            {
                // A malformed document means no change; the list keeps what it had.
                return false;
            }
        }

        /// <summary>
        /// Replaces the list with the one in <paramref name="peripherals"/>, for a reply that lists every peripheral (a
        /// full status, or <c>xStatus Peripherals</c>): a peripheral it leaves out is no longer connected, which merging
        /// cannot show. A document with no <c>ConnectedDevice</c> (or none at all, <c>null</c>) replaces the list with an
        /// empty one. Never throws. Returns true when the list changed.
        /// </summary>
        public bool Replace(JToken? peripherals)
        {
            // Read into a list of its own first, so the list being replaced is never left half-written.
            var fresh = new PeripheralTracker();
            fresh.Apply(peripherals);

            lock (_sync)
            {
                var before = Describe();
                _items.Clear();
                foreach (var item in fresh._items)
                    _items[item.Key] = item.Value;
                return Describe() != before;
            }
        }

        /// <summary>
        /// Forgets every peripheral, for when the codec connection is lost: nothing known about them stays true.
        /// Returns true when the list was not already empty.
        /// </summary>
        public bool Clear()
        {
            lock (_sync)
            {
                if (_items.Count == 0)
                    return false;
                _items.Clear();
                return true;
            }
        }

        /// <summary>The peripherals now listed.</summary>
        public IReadOnlyList<PeripheralInfo> Snapshot()
        {
            lock (_sync)
                return _items.Values.Select(e => new PeripheralInfo(e.Id, e.Mac, e.Type, e.Status, e.Name, e.Role)).ToList();
        }

        /// <summary>
        /// True when at least one touch panel with any of <paramref name="roles"/> is listed and every one listed is
        /// connected.
        /// One that has lost its connection (the codec reports <c>LostConnection</c> for about a minute, then removes
        /// it from the list) makes the answer false while it is listed. Once the codec has removed a panel it can no
        /// longer be seen, so a room with several panels reads as healthy while the rest are connected. How many panels
        /// a room should have is the codec's own setting (<c>Peripherals Profile TouchPanels</c>), not read here.
        /// Matched by role, not by hardware address: a replaced panel has a new MAC address but the same role, so it
        /// counts as soon as it connects. A panel that reports no role counts as <see cref="NotSetRole"/>: the codec
        /// reports a panel's role after the rest of it, and RoomOS versions without the field never report one.
        /// </summary>
        public static bool AreTouchPanelsConnected(IEnumerable<PeripheralInfo>? peripherals, params string[] roles)
        {
            if (peripherals == null)
                return false;

            var panels = peripherals
                .Where(p => p != null
                            && IsNavigatorType(p.Type)
                            && HasRole(p, roles))
                .ToList();

            return panels.Count > 0
                   && panels.All(p => string.Equals(p.Status?.Trim(), ConnectedStatus, StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasRole(PeripheralInfo panel, string[]? roles)
        {
            var reported = panel.Role?.Trim();
            if (string.IsNullOrEmpty(reported))
                reported = NotSetRole;
            return roles != null && roles.Any(r => string.Equals(reported, r?.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private void ApplyItem(JObject item)
        {
            // The item's id is the lowercase "id" property; "ID" (uppercase) is the device's own id (its MAC).
            var id = Text(item.GetValue("id", StringComparison.Ordinal));
            var mac = Text(item.GetValue("ID", StringComparison.Ordinal));
            if (string.IsNullOrEmpty(id))
                id = mac;
            if (string.IsNullOrEmpty(id))
                return;

            if (string.Equals(Text(item.GetValue("ghost", StringComparison.OrdinalIgnoreCase)), "true", StringComparison.OrdinalIgnoreCase))
            {
                _items.Remove(id!);
                return;
            }

            if (!_items.TryGetValue(id!, out var entry))
            {
                entry = new Entry(id!);
                _items[id!] = entry;
            }

            if (mac != null)
                entry.Mac = mac;
            SetIfPresent(item, "Type", v => entry.Type = v);
            SetIfPresent(item, "Status", v => entry.Status = v);
            SetIfPresent(item, "Name", v => entry.Name = v);
            SetIfPresent(item, "Role", v => entry.Role = v);
        }

        private static void SetIfPresent(JObject item, string name, Action<string?> set)
        {
            var token = item.GetValue(name, StringComparison.OrdinalIgnoreCase);
            if (token != null)
                set(Text(token));
        }

        /// <summary>A value as the codec sends it: <c>{"Value":"x"}</c> or a plain scalar.</summary>
        private static string? Text(JToken? token)
        {
            if (token is JObject obj)
                token = obj.GetValue("Value", StringComparison.Ordinal);
            if (token == null || token.Type == JTokenType.Null || token is JContainer)
                return null;
            return token.ToString();
        }

        private string Describe() =>
            string.Join("|", _items.Values.OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => string.Join("\u001f", e.Id, e.Mac, e.Type, e.Status, e.Name, e.Role)));

        private sealed class Entry
        {
            public Entry(string id) => Id = id;
            public string Id { get; }
            public string? Mac { get; set; }
            public string? Type { get; set; }
            public string? Status { get; set; }
            public string? Name { get; set; }
            public string? Role { get; set; }
        }
    }
}
