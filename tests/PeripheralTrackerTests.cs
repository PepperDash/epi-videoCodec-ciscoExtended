using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>
/// The Navigator's online state comes from the codec's connected peripherals, matched by the panel's role
/// (Controller for a Navigator, Scheduler for a schedule panel), not by MAC address, so a replaced panel needs no
/// config change. The JSON follows RoomOS's JSON mode for <c>Status Peripherals ConnectedDevice</c>: an item "id",
/// the device's own "ID", and values as {"Value": "..."}. <see cref="RealRoomBarPeripherals"/> is a capture from a
/// Cisco Room Bar running RoomOS 26.8.1.6 with a Room Navigator connected, so the shape, the "Connected",
/// "TouchPanel" and "Controller" strings and the lowercase MAC format are checked against real output.
/// </summary>
public class PeripheralTrackerTests
{
    private const string Mac = "00:50:60:AA:BB:CC";
    private const string Controller = PeripheralTracker.ControllerRole;
    private const string Scheduler = PeripheralTracker.SchedulerRole;

    private static JToken Peripherals(string json) => JObject.Parse(json);

    private static string Device(string id, string status = "Connected", string type = "TouchPanel", string mac = Mac,
        string name = "Cisco Room Navigator", string? role = "Controller")
    {
        var roleJson = role == null ? string.Empty : $$""" "Role": { "Value": "{{role}}" }, """;
        return $$"""
        { "id": "{{id}}", "ID": { "Value": "{{mac}}" }, "Name": { "Value": "{{name}}" }, {{roleJson}} "Type": { "Value": "{{type}}" }, "Status": { "Value": "{{status}}" } }
        """;
    }

    private static JToken Full(params string[] devices) => Peripherals("{ \"ConnectedDevice\": [" + string.Join(",", devices) + "] }");

