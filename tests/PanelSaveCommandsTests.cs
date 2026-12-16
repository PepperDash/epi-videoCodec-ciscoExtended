using FluentAssertions;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

public class PanelSaveCommandsTests
{
    [Fact]
    public void Save_names_the_panel_and_ends_with_a_single_dot_line()
    {
        PanelSaveCommands.Save("audio", "<Extensions />", "\r\n").Should().Be(
            "xCommand UserInterface Extensions Panel Save PanelId: \"audio\"\r\n<Extensions />\r\n.\r\n");
    }

    [Fact]
    public void Remove_is_a_single_line()
    {
        PanelSaveCommands.Remove("Classroom", "\r\n").Should().Be(
            "xCommand UserInterface Extensions Panel Remove PanelId: \"Classroom\"\r\n");
    }

    [Fact]
    public void Set_is_the_default_mode() =>
        default(UiExtensionsUpdateMode).Should().Be(UiExtensionsUpdateMode.Set);

    [Fact]
    public void Leaving_Classroom_removes_the_panel_once()
    {
        var removal = new ClassroomPanelRemoval();
        removal.ShouldRemove("Classroom").Should().BeFalse();
        removal.ShouldRemove("Standard").Should().BeTrue();
        removal.ShouldRemove("Standard").Should().BeFalse();
        removal.ShouldRemove("Classroom").Should().BeFalse();
        removal.ShouldRemove("Briefing").Should().BeTrue();
    }

    [Fact]
    public void A_panel_left_from_before_a_restart_is_removed()
    {
        var removal = new ClassroomPanelRemoval();
        removal.ShouldRemove("Standard").Should().BeTrue();

        removal.Reset();
        removal.ShouldRemove("Standard").Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Nothing_is_removed_until_the_room_type_is_known(string? roomType)
    {
        var removal = new ClassroomPanelRemoval();
        removal.ShouldRemove(roomType!).Should().BeFalse();
        removal.ShouldRemove("Standard").Should().BeTrue();
    }
}
