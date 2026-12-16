using System;
using System.Collections.Generic;
using System.Xml.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.UserInterfaceExtensions.Panels;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Xml;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config
{
    /// <summary>
    /// json config to build xml commands
    /// xml config for command raw data to configure UIExtensions via API
    /// Json attributes for config, xml attributes for command structure
    /// </summary>
    [XmlRoot("Extensions")]
    public class UiExtensions
    {
        private CiscoCodec parent;
        [XmlElement("Version")]
        public string Version { get; set; }

        [XmlIgnore]
        [JsonProperty("configId")] //0-40
        public ushort ConfigId { get; set; }

        [XmlElement("Panel")]
        [JsonProperty("panels")]
        public List<Panel> Panels { get; set; }

        [XmlIgnore]
        [JsonProperty("doNotSendXml")]
        public bool SkipXml { get; set; }
        // Lets you skip sending the XML command on init if they are added externally

        /// <summary>
        /// "set" (default) sends all panels in one command; "save" adds or updates them one by one and
        /// leaves panels with other IDs on the codec alone (#223).
        /// </summary>
        [XmlIgnore]
        [JsonProperty("updateMode")]
        [JsonConverter(typeof(StringEnumConverter))]
        public UiExtensionsUpdateMode UpdateMode { get; set; }

        //other extensions later

        [JsonIgnore]
        [XmlIgnore]
        public PanelsHandler PanelsHandler { get; set; }

        private readonly ClassroomPanelRemoval classroomPanelRemoval = new ClassroomPanelRemoval();

        // Updates come from the feedback timer, room combine tasks and the codec's receive thread.
        private readonly object sendLock = new object();

        private static readonly Panel classroomPanel = new Panel
        {
            PanelId = "Classroom",
            Origin = "local",
            ActivityType = "Custom",
            Type = "StatusBar",
            Icon = ECiscoPanelIcons.VideoLayoutPresenter,
            Order = 1,
            Name = "Classroom",
            Location = ECiscoPanelLocation.HomeScreenAndCallControls,
            Page = new Page
            {
                Name = "Classroom",
                Options = "hideRowNames=1",
                PageId = "briefing_page",
                Rows = new List<Row>
                {
                    { new Row
                    {
                            Widgets = new List<Widget>
                            {
                                { new Widget
                                    {
                                        WidgetId = "local_presenter",
                                        Type = WidgetType.Button,
                                        Name = "Local Presenter",
                                        Options = "size=3"
                                    }
                                }
                            }
                        }
                    },
                    { new Row
                        {
                            Widgets = new List<Widget>
                            {
                                { new Widget
                                    {
                                        WidgetId = "remote_presenter",
                                        Type = WidgetType.Button,
                                        Name = "Remote Presenter",
                                        Options = "size=3"
                                    }
                                }
                            }
                        }
                    },
                    { new Row
                        {
                            Widgets = new List<Widget>
                            {
                                { new Widget
                                    {
                                        WidgetId = "discussion",
                                        Type = WidgetType.Button,
                                        Name = "Discussion",
                                        Options = "size=3"
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };

        /// <summary>
        /// Initializes the Extensions object, setting up the PanelsHandler and sending the XML command if SkipXml is false.
        /// </summary>
        /// <param name="parent">The parent device that this Extensions object belongs to.</param>
        /// <param name="enqueueCommand">Action to enqueue the command for sending.</param>
        /// <remarks>
        /// This method initializes the PanelsHandler with the provided parent and command enqueue action.
        /// If SkipXml is false, it constructs the XML command string using the xCommand method
        /// and enqueues it for sending.
        /// </remarks>
        /// <exception cref="Exception">Thrown if XML serialization fails.</exception>       

        public void Initialize(CiscoCodec parent, Action<string> enqueueCommand)
        {
            this.parent = parent;

            parent.ProvisioningRoomTypeFeedback.OutputChange += (s, e) => Update(enqueueCommand);

            this.parent.LogDebug("Extensions Initialize, Panels from config length: {count}", Panels.Count);

            if (PanelsHandler == null)
            {
                this.parent.LogDebug("Initializing Panels Handler");
                PanelsHandler = new PanelsHandler(this.parent, this, enqueueCommand, Panels);
            }

            if (SkipXml)
            {
                return;
            }

            lock (sendLock)
                classroomPanelRemoval.Reset();

            SendPanels(enqueueCommand);
        }

        /// <summary>
        /// Updates the Extensions configuration by sending the XML command if SkipXml is false.
        /// </summary>
        /// <param name="enqueueCommand">Action to enqueue the command for sending.</param>
        public void Update(Action<string> enqueueCommand)
        {
            if (SkipXml)
            {
                return;
            }

            SendPanels(enqueueCommand);
        }

        private void SendPanels(Action<string> enqueueCommand)
        {
            lock (sendLock)
            {
                if (UpdateMode == UiExtensionsUpdateMode.Save)
                {
                    SavePanels(enqueueCommand);
                    return;
                }

                var xml = XCommand();

                parent.LogDebug("Sending XML data: {xml}", xml);

                enqueueCommand(xml);
            }
        }

        /// <summary>
        /// Sends one Panel Save per panel. The Classroom panel is the only one ever removed, because the
        /// plugin adds it by itself.
        /// </summary>
        private void SavePanels(Action<string> enqueueCommand)
        {
            try
            {
                PreparePanels();
            }
            catch (Exception ex)
            {
                parent.LogError("Preparing the UI Extensions panels failed: {message}", ex.Message);
                parent.LogVerbose(ex, "Exception");
                return;
            }

            if (classroomPanelRemoval.ShouldRemove(parent.CurrentProvisioningRoomType))
            {
                parent.LogDebug("Removing the Classroom panel from the codec");
                enqueueCommand(PanelSaveCommands.Remove(classroomPanel.PanelId, CiscoCodec.Delimiter));
            }

            foreach (var panel in Panels)
            {
                if (string.IsNullOrEmpty(panel.PanelId))
                {
                    parent.LogError("Panel {name} has no panelId and can't be saved to the codec", panel.Name);
                    continue;
                }

                try
                {
                    var xml = XmlConverter.SerializeObject(
                        new UiExtensions { Version = Version, Panels = new List<Panel> { panel } });

                    var command = PanelSaveCommands.Save(panel.PanelId, xml, CiscoCodec.Delimiter);

                    parent.LogDebug("Sending XML data: {xml}", command);

                    enqueueCommand(command);
                }
                catch (Exception ex)
                {
                    parent.LogError("XML serialize failed for panel {panelId}: {message}", panel.PanelId, ex.Message);
                    parent.LogVerbose(ex, "Exception");
                }
            }
        }

        /// <summary>
        /// Generates the xCommand string for configuring UI Extensions on the Cisco codec.
        /// </summary>
        /// <returns>The complete xCommand string including ConfigId and XML configuration data.</returns>
        public string XCommand() => $"xCommand UserInterface Extensions Set ConfigId: {ConfigId}{CiscoCodec.Delimiter}{ToXmlString()}{CiscoCodec.Delimiter}.{CiscoCodec.Delimiter}";

        /// <summary>
        /// converts the props on this object with xml attributes to 
        /// an xml string for the xCommand
        /// </summary>
        /// <returns></returns>
        private string ToXmlString()
        {
            try
            {
                PreparePanels();

                return XmlConverter.SerializeObject(this);
            }
            catch (Exception ex)
            {
                parent.LogError("XML Command Serialize Failed: {message}", ex.Message);
                parent.LogVerbose(ex, "Exception");
                return "";
            }
        }

        /// <summary>
        /// Adds or drops the Classroom panel for the current room type and sets the icon wrapping. Call
        /// once per update, before serializing.
        /// </summary>
        private void PreparePanels()
        {
            if (parent.CurrentProvisioningRoomType == CodecProvisionMode.Classroom && Panels.Find(p => p.PanelId == classroomPanel.PanelId) == null)
            {
                parent.LogDebug("Provisioning Room Type is Classroom, adding Classroom Panel to UI Extensions");
                // Check if any existing panel has the same order as the classroom panel
                var classroomOrder = classroomPanel.Order;
                var conflictingPanels = Panels.FindAll(p => p.Order >= classroomOrder);

                if (conflictingPanels.Count > 0)
                {
                    // Increment the order of all panels with order >= classroom panel order
                    foreach (var panel in conflictingPanels)
                    {
                        panel.Order++;
                    }
                    parent.LogDebug("Adjusted order of {count} existing panels to accommodate Classroom panel", conflictingPanels.Count);
                }

                Panels.Add(classroomPanel);
                parent.LogDebug("Added Classroom Panel to UI Extensions based on Provisioning Room Type");
            }
            else if (parent.CurrentProvisioningRoomType != CodecProvisionMode.Classroom)
            {
                parent.LogDebug("Provisioning Room Type is not Classroom, removing Classroom Panel from UI Extensions");
                // Remove Classroom panel if it exists and the provisioning mode is not Classroom
                var existingClassroomPanel = Panels.Find(p => p.PanelId == classroomPanel.PanelId);
                if (existingClassroomPanel != null)
                {
                    Panels.Remove(existingClassroomPanel);
                    parent.LogDebug("Removed Classroom Panel from UI Extensions based on Provisioning Room Type");
                }
            }

            // Wrap custom icon base64 only on RS-232, which limits line length (#114). Over SSH
            // RoomOS 26.7 rejects wrapped base64 (#177).
            var wrapIcons = parent.UsesSerialPort;
            foreach (var panel in Panels)
            {
                if (panel.CustomIcon != null)
                    panel.CustomIcon.WrapContent = wrapIcons;
            }
        }
    }
}