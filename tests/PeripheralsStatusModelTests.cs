using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>
/// The real <c>CiscoCodecStatus.Peripherals</c> model, populated the way the plugin populates its long-lived status
/// model (the real <see cref="StateModelContractResolver"/>), from documents a Room Bar (RoomOS 26.8.1.6) sent when a
/// Room Navigator was connected, unplugged and plugged back in (2026-12-01).
/// </summary>
[Collection("ValueProperty counters")] // the resolver shares ValueProperty's static state with the other model tests
public class PeripheralsStatusModelTests
{
    private static readonly StateModelContractResolver Resolver = new();

    private const string FullList = """
        {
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
              "RoomAnalytics": { "AmbientTemperature": { "Value": "23.0" } },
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
        """;

    private static void Populate(CiscoCodecStatus.Peripherals model, string json) =>
        CodecJson.PopulateFromToken(JToken.Parse(json), model, Resolver.Settings);

    private static CiscoCodecStatus.Peripherals FromFullList()
    {
        var model = new CiscoCodecStatus.Peripherals();
        Populate(model, FullList);
        return model;
    }

    [Fact]
    public void A_Real_Full_List_Populates_Every_Field_We_Model()
    {
        var device = FromFullList().ConnectedDevices.Should().ContainSingle().Subject;

        device.ConnectedDeviceItemId.Should().Be("1001");
        device.ConnectedDeviceId.Value.Should().Be("d8:62:ca:3d:96:fc", "the device's own id is the MAC address");
        device.Name.Value.Should().Be("Cisco Room Navigator");
        device.Type.Value.Should().Be("TouchPanel");
        device.Status.Value.Should().Be("Connected", "the status was typed as the root Status class and could not hold this");
        device.Role.Value.Should().Be("Controller");
        device.Location.Value.Should().Be("InsideRoom");
        device.Model.Value.Should().Be("TableStand");
        device.SerialNumber.Value.Should().Be("FVH3014SKG7");
        device.NetworkAddress.Value.Should().Be("169.254.1.41");
        device.HardwareInfo.Value.Should().Be("73-101864-1");
        device.SoftwareInfo.Value.Should().Be("ce26.8.1.6.e4f8f07bed3");
        device.UpgradeStatus.Value.Should().Be("None");
    }