    private static PeripheralTracker With(params string[] devices)
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(Full(devices));
        return tracker;
    }

    // Online means at least one touch panel with one of the roles is listed and every one listed is connected. With no
    // roles named, they are the Navigator's: Controller, PersistentWebApp and NotSet.
    private static bool Connected(PeripheralTracker tracker, params string[] roles) =>
        PeripheralTracker.AreTouchPanelsConnected(tracker.Snapshot(),
            roles.Length == 0 ? PeripheralTracker.NavigatorRoles.ToArray() : roles);

    [Fact]
    public void A_Connected_Controller_Touch_Panel_Is_Online()
    {
        Connected(With(Device("1001"))).Should().BeTrue();
    }

    [Theory]
    [InlineData("LostConnection")] // what a RoomOS 26.8 Room Bar reports about 20 s after a Navigator is unplugged
    [InlineData("Disconnected")]
    [InlineData("")]
    [InlineData("Unknown")]
    public void A_Touch_Panel_That_Is_Not_Connected_Is_Offline(string status)
    {
        Connected(With(Device("1001", status: status))).Should().BeFalse();
    }

    [Fact]
    public void No_Peripherals_Is_Offline()
    {
        Connected(new PeripheralTracker()).Should().BeFalse();
        Connected(With()).Should().BeFalse();
        PeripheralTracker.AreTouchPanelsConnected(null, Controller).Should().BeFalse();
    }

    [Theory]
    [InlineData("Camera")]
    [InlineData("Microphone")]
    [InlineData("ISDNLink")]
    public void Other_Peripheral_Types_Do_Not_Count(string type)
    {
        Connected(With(Device("1001", type: type))).Should().BeFalse();
    }

    [Fact]
    public void Status_Type_And_Role_Ignore_Case_And_Padding()
    {
        Connected(With(Device("1001", status: " connected ", type: "touchpanel", role: " controller "))).Should().BeTrue();
    }

    // ---- Roles ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_Scheduler_Panel_Does_Not_Make_The_Navigator_Online()
    {
        var tracker = With(Device("1002", role: "Scheduler", name: "Cisco Room Navigator Scheduler"));

        Connected(tracker, Controller).Should().BeFalse("only a scheduler is connected");
        Connected(tracker, Scheduler).Should().BeTrue();
    }

    [Fact]
    public void A_Disconnected_Navigator_Is_Offline_Even_While_A_Scheduler_Is_Connected()
    {
        var tracker = With(Device("1001", status: "Disconnected"), Device("1002", mac: "11:22:33:44:55:66", role: "Scheduler"));

        Connected(tracker, Controller).Should().BeFalse();
        Connected(tracker, Scheduler).Should().BeTrue();
    }

    [Fact]
    public void A_Disconnected_Scheduler_Does_Not_Affect_The_Navigator()
    {
        var tracker = With(Device("1001"), Device("1002", status: "Disconnected", mac: "11:22:33:44:55:66", role: "Scheduler"));

        Connected(tracker, Controller).Should().BeTrue();
        Connected(tracker, Scheduler).Should().BeFalse();
    }

    [Fact]
    public void A_Panel_That_Reports_No_Role_Yet_Counts_As_A_Navigator_But_Not_As_A_Scheduler()
    {
        var tracker = With(Device("1001", role: null));

        Connected(tracker).Should().BeTrue("the codec reports a panel's role after the rest of it");
        Connected(tracker, Scheduler).Should().BeFalse();
        Connected(tracker, Controller).Should().BeFalse("named strictly, a panel with no role is not a Controller");
    }

    // ---- Modes are exclusive: a lockout switches the Navigator between Controller and PersistentWebApp ----------

    [Fact]
    public void The_Navigator_Roles_Are_Controller_PersistentWebApp_And_NotSet()
    {
        PeripheralTracker.NavigatorRoles.Should().Equal("Controller", "PersistentWebApp", "NotSet");
    }

    [Fact]
    public void A_Navigator_In_Persistent_Web_App_Mode_Is_Still_Online()
    {
        var tracker = With(Device("1001", role: "PersistentWebApp"));

        Connected(tracker).Should().BeTrue();
        Connected(tracker, Controller).Should().BeFalse("the codec's modes are exclusive: it is not in Controller mode now");
    }

    [Fact]
    public void A_Lockout_Switching_The_Mode_And_Back_Never_Makes_The_Navigator_Look_Offline()
    {
        var tracker = With(Device("1001", role: "Controller"));
        Connected(tracker).Should().BeTrue();

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Role": { "Value": "PersistentWebApp" } } ] }""")).Should().BeTrue();
        Connected(tracker).Should().BeTrue("the lockout puts the Navigator in PersistentWebApp, which is still the Navigator");

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Role": { "Value": "Controller" } } ] }""")).Should().BeTrue();
        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_Navigator_In_Persistent_Web_App_Mode_That_Loses_Its_Connection_Is_Offline()
    {
        var tracker = With(Device("1001", role: "PersistentWebApp"));

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "LostConnection" } } ] }"""));

        Connected(tracker).Should().BeFalse();
    }

    [Fact]
    public void A_Scheduler_Is_Not_A_Navigator_In_Any_Mode()
    {
        var tracker = With(Device("1002", role: "Scheduler"));

        Connected(tracker).Should().BeFalse();
        Connected(tracker, Scheduler).Should().BeTrue();
    }

    [Theory]
    [InlineData("CameraAuto")]
    [InlineData("CameraManual")]
    [InlineData("CameraSpeakerTrackPrimary")]
    [InlineData("CameraSpeakerTrackSecondary")]
    public void An_External_Camera_Never_Counts_Whatever_Its_Role_Or_Status(string cameraRole)
    {
        var navigator = Device("1001", role: "Controller");
        var camera = Device("2001", type: "Camera", role: cameraRole, mac: "AA:AA:AA:AA:AA:AA", status: "LostConnection");

        Connected(With(navigator, camera)).Should().BeTrue("a camera that has lost its connection is not the Navigator");
        Connected(With(camera)).Should().BeFalse("a camera is not a touch panel");
    }

    [Fact]
    public void With_Several_Controllers_All_Connected_Is_Online()
    {
        Connected(With(Device("1001"), Device("1002", mac: "11:22:33:44:55:66"))).Should().BeTrue();
    }

    [Theory]
    [InlineData("LostConnection")]
    [InlineData("Disconnected")]
    public void With_Several_Controllers_One_That_Is_Not_Connected_Makes_It_Offline(string status)
    {
        var tracker = With(Device("1001"), Device("1002", mac: "11:22:33:44:55:66", status: status));

        Connected(tracker).Should().BeFalse("every Navigator must be connected, and one is not");
    }

    [Fact]
    public void A_Disconnected_Scheduler_Does_Not_Make_The_Navigators_Offline()
    {
        var tracker = With(Device("1001"), Device("1002", mac: "11:22:33:44:55:66"),
            Device("1003", mac: "99:88:77:66:55:44", role: "Scheduler", status: "LostConnection"));

        Connected(tracker, Controller).Should().BeTrue();
    }

    [Fact]
    public void A_Navigator_The_Codec_Has_Dropped_Is_No_Longer_Seen()
    {
        // Two Navigators; one is unplugged and, about a minute later, the codec removes it from its list. The panel
        // the codec has forgotten can't be seen, so the one left connected reads as online. How many panels a room
        // should have is the codec's own Peripherals Profile TouchPanels setting, which is not read here.
        var tracker = With(Device("1001"), Device("1002", mac: "11:22:33:44:55:66"));
        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1002", "ghost": "True" } ] }"""));

        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void No_Navigator_At_All_Is_Never_Online()
    {
        Connected(new PeripheralTracker()).Should().BeFalse();
        Connected(With(Device("1002", role: "Scheduler"))).Should().BeFalse("a scheduler is not a Navigator");
    }

    // ---- Replacing the hardware ---------------------------------------------------------------------------------

    [Fact]
    public void A_Replacement_Navigator_With_A_New_Mac_Is_Online_Without_Any_Config_Change()
    {
        // The old unit loses its connection, and a new one (new id, new MAC address, same role) connects in its place.
        var tracker = With(Device("1001", mac: "d8:62:ca:3d:96:fc"));
        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "LostConnection" } } ] }"""));
        Connected(tracker).Should().BeFalse("the old unit is gone");

        tracker.Apply(Full(Device("1007", mac: "aa:bb:cc:dd:ee:ff")));
        Connected(tracker).Should().BeFalse("the old unit is still listed as lost until the codec drops it");

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "ghost": "True" } ] }"""));
        Connected(tracker).Should().BeTrue("the new unit has the Controller role, whatever its MAC address");
    }

    [Fact]
    public void A_Removed_Navigator_Then_A_New_One_Is_Online()
    {
        var tracker = With(Device("1001", mac: "d8:62:ca:3d:96:fc"));
        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "ghost": "true" } ] }"""));
        Connected(tracker).Should().BeFalse();

        tracker.Apply(Full(Device("1002", mac: "aa:bb:cc:dd:ee:ff")));

        Connected(tracker).Should().BeTrue();
    }

    // ---- Reading the codec's JSON -------------------------------------------------------------------------------

    [Fact]
    public void Plain_String_Values_Are_Read_Like_Value_Objects()
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "ID": "00:50:60:AA:BB:CC", "Role": "Controller", "Type": "TouchPanel", "Status": "Connected" } ] }"""));

        Connected(tracker).Should().BeTrue();
        tracker.Snapshot().Single().Mac.Should().Be(Mac);
    }

    [Fact]
    public void A_Single_Device_Not_In_A_List_Is_Read()
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(Peripherals("{ \"ConnectedDevice\": " + Device("1001") + " }"));

        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void Feedback_Of_One_Changed_Field_Updates_That_Device_Only()
    {
        var tracker = With(Device("1001"), Device("1002", type: "Camera", mac: "AA:AA:AA:AA:AA:AA"));

        var changed = tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "Disconnected" } } ] }"""));

        changed.Should().BeTrue();
        Connected(tracker).Should().BeFalse();
        var snapshot = tracker.Snapshot();
        snapshot.Should().HaveCount(2);
        var navigator = snapshot.Single(p => p.Id == "1001");
        navigator.Mac.Should().Be(Mac, "fields the update did not mention are kept");
        navigator.Type.Should().Be("TouchPanel");
        navigator.Role.Should().Be("Controller");
    }

    [Fact]
    public void A_Device_That_Reconnects_Is_Online_Again()
    {
        var tracker = With(Device("1001", status: "Disconnected"));
        Connected(tracker).Should().BeFalse();

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "Connected" } } ] }""")).Should().BeTrue();

        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_New_Device_In_Feedback_Is_Added()
    {
        var tracker = With(Device("1002", type: "Camera"));

        tracker.Apply(Full(Device("1001"))).Should().BeTrue();

        tracker.Snapshot().Should().HaveCount(2);
        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_Ghost_Removes_The_Device()
    {
        var tracker = With(Device("1001"));

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "ghost": "true" } ] }""")).Should().BeTrue();

        tracker.Snapshot().Should().BeEmpty();
        Connected(tracker).Should().BeFalse();
    }

    [Fact]
    public void Repeating_A_Document_Reports_No_Change()
    {
        var tracker = With(Device("1001"));

        tracker.Apply(Full(Device("1001"))).Should().BeFalse("the same list again changes nothing, so nobody is notified");
        tracker.Snapshot().Should().HaveCount(1);
    }

    [Fact]
    public void A_Role_Change_Is_A_Change()
    {
        var tracker = With(Device("1001", role: "Controller"));

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Role": { "Value": "Scheduler" } } ] }""")).Should().BeTrue();

        Connected(tracker, Controller).Should().BeFalse();
        Connected(tracker, Scheduler).Should().BeTrue();
    }

    [Fact]
    public void Clear_Forgets_Everything_And_Reports_Whether_There_Was_Anything()
    {
        var tracker = With(Device("1001"));

        tracker.Clear().Should().BeTrue();
        tracker.Snapshot().Should().BeEmpty();
        Connected(tracker).Should().BeFalse();
        tracker.Clear().Should().BeFalse();
    }

    [Theory]
    [InlineData("""{ }""")]
    [InlineData("""{ "ConnectedDevice": null }""")]
    [InlineData("""{ "ConnectedDevice": [] }""")]
    [InlineData("""{ "ConnectedDevice": [ null, 5, "x", [], {} ] }""")]
    [InlineData("""{ "ConnectedDevice": [ { "id": { "Value": { "nested": 1 } } } ] }""")]
    [InlineData("""{ "ConnectedDevice": "nonsense" }""")]
    public void Malformed_Documents_Do_Not_Throw_And_Leave_The_List_Alone(string json)
    {
        var tracker = With(Device("1001"));

        var act = () => tracker.Apply(Peripherals(json));

        act.Should().NotThrow();
        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void Null_And_Non_Object_Tokens_Are_Ignored()
    {
        var tracker = new PeripheralTracker();

        tracker.Apply(null).Should().BeFalse();
        tracker.Apply(new JArray()).Should().BeFalse();
        tracker.Apply(JValue.CreateNull()).Should().BeFalse();
    }

    [Fact]
    public void An_Item_Without_Id_Uses_The_Devices_Own_Id()
    {
        var tracker = new PeripheralTracker();

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "ID": { "Value": "00:50:60:AA:BB:CC" }, "Role": "Controller", "Type": "TouchPanel", "Status": "Connected" } ] }"""));

        tracker.Snapshot().Single().Id.Should().Be("00:50:60:AA:BB:CC");
        Connected(tracker).Should().BeTrue();
    }

    // ---- A real capture -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>xStatus Peripherals</c> from a Cisco Room Bar (RoomOS 26.8.1.6) with a Room Navigator connected, as the
    /// codec printed it in JSON mode (2026-12-01).
    /// </summary>
    private const string RealRoomBarPeripherals = """
        {
          "Status": {
            "Peripherals": {
              "ConnectedDevice": [
                {
                  "DRAM": { "Value": "4" },
                  "HardwareInfo": { "Value": "73-101864-1" },
                  "ID": { "Value": "d8:62:ca:3d:96:fc" },
                  "Location": { "Value": "InsideRoom" },
                  "Model": { "Value": "TableStand" },
                  "Name": { "Value": "Cisco Room Navigator" },
                  "NetworkAddress": { "Value": "169.254.1.41" },
                  "Role": { "Value": "Controller" },
                  "RoomAnalytics": {
                    "AirQuality": { "Index": { "Value": "2.3" }, "TVOCppb": { "Value": "224" } },
                    "AmbientTemperature": { "Value": "23.0" },
                    "RelativeHumidity": { "Value": "28" }
                  },
                  "SerialNumber": { "Value": "FVH3014SKG7" },
                  "SoftwareInfo": { "Value": "ce26.8.1.6.e4f8f07bed3" },
                  "Status": { "Value": "Connected" },
                  "Type": { "Value": "TouchPanel" },
                  "UpgradeStatus": { "Value": "None" },
                  "id": "1001"
                }
              ],
              "PinPairing": { "TimeRemaining": { "Value": "0" } }
            }
          }
        }
        """;

    private static PeripheralTracker FromRealCapture()
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(JObject.Parse(RealRoomBarPeripherals).SelectToken("Status.Peripherals"));
        return tracker;
    }

    [Fact]
    public void A_Real_Room_Bar_Capture_Lists_The_Navigator()
    {
        var device = FromRealCapture().Snapshot().Should().ContainSingle().Subject;

        device.Id.Should().Be("1001");
        device.Mac.Should().Be("d8:62:ca:3d:96:fc");
        device.Type.Should().Be("TouchPanel");
        device.Status.Should().Be("Connected");
        device.Name.Should().Be("Cisco Room Navigator");
        device.Role.Should().Be("Controller");
    }

    [Fact]
    public void A_Real_Room_Bar_Capture_Is_A_Controller_And_Not_A_Scheduler()
    {
        var tracker = FromRealCapture();

        Connected(tracker, Controller).Should().BeTrue();
        Connected(tracker, Scheduler).Should().BeFalse();
    }

    [Fact]
    public void A_Real_Room_Bar_Navigator_Going_Offline_Is_Seen_From_A_Partial_Update()
    {
        var tracker = FromRealCapture();

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "Disconnected" } } ] }""")).Should().BeTrue();

        Connected(tracker).Should().BeFalse();
        tracker.Snapshot().Single().Mac.Should().Be("d8:62:ca:3d:96:fc", "the update named only the changed field");
    }

    /// <summary>
    /// The feedback a Room Bar sent (09:27-09:29, 2026-12-01) while a Navigator was connected and then unplugged: routine
    /// RoomAnalytics partials, then "LostConnection" about 20 s after the unplug, then a ghost about 60 s later.
    /// </summary>
    private static readonly string[] RealUnplugFeedback =
    {
        """{ "ConnectedDevice": [ { "RoomAnalytics": { "AmbientTemperature": { "Value": "23.2" } }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "RoomAnalytics": { "AirQuality": { "Index": { "Value": "2.4" }, "TVOCppb": { "Value": "237" } } }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "Status": { "Value": "LostConnection" }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "ghost": "True", "id": "1001" } ] }""",
    };

    [Fact]
    public void Routine_Room_Analytics_Updates_Change_Nothing()
    {
        var tracker = FromRealCapture();

        tracker.Apply(Peripherals(RealUnplugFeedback[0])).Should().BeFalse();
        tracker.Apply(Peripherals(RealUnplugFeedback[1])).Should().BeFalse();

        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_Real_Unplug_Goes_Offline_On_Lost_Connection_And_Is_Removed_By_The_Ghost()
    {
        var tracker = FromRealCapture();
        foreach (var routine in RealUnplugFeedback.Take(2))
            tracker.Apply(Peripherals(routine));

        tracker.Apply(Peripherals(RealUnplugFeedback[2])).Should().BeTrue();
        Connected(tracker).Should().BeFalse("LostConnection is not Connected, about 20 s after the unplug");
        tracker.Snapshot().Should().ContainSingle("the device is still listed until the ghost");

        tracker.Apply(Peripherals(RealUnplugFeedback[3])).Should().BeTrue();
        tracker.Snapshot().Should().BeEmpty();
        Connected(tracker).Should().BeFalse();
    }

    [Fact]
    public void A_Navigator_Plugged_Back_In_After_A_Real_Unplug_Is_Online_Again()
    {
        var tracker = FromRealCapture();
        foreach (var feedback in RealUnplugFeedback)
            tracker.Apply(Peripherals(feedback));
        Connected(tracker).Should().BeFalse();

        // The codec lists it again with a full item (the item id may be new).
        tracker.Apply(Full(Device("1002", mac: "d8:62:ca:3d:96:fc"))).Should().BeTrue();

        Connected(tracker).Should().BeTrue();
    }

    /// <summary>
    /// The feedback the same Room Bar sent when the Navigator was plugged back in (09:49:00, 2026-12-01), about 70 s
    /// after the plug-in: the full item first, with Status and Type but no Role and Location "NotSet", then the rest
    /// in separate documents. Each document arrived twice (two registrations covered the path).
    /// </summary>
    private static readonly string[] RealReconnectFeedback =
    {
        """{ "ConnectedDevice": [ { "DRAM": { "Value": "4" }, "HardwareInfo": { "Value": "73-101864-1" }, "ID": { "Value": "d8:62:ca:3d:96:fc" }, "Location": { "Value": "NotSet" }, "Name": { "Value": "Cisco Room Navigator" }, "NetworkAddress": { "Value": "169.254.1.41" }, "SerialNumber": { "Value": "FVH3014SKG7" }, "SoftwareInfo": { "Value": "ce26.8.1.6.e4f8f07bed3" }, "Status": { "Value": "Connected" }, "Type": { "Value": "TouchPanel" }, "UpgradeStatus": { "Value": "None" }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "Location": { "Value": "InsideRoom" }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "Role": { "Value": "Controller" }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "Model": { "Value": "TableStand" }, "id": "1001" } ] }""",
        """{ "ConnectedDevice": [ { "RoomAnalytics": { "AmbientTemperature": { "Value": "19.3" } }, "id": "1001" } ] }""",
    };

    private static PeripheralTracker AfterRealUnplug()
    {
        var tracker = FromRealCapture();
        foreach (var feedback in RealUnplugFeedback)
            tracker.Apply(Peripherals(feedback));
        return tracker;
    }

    [Fact]
    public void A_Real_Reconnect_Is_Online_From_The_First_Document_And_Stays_Online_As_The_Role_Arrives()
    {
        var tracker = AfterRealUnplug();
        Connected(tracker).Should().BeFalse();

        tracker.Apply(Peripherals(RealReconnectFeedback[0])).Should().BeTrue();
        Connected(tracker).Should().BeTrue("Connected and a touch panel, and no role is reported yet, which counts as a Controller");

        foreach (var rest in RealReconnectFeedback.Skip(1))
        {
            tracker.Apply(Peripherals(rest));
            Connected(tracker).Should().BeTrue();
        }

        var device = tracker.Snapshot().Should().ContainSingle().Subject;
        device.Id.Should().Be("1001", "it came back as the same item");
        device.Role.Should().Be("Controller");
        device.Mac.Should().Be("d8:62:ca:3d:96:fc");
    }

    [Fact]
    public void Each_Real_Reconnect_Document_Arriving_Twice_Changes_Nothing_The_Second_Time()
    {
        var tracker = AfterRealUnplug();

        foreach (var feedback in RealReconnectFeedback)
        {
            tracker.Apply(Peripherals(feedback));
            tracker.Apply(Peripherals(feedback)).Should().BeFalse("two registrations send every document twice");
        }

        Connected(tracker).Should().BeTrue();
    }

    // ---- A real PWA mode switch (Room Bar, RoomOS 26.8.1.6, 2026-12-01 12:33-12:34) -----------------------------------
    // The Navigator stayed Connected throughout. Switching in sent Type then Role about 50 ms apart; a full status read
    // while in the mode showed Type PersistentWebApp and Role PersistentWebApp; switching back sent Type then Role again.

    private const string RealPwaSwitchInType = """{ "ConnectedDevice": [ { "Type": { "Value": "PersistentWebApp" }, "id": "1001" } ] }""";
    private const string RealPwaSwitchInRole = """{ "ConnectedDevice": [ { "Role": { "Value": "PersistentWebApp" }, "id": "1001" } ] }""";
    private const string RealPwaSwitchBackType = """{ "ConnectedDevice": [ { "Type": { "Value": "TouchPanel" }, "id": "1001" } ] }""";
    private const string RealPwaSwitchBackRole = """{ "ConnectedDevice": [ { "Role": { "Value": "Controller" }, "id": "1001" } ] }""";

    private const string RealPwaStatusRead = """
        { "ConnectedDevice": [ {
          "DRAM": { "Value": "4" }, "HardwareInfo": { "Value": "73-101864-1" }, "ID": { "Value": "d8:62:ca:3d:96:fc" },
          "Location": { "Value": "InsideRoom" }, "Model": { "Value": "TableStand" }, "Name": { "Value": "Cisco Room Navigator" },
          "NetworkAddress": { "Value": "169.254.1.41" }, "Role": { "Value": "PersistentWebApp" },
          "SerialNumber": { "Value": "FVH3014SKG7" }, "SoftwareInfo": { "Value": "ce26.8.1.6.e4f8f07bed3" },
          "Status": { "Value": "Connected" }, "Type": { "Value": "PersistentWebApp" }, "UpgradeStatus": { "Value": "None" },
          "id": "1001" } ] }
        """;

    [Fact]
    public void A_Real_Pwa_Switch_In_Never_Makes_The_Navigator_Look_Offline_At_Any_Step()
    {
        var tracker = FromRealCapture();
        Connected(tracker).Should().BeTrue();

        // Type changes first, then the role: in between it is a PersistentWebApp type with the old Controller role.
        tracker.Apply(Peripherals(RealPwaSwitchInType)).Should().BeTrue();
        Connected(tracker).Should().BeTrue("a panel switched to persistent web app mode is still the Navigator");

        tracker.Apply(Peripherals(RealPwaSwitchInRole)).Should().BeTrue();
        Connected(tracker).Should().BeTrue();

        var device = tracker.Snapshot().Should().ContainSingle().Subject;
        device.Type.Should().Be("PersistentWebApp");
        device.Role.Should().Be("PersistentWebApp");
        device.Status.Should().Be("Connected");
    }

    [Fact]
    public void A_Real_Pwa_Status_Read_Lists_The_Navigator_As_Online()
    {
        var tracker = new PeripheralTracker();

        tracker.Apply(Peripherals(RealPwaStatusRead));

        Connected(tracker).Should().BeTrue("the type and role are both PersistentWebApp, and it is connected");
        Connected(tracker, Controller).Should().BeFalse("the codec's modes are exclusive");
    }

    [Fact]
    public void A_Real_Pwa_Switch_Back_Never_Makes_The_Navigator_Look_Offline_At_Any_Step()
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(Peripherals(RealPwaStatusRead));

        tracker.Apply(Peripherals(RealPwaSwitchBackType)).Should().BeTrue();
        Connected(tracker).Should().BeTrue("in between it is a TouchPanel type with the old PersistentWebApp role");

        tracker.Apply(Peripherals(RealPwaSwitchBackRole)).Should().BeTrue();
        Connected(tracker).Should().BeTrue();

        var device = tracker.Snapshot().Should().ContainSingle().Subject;
        device.Type.Should().Be("TouchPanel");
        device.Role.Should().Be("Controller");
    }

    [Fact]
    public void The_Whole_Real_Pwa_Round_Trip_Is_Online_From_Start_To_End()
    {
        var tracker = FromRealCapture();
        var states = new List<bool> { Connected(tracker) };

        foreach (var document in new[] { RealPwaSwitchInType, RealPwaSwitchInRole, RealPwaSwitchBackType, RealPwaSwitchBackRole })
        {
            tracker.Apply(Peripherals(document));
            states.Add(Connected(tracker));
        }

        states.Should().AllBeEquivalentTo(true);
    }

    [Fact]
    public void A_Persistent_Web_App_Panel_That_Loses_Its_Connection_Is_Offline()
    {
        var tracker = new PeripheralTracker();
        tracker.Apply(Peripherals(RealPwaStatusRead));

        tracker.Apply(Peripherals("""{ "ConnectedDevice": [ { "id": "1001", "Status": { "Value": "LostConnection" } } ] }"""));

        Connected(tracker).Should().BeFalse();
    }

    [Theory]
    [InlineData("TouchPanel", true)]
    [InlineData("PersistentWebApp", true)]
    [InlineData(" persistentwebapp ", true)]
    [InlineData("Camera", false)]
    [InlineData("Microphone", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_Touch_Panel_And_Persistent_Web_App_Are_Navigator_Types(string? type, bool expected)
    {
        PeripheralTracker.IsNavigatorType(type).Should().Be(expected);
    }

    // ---- A reply that lists every peripheral replaces the list (a full status, or xStatus Peripherals) -----------

    [Fact]
    public void A_Replacement_Removes_A_Peripheral_The_Reply_No_Longer_Lists()
    {
        // A panel was Connected when the session ended. In the new session's full status it is not listed, and merging
        // could not show that: it would stay Connected for as long as the codec sent no change about it.
        var tracker = FromRealCapture();
        Connected(tracker).Should().BeTrue();

        tracker.Replace(Peripherals("""{ "PinPairing": { "TimeRemaining": { "Value": "0" } } }""")).Should().BeTrue();

        tracker.Snapshot().Should().BeEmpty();
        Connected(tracker).Should().BeFalse();
    }

    [Fact]
    public void A_Replacement_With_No_Peripherals_Node_At_All_Empties_The_List()
    {
        var tracker = FromRealCapture();

        tracker.Replace(null).Should().BeTrue();

        tracker.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public void A_Replacement_Keeps_The_Peripherals_It_Lists_And_Drops_The_Rest()
    {
        var tracker = With(Device("1001"), Device("1002", mac: "11:22:33:44:55:66", type: "Camera", role: "CameraAuto"));

        tracker.Replace(Full(Device("1001"))).Should().BeTrue();

        tracker.Snapshot().Should().ContainSingle().Which.Id.Should().Be("1001");
        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_Replacement_Takes_The_Replies_Values_Not_The_Old_Ones()
    {
        var tracker = FromRealCapture();

        // The codec says the Navigator is not connected any more, in a reply that lists it with a new status.
        tracker.Replace(Full(Device("1001", status: "LostConnection"))).Should().BeTrue();

        Connected(tracker).Should().BeFalse();
        tracker.Snapshot().Single().Role.Should().Be("Controller", "the reply, not the old list, is the source of every field");
    }

    [Fact]
    public void A_Replacement_Brings_Back_A_Peripheral_An_Empty_List_Lacked()
    {
        // The list was cleared (the monitor-recovery case: nothing arrives about an unchanged, connected Navigator).
        var tracker = FromRealCapture();
        tracker.Clear();
        Connected(tracker).Should().BeFalse();

        tracker.Replace(Peripherals(RealPeripheralsDocument())).Should().BeTrue();

        Connected(tracker).Should().BeTrue("asking the codec for the peripherals refills the list");
    }

    [Fact]
    public void Replacing_With_The_Same_List_Reports_No_Change()
    {
        var tracker = FromRealCapture();

        tracker.Replace(Peripherals(RealPeripheralsDocument())).Should().BeFalse("nothing is notified when nothing differs");
        Connected(tracker).Should().BeTrue();
    }

    [Fact]
    public void A_Replacement_Is_Not_Half_Done_When_The_Reply_Cannot_Be_Read()
    {
        var tracker = FromRealCapture();

        var act = () => tracker.Replace(Peripherals("""{ "ConnectedDevice": "nonsense" }"""));

        act.Should().NotThrow();
        // A document that lists no usable peripheral replaces the list with an empty one, never with part of it.
        tracker.Snapshot().Should().BeEmpty();
    }

    private static string RealPeripheralsDocument() =>
        JObject.Parse(RealRoomBarPeripherals).SelectToken("Status.Peripherals")!.ToString();

    [Fact]
    public async Task Concurrent_Updates_And_Reads_Are_Safe()
    {
        var tracker = new PeripheralTracker();
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
                tracker.Apply(Full(Device((1000 + (i % 5)).ToString(), status: i % 2 == 0 ? "Connected" : "Disconnected")));
        }));
        var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
                _ = Connected(tracker);
        }));

        var act = async () => await Task.WhenAll(writers.Concat(readers));

        await act.Should().NotThrowAsync();
    }
}
