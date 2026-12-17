using FluentAssertions;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>
/// sharingStart presents the selected source, else the one being presented, else sharing.defaultPresentationSource,
/// so it works at boot and after a stop without a route first. A camera connector is never presented as the default,
/// nor is the default before the codec has said which connectors are cameras.
/// </summary>
public class PresentationSourceChoiceTests
{
    private static bool NoCameras(int connector) => false;
    private static bool AllKnown(int connector) => true;
    private static bool NoneKnown(int connector) => false;

    [Fact]
    public void Selected_source_wins_over_the_default()
    {
        PresentationSourceChoice.Resolve(selected: 3, active: 0, configuredDefault: 2, NoCameras, AllKnown)
            .Should().Be(3);
    }

    [Fact]
    public void Selected_source_wins_over_the_active_source()
    {
        PresentationSourceChoice.Resolve(selected: 3, active: 4, configuredDefault: 2, NoCameras, AllKnown)
            .Should().Be(3);
    }

    [Fact]
    public void Active_source_wins_over_the_default_when_nothing_is_selected()
    {
        // A share started from the Navigator, then a sending-mode change: it keeps presenting connector 3.
        PresentationSourceChoice.Resolve(selected: 0, active: 3, configuredDefault: 2, NoCameras, AllKnown)
            .Should().Be(3);
    }

    [Fact]
    public void Active_source_is_kept_before_connector_types_are_known()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 3, configuredDefault: 2, NoCameras, NoneKnown)
            .Should().Be(3);
    }

    [Fact]
    public void Default_is_used_when_nothing_is_selected_or_presented()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: 2, NoCameras, AllKnown)
            .Should().Be(2);
    }

    [Fact]
    public void Default_is_not_used_before_connector_types_are_known()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: 2, NoCameras, NoneKnown)
            .Should().Be(0, "until then every connector looks like it is not a camera");
    }

    [Fact]
    public void Default_is_not_used_when_only_another_connectors_type_is_known()
    {
        // A partial configuration update for connector 1 arrived; the default, connector 2, is still unknown.
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: 2, NoCameras,
                connector => connector == 1)
            .Should().Be(0, "connector 2 may still be a camera");
    }

    [Fact]
    public void Nothing_to_present_without_a_selection_or_a_default()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: 0, NoCameras, AllKnown)
            .Should().Be(0, "sharingStart then does nothing, as before");
    }

    [Fact]
    public void A_default_that_is_a_camera_connector_is_not_presented()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: 1, connector => connector == 1,
                AllKnown)
            .Should().Be(0);
    }

    [Fact]
    public void A_negative_default_counts_as_none()
    {
        PresentationSourceChoice.Resolve(selected: 0, active: 0, configuredDefault: -1, NoCameras, AllKnown)
            .Should().Be(0);
    }
}
