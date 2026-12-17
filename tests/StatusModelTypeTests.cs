using FluentAssertions;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>
/// A guard on the shape of the status model, read from the built plugin by reflection (as the factory tests do).
/// </summary>
public class StatusModelTypeTests
{
    private const string ModelType = "PepperDash.Essentials.Plugin.CiscoRoomOsCodec.CiscoCodecStatus";

    /// <summary>
    /// Inside <c>CiscoCodecStatus</c> the name <c>Status</c> is the root class that holds Audio, Cameras and the rest. A
    /// property written as <c>public Status Status</c> in a nested class compiled but could never hold the codec's
    /// <c>{"Value": "..."}</c>, and populating it built a whole new root tree for nothing. A status value is a
    /// <c>StatusString</c>; only <c>RootObject</c> holds the root <c>Status</c>.
    /// </summary>
    [Fact]
    public void No_Nested_Model_Class_Except_The_Root_Holds_The_Root_Status_Class()
    {
        var assembly = AssemblyFixture.PluginAssembly;
        var root = assembly.GetType(ModelType + "+Status")!;
        root.Should().NotBeNull("the root status class is part of the model");

        var offenders = assembly.GetTypes()
            .Where(t => t.DeclaringType?.FullName == ModelType && t.Name != "RootObject")
            .SelectMany(t => t.GetProperties().Where(p => p.PropertyType == root).Select(p => $"{t.Name}.{p.Name}"))
            .ToList();

        offenders.Should().BeEmpty("a status value is a StatusString, not the root Status class");
    }

    [Fact]
    public void The_Peripheral_Item_Has_Both_An_Item_Id_And_A_Device_Id()
    {
        var device = AssemblyFixture.PluginAssembly.GetType(ModelType + "+ConnectedDevice")!;

        device.GetProperty("ConnectedDeviceItemId").Should().NotBeNull();
        device.GetProperty("ConnectedDeviceId").Should().NotBeNull("the MAC address is the device's own id, separate from the item id");
    }
}