    [Fact]
    public void A_Partial_Update_Changes_One_Field_Of_The_Same_Device()
    {
        var model = FromFullList();

        Populate(model, """{ "ConnectedDevice": [ { "Status": { "Value": "LostConnection" }, "id": "1001" } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle("the update merges by item id instead of replacing the list").Subject;
        device.Status.Value.Should().Be("LostConnection");
        device.Name.Value.Should().Be("Cisco Room Navigator", "fields the update did not name are kept");
        device.ConnectedDeviceId.Value.Should().Be("d8:62:ca:3d:96:fc");
        device.Role.Value.Should().Be("Controller");
    }

    [Fact]
    public void The_Devices_Own_Id_Is_Not_Mistaken_For_The_Item_Id()
    {
        // Both "id" and "ID" are named id ignoring case. If the MAC were taken as the item id, an update naming item
        // 1001 would not match the stored item and a second one would be added.
        var model = FromFullList();

        Populate(model, """{ "ConnectedDevice": [ { "id": "1001", "ID": { "Value": "aa:bb:cc:dd:ee:ff" } } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle().Subject;
        device.ConnectedDeviceItemId.Should().Be("1001");
        device.ConnectedDeviceId.Value.Should().Be("aa:bb:cc:dd:ee:ff");
    }

    [Fact]
    public void A_Ghost_Removes_The_Device()
    {
        var model = FromFullList();

        Populate(model, """{ "ConnectedDevice": [ { "ghost": "True", "id": "1001" } ] }""");

        model.ConnectedDevices.Should().BeEmpty();
    }

    [Fact]
    public void A_Device_The_Codec_Lists_Again_Is_Added()
    {
        var model = FromFullList();
        Populate(model, """{ "ConnectedDevice": [ { "ghost": "True", "id": "1001" } ] }""");

        Populate(model, """{ "ConnectedDevice": [ { "ID": { "Value": "d8:62:ca:3d:96:fc" }, "Status": { "Value": "Connected" }, "Type": { "Value": "TouchPanel" }, "id": "1001" } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle().Subject;
        device.Status.Value.Should().Be("Connected");
        device.Role.Should().BeNull("the role arrives in a later document");
    }

    [Fact]
    public void The_Same_Document_Twice_Does_Not_Grow_The_List()
    {
        var model = FromFullList();

        Populate(model, FullList);
        Populate(model, FullList);

        model.ConnectedDevices.Should().ContainSingle("two registrations send every document twice");
    }

    [Fact]
    public void An_Update_To_One_Device_Leaves_The_Others_Alone()
    {
        var model = FromFullList();
        Populate(model, """
            { "ConnectedDevice": [
              { "ID": { "Value": "11:22:33:44:55:66" }, "Role": { "Value": "Scheduler" }, "Status": { "Value": "Connected" }, "Type": { "Value": "TouchPanel" }, "id": "1002" }
            ] }
            """);

        Populate(model, """{ "ConnectedDevice": [ { "Status": { "Value": "LostConnection" }, "id": "1002" } ] }""");

        model.ConnectedDevices.Should().HaveCount(2);
        model.ConnectedDevices.Single(d => d.ConnectedDeviceItemId == "1001").Status.Value.Should().Be("Connected");
        model.ConnectedDevices.Single(d => d.ConnectedDeviceItemId == "1002").Status.Value.Should().Be("LostConnection");
    }

    [Fact]
    public void Routine_Room_Analytics_Updates_Leave_The_Modelled_Fields_Alone()
    {
        var model = FromFullList();

        Populate(model, """{ "ConnectedDevice": [ { "RoomAnalytics": { "AirQuality": { "Index": { "Value": "2.4" } } }, "id": "1001" } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle().Subject;
        device.Status.Value.Should().Be("Connected");
        device.Type.Value.Should().Be("TouchPanel");
    }

    [Fact]
    public void A_Real_Unplug_And_Reconnect_Leave_One_Connected_Navigator_With_Its_Role()
    {
        var model = FromFullList();
        Populate(model, """{ "ConnectedDevice": [ { "Status": { "Value": "LostConnection" }, "id": "1001" } ] }""");
        Populate(model, """{ "ConnectedDevice": [ { "ghost": "True", "id": "1001" } ] }""");
        model.ConnectedDevices.Should().BeEmpty();

        Populate(model, """{ "ConnectedDevice": [ { "ID": { "Value": "d8:62:ca:3d:96:fc" }, "Location": { "Value": "NotSet" }, "Name": { "Value": "Cisco Room Navigator" }, "Status": { "Value": "Connected" }, "Type": { "Value": "TouchPanel" }, "id": "1001" } ] }""");
        Populate(model, """{ "ConnectedDevice": [ { "Role": { "Value": "Controller" }, "id": "1001" } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle().Subject;
        device.Status.Value.Should().Be("Connected");
        device.Role.Value.Should().Be("Controller");
    }

    [Fact]
    public void A_Real_Pwa_Switch_Changes_The_Type_And_The_Role_Of_The_Same_Device()
    {
        var model = FromFullList();

        Populate(model, """{ "ConnectedDevice": [ { "Type": { "Value": "PersistentWebApp" }, "id": "1001" } ] }""");
        Populate(model, """{ "ConnectedDevice": [ { "Role": { "Value": "PersistentWebApp" }, "id": "1001" } ] }""");

        var device = model.ConnectedDevices.Should().ContainSingle().Subject;
        device.Type.Value.Should().Be("PersistentWebApp", "switching a Navigator to that mode changes its type as well as its role");
        device.Role.Value.Should().Be("PersistentWebApp");
        device.Status.Value.Should().Be("Connected", "the panel stays connected through the switch");

        Populate(model, """{ "ConnectedDevice": [ { "Type": { "Value": "TouchPanel" }, "id": "1001" } ] }""");
        Populate(model, """{ "ConnectedDevice": [ { "Role": { "Value": "Controller" }, "id": "1001" } ] }""");

        model.ConnectedDevices.Should().ContainSingle().Which.Type.Value.Should().Be("TouchPanel");
    }

    [Fact]
    public void An_Empty_Peripherals_Document_Leaves_An_Empty_List()
    {
        var model = new CiscoCodecStatus.Peripherals();

        Populate(model, "{ }");

        model.ConnectedDevices.Should().NotBeNull().And.BeEmpty();
    }
}
