using System;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec
{
    /// <summary>
    /// Which codec connector a sharingStart presents. No Crestron dependencies, so it is tested directly.
    /// </summary>
    public static class PresentationSourceChoice
    {
        /// <summary>
        /// The selected source when there is one (a route to a codec input, the SIMPL presentation source join);
        /// otherwise the source being presented (a share started from the Navigator, which a sending-mode change
        /// restarts and must not switch); otherwise the configured default (sharing.defaultPresentationSource), unless
        /// that is a camera connector or it is not yet known whether it is one.
        /// 0 means there is nothing to present, and sharingStart does nothing (as before).
        /// </summary>
        /// <param name="selected">The selected presentation source, or 0 (at boot and after every stop).</param>
        /// <param name="active">The source the codec reports it is presenting, or 0 when no presentation is running.</param>
        /// <param name="configuredDefault">sharing.defaultPresentationSource, or 0 when not configured.</param>
        /// <param name="isCameraConnector">True for a connector a camera is wired to; presenting it would put the
        /// camera image on the room display.</param>
        /// <param name="isConnectorTypeKnown">True for a connector whose source type has been read. Until then
        /// <paramref name="isCameraConnector"/> is false for it whatever is wired, so the default is not presented.</param>
        public static int Resolve(int selected, int active, int configuredDefault, Func<int, bool> isCameraConnector,
            Func<int, bool> isConnectorTypeKnown)
        {
            if (selected > 0)
                return selected;

            if (active > 0)
                return active;

            if (configuredDefault <= 0 || isConnectorTypeKnown == null || !isConnectorTypeKnown(configuredDefault))
                return 0;

            return isCameraConnector != null && isCameraConnector(configuredDefault) ? 0 : configuredDefault;
        }
    }
}
