using System;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config
{
    /// <summary>How the configured panels are sent to the codec (#223).</summary>
    public enum UiExtensionsUpdateMode
    {
        /// <summary>One <c>Extensions Set</c> with all panels. May replace panels added by others.</summary>
        Set,

        /// <summary>One <c>Extensions Panel Save</c> per panel, which adds or updates only that panel.</summary>
        Save,
    }

    /// <summary>Builds the per-panel xCommands used in <see cref="UiExtensionsUpdateMode.Save"/> mode.</summary>
    /// <remarks>Kept free of Crestron types so it can be unit tested.</remarks>
    public static class PanelSaveCommands
    {
        /// <param name="panelId">The panel to add or update.</param>
        /// <param name="xml">An <c>Extensions</c> document that holds only this panel.</param>
        /// <param name="delimiter">The codec's line delimiter.</param>
        public static string Save(string panelId, string xml, string delimiter) =>
            $"xCommand UserInterface Extensions Panel Save PanelId: \"{panelId}\"{delimiter}{xml}{delimiter}.{delimiter}";

        public static string Remove(string panelId, string delimiter) =>
            $"xCommand UserInterface Extensions Panel Remove PanelId: \"{panelId}\"{delimiter}";
    }

    /// <summary>
    /// Decides when the Classroom panel, which the plugin adds by itself in Classroom mode, must be removed
    /// from the codec. Leaving a panel out of a <c>Panel Save</c> update doesn't remove it.
    /// </summary>
    /// <remarks>Kept free of Crestron types so it can be unit tested.</remarks>
    public sealed class ClassroomPanelRemoval
    {
        private const string classroomRoomType = "Classroom";

        // True until a removal is sent: the panel can be left from before a program restart.
        private bool mayBeOnCodec = true;

        /// <summary>Call when the codec session is (re)initialized: what it holds is unknown again.</summary>
        public void Reset() => mayBeOnCodec = true;

        /// <summary>
        /// Call once per update. True when the panel should be removed now. While the codec hasn't reported
        /// its room type yet the answer is false, so the panel isn't removed and then added back at startup.
        /// </summary>
        public bool ShouldRemove(string roomType)
        {
            if (string.IsNullOrEmpty(roomType))
                return false;

            if (string.Equals(roomType, classroomRoomType, StringComparison.Ordinal))
            {
                mayBeOnCodec = true;
                return false;
            }

            var remove = mayBeOnCodec;
            mayBeOnCodec = false;
            return remove;
        }
    }
}
