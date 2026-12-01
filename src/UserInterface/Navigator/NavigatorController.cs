using System;
using System.Linq;
using System.Threading;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView;
using Serilog.Events;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator
{
    public class NavigatorController : CiscoCodecUserInterface, IMobileControlTouchpanelController, IOnline
    {
        private readonly NavigatorConfig props;
        private IMobileControlRoomMessenger bridge;
        private IMobileControl mobileControl;
        private string appUrl;

        public StringFeedback AppUrlFeedback { get; private set; }

        /// <summary>
        /// True while the codec is online and lists at least one touch panel with the Controller role (a Navigator) and
        /// every one it lists is connected. One Navigator that has lost its connection makes this false. Matched by role, not MAC address, so replacing a Navigator needs no
        /// config change. The Navigator has no connection of its own; it is a peripheral of the codec, so the codec
        /// is the only source of its state. A Scheduler panel is a different role and does not count.
        /// </summary>
        public BoolFeedback IsOnline { get; private set; }

        public string DefaultRoomKey => props.DefaultRoomKey;

        public bool UseDirectServer => props.UseDirectServer;

        bool IMobileControlTouchpanelController.ZoomRoomController => false;

        //public BoolFeedback WebViewOpenFeedback => throw new NotImplementedException();

        private INavigatorLockoutHandler router;

        public NavigatorController(DeviceConfig config) : base(config)
        {
            props = config.Properties.ToObject<NavigatorConfig>();

            AddPostActivationAction(SubscribeForMobileControlUpdates);

            AppUrlFeedback = new StringFeedback("appUrl", () => appUrl);

            IsOnline = new BoolFeedback("isOnline", IsNavigatorConnectedToCodec);
        }

        /// <summary>
        /// True when the codec is online and all the Controller-role touch panels it lists are connected.
        /// </summary>
        private bool IsNavigatorConnectedToCodec()
        {
            try
            {
                var codec = Parent;
                if (codec == null || codec.CommunicationMonitor?.IsOnline != true)
                    return false;

                return PeripheralTracker.AreTouchPanelsConnected(codec.ConnectedPeripherals, PeripheralTracker.ControllerRole);
            }
            catch (Exception ex)
            {
                // An unreadable state is offline, never an exception into the caller (a feedback read).
                this.LogError("IsOnline Error: {message}", ex.Message);
                return false;
            }
        }

        // 0 offline, 1 online, -1 not logged yet.
        private int lastLoggedOnline = -1;

        private void RefreshOnline()
        {
            try
            {
                IsOnline.FireUpdate();
                LogOnlineChange(IsOnline.BoolValue);
            }
            catch (Exception ex)
            {
                this.LogError("Refreshing IsOnline failed: {message}", ex.Message);
            }
        }

        /// <summary>
        /// Logs the online state when it changes (and once at the start), with the touch panels the codec lists. A change
        /// is rare (a Navigator plugged in or out, or the codec connection lost), and the line is what you read on the
        /// console to see when the codec reported it. At Debug, so it stays out of normal runtime logging; raise the
        /// sink's level (<c>appdebug</c>) to read it.
        /// </summary>
        private void LogOnlineChange(bool online)
        {
            var now = online ? 1 : 0;
            if (Interlocked.Exchange(ref lastLoggedOnline, now) == now)
                return;

            var panels = Parent?.ConnectedPeripherals
                .Where(p => string.Equals(p.Type, PeripheralTracker.TouchPanelType, StringComparison.OrdinalIgnoreCase))
                .Select(p => $"{p.Id} {p.Role ?? "no role"} {p.Status}")
                .ToList();

            this.LogDebug("Navigator is {state}; codec {codecState}; touch panels listed: {panels}",
                online ? "online" : "offline",
                Parent?.CommunicationMonitor?.IsOnline == true ? "online" : "offline",
                panels == null || panels.Count == 0 ? "none" : string.Join(", ", panels));
        }

        private void HandleCodecReady(object sender, IsReadyEventArgs e)
        {
            try
            {
                if (Parent.UiExtensions != null)
                {
                    this.LogError("****Unable to add extensions from navigator. Parent codec possible has different configuration****");
                    return;
                }

                this.LogInformation("Initializing Extensions");

                UiExtensions.Initialize(Parent, Parent.EnqueueCommand);

                UiExtensions.PanelsHandler?.Initialize(props.DefaultRoomKey);

                // Set the extensions and handler on the parent codec as they are used to process feedback

                Parent.UiExtensions = UiExtensions;

                Parent.UiExtensionsHandler = UiExtensionsHandler;
            }
            catch (Exception ex)
            {
                this.LogError("HandleCodecReady Error: {message}", ex.Message);
                this.LogVerbose(ex, "Exception");
            }
        }

        protected override bool CustomActivate()
        {
            if (Parent != null)
            {
                this.LogDebug("Subscribing for IsReady Change");
                Parent.IsReadyEvent += HandleCodecReady;

                // The Navigator's online state follows the codec's connected peripherals and the codec's own link.
                Parent.PeripheralsChanged += (s, a) => RefreshOnline();
                if (Parent.CommunicationMonitor != null)
                    Parent.CommunicationMonitor.StatusChange += (s, a) => RefreshOnline();
                RefreshOnline();
            }

            mobileControl = DeviceManager.AllDevices.OfType<IMobileControl>().FirstOrDefault();

            if (mobileControl == null)
            {
                return base.CustomActivate();
            }

            var messenger = new NavigatorMessenger($"appControlMessenger-{Key}", $"/device/{Key}", this);

            mobileControl.AddDeviceMessenger(messenger);

            return base.CustomActivate();
        }

        private void SubscribeForMobileControlUpdates()
        {
            try
            {
                if (mobileControl == null)
                {
                    this.LogDebug("Mc is null");
                    return;
                }
                var bridge = mobileControl.GetRoomMessenger(props.DefaultRoomKey);
                if (bridge == null)
                {
                    this.LogDebug("No Mobile Control bridge for {defaultRoomKey} found ", props.DefaultRoomKey);
                    return;
                }

                this.LogDebug("Got Bridge: {roomName}", bridge.RoomName);

                this.bridge = bridge;

                SetAppUrl(this.bridge.AppUrl);

                this.bridge.UserCodeChanged += UpdateFeedbacks;

                //SetAppUrl here fixing AppUrlFeedback.StringValue null after initial event
                this.bridge.AppUrlChanged += (s, a) =>
                {
                    this.LogInformation("AppURL changed");

                    UpdateFeedbacks(s, a);

                    SetAppUrl(this.bridge.AppUrl);
                };

                // Initialize Lockout Handler
                router = Parent.UsePersistentWebAppForLockout
                    ? new NavigatorLockoutHandlerWithPWA(this, props) as INavigatorLockoutHandler
                    : new NavigatorLockoutHandlerWithModal(this, props) as INavigatorLockoutHandler;

                router.Activate(this);
            }
            catch (Exception e)
            {
                this.LogError("SubscribeForMobileControlUpdates Error: {message}", e.Message);
                this.LogVerbose(e, "Exception");
            }
        }

        public void SetAppUrl(string url)
        {
            try
            {
                this.LogDebug("Setting AppUrl to: {url}", url);
                appUrl = url;
                AppUrlFeedback.FireUpdate();
            }
            catch (Exception e)
            {
                this.LogError("SetAppUrl Error: {message}", e.Message);
                this.LogVerbose(e, "Exception");
            }
        }

        private void UpdateFeedbacks(object sender, EventArgs args)
        {
            UpdateFeedbacks();
        }

        private void UpdateFeedbacks()
        {
            AppUrlFeedback.FireUpdate();
        }

        public void CloseWebViewController()
        {
            router.ClearWebView();
        }

        public void CloseWebViewOsd()
        {
            router.ClearWebViewOsd();
        }

        public void ShowWebViewOsd(string url, WebViewDisplayConfig webviewConfig)
        {
            // Check if the URL starts with a protocol scheme (http:// or https://)
            // This handles the case where paths starting with '/' on Linux would be 
            // incorrectly treated as absolute file:// URLs by Uri.TryCreate
            bool isAbsoluteUrl = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                               url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (isAbsoluteUrl)
            {
                var uriSuccess = Uri.TryCreate(url, UriKind.Absolute, out var uri);
                if (!uriSuccess)
                {
                    this.LogError("Invalid absolute URL: {url}", url);
                    return;
                }
                this.LogDebug("Sending absolute URL to WebViewOsd: {url}", uri);
                router.SendWebViewUrl(uri.ToString(), webviewConfig);
                return;
            }

            // Treat everything else as a relative URL (including paths starting with '/')
            this.LogDebug("Sending relative URL to WebViewOsd: {url}", url);
            router.SendWebViewMcUrl(url, webviewConfig, true);
        }

        /// <summary>
        /// Enters PWA mode on the navigator with the specified URL
        /// </summary>
        /// <param name="url"></param>
        public void EnterPwaMode(string url)
        {
            // Check if the URL starts with a protocol scheme (http:// or https://)
            // This handles the case where paths starting with '/' on Linux would be 
            // incorrectly treated as absolute file:// URLs by Uri.TryCreate
            bool isAbsoluteUrl = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                               url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);



            if (router is INavigatorLockoutHandlerWithPwa pwaRouter)
            {
                if(isAbsoluteUrl)
                {
                    var uriSuccess = Uri.TryCreate(url, UriKind.Absolute, out var uri);
                    if (!uriSuccess)
                    {
                        this.LogError("Invalid absolute URL: {url}", url);
                        return;
                    }
                    pwaRouter.EnterPwaMode(uri.ToString(), false);
                    return;
                }

                pwaRouter.EnterPwaMode(url, true);
            }
            else
            {
                this.LogWarning("Current lockout handler does not support PWA mode.");
            }
        }

        /// <summary>
        /// Exits PWA mode on the navigator and returns to the default UI
        /// </summary>
        public void ExitPwaMode()
        {
            if (router is INavigatorLockoutHandlerWithPwa pwaRouter)
            {
                pwaRouter.ExitPwaMode();
            }
            else
            {
                this.LogWarning("Current lockout handler does not support PWA mode.");
            }
        }
    }
}
