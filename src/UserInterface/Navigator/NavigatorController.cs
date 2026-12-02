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
    public class NavigatorController : CiscoCodecUserInterface, IMobileControlTouchpanelController, IOnline, IHasFeedback
    {
        private readonly NavigatorConfig props;
        private IMobileControlRoomMessenger bridge;
        private IMobileControl mobileControl;
        private string appUrl;

        /// <summary>
        /// The Navigator's Mobile Control app URL (http(s)://processor:port/mc/app?token=…), pushed in by Mobile
        /// Control through <see cref="SetAppUrl"/>. Key "appUrl".
        /// </summary>
        public StringFeedback AppUrlFeedback { get; private set; }

        /// <summary>
        /// Listed through Essentials' IHasFeedback so other plugins (e.g. a room opening Mobile Control pages on
        /// this Navigator) can read the "appUrl" and "isOnline" feedbacks without referencing this plugin. The URL
        /// carries the Navigator's token, which console and processor Dev Tools users can already see.
        /// </summary>
        public FeedbackCollection<Feedback> Feedbacks { get; private set; }

        /// <summary>
        /// True while the codec is online and lists at least one Navigator (a touch panel in the Controller role, or in
        /// PersistentWebApp during a PWA lockout, or with no role yet) and every one it lists is connected. A Scheduler
        /// panel is not a Navigator. One Navigator that has lost its connection makes this false. Matched by role, not MAC address, so replacing a Navigator needs no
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

            // What IsOnline reports is the debounced reading (see OnlineDebouncer), so a brief offline reading, as when the
            // panel is switched between modes, doesn't flap the feedback.
            onlineState = new OnlineDebouncer(OfflineDebounce, OnPublishedOnlineChanged);
            IsOnline = new BoolFeedback("isOnline", () => onlineState.Value);

            Feedbacks = new FeedbackCollection<Feedback> { AppUrlFeedback, IsOnline };
        }

        /// <summary>
        /// How long the Navigator must look offline before IsOnline reports it. Going online is reported at once. A real
        /// loss of the panel shows in the codec's status about 20 s after it happens, so this adds to that.
        /// </summary>
        private static readonly TimeSpan OfflineDebounce = TimeSpan.FromSeconds(10);

        private readonly OnlineDebouncer onlineState;

        /// <summary>
        /// True when the codec is online and all the Navigator touch panels it lists are connected.
        /// </summary>
        private bool IsNavigatorConnectedToCodec()
        {
            try
            {
                var codec = Parent;
                if (codec == null || codec.CommunicationMonitor?.IsOnline != true)
                    return false;

                return PeripheralTracker.AreTouchPanelsConnected(codec.ConnectedPeripherals, PeripheralTracker.NavigatorRoles.ToArray());
            }
            catch (Exception ex)
            {
                // An unreadable state is offline, never an exception into the caller (a feedback read).
                this.LogError("IsOnline Error: {message}", ex.Message);
                return false;
            }
        }

        // 0 offline, 1 online, -1 not read yet.
        private int lastReading = -1;

        /// <summary>
        /// Reads the codec's current state of the Navigator and hands it to the debouncer, which decides what IsOnline
        /// reports. Called when the codec's peripherals or its connection change.
        /// </summary>
        private readonly object refreshSync = new object();

        private void RefreshOnline()
        {
            try
            {
                // The codec's receive thread (peripherals) and the monitor's timer (the link) both call this. Read and
                // submitted together, one at a time: otherwise one could read true, be paused, and submit it after another
                // had submitted false, and that stale true would cancel the pending offline report.
                lock (refreshSync)
                {
                    var reading = IsNavigatorConnectedToCodec();
                    LogReading(reading);
                    onlineState.Update(reading);
                }
            }
            catch (Exception ex)
            {
                this.LogError("Refreshing IsOnline failed: {message}", ex.Message);
            }
        }

        /// <summary>
        /// Called by the debouncer when the state IsOnline reports changes: the feedback is updated and the change logged.
        /// </summary>
        private void OnPublishedOnlineChanged(bool online)
        {
            try
            {
                IsOnline.FireUpdate();
                this.LogDebug("Navigator is reported {state}", online ? "online" : "offline");
            }
            catch (Exception ex)
            {
                this.LogError("Updating IsOnline failed: {message}", ex.Message);
            }
        }

        /// <summary>
        /// Logs the reading when it changes (and once at the start), with the touch panels the codec lists, and, when it
        /// is offline, that the report waits out the debounce. A change is rare (a Navigator plugged in or out, a mode
        /// switch, or the codec connection lost), and the line is what you read on the console to see when the codec
        /// reported it, and how long a brief reading lasted. At Debug, so it stays out of normal runtime logging; raise
        /// the sink's level (<c>appdebug</c>) to read it.
        /// </summary>
        private void LogReading(bool online)
        {
            var now = online ? 1 : 0;
            if (Interlocked.Exchange(ref lastReading, now) == now)
                return;

            var panels = Parent?.ConnectedPeripherals
                .Where(p => PeripheralTracker.IsNavigatorType(p.Type))
                .Select(p => $"{p.Id} {p.Role ?? "no role"} {p.Status}")
                .ToList();

            this.LogDebug("Navigator reads {state}; codec {codecState}; touch panels listed: {panels}{wait}",
                online ? "online" : "offline",
                Parent?.CommunicationMonitor?.IsOnline == true ? "online" : "offline",
                panels == null || panels.Count == 0 ? "none" : string.Join(", ", panels),
                online ? string.Empty : $"; reported offline after {OfflineDebounce.TotalSeconds:0} s if that holds");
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
