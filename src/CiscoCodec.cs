using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharpPro.DeviceSupport;
using Crestron.SimplSharpPro.DM.Cards;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Intersystem;
using PepperDash.Core.Intersystem.Tokens;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Bridges;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Core.Queues;
using PepperDash.Essentials.Devices.Common.Cameras;
using PepperDash.Essentials.Devices.Common.Codec;
using PepperDash.Essentials.Devices.Common.Codec.Cisco;
using PepperDash.Essentials.Devices.Common.VideoCodec;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Cameras;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Enums;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Interfaces;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.UserInterfaceExtensions;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView;
using Feedback = PepperDash.Essentials.Core.Feedback;


namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec
{

	/// <summary>
	/// Extended Cisco video codec implementation that provides comprehensive control and monitoring capabilities for Cisco Room OS devices.
	/// This class extends VideoCodecBase and implements numerous interfaces to support advanced features including
	/// call management, directory services, camera control, UI extensions, scheduling, and occupancy sensing.
	/// </summary>
	/// <remarks>
	/// This implementation supports a wide range of Cisco codec models running Room OS and provides:
	/// - Call history and favorites management
	/// - Directory and phonebook integration
	/// - Camera tracking (SpeakerTrack and PresenterTrack)
	/// - UI extensions for custom panels
	/// - Room preset management
	/// - External source switching
	/// - Do Not Disturb and half-wake modes
	/// - Occupancy and people count monitoring
	/// - WebEx integration and branding
	/// </remarks>
	public partial class CiscoCodec
		: VideoCodecBase,
			IHasCallHistory,
			IHasCallFavorites,
			IHasDirectory,
			IHasScheduleAwareness,
			IOccupancyStatusProvider,
			IHasCodecLayoutsAvailable,
			IHasCodecSelfView,
			ICommunicationMonitor,
			IRoutingSinkWithFeedback,
			IRoutingSource,
			IHasCodecCameras,
			IHasCameraAutoMode,
			IHasCodecRoomPresets,
			IHasExternalSourceSwitching,
			IHasBranding,
			IHasCameraOff,
			IHasCameraMute,
			IHasDoNotDisturbMode,
			IHasHalfWakeMode,
			IHasCallHold,
			IJoinCalls,
			IDeviceInfoProvider,
			IHasPhoneDialing,
			ICiscoCodecCameraConfig,
			ISpeakerTrack,
			IPresenterTrack,
			IEmergencyOSD,
			IHasWebViewWithPwaMode

	{
		private RoutingInputPort currentInputPort;

		public RoutingInputPort CurrentInputPort
		{
			get
			{
				return currentInputPort;
			}

			protected set
			{
				if (currentInputPort == value) return;

				currentInputPort = value;

				InputChanged?.Invoke(this, currentInputPort);
			}
		}
		public event InputChangedEventHandler InputChanged;
		public event EventHandler<AvailableLayoutsChangedEventArgs> AvailableLayoutsChanged;
		public event EventHandler<CurrentLayoutChangedEventArgs> CurrentLayoutChanged;
		private event EventHandler<MinuteChangedEventArgs> MinuteChanged;
		public event EventHandler<CodecInfoChangedEventArgs> CodecInfoChanged;
		public event EventHandler<CameraTrackingCapabilitiesArgs> CameraTrackingCapabilitiesChanged;
		public event EventHandler<WebViewStatusChangedEventArgs> WebViewStatusChanged;

		// The devices the codec lists as connected peripherals (a Navigator registers here). Kept from the raw
		// Status Peripherals JSON, not the status model: the codec sends changed fields only in feedback, and the
		// model's peripheral classes don't carry the item id or value types a merge needs.
		private readonly PeripheralTracker _peripherals = new PeripheralTracker();

		// 1 while the communication monitor last reported online, else 0.
		private int _monitorWasOnline;

		// Times a peripherals request that got no reply has been asked again, since the last one that did.
		private int _peripheralsRetries;
		private const int MaxPeripheralsRetries = 3;

		// 1 when feedback registrations were lost and sent again, so the next time they are in place the peripherals are
		// asked for: a change in the gap would have gone unseen.
		private int _peripheralsRefreshAfterReregistration;

		/// <summary>Raised when the list of connected peripherals changes, and when it is cleared because the codec went offline.</summary>
		public event EventHandler PeripheralsChanged;

		/// <summary>The peripherals the codec now lists as connected, with their type and status.</summary>
		public IReadOnlyList<PeripheralInfo> ConnectedPeripherals => _peripherals.Snapshot();

		/// <summary>
		/// Forgets the connected peripherals, for when a session ends: feedback registrations end with it, so a peripheral
		/// that connects or disconnects before the next session registers again would go unseen. The next session's full
		/// status lists them again.
		/// </summary>
		internal void ClearPeripherals()
		{
			if (_peripherals.Clear())
				RaisePeripheralsChanged();
		}

		/// <summary>The peripherals the codec lists, as one line for the log: id, type, role and status of each.</summary>
		private string DescribePeripherals()
		{
			var peripherals = _peripherals.Snapshot();
			return peripherals.Count == 0
				? "none listed"
				: string.Join(", ", peripherals.Select(p => $"{p.Id} {p.Type} {p.Role ?? "no role"} {p.Status}"));
		}

		private void RaisePeripheralsChanged()
		{
			this.LogDebug("Peripherals changed: {peripherals}", DescribePeripherals());

			var handlers = PeripheralsChanged;
			if (handlers == null)
				return;

			// Each subscriber on its own: one that throws must not stop the others or the status being processed.
			foreach (EventHandler handler in handlers.GetInvocationList())
			{
				try
				{
					handler(this, EventArgs.Empty);
				}
				catch (Exception e)
				{
					this.LogError("A PeripheralsChanged subscriber failed: {message}", e.Message);
					this.LogVerbose(e, "Exception");
				}
			}
		}

		public eCameraTrackingCapabilities CameraTrackingCapabilities { get; private set; }

		private CTimer _scheduleCheckTimer;
		private DateTime _scheduleCheckLast;

		public Meeting ActiveMeeting { get; private set; }

		private const int XSigEncoding = 28591;
		public bool EndAllCallsOnMeetingJoin;
		private List<Meeting> _currentMeetings;

		private StringBuilder _feedbackListMessage;

		private bool _feedbackListMessageIncoming;

		private int _selectedPreset;

		private bool _IsInPresentation;

		private MediaChannelStatus _incomingPresentation;

		private readonly Version _testedCodecFirmware = new Version("10.11.5.2");
		private readonly Version _enhancedLayoutsFirmware = new Version("9.15.10.8");
		private readonly Version _regressionFirmware = new Version("9.15.3.26");
		private readonly Version _zoomDialFeatureFirmware = new Version("11.1.0.0");
		public Version CodecFirmware { get; private set; }

		private bool EnhancedLayouts
		{
			get
			{
				if (CodecFirmware == null)
					return false;
				var returnValue = CodecFirmware.CompareTo(_enhancedLayoutsFirmware) >= 0;
				return returnValue;
			}
		}

		private bool ZoomDialerFirmware
		{
			get
			{
				var returnValue = FirmwareCompare(_zoomDialFeatureFirmware);
				this.LogVerbose("Zoom Dialer Functionality is {0}.", returnValue ? "enabled" : "disabled");
				return returnValue;
			}
		}

		public WebexPinRequestHandler WebexPinRequestHandler { get; }
		public readonly DoNotDisturbHandler DoNotDisturbHandler;
		public readonly UIExtensionsHandler UIExtensionsHandler;

		private Dictionary<string, PepperDash.Essentials.Core.DeviceTypeInterfaces.WebViewEvent> WebViewEvents = new Dictionary<string, PepperDash.Essentials.Core.DeviceTypeInterfaces.WebViewEvent>();

		private Meeting _currentMeeting;

		private StandbyState _standbyState;
		private bool _presentationActive;
		public UiExtensions UiExtensions { get; set; }

		private readonly bool _phonebookAutoPopulate;
		private readonly bool _phonebookUseEmailForWebexContacts;
		private bool _phonebookInitialSearch;

		private string _lastSearched;
		private readonly CiscoCodecConfig config;

		public bool UsePersistentWebAppForLockout => config.UsePersistentWebAppForLockout;

		private readonly int _joinableCooldownSeconds;

		public string ZoomMeetingId { get; private set; }
		public string ZoomMeetingPasscode { get; private set; }
		public string ZoomMeetingCommand { get; private set; }
		public string ZoomMeetingHostKey { get; private set; }
		public string ZoomMeetingReservedCode { get; private set; }
		public string ZoomMeetingDialCode { get; private set; }
		public string ZoomMeetingIp { get; private set; }

		public string WebexMeetingNumber { get; private set; }
		public string WebexMeetingRole { get; private set; }
		public string WebexMeetingPin { get; private set; }

		public eCodecPresentationStates PresentationStates;

		private bool _externalSourceChangeRequested;

		public bool Room { get; private set; }

		public event EventHandler<DirectoryEventArgs> DirectoryResultReturned;

		private CTimer _brandingTimer;
		private CTimer _registrationCheckTimer;

		// Pre-sync self-heal for the xFeedback List verify, whose reply can be lost in the startup
		// flood, leaving FeedbackWasRegistered false with no other recovery until sync completes.
		private CTimer _feedbackRegistrationRecoveryTimer;
		private int _feedbackRecoveryAttempts;
		private int _lastFeedbackReceivedCount = -1;
		private const long FeedbackRecoveryFastMs = 10000;
		private const long FeedbackRecoverySlowMs = 30000;
		private const int FeedbackRecoveryWarnAfter = 6;
		private const int FeedbackRecoverySlowReWarnEvery = 10;

		public CommunicationGather PortGather { get; private set; }

		public StatusMonitorBase CommunicationMonitor { get; private set; }

		private readonly GenericQueue _receiveQueue;

		public BoolFeedback PresentationViewMaximizedFeedback { get; private set; }

		public BoolFeedback PresentationViewMinimizedFeedback { get; private set; }

		public BoolFeedback PresentationViewDefaultFeedback { get; private set; }

		public FeedbackGroup PresentationViewFeedbackGroup { get; private set; }

		private string _currentPresentationView;

		private eCameraTrackingCapabilities PreferredTrackingMode { get; set; }

		public BoolFeedback RoomIsOccupiedFeedback { get; private set; }

		public IntFeedback PeopleCountFeedback { get; private set; }

		public BoolFeedback SelfviewIsOnFeedback { get; private set; }

		public StringFeedback SelfviewPipPositionFeedback { get; private set; }

		public StringFeedback LocalLayoutFeedback { get; private set; }

		public BoolFeedback PresentationActiveFeedback { get; private set; }

		public bool SpeakerTrackAvailability { get; private set; }
		public bool SpeakerTrackStatus { get; private set; }
		public bool PresenterTrackAvailability { get; private set; }
		public bool PresenterTrackStatus { get; private set; }

		public bool WebviewIsVisible { get; private set; }

		/// <summary>
		/// True when the codec reports any active call (native SIP/H.323, MTR, Webex, Zoom, WebRTC, etc.).
		/// Derived from xStatus SystemUnit State NumberOfActiveCalls.
		/// </summary>
		public bool IsAnyCallActive
		{
			get
			{
				var raw = CodecStatus?.Status?.SystemUnit?.SystemUnitState?.NumberOfActiveCalls?.Value;
				return int.TryParse(raw, out var n) && n > 0;
			}
		}

		private bool _isInPwaMode;

		public bool IsInPwaMode
		{
			get { return _isInPwaMode; }
			private set { if (_isInPwaMode == value) return; _isInPwaMode = value; IsInPwaModeFeedback.FireUpdate(); }
		}

		public BoolFeedback IsInPwaModeFeedback { get; private set; }
		public string PresenterTrackStatusName { get; private set; }

		private string _currentLayoutBacker;

		private string CurrentLayout
		{
			get { return _currentLayoutBacker != "Grid" ? _currentLayoutBacker : "Side by Side"; }
			set { _currentLayoutBacker = value; }
		}

		public StringFeedback AvailableLayoutsFeedback { get; private set; }

		public BoolFeedback LocalLayoutIsProminentFeedback { get; private set; }

		public BoolFeedback FarEndIsSharingContentFeedback { get; private set; }

		#region AutoCamera Feedbacks

		public BoolFeedback CameraAutoModeIsOnFeedback { get; private set; }
		public BoolFeedback SpeakerTrackStatusOnFeedback { get; private set; }
		public BoolFeedback PresenterTrackStatusOnFeedback { get; private set; }

		public StringFeedback PresenterTrackStatusNameFeedback { get; private set; }
		public BoolFeedback PresenterTrackStatusOffFeedback { get; private set; }
		public BoolFeedback PresenterTrackStatusFollowFeedback { get; private set; }
		public BoolFeedback PresenterTrackStatusBackgroundFeedback { get; private set; }
		public BoolFeedback PresenterTrackStatusPersistentFeedback { get; private set; }

		public BoolFeedback CameraAutoModeAvailableFeedback { get; private set; }
		public BoolFeedback SpeakerTrackAvailableFeedback { get; private set; }
		public BoolFeedback PresenterTrackAvailableFeedback { get; private set; }
		public BoolFeedback DirectorySearchInProgress { get; private set; }

		public FeedbackGroup PresenterTrackFeedbackGroup { get; private set; }

		#endregion

		public IntFeedback RingtoneVolumeFeedback { get; private set; }

		public List<CodecCommandWithLabel> AvailableLayouts { get; private set; }

		private CodecCommandWithLabel _currentSelfviewPipPosition;

		private readonly List<CodecCommandWithLabel> _legacyLayouts =
			new List<CodecCommandWithLabel>()
			{
                //new CodecCommandWithLabel("auto", "Auto"),
                //new CiscoCodecLocalLayout("custom", "Custom"),    // Left out for now
                new CodecCommandWithLabel("equal", "Equal"),
				new CodecCommandWithLabel("overlay", "Overlay"),
				new CodecCommandWithLabel("prominent", "Prominent"),
				new CodecCommandWithLabel("single", "Single")
			};

		private CodecCommandWithLabel _currentLegacyLayout;

		public List<CodecCommandWithLabel> SelfviewPipPositions = new List<CodecCommandWithLabel>()
		{
			new CodecCommandWithLabel("CenterLeft", "Center Left"),
			new CodecCommandWithLabel("CenterRight", "Center Right"),
			new CodecCommandWithLabel("LowerLeft", "Lower Left"),
			new CodecCommandWithLabel("LowerRight", "Lower Right"),
			new CodecCommandWithLabel("UpperCenter", "Upper Center"),
			new CodecCommandWithLabel("UpperLeft", "Upper Left"),
			new CodecCommandWithLabel("UpperRight", "Upper Right"),
		};

		private CiscoCodecConfiguration.RootObject CodecConfiguration =
			new CiscoCodecConfiguration.RootObject();

		private CiscoCodecStatus.RootObject CodecStatus;


		public CodecCallHistory CallHistory { get; private set; }

		public CodecCallFavorites CallFavorites { get; private set; }

		public CodecDirectory DirectoryRoot { get; private set; }

		public CodecDirectory CurrentDirectoryResult
		{
			get
			{
				if (DirectoryBrowseHistory.Count > 0)
					return DirectoryBrowseHistory[DirectoryBrowseHistory.Count - 1];
				else
					return DirectoryRoot;
			}
		}

		public BoolFeedback CurrentDirectoryResultIsNotDirectoryRoot { get; private set; }

		public List<CodecDirectory> DirectoryBrowseHistory { get; private set; }

		public CodecScheduleAwareness CodecSchedule { get; private set; }

		protected override Func<int> VolumeLevelFeedbackFunc
		{
			get
			{
				return () =>
					CrestronEnvironment.ScaleWithLimits(
						CodecStatus.Status.Audio.Volume.IntValue,
						100,
						0,
						65535,
						0
					);
			}
		}

		protected override Func<bool> PrivacyModeIsOnFeedbackFunc
		{
			get { return () => CodecStatus.Status.Audio.Microphones.Mute.BoolValue; }
		}

		protected override Func<bool> StandbyIsOnFeedbackFunc
		{
			get { return () => _standbyState == StandbyState.Standby; }
		}

		protected override Func<string> SharingSourceFeedbackFunc
		{
			get { return () => _presentationSourceKey; }
		}

		protected override Func<bool> SharingContentIsOnFeedbackFunc
		{
			get
			{
				return () => PresentationActiveFeedback.BoolValue;
			}
		}

		protected Func<bool> FarEndIsSharingContentFeedbackFunc
		{
			get
			{
				return () =>
					CodecStatus
						.Status
						.StatusConference
						.Presentation
						.ModeValueProperty
						.ReceivingBoolValue;
			}
		}

		protected override Func<bool> MuteFeedbackFunc
		{
			get { return () => CodecStatus.Status.Audio.VolumeMute.BoolValue; }
		}

		protected Func<bool> RoomIsOccupiedFeedbackFunc
		{
			get { return () => CodecStatus.Status.RoomAnalytics.PeoplePresence.BoolValue; }
		}

		protected Func<bool> PhoneOffHookFeedbackFunc
		{
			get { return CheckAudioCallActive; }
		}

		protected Func<string> CallerIdNumberFeedbackFunc
		{
			get { return GetCallerIdNumber; }
		}

		private string GetCallerIdNumber()
		{
			var activeAudioCall = ActiveCalls.FirstOrDefault(o =>
				o.Type == eCodecCallType.Audio && o.Direction == eCodecCallDirection.Incoming
			);
			return activeAudioCall == null ? "" : activeAudioCall.Number;
		}

		private string GetCallerIdName()
		{
			var activeAudioCall = ActiveCalls.FirstOrDefault(o =>
				o.Type == eCodecCallType.Audio && o.Direction == eCodecCallDirection.Incoming
			);
			return activeAudioCall == null ? "" : activeAudioCall.Name;
		}

		protected Func<string> CallerIdNameFeedbackFunc
		{
			get { return GetCallerIdName; }
		}

		private bool CheckAudioCallActive()
		{
			var activeAudioCall = ActiveCalls.FirstOrDefault(o => o.Type == eCodecCallType.Audio);
			return activeAudioCall != null;
		}

		protected Func<bool> PresentationActiveFeedbackFunc
		{
			get
			{
				return () => /*CodecStatus.Status.StatusConference.Presentation.ModeValueProperty.ActiveBoolValue*/
					_presentationActive;
			}
		}

		protected Func<int> PeopleCountFeedbackFunc
		{
			get
			{
				return () =>
					CodecStatus.Status.RoomAnalytics.PeopleCount.CurrentPeopleCount.IntValue;
			}
		}

		protected Func<string> AvailableLayoutsFeedbackFunc
		{
			get { return () => UpdateLayoutsXSig(AvailableLayouts); }
		}

		protected Func<bool> SelfViewIsOnFeedbackFunc
		{
			get { return () => CodecStatus.Status.Video.Selfview.SelfViewMode.BoolValue; }
		}

		protected Func<string> SelfviewPipPositionFeedbackFunc
		{
			get { return () => _currentSelfviewPipPosition.Label; }
		}

		protected Func<string> LocalLayoutFeedbackFunc
		{
			get { return () => CurrentLayout; }
		}

		protected Func<bool> LocalLayoutIsProminentFeedbackFunc
		{
			get
			{
				return () => CurrentLayout.Contains("Prominent") || CurrentLayout.Contains("Stack");
			}
		}

		public StringFeedback ProvisioningRoomTypeFeedback { get; private set; }

		private string currentProvisioningRoomType;

		public string CurrentProvisioningRoomType
		{
			get { return currentProvisioningRoomType; }
			private set
			{
				if (currentProvisioningRoomType == value) return;

				currentProvisioningRoomType = value;

				ProvisioningRoomTypeFeedback.FireUpdate();
			}
		}

		private Func<JObject, string, JToken> JTokenValidInObject = CheckJTokenInObject;

		private Func<JToken, string, JToken> JTokenValidInToken = CheckJTokenInToken;

		private static JToken CheckJTokenInToken(JToken jToken, string tokenSelector)
		{
			try
			{
				if (jToken == null)
				{
					return null;
				}

				if (string.IsNullOrEmpty(tokenSelector))
				{
					return null;
				}

				return jToken.SelectToken(tokenSelector, false);
			}
			catch (Exception ex)
			{
				Debug.LogError("Exception in CheckJTokenInToken: {message}", ex.Message);
				Debug.LogVerbose(ex, "Exception");
				return null;
			}
		}

		private static JToken CheckJTokenInObject(JObject jObject, string tokenSelector)
		{
			try
			{
				if (jObject == null)
				{
					return null;
				}

				if (string.IsNullOrEmpty(tokenSelector))
				{
					return null;
				}

				return jObject.SelectToken(tokenSelector, false);
			}
			catch (Exception ex)
			{
				Debug.LogError("Exception: {message}", ex.Message);
				Debug.LogVerbose(ex, "Exception");
				return null;
			}
		}

		// Cisco RoomOS marks an item in a list (calls, participants, layouts, etc.) with
		// "ghost": "True" to indicate that item has been removed/is no longer available. Ghost
		// entries only carry an "id" (and the ghost flag) - none of the item's normal data - so
		// callers should skip/remove them rather than treat them as incomplete data.
		private static bool IsGhostItem(JObject item)
		{
			var ghostToken = CheckJTokenInObject(item, "ghost");
			return ghostToken != null && bool.TryParse(ghostToken.ToString(), out var ghost) && ghost;
		}

		private bool FirmwareCompare(Version ver)
		{
			if (CodecFirmware == null)
				return false;
			var returnValue = CodecFirmware.CompareTo(ver) >= 0;
			return returnValue;
		}

		#region CameraAutoTrackingFeedbackFunc


		protected Func<bool> CameraTrackingAvailableFeedbackFunc
		{
			get { return () => PresenterTrackAvailability || SpeakerTrackAvailability; }
		}

		protected Func<bool> CameraTrackingOnFeedbackFunc
		{
			get
			{
				return () =>
					(SpeakerTrackAvailability && SpeakerTrackStatus)
					|| (PresenterTrackAvailability && PresenterTrackStatus);
			}
		}

		protected Func<bool> PresenterTrackAvailableFeedbackFunc
		{
			get { return () => PresenterTrackAvailability; }
		}

		protected Func<bool> SpeakerTrackAvailableFeedbackFunc
		{
			get { return () => SpeakerTrackAvailability; }
		}

		protected Func<bool> SpeakerTrackStatusOnFeedbackFunc
		{
			get { return () => SpeakerTrackStatus; }
		}

		protected Func<string> PresenterTrackStatusNameFeedbackFunc
		{
			get { return () => PresenterTrackStatusName; }
		}

		protected Func<bool> PresenterTrackStatusOnFeedbackFunc
		{
			get
			{
				return () =>
					PresenterTrackStatus || string.IsNullOrEmpty(PresenterTrackStatusName);
			}
		}

		protected Func<bool> PresenterTrackStatusOffFeedbackFunc
		{
			get { return () => PresenterTrackStatusName == "off"; }
		}

		protected Func<bool> PresenterTrackStatusFollowFeedbackFunc
		{
			get { return () => PresenterTrackStatusName == "follow"; }
		}

		protected Func<bool> PresenterTrackStatusBackgroundFeedbackFunc
		{
			get { return () => PresenterTrackStatusName == "background"; }
		}

		protected Func<bool> PresenterTrackStatusPersistentFeedbackFunc
		{
			get { return () => PresenterTrackStatusName == "persistent"; }
		}

		#endregion


		public CodecSyncState SyncState { get; }

		/// <summary>
		/// Timings of sync, phonebook, bookings, calls and JSON parsing (#129). See the codecperf console command.
		/// </summary>
		internal CodecTimings Timings { get; } = new CodecTimings();

		// Frames the codec's output into JSON documents and the lines between them (#129). Only
		// touched from the receive queue; its events are handled in the On*Framer* methods.
		private readonly XapiStreamFramer _framer = new XapiStreamFramer();

		// Routes each framed document to the parsers for the paths it contains (#129, stage 4).
		private readonly XapiDispatcher _dispatcher = new XapiDispatcher();

		// Matches replies to requests by resultId (#129, stage 4; #109). Phonebook searches and the
		// sync's full xStatus (#142) use it. The full status is about 13 s over RS-232 at 115200, so
		// it gets a longer timeout; the sync watchdog re-requests it if it never arrives.
		private const string PhonebookSearchRequest = "phonebook.search";
		private const string PhonebookFolderRequest = "phonebook.folder";
		private const string SyncStatusRequest = "sync.xstatus";
		private const string PeripheralsStatusRequest = "peripherals.xstatus";
		private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
		private static readonly TimeSpan SyncStatusTimeout = TimeSpan.FromSeconds(120);
		private readonly XapiRequestTracker _requests = new XapiRequestTracker(RequestTimeout);
		private CTimer _requestExpiryTimer;

		// Populates the long-lived CodecStatus / CodecConfiguration from every document (#129, stage 6d).
		// Lists merge by id instead of growing. Status.RoomPresets is left to ParseRoomPresetList.
		// Cameras.CameraList (stage 6e) and Status.Calls (stage 6f) are merged by the model too; the
		// active calls Essentials sees are still ActiveCalls, built by ParseCallArrayToken.
		private static readonly StateModelContractResolver ModelResolver = new StateModelContractResolver(new[]
		{
			(typeof(CiscoCodecStatus.Status), nameof(CiscoCodecStatus.Status.RoomPresets)),
		});
		private static readonly JsonSerializerSettings ModelSettings = ModelResolver.Settings;
		private static int _modelPrepared;
		private static double _modelWarmupMs = -1;

		// When the line being processed arrived from the transport, when the JSON message being
		// accumulated started, and (while one is being parsed) when that message started (#129).
		private long _lineReceivedAt;
		private long _jsonMessageStartedAt;
		private long _parsingMessageStartedAt;

		public CodecPhonebookSyncState PhonebookSyncState { get; private set; }

		private volatile bool _jsonFeedbackMessageIsIncoming;

		// Time of the last line received for the JSON message currently being accumulated.
		private DateTime _jsonMessageLastLineUtc = DateTime.MinValue;

		// A JSON message that receives no new lines for this long is treated as abandoned.
		private const int JsonMessageStallTimeoutMs = 5000;

		/// <summary>
		/// True while a JSON response from the codec is currently being accumulated. Used to hold
		/// off sending queued commands, since sending a command while a response is mid-stream can
		/// cause the codec to echo it back into the response and corrupt the JSON buffer.
		/// A message that stops arriving (connection dropped, codec restarted mid-response) would
		/// otherwise hold the queue forever, so it is abandoned after JsonMessageStallTimeoutMs.
		/// </summary>
		internal bool IsReceivingJsonMessage
		{
			get
			{
				if (!_jsonFeedbackMessageIsIncoming)
					return false;

				if ((DateTime.UtcNow - _jsonMessageLastLineUtc).TotalMilliseconds < JsonMessageStallTimeoutMs)
					return true;

				var reason = $"no data for {JsonMessageStallTimeoutMs} ms while a JSON response was being received";
				ResetJsonReceiveState(reason);
				ResetFramerFromAnotherThread(reason);
				return false;
			}
		}

		/// <summary>
		/// Abandons a partially received JSON message so the command queue is no longer held.
		/// </summary>
		private void ResetJsonReceiveState(string reason)
		{
			if (!_jsonFeedbackMessageIsIncoming)
				return;

			_jsonFeedbackMessageIsIncoming = false;
			this.LogWarning("Discarding incomplete JSON response from codec: {reason}", reason);
		}

		public bool CommDebuggingIsOn;

		internal const string Delimiter = "\r\n";

		public IntFeedback PresentationSourceFeedback { get; private set; }

		public BoolFeedback PresentationSendingLocalOnlyFeedback { get; private set; }

		public BoolFeedback PresentationSendingLocalRemoteFeedback { get; private set; }

		public BoolFeedback ContentInputActiveFeedback { get; private set; }

		private int _presentationSource;

		private int _desiredPresentationSource;

		private string _presentationSourceKey;

		private bool _presentationLocalOnly;

		private bool _presentationLocalRemote;

		private string _phonebookMode = "Local"; // Default to Local

		// RoomOS rejects any phonebook query whose limit falls outside [1,100].
		private const uint PhonebookResultsLimitMax = 100;

		private uint _phonebookResultsLimit = PhonebookResultsLimitMax; // Could be set later by config.

		private CTimer _loginMessageReceivedTimer;
		private CTimer _retryConnectionTimer;

		// RS-232 login prompt handling (#115). Only set on a serial connection.
		private SerialLoginDetector _serialLogin;
		private volatile bool _atSerialLoginPrompt;
		private bool _serialWakeProbeSent;
		private CTimer _serialWakeProbeTimer;
		private string _serialLoginUsername;
		private string _serialLoginPassword;
		private SerialLoginStep _serialLoginStep;
		private bool _serialLoginFailed;

		// Set on the port thread as soon as the detector sees a login prompt (or a login result), so
		// no plugin write reaches the prompt while the signal waits on the receive queue. Checked
		// inside _sendLock right before each write; cleared when the session is logged in again.
		private volatile bool _serialTransmitBlocked;

		// Only changed under _sendLock. The port thread adds one for each login signal it sees (login:,
		// Password:, a rejection or a lockout), and a return to the logged-in session adds one, so a
		// username or password is written only if nothing newer has been seen since the prompt it answers.
		private int _serialLoginPromptSeq;

		// Login signals seen on the port thread and not yet handled on the receive queue (under
		// _sendLock). A session response handled while one is pending is older than that prompt.
		private int _serialLoginSignalsPending;

		// Set after the plugin answers a Password: prompt it didn't start with an empty line; cleared
		// when the session is logged in. A second one before then is treated as a blocked login.
		private bool _serialLoginAbandoned;
		private CTimer _serialLoginUsernameTimer;

		private enum SerialLoginStep
		{
			None,
			UsernameSent,
			PasswordSent,
		}

		// **___________________________________________________________________**
		//  Timers to be moved to the global system timer at a later point....
		private CTimer BookingsRefreshTimer;
		private CTimer PhonebookRefreshTimer;

		// The start-up search waits for the phonebook sync instead of overlapping it (#109). 1 while it
		// is waiting; the fallback timer runs it anyway if the phonebook sync never completes.
		private int _startupSearchPending;
		private CTimer _startupSearchFallback;
		private const long StartupSearchFallbackMs = 30000;

		// **___________________________________________________________________**

		//public RoutingInputPort CodecOsdIn { get; private set; }

		public RoutingInputPort HdmiIn1 { get; private set; }
		public RoutingInputPort HdmiIn2 { get; private set; }
		public RoutingInputPort HdmiIn3 { get; private set; }
		public RoutingInputPort HdmiIn4 { get; private set; }
		public RoutingInputPort HdmiIn5 { get; private set; }
		public RoutingInputPort SdiInput { get; private set; }


		public RoutingOutputPort HdmiOut1 { get; private set; }
		public RoutingOutputPort HdmiOut2 { get; private set; }
		public RoutingOutputPort HdmiOut3 { get; private set; }

		public ExtensionsHandler UiExtensionsHandler { get; set; }

		public uint VLanId { get; private set; }

		// Constructor for IBasicCommunication
		public CiscoCodec(DeviceConfig config, IBasicCommunication comm)
			: base(config)
		{
			CodecStatus = new CiscoCodecStatus.RootObject();
			PrepareStateModel();
			DeviceInfo = new DeviceInfo();
			CodecInfo = new CiscoCodecInfo(this);
			_lastSearched = string.Empty;
			_phonebookInitialSearch = true;
			CurrentLayout = string.Empty;
			_receiveQueue = new GenericQueue(Key + "-queue", 500);
			WebexPinRequestHandler = new WebexPinRequestHandler(this, comm, _receiveQueue);
			DoNotDisturbHandler = new DoNotDisturbHandler(this, comm, _receiveQueue);
			UIExtensionsHandler = new UIExtensionsHandler(this, comm, _receiveQueue);

			CrestronEnvironment.ProgramStatusEventHandler += a =>
			{
				if (a != eProgramStatusEventType.Stopping)
					return;
				EndGracefully();
			};

			CrestronEnvironment.SystemEventHandler += a =>
			{
				if (a != eSystemEventType.Rebooting)
					return;
				EndGracefully();
			};

			var props = JsonConvert.DeserializeObject<CiscoCodecConfig>(
				config.Properties.ToString()
			);

			VLanId = props.VLanId ?? 0u;

			UiExtensions = props.Extensions;
			if (props?.Extensions?.ConfigId > 0)
			{
				UiExtensionsHandler = new ExtensionsHandler(
					this,
					EnqueueCommand
				);
				
				// Subscribe to webview cleared event to fire WebViewStatusChanged
				// (codec doesn't always send feedback when we command it to clear)
				UiExtensionsHandler.WebViewClearedByCommand += HandleWebViewClearedByCommand;
			}

			_scheduleCheckTimer = new CTimer(ScheduleTimeCheck, null, 0, 15000);

			this.config = props;

			MeetingsToDisplay = this.config.OverrideMeetingsLimit ? 50 : 0;
			_timeFormatSpecifier = this.config.TimeFormatSpecifier ?? "t";
			_dateFormatSpecifier = this.config.DateFormatSpecifier ?? "d";
			_joinableCooldownSeconds = this.config.JoinableCooldownSeconds;
			EndAllCallsOnMeetingJoin = this.config.EndAllCallsOnMeetingJoin;

			if (this.config.Sharing != null)
			{
				PresentationStates = this.config.Sharing.DefaultShareLocalOnly
					? eCodecPresentationStates.LocalOnly
					: eCodecPresentationStates.LocalRemote;
			}
			else
			{
				PresentationStates = eCodecPresentationStates.LocalRemote;
			}

			PreferredTrackingMode = eCameraTrackingCapabilities.SpeakerTrack;

			var trackingMode = this.config.DefaultCameraTrackingMode ?? string.Empty;

			if (!string.IsNullOrEmpty(trackingMode))
			{
				if (trackingMode.Contains("presenter"))
				{
					PreferredTrackingMode = eCameraTrackingCapabilities.PresenterTrack;
				}
			}

			// Use the configured phonebook results limit if present, clamped to what RoomOS accepts
			if (props.PhonebookResultsLimit > 0)
			{
				_phonebookResultsLimit = Math.Min(
					props.PhonebookResultsLimit,
					PhonebookResultsLimitMax
				);
			}

			// The queue that will collect the repsonses in the order they are received

			RoomIsOccupiedFeedback = new BoolFeedback(RoomIsOccupiedFeedbackFunc);
			PeopleCountFeedback = new IntFeedback(PeopleCountFeedbackFunc);
			SelfviewIsOnFeedback = new BoolFeedback(SelfViewIsOnFeedbackFunc);
			SelfviewPipPositionFeedback = new StringFeedback(SelfviewPipPositionFeedbackFunc);
			LocalLayoutFeedback = new StringFeedback(LocalLayoutFeedbackFunc);
			LocalLayoutIsProminentFeedback = new BoolFeedback(LocalLayoutIsProminentFeedbackFunc);
			FarEndIsSharingContentFeedback = new BoolFeedback(FarEndIsSharingContentFeedbackFunc);
			CameraIsOffFeedback = new BoolFeedback(
				// Null-safe: MainVideoMute may be absent until the codec first reports a mute status.
				// Evaluated from the SelectedCamera setter, so an NRE here throws out of SelectCamera and
				// (on the CameraManager timer thread) is silently swallowed, wedging role application.
				() => CodecStatus?.Status?.Video?.VideoInput?.MainVideoMute?.BoolValue ?? false
			);
			AvailableLayoutsFeedback = new StringFeedback(AvailableLayoutsFeedbackFunc);
			DirectorySearchInProgress = new BoolFeedback(() => _searchInProgress);
			PhoneOffHookFeedback = new BoolFeedback(PhoneOffHookFeedbackFunc);
			CallerIdNameFeedback = new StringFeedback(CallerIdNameFeedbackFunc);
			CallerIdNumberFeedback = new StringFeedback(CallerIdNumberFeedbackFunc);

			ProvisioningRoomTypeFeedback = new StringFeedback("provisioningRoomType",
				() => CurrentProvisioningRoomType
			);

			//PresentationActiveFeedback = new BoolFeedback(PresentationActiveFeedbackFunc);


			#region CameraAutoFeedbackRegistration

			CameraAutoModeIsOnFeedback = new BoolFeedback(CameraTrackingOnFeedbackFunc);
			SpeakerTrackStatusOnFeedback = new BoolFeedback(SpeakerTrackStatusOnFeedbackFunc);
			PresenterTrackStatusOnFeedback = new BoolFeedback(PresenterTrackStatusOnFeedbackFunc);

			PresenterTrackStatusNameFeedback = new StringFeedback(
				PresenterTrackStatusNameFeedbackFunc
			);
			PresenterTrackStatusOffFeedback = new BoolFeedback(PresenterTrackStatusOffFeedbackFunc);
			PresenterTrackStatusFollowFeedback = new BoolFeedback(
				PresenterTrackStatusFollowFeedbackFunc
			);
			PresenterTrackStatusBackgroundFeedback = new BoolFeedback(
				PresenterTrackStatusBackgroundFeedbackFunc
			);
			PresenterTrackStatusPersistentFeedback = new BoolFeedback(
				PresenterTrackStatusPersistentFeedbackFunc
			);

			CameraAutoModeAvailableFeedback = new BoolFeedback(CameraTrackingAvailableFeedbackFunc);
			PresenterTrackAvailableFeedback = new BoolFeedback(PresenterTrackAvailableFeedbackFunc);
			SpeakerTrackAvailableFeedback = new BoolFeedback(SpeakerTrackAvailableFeedbackFunc);

			PresenterTrackFeedbackGroup = new FeedbackGroup(
				new FeedbackCollection<Feedback>()
				{
					PresenterTrackStatusOnFeedback,
					PresenterTrackStatusNameFeedback,
					PresenterTrackStatusOffFeedback,
					PresenterTrackStatusFollowFeedback,
					PresenterTrackStatusBackgroundFeedback,
					PresenterTrackStatusPersistentFeedback
				}
			);

			#endregion



			CameraIsMutedFeedback = CameraIsOffFeedback;
			SupportsCameraOff = true;

			HalfWakeModeIsOnFeedback = new BoolFeedback(
				() => _standbyState == StandbyState.HalfWake
						);

			EnteringStandbyModeFeedback = new BoolFeedback(
				() => _standbyState == StandbyState.EnteringStandby
						);

			PresentationViewMaximizedFeedback = new BoolFeedback(
				() => _currentPresentationView == "Maximized"
			);
			PresentationViewMinimizedFeedback = new BoolFeedback(
				() => _currentPresentationView == "Minimized"
			);
			PresentationViewDefaultFeedback = new BoolFeedback(
				() => _currentPresentationView == "Default"
			);

			PresentationViewFeedbackGroup = new FeedbackGroup(
				new FeedbackCollection<Feedback>()
				{
					PresentationViewMaximizedFeedback,
					PresentationViewMinimizedFeedback,
					PresentationViewDefaultFeedback
				}
			);

			RingtoneVolumeFeedback = new IntFeedback(
				() => CodecConfiguration.Configuration.Audio.SoundsAndAlerts.RingVolume.Volume
			);

			PresentationSourceFeedback = new IntFeedback(() => _presentationSource);
			// While presenting, these show the codec's actual sending mode. While nothing is shared the
			// codec reports Off, so they show the selected mode instead, so a panel can show the choice
			// before presenting (#40).
			PresentationSendingLocalOnlyFeedback = new BoolFeedback(() =>
				_presentationActive ? _presentationLocalOnly : PresentationStates == eCodecPresentationStates.LocalOnly);
			PresentationSendingLocalRemoteFeedback = new BoolFeedback(() =>
				_presentationActive ? _presentationLocalRemote : PresentationStates == eCodecPresentationStates.LocalRemote);
			PresentationActiveFeedback = new BoolFeedback(() => _presentationActive);
			ContentInputActiveFeedback = new BoolFeedback(() => _presentationSource != 0);

			IsInPwaModeFeedback = new BoolFeedback(() => IsInPwaMode);

			PresentationActiveFeedback.OutputChange += (o, a) => SharingContentIsOnFeedback.FireUpdate();

			Communication = comm;

			// The monitor polls through SendTextWithoutQueue rather than writing the poll string to
			// the connection itself, so its polls take the same send lock as every other plugin write
			// and can't interleave with them on the wire (#123). SendTextWithoutQueue also adds the
			// codec delimiter, without which the poll would merge with the next command.
			if (props.CommunicationMonitorProperties != null)
			{
				var monitorConfig = props.CommunicationMonitorProperties;
				var pollString = monitorConfig.PollString;

				CommunicationMonitor = new CiscoCommunicationMonitor(
					this,
					Communication,
					monitorConfig.PollInterval,
					monitorConfig.TimeToWarning,
					monitorConfig.TimeToError,
					() => PollCodec(pollString)
				);
			}
			else
			{
				const string pollString =
					"xstatus systemunit"
					+ Delimiter
					+ "xstatus cameras"
					+ Delimiter
					+ "xstatus sip/registration"
					+ Delimiter
					+ "xStatus Audio Volume";

				CommunicationMonitor = new CiscoCommunicationMonitor(
					this,
					Communication,
					30000,
					120000,
					300000,
					() => PollCodec(pollString)
				);
			}

			// The communication monitor can go offline and recover without a new session, so no full status follows and
			// the codec sends only changes: when it recovers, ask for the peripherals so the list is the codec's now.
			// (Nothing is cleared when it goes offline: the Navigator is reported offline while the monitor is, and an
			// emptied list that is never refilled would keep it offline.)
			CommunicationMonitor.StatusChange += (sender, args) =>
			{
				var online = CommunicationMonitor.IsOnline;
				var wasOnline = Interlocked.Exchange(ref _monitorWasOnline, online ? 1 : 0) == 1;
				if (online && !wasOnline && SyncState != null && SyncState.InitialSyncComplete)
					RequestPeripherals();
			};

			if (props.Sharing != null)
				AutoShareContentWhileInCall = props.Sharing.AutoShareContentWhileInCall;

			ShowSelfViewByDefault = props.ShowSelfViewByDefault;

			//DeviceManager.AddDevice(CommunicationMonitor);

			_phonebookMode = props.PhonebookMode;
			_phonebookAutoPopulate = !props.PhonebookDisableAutoPopulate;
			_phonebookUseEmailForWebexContacts = props.PhonebookUseEmailForWebexContacts;

			SyncState = new CodecSyncState(Key + "--Sync", this);
			WireFramer();
			WireDispatcher();

			PhonebookSyncState = new CodecPhonebookSyncState(Key + "--PhonebookSync");

			SyncState.InitialSyncCompleted += SyncState_InitialSyncCompleted;

			PortGather = new CommunicationGather(Communication, Delimiter)
			{
				IncludeDelimiter = true
			};
			PortGather.LineReceived += Port_LineReceived;

			// The login prompts have no line ending, so they never reach the line gather (#115). The
			// detector runs on the port's receive thread (one port raises TextReceived on one thread);
			// queuing every raw RS-232 chunk instead slowed the whole program during a sync. Only a
			// signal goes on the receive queue, behind the lines already received.
			if (Communication is ComPortController)
			{
				// The codec account for the RS-232 login (#116) comes from control.tcpSshProperties, as
				// for SSH control; Essentials has already replaced any secrets-provider reference there.
				var sshProperties = CommFactory.GetControlPropertiesConfig(config)?.TcpSshProperties;
				_serialLoginUsername = sshProperties?.Username;
				_serialLoginPassword = sshProperties?.Password;

				_serialLogin = new SerialLoginDetector();
				_serialLogin.SignalReceived += signal =>
				{
					// Close the transmit gate now, on the port thread. Taking the send lock means no write
					// that hasn't started yet goes out after this returns.
					int promptSeq;
					lock (_sendLock)
					{
						_serialTransmitBlocked = true;
						_serialLoginSignalsPending++;
						// Any prompt or result makes a credential write queued for an earlier prompt stale.
						promptSeq = ++_serialLoginPromptSeq;
					}
					_receiveQueue.Enqueue(new ProcessStringMessage(signal.ToString(), _ => OnSerialLoginSignal(signal, promptSeq)));
				};
				Communication.TextReceived += (sender, args) => _serialLogin.Feed(args.Text);

				if (HasSerialLoginCredentials)
					this.LogWarning(
						"Serial login credentials are configured (control.tcpSshProperties). While Tx stream debugging is on for this port, the password is shown on the console at each RS-232 login.");
				else if (!string.IsNullOrEmpty(_serialLoginUsername) || !string.IsNullOrEmpty(_serialLoginPassword))
					this.LogError("control.tcpSshProperties needs both a username and a password for the RS-232 login; the plugin won't log in over RS-232.");
			}

			CallHistory = new CodecCallHistory();

			if (props.Favorites != null)
			{
				CallFavorites = new CodecCallFavorites();
				CallFavorites.Favorites = props.Favorites;
			}

			DirectoryRoot = new CodecDirectory();

			DirectoryBrowseHistory = new List<CodecDirectory>();

			CurrentDirectoryResultIsNotDirectoryRoot = new BoolFeedback(
				() => DirectoryBrowseHistory.Count > 0
			);

			CurrentDirectoryResultIsNotDirectoryRoot.FireUpdate();

			CodecSchedule = new CodecScheduleAwareness();

			//Set Feedback Actions
			SetFeedbackActions();

			HdmiIn1 = new RoutingInputPort(
				RoutingPortNames.HdmiIn1,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				1,
				this
			)
			{ FeedbackMatchObject = 1 };

			HdmiIn2 = new RoutingInputPort(
					RoutingPortNames.HdmiIn2,
					eRoutingSignalType.Audio | eRoutingSignalType.Video,
					eRoutingPortConnectionType.Hdmi,
					2,
					this
				)
			{ FeedbackMatchObject = 2 };

			HdmiIn3 = new RoutingInputPort(
				RoutingPortNames.HdmiIn3,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				3,
				this
			)
			{ FeedbackMatchObject = 3 };

			HdmiIn4 = new RoutingInputPort(
				RoutingPortNames.HdmiIn4,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				4,
				this
			)
			{ FeedbackMatchObject = 4 };

			HdmiIn5 = new RoutingInputPort(
				RoutingPortNames.HdmiIn5,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				5,
				this
			)
			{ FeedbackMatchObject = 5 };

			SdiInput = new RoutingInputPort(
				RoutingPortNames.SdiIn,
				eRoutingSignalType.Video,
				eRoutingPortConnectionType.Sdi,
				6,
				this
			)
			{ FeedbackMatchObject = 6 };

			HdmiOut1 = new RoutingOutputPort(
				RoutingPortNames.HdmiOut1,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				null,
				this
			);

			HdmiOut2 = new RoutingOutputPort(
				RoutingPortNames.HdmiOut2,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				null,
				this
			);

			HdmiOut3 = new RoutingOutputPort(
				RoutingPortNames.HdmiOut3,
				eRoutingSignalType.Audio | eRoutingSignalType.Video,
				eRoutingPortConnectionType.Hdmi,
				null,
				this
			);

			//InputPorts.Add(CodecOsdIn);
			InputPorts.Add(HdmiIn1);
			InputPorts.Add(HdmiIn2);
			InputPorts.Add(HdmiIn3);
			InputPorts.Add(HdmiIn4);
			InputPorts.Add(HdmiIn5);
			InputPorts.Add(SdiInput);
			OutputPorts.Add(HdmiOut1);
			OutputPorts.Add(HdmiOut2);
			OutputPorts.Add(HdmiOut3);
			//CreateOsdSource();

			ExternalSourceListEnabled = props.ExternalSourceListEnabled;
			ExternalSourceInputPort = props.ExternalSourceInputPort;

			// moved these event subscriptions prior to checking for UI Braning, as they weren't being subscribed to at all.
			AvailableLayoutsChanged += CiscoCodec_AvailableLayoutsChanged;
			CurrentLayoutChanged += CiscoCodec_CurrentLayoutChanged;
			CallStatusChange += CiscoCodec_CallStatusChange;
			CodecInfoChanged += CiscoCodec_CodecInfoChanged;

			if (props.UiBranding == null)
			{
				return;
			}

			_brandingUrl = props.UiBranding.BrandingUrl;
		}

		/// <summary>
		/// Raised once when the program is stopping or the processor is rebooting, so owned helpers
		/// (e.g. the navigator lockout poll) can stop their timers before the queue is disposed.
		/// </summary>
		internal event EventHandler ShuttingDown;

		private void EndGracefully()
		{
			try
			{
				ShuttingDown?.Invoke(this, EventArgs.Empty);
			}
			catch (Exception ex)
			{
				this.LogError(ex, "Error notifying ShuttingDown subscribers");
			}

			// Block any timer a concurrent sync or bookings response would create from here on,
			// then stop the existing ones.
			lock (_refreshTimerLock)
			{
				_refreshTimersDisabled = true;
			}
			StopRefreshTimers();
			_serialWakeProbeTimer?.Dispose();
			ReplaceTimer(ref _serialLoginUsernameTimer, null);

			if (_loginMessageReceivedTimer != null)
			{
				_loginMessageReceivedTimer.Stop();
				_loginMessageReceivedTimer.Dispose();
			}
			if (_retryConnectionTimer != null)
			{
				_retryConnectionTimer.Stop();
				_retryConnectionTimer.Dispose();
			}
			if (_scheduleCheckTimer != null)
			{
				_scheduleCheckTimer.Stop();
				_scheduleCheckTimer.Dispose();
			}

			// Timers that enqueue to the receive queue or send to the codec; the queue is disposed
			// as the program stops, so these would otherwise keep firing against it.
			StopAndDisposeTimer(ref _requestExpiryTimer);
			StopAndDisposeTimer(ref _feedbackListQuietTimer);
			StopAndDisposeTimer(ref _feedbackRegistrationRecoveryTimer);
			StopAndDisposeTimer(ref _brandingTimer);

			// Stops the monitor's poll and warning/error timers so they can't flip status (and run
			// its StatusChange handlers) or poll the codec during shutdown.
			CommunicationMonitor?.Stop();
		}

		private static void StopAndDisposeTimer(ref CTimer timer)
		{
			var t = timer;
			timer = null;
			if (t == null)
				return;
			t.Stop();
			t.Dispose();
		}

		/// <summary>
		/// Stops and disposes the timers created when initial sync completes (phonebook refresh,
		/// bookings refresh and feedback registration check). Called when sync is reset, before the
		/// timers are recreated on every sync, and on disconnect/shutdown, so a re-sync replaces them
		/// instead of adding duplicates that keep running.
		/// </summary>
		internal void StopRefreshTimers()
		{
			ReplaceTimer(ref PhonebookRefreshTimer, null);
			ReplaceTimer(ref BookingsRefreshTimer, null);
			ReplaceTimer(ref _registrationCheckTimer, null);
			ReplaceTimer(ref _startupSearchFallback, null);
		}

		// Guards every create/replace/stop/reset of the refresh timers, which happen on the socket
		// callback, the sync worker, the receive thread (bookings responses) and shutdown.
		private readonly object _refreshTimerLock = new object();

		// Set on shutdown so no new refresh timer can be created after the final cleanup.
		private bool _refreshTimersDisabled;

		/// <summary>
		/// Sets a timer field to <paramref name="replacement"/> and stops and disposes whatever timer
		/// was there before, under the refresh-timer lock. After shutdown a replacement is discarded
		/// instead of started.
		/// </summary>
		private void ReplaceTimer(ref CTimer field, CTimer replacement)
		{
			CTimer previous;
			lock (_refreshTimerLock)
			{
				if (_refreshTimersDisabled && replacement != null)
				{
					replacement.Stop();
					replacement.Dispose();
					replacement = null;
				}

				previous = field;
				field = replacement;
			}

			if (previous == null || ReferenceEquals(previous, replacement))
				return;

			previous.Stop();
			previous.Dispose();
		}

		private void CiscoCodec_CodecInfoChanged(object sender, CodecInfoChangedEventArgs args)
		{
			if (args.InfoChangeType == eCodecInfoChangeType.Firmware)
			{
				if (string.IsNullOrEmpty(args.Firmware))
					return;
				CodecFirmware = new Version(args.Firmware);
				if (_testedCodecFirmware > CodecFirmware)
				{
					this.LogWarning(
						"Be advised that all functionality may not be available for this plugin. The installed firmware is {installedFirmware} and the minimum tested firmware is {minimumFirmware}",
						CodecFirmware.ToString(),
						_testedCodecFirmware.ToString()
					);
				}
				if (!string.IsNullOrEmpty(CodecFirmware.ToString()))
				{
					DeviceInfo.FirmwareVersion = CodecFirmware.ToString();
					UpdateDeviceInfo();
				}
				SyncState.InitialSoftwareVersionMessageReceived();
			}
			if (args.InfoChangeType == eCodecInfoChangeType.SerialNumber)
			{
				if (!string.IsNullOrEmpty(args.SerialNumber))
				{
					DeviceInfo.SerialNumber = args.SerialNumber;
					UpdateDeviceInfo();
				}
			}
			if (args.InfoChangeType == eCodecInfoChangeType.Network)
			{
				if (!string.IsNullOrEmpty(args.IpAddress))
				{
					DeviceInfo.IpAddress = args.IpAddress;
					UpdateDeviceInfo();
				}
			}
		}

		public void DialZoom()
		{
			if (ZoomMeetingId.NullIfEmpty() == null)
				return;
			var zoomDialCommand = ZoomDialerFirmware ? DialZoomEnhanced() : DialZoomLegacy();
			EnqueueCommand(zoomDialCommand);
		}

		private string DialZoomLegacy()
		{
			var dialOptions = string
				.Format(
					"{0}.{1}.{2}.{3}.{4}.{5}",
					ZoomMeetingId,
					ZoomMeetingPasscode,
					ZoomMeetingCommand,
					ZoomMeetingHostKey,
					ZoomMeetingReservedCode,
					ZoomMeetingDialCode
				)
				.Trim('.');
			var dialAddress = ZoomMeetingIp.NullIfEmpty() ?? "zoomcrc.com";
			var dialString = string.Format("{0}@{1}", dialOptions, dialAddress);

			Dial(dialString);
			return string.Empty;
		}

		public string DialZoomEnhanced()
		{
			var zoomMeetingId =
				ZoomMeetingId.NullIfEmpty() == null
					? string.Empty
					: string.Format("MeetingID: \"{0}\"", ZoomMeetingId);
			var zoomHostKey =
				ZoomMeetingHostKey.NullIfEmpty() == null
					? string.Empty
					: string.Format("HostKey: \"{0}\"", ZoomMeetingHostKey);
			var zoomPasscode =
				ZoomMeetingPasscode.NullIfEmpty() == null
					? string.Empty
					: string.Format("MeetingPasscode: \"{0}\"", ZoomMeetingPasscode);

			var zoomCmd = string
				.Format("xCommand Zoom Join {0} {1} {2}", zoomMeetingId, zoomHostKey, zoomPasscode)
				.Trim();

			return zoomCmd;
		}

		public void DialWebex()
		{
			var webexNumber =
				WebexMeetingNumber.NullIfEmpty() == null
					? string.Empty
					: string.Format("Number: \"{0}\"", WebexMeetingNumber);
			var webexRole =
				WebexMeetingRole.NullIfEmpty() == null
					? string.Empty
					: string.Format("Role: {0}", WebexMeetingRole);
			var webexPin =
				WebexMeetingPin.NullIfEmpty() == null
					? string.Empty
					: string.Format("Pin: \"{0}\"", WebexMeetingPin);

			if (webexNumber == null)
				return;

			var webexCmd = string
				.Format(
					"xCommand Webex Join DisplayName: \"{0}\" {1} {2} {3}",
					this.CodecInfo.SipUri,
					webexNumber,
					webexRole,
					webexPin
				)
				.Trim();

			EnqueueCommand(webexCmd);
		}

		private void ScheduleTimeCheck(object time)
		{
			DateTime currentTime;

			if (time != null)
			{
				var currentTimeString = (time as string);
				if (string.IsNullOrEmpty(currentTimeString))
					return;
				currentTime = DateTime.ParseExact(
					currentTimeString,
					"o",
					CultureInfo.InvariantCulture
				);
			}
			else
				currentTime = DateTime.Now;

			if (_scheduleCheckLast == DateTime.MinValue)
			{
				_scheduleCheckLast = currentTime;
				return;
			}
			if (currentTime.Minute == _scheduleCheckLast.Minute)
				return;
			_scheduleCheckLast = currentTime;
			OnMinuteChanged(currentTime);
		}

		private void OnMinuteChanged(DateTime currentTime)
		{
			var handler = MinuteChanged;
			if (MinuteChanged == null)
				return;
			handler(this, new MinuteChangedEventArgs(currentTime));
		}

		private void CiscoCodec_CallStatusChange(
			object sender,
			CodecCallStatusItemChangeEventArgs e
		)
		{
			var callPresent = ActiveCalls.Any(call => call.IsActiveCall);
			if (!EnhancedLayouts)
			{
				OnAvailableLayoutsChanged(_legacyLayouts);
			}
			if (callPresent)
				return;
			OnAvailableLayoutsChanged(new List<CodecCommandWithLabel>());
			OnCurrentLayoutChanged(string.Empty);
		}

		private string UpdateActiveMeetingXSig(Meeting currentMeeting)
		{
			//const int _meetingsToDisplay = 3;
			const int maxDigitals = 3;
			const int maxStrings = 8;
			const int offset = maxDigitals + maxStrings;
			const int digitalIndex = maxStrings; //15
			const int stringIndex = 0;
			// const int meetingIndex = 0;
			var meeting = currentMeeting;

			var tokenArray = new XSigToken[offset];
			/*
             * Digitals
             * IsJoinable - 1
             * IsDialable - 2
             * IsAvailable - 3
             *
             * Serials
             * Organizer - 1
             * Title - 2
             * Start Date - 3
             * Start Time - 4
             * End Date - 5
             * End Time - 6
             * OrganizerId - 7
             * Active "StartTime - EndTime" - 8
            */
			try
			{
				if (meeting != null)
				{
					//digitals
					tokenArray[digitalIndex] = new XSigDigitalToken(
						digitalIndex + 1,
						meeting.Joinable
					);
					tokenArray[digitalIndex + 1] = new XSigDigitalToken(
						digitalIndex + 2,
						meeting.Dialable
					);
					tokenArray[digitalIndex + 2] = new XSigDigitalToken(
						digitalIndex + 3,
						meeting.Joinable && meeting.Dialable
					);

					tokenArray[stringIndex] = new XSigSerialToken(
						stringIndex + 1,
						meeting.Organizer
					);
					tokenArray[stringIndex + 1] = new XSigSerialToken(
						stringIndex + 2,
						meeting.Title
					);
					tokenArray[stringIndex + 2] = new XSigSerialToken(
						stringIndex + 3,
						meeting.StartTime.ToString(_dateFormatSpecifier, Global.Culture)
					);
					tokenArray[stringIndex + 3] = new XSigSerialToken(
						stringIndex + 4,
						meeting.StartTime.ToString(_timeFormatSpecifier, Global.Culture)
					);
					tokenArray[stringIndex + 4] = new XSigSerialToken(
						stringIndex + 5,
						meeting.EndTime.ToString(_dateFormatSpecifier, Global.Culture)
					);
					tokenArray[stringIndex + 5] = new XSigSerialToken(
						stringIndex + 6,
						meeting.EndTime.ToString(_timeFormatSpecifier, Global.Culture)
					);
					tokenArray[stringIndex + 6] = new XSigSerialToken(stringIndex + 7, meeting.Id);
					tokenArray[stringIndex + 7] = new XSigSerialToken(
						stringIndex + 8,
						string.Format(
							"{0} - {1}",
							meeting.StartTime.ToString(_timeFormatSpecifier, Global.Culture),
							meeting.EndTime.ToString(_timeFormatSpecifier, Global.Culture)
						)
					);
				}
				else
				{
					//digitals
					tokenArray[digitalIndex] = new XSigDigitalToken(digitalIndex + 1, false);
					tokenArray[digitalIndex + 1] = new XSigDigitalToken(digitalIndex + 2, false);
					tokenArray[digitalIndex + 2] = new XSigDigitalToken(digitalIndex + 3, false);

					//serials
					tokenArray[stringIndex] = new XSigSerialToken(stringIndex + 1, string.Empty);
					tokenArray[stringIndex + 1] = new XSigSerialToken(
						stringIndex + 2,
						string.Empty
					);
					tokenArray[stringIndex + 2] = new XSigSerialToken(
						stringIndex + 3,
						string.Empty
					);
					tokenArray[stringIndex + 3] = new XSigSerialToken(
						stringIndex + 4,
						string.Empty
					);
					tokenArray[stringIndex + 4] = new XSigSerialToken(
						stringIndex + 5,
						string.Empty
					);
					tokenArray[stringIndex + 5] = new XSigSerialToken(
						stringIndex + 6,
						string.Empty
					);
					tokenArray[stringIndex + 6] = new XSigSerialToken(
						stringIndex + 7,
						string.Empty
					);
					tokenArray[stringIndex + 7] = new XSigSerialToken(
						stringIndex + 8,
						string.Empty
					);
				}

				return GetXSigString(tokenArray);
			}
			catch (Exception e)
			{
				this.LogError("Exception in UpdateActiveMeetingXsig : {message}", e.Message);
				this.LogVerbose(e, "Exception");
				return string.Empty;
			}
		}

		private void SetFeedbackActions()
		{
			CodecStatus.Status.Audio.Volume.ValueChangedAction = VolumeLevelFeedback.FireUpdate;
			CodecStatus.Status.Audio.VolumeMute.ValueChangedAction = MuteFeedback.FireUpdate;

			CodecStatus.Status.Audio.Microphones.Mute.ValueChangedAction =
				PrivacyModeIsOnFeedback.FireUpdate;

			CodecStatus.Status.Standby.State.ValueChangedAction = () =>
			{
				StandbyIsOnFeedback.FireUpdate();
				HalfWakeModeIsOnFeedback.FireUpdate();
				EnteringStandbyModeFeedback.FireUpdate();
			};

			CodecStatus.Status.RoomAnalytics.PeoplePresence.ValueChangedAction =
				RoomIsOccupiedFeedback.FireUpdate;

			CodecStatus.Status.RoomAnalytics.PeopleCount.CurrentPeopleCount.ValueChangedAction =
				PeopleCountFeedback.FireUpdate;

			// One action for both jobs: a second "=" assignment below used to replace this one, so
			// CurrentLayoutChanged was never raised from a layout change (#145).
			CodecStatus.Status.Video.Layout.CurrentLayouts.ActiveLayout.ValueChangedAction = () =>
			{
				// Layouts are only exposed while presenting (ParseLayoutToken clears them otherwise).
				if (!_IsInPresentation)
					return;
				var activeLayout = CodecStatus.Status.Video.Layout.CurrentLayouts.ActiveLayout.Value;
				this.LogVerbose("ActiveLayout = {layout}", activeLayout);
				OnCurrentLayoutChanged(activeLayout);
				LocalLayoutFeedback.FireUpdate();
			};

			CodecStatus.Status.Video.Selfview.SelfViewMode.ValueChangedAction =
				SelfviewIsOnFeedback.FireUpdate;

			CodecStatus.Status.Video.Selfview.PipPosition.ValueChangedAction =
				ComputeSelfviewPipStatus;

			CodecStatus.Status.Video.Layout.LayoutFamily.Local.ValueChangedAction =
				ComputeLegacyLayout;

			CodecConfiguration.Configuration.Audio.SoundsAndAlerts.RingVolume.ValueChangedAction =
				RingtoneVolumeFeedback.FireUpdate;

			#region CameraTrackingFeedbackRegistration

			CodecStatus.Status.Cameras.SpeakerTrack.SpeakerTrackStatus.ValueChangedAction += () =>
			{
				SpeakerTrackStatusOnFeedback.FireUpdate();
				CameraAutoModeIsOnFeedback.FireUpdate();
			};
			CodecStatus.Status.Cameras.PresenterTrack.PresenterTrackStatus.ValueChangedAction +=
				() =>
				{
					PresenterTrackFeedbackGroup.FireUpdate();
					CameraAutoModeIsOnFeedback.FireUpdate();
				};
			// Availability is set by ParseSpeakerTrackToken / ParsePresenterTrackToken, which run after the
			// model populate that fires these, so the capabilities are updated there (#117).
			CodecStatus.Status.Cameras.SpeakerTrack.Availability.ValueChangedAction += () =>
			{
				SpeakerTrackAvailableFeedback.FireUpdate();
				CameraAutoModeAvailableFeedback.FireUpdate();
			};
			CodecStatus.Status.Cameras.PresenterTrack.Availability.ValueChangedAction += () =>
			{
				PresenterTrackAvailableFeedback.FireUpdate();
				CameraAutoModeAvailableFeedback.FireUpdate();
			};

			#endregion

			try
			{
				CodecStatus.Status.Video.VideoInput.MainVideoMute.ValueChangedAction =
					CameraIsOffFeedback.FireUpdate;
			}
			catch (Exception ex)
			{
				this.LogError("Error setting MainVideoMute Action: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
			}
		}

		public void InitializeBranding(string roomKey)
		{
			this.LogDebug("Initializing Branding for room {0}", roomKey);

			if (!BrandingEnabled)
			{
				return;
			}

			var mcBridgeKey = string.Format("mobileControlBridge-{0}", roomKey);


			var mcBridge =
				DeviceManager.GetDeviceForKey(mcBridgeKey) as IMobileControlRoomMessenger;

			if (!string.IsNullOrEmpty(_brandingUrl))
			{
				this.LogVerbose("Branding URL found: {url}", _brandingUrl);
				if (_brandingTimer != null)
				{
					_brandingTimer.Stop();
					_brandingTimer.Dispose();
				}

				_brandingTimer = new CTimer(
					(o) =>
					{
						if (_sendMcUrl)
						{
							SendMcBrandingUrl(mcBridge);
							_sendMcUrl = false;
						}
						else
						{
							SendBrandingUrl();
							_sendMcUrl = true;
						}
					},
					0,
					15000
				);
			}
			else if (string.IsNullOrEmpty(_brandingUrl))
			{
				this.LogVerbose("No Branding URL found");
				if (mcBridge == null)
					return;

				this.LogVerbose("Setting QR code URL: {url}", mcBridge.QrCodeUrl);

				mcBridge.UserCodeChanged += (o, a) => SendMcBrandingUrl(mcBridge);
				mcBridge.UserPromptedForCode += (o, a) => DisplayUserCode(mcBridge.UserCode);

				SendMcBrandingUrl(mcBridge);
			}
		}

		public void PollSpeakerTrack()
		{
			EnqueueCommand("xStatus Cameras SpeakerTrack");
		}

		public void PollPresenterTrack()
		{
			EnqueueCommand("xStatus Cameras PresenterTrack");
		}

		private void DisplayUserCode(string code)
		{
			EnqueueCommand(
				string.Format(
					"xcommand userinterface message alert display title:\"Mobile Control User Code:\" text:\"{0}\" duration: 30",
					code
				)
			);
		}

		private void SendMcBrandingUrl(IMobileControlRoomMessenger roomMessenger)
		{
			if (roomMessenger == null)
			{
				return;
			}

			this.LogVerbose("Sending url: {url}", roomMessenger.QrCodeUrl);

			EnqueueCommand(
				"xconfiguration userinterface custommessage: \"Scan the QR code with a mobile phone to get started\""
			);
			EnqueueCommand(
				"xconfiguration userinterface osd halfwakemessage: \"Tap the touch panel or scan the QR code with a mobile phone to get started\""
			);

			var checksum = !string.IsNullOrEmpty(roomMessenger.QrCodeChecksum)
				? string.Format("checksum: {0} ", roomMessenger.QrCodeChecksum)
				: string.Empty;

			EnqueueCommand(
				string.Format(
					"xcommand userinterface branding fetch {1}type: branding url: {0}",
					roomMessenger.QrCodeUrl,
					checksum
				)
			);
			EnqueueCommand(
				string.Format(
					"xcommand userinterface branding fetch {1}type: halfwakebranding url: {0}",
					roomMessenger.QrCodeUrl,
					checksum
				)
			);
		}

		private void SendBrandingUrl()
		{
			this.LogDebug("Sending url: {brandingUrl}", _brandingUrl);

			EnqueueCommand(
				string.Format(
					"xcommand userinterface branding fetch type: branding url: {0}",
					_brandingUrl
				)
			);
			EnqueueCommand(
				string.Format(
					"xcommand userinterface branding fetch type: halfwakebranding url: {0}",
					_brandingUrl
				)
			);
		}

		protected override bool CustomActivate()
		{
			AddPerfConsoleCommand();

			AddCommDebugConsoleCommand();
			CrestronConsole.AddNewConsoleCommand(
				GetPhonebook,
				"GetCodecPhonebook",
				"Triggers a refresh of the codec phonebook",
				ConsoleAccessLevelEnum.AccessOperator
			);
			CrestronConsole.AddNewConsoleCommand(
				GetBookings,
				"GetCodecBookings",
				"Triggers a refresh of the booking data for today",
				ConsoleAccessLevelEnum.AccessOperator
			);

			PhonebookSyncState.InitialSyncCompleted += PhonebookSyncState_InitialSyncCompleted;

			//Reserved for future use
			CodecSchedule.MeetingsListHasChanged += (sender, args) => { };
			CodecSchedule.MeetingEventChange += (sender, args) => { };

			var mc = DeviceManager.AllDevices.OfType<IMobileControl>().FirstOrDefault();

			if (mc == null)
			{
				return base.CustomActivate();
			}

			var speakerTrackMessenger = new ISpeakerTrackMessenger($"speakerTrack-{Key}", $"/device/{Key}", this);
			mc.AddDeviceMessenger(speakerTrackMessenger);

			var presenterTrackMessenger = new IPresenterTrackMessenger($"presenterTrack-{Key}", $"/device/{Key}", this);
			mc.AddDeviceMessenger(presenterTrackMessenger);

			return base.CustomActivate();
		}

		private void CiscoCodec_AvailableLayoutsChanged(
			object sender,
			AvailableLayoutsChangedEventArgs e
		)
		{
			if (e == null)
				return;
			AvailableLayouts = e.AvailableLayouts;
			AvailableLayoutsFeedback.FireUpdate();
		}

		private void CiscoCodec_CurrentLayoutChanged(object sender, CurrentLayoutChangedEventArgs e)
		{
			if (e == null)
				return;
			CurrentLayout = e.CurrentLayout;
			LocalLayoutFeedback.FireUpdate();
		}

		private void PhonebookSyncState_InitialSyncCompleted(object sender, EventArgs e)
		{
			this.LogVerbose("Phonebook Initial Sync Completed");
			RunStartupSearch("the phonebook sync completed");
			if (DirectoryRoot == null)
				return;
			OnDirectoryResultReturned(DirectoryRoot);
		}

		#region Overrides of Device

		protected override void Initialize()
		{
			try
			{
				RegisterNetworkEvents();
				RegisterRoomPresetEvents();
				RegisterH323Configuration();
				RegisterAutoAnswer();

				if (Communication is ISocketStatus socket)
				{
					socket.ConnectionChange += Socket_ConnectionChange;

					if (socket is GenericSshClient ssh)
					{
						DeviceInfo.IpAddress = ssh.Hostname;
						DeviceInfo.HostName = ssh.Hostname;
					}


					if (socket is GenericTcpIpClient tcp)
					{
						DeviceInfo.IpAddress = tcp.Hostname;
						DeviceInfo.HostName = tcp.Hostname;
					}
				}

				if (Communication == null)
					throw new NullReferenceException("Coms");

				if (config.EnableCommDebugOnStartup)
					SetCommDebug(true);

				Communication.Connect();

				CommunicationMonitor.Start();
			}
			catch (Exception ex)
			{
				this.LogError("Caught an exception in initialize: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
			}
		}

		#endregion

		private string BuildFeedbackRegistrationExpression()
		{
			const string prefix = "xFeedback register ";

			var feedbackRegistrationExpression =
				prefix
				+ "/Configuration"
				+ Delimiter
				+ prefix
				+ "/Status/Audio"
				+ Delimiter
				+ prefix
				+ "/Status/Audio/Microphones/Mute"
				+ Delimiter
				+ prefix
				+ "/Status/Call"
				+ Delimiter
				+ prefix
				+ "/Status/SystemUnit/State"
				+ Delimiter
				+ prefix
				+ "/Status/Conference/Presentation"
				+ Delimiter
				+ prefix
				+ "/Status/Conference/Call/AuthenticationRequest"
				+ Delimiter
				+ prefix
				+ "/Status/Conference/DoNotDisturb"
				+ Delimiter
				+ prefix
				+ "/Status/Diagnostics"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/Camera"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/SpeakerTrack"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/SpeakerTrack/Status"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/SpeakerTrack/Availability"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/PresenterTrack"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/PresenterTrack/Status"
				+ Delimiter
				+ prefix
				+ "/Status/Cameras/PresenterTrack/Availability"
				+ Delimiter
				+ prefix
				+ "/Status/RoomAnalytics"
				+ Delimiter
				+ prefix
				+ "/Status/RoomPreset"
				+ Delimiter
				+ prefix
				+ "/Status/Standby"
				+ Delimiter
				+ prefix
				+ "/Status/Video/Selfview"
				+ Delimiter
				+ prefix
				+ "/Status/MediaChannels/Call"
				+ Delimiter
				+ prefix
				+ "/Status/Video/Layout/CurrentLayouts"
				+ Delimiter
				+ prefix
				+ "/Status/Video/Layout/LayoutFamily"
				+ Delimiter
				+ prefix
				+ "/Status/Video/Input/MainVideoMute"
				+ Delimiter
				+ prefix
				+ "/Status/Video/Input/MainVideoSource"
				+ Delimiter
				+ prefix
				+ "/Bookings"
				+ Delimiter
				+ prefix
				+ "/Event/Bookings"
				+ Delimiter
				+ prefix
				+ "/Event/CameraPresetListUpdated"
				+ Delimiter
				+ prefix
				+ "/Status/Peripherals"
				+ Delimiter
				+ prefix
				+ "/Event/Peripherals"
				+ Delimiter
				+ prefix
				+ "/Event/Conference/Call/AuthenticationResponse"
				+ Delimiter
				+ prefix
				+ "/Event/UserInterface/Presentation/ExternalSource/Selected/SourceIdentifier"
				+ Delimiter
				+ prefix
				+ "/Status/UserInterface/WebView/Status"
				+ Delimiter
				+ prefix
				+ "/Event/UserInterface/WebView/Display"
				+ Delimiter
				+ prefix
				+ "/Status/Network/Ethernet/MacAddress"
				+ Delimiter
				+ prefix
				+ "/Event/UserInterface/Extensions/Panel/Clicked"
				+ Delimiter
				+ prefix
				+ "/Status/Provisioning/RoomType"
				+ Delimiter
				+ prefix
				+ "/Event/CallDisconnect"
				+ Delimiter;
			// Keep CallDisconnect last to detect when feedback registration completes correctly
			return feedbackRegistrationExpression;
		}

		private void SyncState_InitialSyncCompleted(object sender, EventArgs e)
		{
			this.LogInformation(
				"Initial Sync Complete - There are {activeCallCount} Active Calls",
				ActiveCalls.Count
			);

			StopFeedbackRegistrationRecovery();

			// A re-sync (e.g. after a serial session restart, where no socket disconnect fires)
			// must not leave the previous sync's timers running alongside the new ones.
			StopRefreshTimers();

			if (config.GetPhonebookOnStartup)
			{
				this.LogInformation("Getting phonebook on startup");
				// Sent once the phonebook sync below (folders, then root contacts) completes, not alongside
				// it: against a large corporate directory the overlapping blank search timed out on every
				// restart (#109, Codec Pro bench), while the same search on its own succeeds.
				System.Threading.Interlocked.Exchange(ref _startupSearchPending, 1);
				ReplaceTimer(ref _startupSearchFallback, new CTimer(_ =>
					_receiveQueue.Enqueue(new ProcessStringMessage("startup-search",
						__ => RunStartupSearch("the phonebook sync did not complete in time"))),
					StartupSearchFallbackMs));
			}

			if (ActiveCalls.Count < 1)
			{
				OnCallStatusChange(
					new CodecActiveCallItem()
					{
						Name = string.Empty,
						Number = string.Empty,
						Type = eCodecCallType.Unknown,
						Status = eCodecCallStatus.Unknown,
						Direction = eCodecCallDirection.Unknown,
						Id = string.Empty
					}
				);
			}

			// Check for camera config info 
			if (config.CameraInfo != null && config.CameraInfo.Count > 0)
			{
				SetUpCamerasFromConfig(config.CameraInfo);
			}
			else
			{
				this.LogDebug(
					"No cameraInfo defined in video codec config.  Attempting to get camera info from codec status data"
				);
				try
				{
					var cameraInfo = new List<CameraInfo>();

					this.LogDebug(
						"Codec reports {cameraCount} camera(s)",
						CodecStatus.Status.Cameras.CameraList.Count
					);

					foreach (var camera in CodecStatus.Status.Cameras.CameraList)
					{
						var id = Convert.ToUInt16(camera.CameraId);
						var newCamera = cameraInfo.FirstOrDefault(o => o.CameraNumber == id);
						if (newCamera != null)
							continue;
						var info = new CameraInfo()
						{
							CameraNumber = id,
							Name = string.Format(
								"{0} {1}",
								camera.Manufacturer.Value,
								camera.Model.Value
							),
							SourceId = camera.DetectedConnector.DetectedConnectorId
						};
						cameraInfo.Add(info);
					}

					this.LogDebug(
						"Got cameraInfo for {0} cameras from codec.",
						cameraInfo.Count
					);

					SetUpCameras(cameraInfo);
				}
				catch (Exception ex)
				{
					this.LogError("Error generating camera info from codec status data: {message}", ex.Message);
					this.LogVerbose(ex, "Exception");
				}
			}

			// Poll for full camera status including serial numbers to ensure cameras are properly matched
			// to CiscoCamera devices. The initial xStatus response may not include serial numbers.
			EnqueueCommand("xStatus Cameras Camera");

			GetCallHistory();

			if (config.GetPhonebookOnStartup)
			{
				ReplaceTimer(ref PhonebookRefreshTimer, new CTimer(CheckCurrentHour, 3600000, 3600000));
				// check each hour to see if the phonebook should be downloaded
				GetPhonebook(null);
			}

			if (config.GetBookingsOnStartup)
			{
				ReplaceTimer(ref BookingsRefreshTimer, new CTimer(GetBookings, 900000, 900000));
				// 15 minute timer to check for new booking info
				GetBookings(null);
			}

			var msg =
				UiExtensions != null
					? "Initializing Video Codec UI Extensions"
					: "No Ui Extensions in config";

			this.LogDebug(msg);

			if (UiExtensions != null)
			{
				UiExtensions?.Initialize(this, EnqueueCommand);
				UiExtensions?.PanelsHandler?.Initialize(string.Empty);
			}

			if (!string.IsNullOrEmpty(config.DefaultProvisioningMode))
			{
				this.LogInformation(
					"Setting Provisioning Mode to {provisioningMode}",
					config.DefaultProvisioningMode
				);

				SetCodecProvisionMode(config.DefaultProvisioningMode);
			}

			// Fire the ready event
			SetIsReady();

			ReplaceTimer(ref _registrationCheckTimer, new CTimer(EnqueueCommand, "xFeedback list", 90000, 90000));
		}

		/// <summary>
		/// Turns comm debug on or off: Essentials stream debug (both directions, default timeout) on
		/// this codec's communication device. CommDebuggingIsOn used to be set and never read (#120).
		/// </summary>
		public void SetCommDebug(bool on)
		{
			CommDebuggingIsOn = on;
			if (Communication is IStreamDebugging streamDebugging)
				streamDebugging.StreamDebugging.SetDebuggingWithDefaultTimeout(
					on ? eStreamDebuggingSetting.Both : eStreamDebuggingSetting.Off);
			else
				this.LogWarning("Comm debug: {comm} does not support stream debugging", Communication?.Key);
		}

		private static readonly object CommDebugConsoleCommandLock = new object();
		private static bool _commDebugConsoleCommandAdded;

		// Registered once for all codecs, like codecperf: a per-instance registration under one name
		// only ever reached the first codec (#120).
		private static void AddCommDebugConsoleCommand()
		{
			lock (CommDebugConsoleCommandLock)
			{
				if (_commDebugConsoleCommandAdded)
					return;

				// Short, plain help text: on the CP4N bench a longer one stopped this registration, and the
				// commands registered after it (GetCodecPhonebook, GetCodecBookings) were missing. A
				// failure here must never skip the rest of CustomActivate.
				try
				{
					if (!CrestronConsole.AddNewConsoleCommand(
						CommDebugConsoleCommand,
						"SetCodecCommDebug",
						"Codec comm debug: codecKey 0 or 1",
						ConsoleAccessLevelEnum.AccessOperator
					))
						Debug.LogWarning("SetCodecCommDebug console command could not be registered");
				}
				catch (Exception ex)
				{
					Debug.LogError("SetCodecCommDebug console command could not be registered: {message}", ex.Message);
				}
				_commDebugConsoleCommandAdded = true;
			}
		}

		private static void CommDebugConsoleCommand(string args)
		{
			const string usage = "Usage: SetCodecCommDebug <codecKey> <0|1>, or SetCodecCommDebug <0|1> when there is one codec\r\n";
			var parts = (args ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			CiscoCodec codec;
			string value;
			if (parts.Length == 2)
			{
				codec = DeviceManager.GetDeviceForKey(parts[0]) as CiscoCodec;
				value = parts[1];
				if (codec == null)
				{
					CrestronConsole.ConsoleCommandResponse("No Cisco codec with key '{0}'\r\n", parts[0]);
					return;
				}
			}
			else if (parts.Length == 1)
			{
				var codecs = DeviceManager.AllDevices.OfType<CiscoCodec>().ToList();
				if (codecs.Count != 1)
				{
					CrestronConsole.ConsoleCommandResponse("{0} Cisco codecs configured; give the codec key. {1}", codecs.Count, usage);
					return;
				}
				codec = codecs[0];
				value = parts[0];
			}
			else
			{
				CrestronConsole.ConsoleCommandResponse(usage);
				return;
			}

			if (value != "0" && value != "1")
			{
				CrestronConsole.ConsoleCommandResponse(usage);
				return;
			}

			var on = value == "1";
			codec.SetCommDebug(on);
			CrestronConsole.ConsoleCommandResponse("{0} codec comm debug {1} (stream debug on {2})\r\n",
				codec.Key, on ? "on" : "off", codec.Communication?.Key);
		}

		private void Socket_ConnectionChange(object sender, GenericSocketStatusChageEventArgs e)
		{
			this.LogDebug("Socket status change {clientStatus}", e.Client.ClientStatus);

			// Any response that was mid-stream is gone with the old connection; release the
			// command queue so SyncState.CodecDisconnected() and the re-sync can run.
			ResetJsonReceiveState("connection to codec changed");
			ResetFramerFromAnotherThread("connection to codec changed");
			AbandonPendingRequestsFromAnotherThread("connection to codec changed");

			if (e.Client.IsConnected)
			{
				if (!SyncState.LoginMessageWasReceived)
					_loginMessageReceivedTimer = new CTimer(
						o => DisconnectClientAndReconnect(),
						5000
					);
			}
			else
			{
				// The next session's full status reports the address again.
				_contactSipAddress = null;

				ClearPeripherals();

				SyncState.CodecDisconnected();
				PhonebookSyncState.CodecDisconnected();
				StopFeedbackRegistrationRecovery();
				StopRefreshTimers();
			}
		}

		private void DisconnectClientAndReconnect()
		{
			this.LogDebug("Retrying connection to codec.");

			Communication.Disconnect();

			_retryConnectionTimer = new CTimer(o => Communication.Connect(), 2000);
		}

		private static readonly object PerfConsoleCommandLock = new object();
		private static bool _perfConsoleCommandAdded;

		// One console command for every codec instance: codecperf <codecKey> [reset].
		private static void AddPerfConsoleCommand()
		{
			lock (PerfConsoleCommandLock)
			{
				if (_perfConsoleCommandAdded)
					return;

				CrestronConsole.AddNewConsoleCommand(
					PerfConsoleCommand,
					"codecperf",
					"Cisco codec timings (ms): codecperf <codecKey> [reset]",
					ConsoleAccessLevelEnum.AccessOperator
				);
				_perfConsoleCommandAdded = true;
			}
		}

		private static void PerfConsoleCommand(string args)
		{
			var parts = (args ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0)
			{
				CrestronConsole.ConsoleCommandResponse("Usage: codecperf <codecKey> [reset]\r\n");
				return;
			}

			if (!(DeviceManager.GetDeviceForKey(parts[0]) is CiscoCodec codec))
			{
				CrestronConsole.ConsoleCommandResponse("No Cisco codec with key '{0}'\r\n", parts[0]);
				return;
			}

			if (parts.Length > 1 && parts[1].Equals("reset", StringComparison.OrdinalIgnoreCase))
			{
				codec.Timings.Reset();
				ValueProperty.ResetCounts();
				CrestronConsole.ConsoleCommandResponse("{0}: timings reset\r\n", codec.Key);
				return;
			}

			CrestronConsole.ConsoleCommandResponse("{0}", codec.FormatPerfReport());
		}

		internal string FormatPerfReport()
		{
			var sync = SyncState;
			var cameraList = CodecStatus.Status.Cameras.CameraList.ToList();
			return string.Format(
				"{0} timings since {1:yyyy-MM-dd HH:mm:ss} UTC\r\n"
					+ "SyncState: Login={2} JsonMode={3} Status={4} Configuration={5} SoftwareVersion={6} Feedback={7} Complete={8} FullStatus={12}\r\n"
					+ "Model values (all codecs): notified={10} unchanged={11} warmup={13:0} ms\r\n"
					+ "Cameras: listed={14} connected={15} devices={16}\r\n"
					+ "Calls: listed={17} active={18}\r\n"
					+ "{9}",
				Key, Timings.SinceUtc,
				sync.LoginMessageWasReceived, sync.JsonResponseModeSet, sync.InitialStatusMessageWasReceived,
				sync.InitialConfigurationMessageWasReceived, sync.InitialSoftwareVersionMessageWasReceived,
				sync.FeedbackWasRegistered, sync.InitialSyncComplete,
				Timings.FormatTable(),
				ValueProperty.NotifiedCount, ValueProperty.UnchangedCount,
				sync.FullStatusWasReceived, _modelWarmupMs,
				cameraList.Count,
				cameraList.Count(c => string.Equals(c.Connected?.Value, "True", StringComparison.OrdinalIgnoreCase)),
				Cameras?.Count ?? 0,
				CodecStatus.Status.Calls?.Count ?? 0,
				ActiveCalls?.Count ?? 0
			);
		}

		private void Port_LineReceived(object dev, GenericCommMethodReceiveTextArgs args)
		{
			var receivedAt = CodecTimings.Now;
			var message = new ProcessStringMessage(args.Text, text =>
			{
				_lineReceivedAt = receivedAt;
				Timings.RecordSince("rx.queueDelay", receivedAt);
				FeedFramer(text);
			});
			_receiveQueue.Enqueue(message);
		}

		// ---- Receive path (#129, stage 3) --------------------------------------------------------
		// CommunicationGather delivers lines; XapiStreamFramer turns them into complete JSON documents
		// and classified lines between them, independent of how the codec split its output.

		private void WireFramer()
		{
			_framer.DocumentStarted += OnFramerDocumentStarted;
			_framer.DocumentReceived += OnFramerDocument;
			_framer.LineReceived += OnFramerLine;
			_framer.DocumentAbandoned += reason => ResetJsonReceiveState(reason);
			_framer.EchoDropped += line =>
				this.LogDebug("Dropped echoed command line embedded in JSON stream: {line}", line);
			_framer.RemainderDropped += line =>
				this.LogVerbose("Dropped a line of an abandoned JSON document: {line}", line);
			_framer.UnterminatedString += line =>
				this.LogWarning(
					"A JSON line from the codec ended inside a string (damaged text); closed it to keep framing: {line}",
					line.Length > 120 ? line.Substring(0, 120) + "..." : line);
		}

		// The same four parsers, in the same order, as before; each is now only called when its
		// top-level key is present (they all returned straight away on null before). A parser that
		// throws no longer stops the others for that message.
		private void WireDispatcher()
		{
			_dispatcher.On("Status", (token, message) =>
			{
				// The sync's full status and the peripherals request both list every peripheral, so what they leave out is
				// gone; ordinary feedback and polls carry only what changed. Asked before the parse, which completes nothing:
				// the request is completed below.
				var listsEveryPeripheral = _requests.IsPending(message.ResultId, SyncStatusRequest)
					|| _requests.IsPending(message.ResultId, PeripheralsStatusRequest);

				try
				{
					ParseStatusObject(token, listsEveryPeripheral);
				}
				finally
				{
					// Only the reply to the sync's own tagged xStatus completes the full-status step (#142);
					// poll replies and status feedback carry no resultId, or another request's. Completed
					// even when the parse throws (the dispatcher still logs it): otherwise the request
					// stays pending until it expires and every re-request fails the same way.
					if (_requests.TryComplete(message.ResultId, out var kind))
					{
						if (kind == SyncStatusRequest)
						{
							Timings.Stop(SyncStatusRequest, message.ResultId);
							SyncState.FullStatusReceived();
						}
						else if (kind == PeripheralsStatusRequest)
						{
							Interlocked.Exchange(ref _peripheralsRetries, 0);
						}
					}
				}
			});
			_dispatcher.On("Configuration", (token, _) => ParseConfigurationObject(token));
			// Events are one-off notices, not state: each area has its own handler (#129, stage 6b).
			_dispatcher.On("Event/CallDisconnect", (token, _) => OnCallDisconnectEvent(token));
			_dispatcher.On("Event/Bookings", (token, _) => GetBookings(null));
			_dispatcher.On("Event/UserInterface", (token, _) => OnUserInterfaceEvent(token));
			_dispatcher.On("Event/Conference", (token, _) => WebexPinRequestHandler.ParseAuthenticationResponse(token));
			// Command replies: one handler per result type (#129, stage 6c). Each reply carries one result,
			// and the parsers take the whole CommandResponse object.
			OnCommandResult("CallHistoryRecentsResult", (response, _) => ParseCallHistoryResponseToken(response));
			OnCommandResult("CallHistoryDeleteEntryResult", (response, _) => OnCallHistoryDeleteEntryResult(response));
			OnCommandResult("BookingsListResult", (response, _) => ParseBookingsListResultToken(response));
			OnCommandResult("PhonebookSearchResult", (response, message) => ParsePhonebookSearchResultResponse(response, message.ResultId));
			OnCommandResult("PresentationStopResult", (response, _) => OnPresentationStopResult(response));
			OnCommandResult("ExtensionsSetResult", (response, _) => OnExtensionsSetResult(response));
			OnCommandResult("PanelSaveResult", (response, _) => OnExtensionsPanelSaveResult(response));
			OnCommandResult("PanelRemoveResult", (response, _) => OnExtensionsPanelRemoveResult(response));
			_dispatcher.HandlerFailed += (path, ex) =>
			{
				this.LogError("Error handling {path} from codec: {error}", path, ex.Message);
				this.LogVerbose(ex, "Stack Trace: ");
			};
		}

		/// <summary>
		/// Requests the full status for the sync, tagged so that its reply (and only its reply) marks
		/// the full-status step done (#142).
		/// </summary>
		internal void RequestFullStatus()
		{
			var id = _requests.Begin(SyncStatusRequest, SyncStatusTimeout);
			Timings.Start(SyncStatusRequest, id);
			StartRequestExpiryTimer();
			SendTextWithoutQueue(string.Format("xStatus | resultId=\"{0}\"", id));
		}

		/// <summary>
		/// Asks for the connected peripherals, tagged so that the reply replaces the list. For when the codec's state may
		/// have changed without a new session to bring a full status: the codec sends only changes after that.
		/// </summary>
		internal void RequestPeripherals(bool isRetry = false)
		{
			if (Communication == null || !Communication.IsConnected)
				return;

			if (!isRetry)
				Interlocked.Exchange(ref _peripheralsRetries, 0);

			var id = _requests.Begin(PeripheralsStatusRequest);
			StartRequestExpiryTimer();
			this.LogDebug("Asking the codec for its peripherals{again}",
				isRetry ? " (again: the last request got no reply)" : string.Empty);

			// Queued, not sent at once: the queue holds a command while a JSON message is being received, and this can be
			// called as one starts (a feedback check ends when the next document begins).
			EnqueueCommand(string.Format("xStatus Peripherals | resultId=\"{0}\"", id));
		}

		private void StartRequestExpiryTimer()
		{
			if (_requestExpiryTimer == null)
				_requestExpiryTimer = new CTimer(
					_ => _receiveQueue.Enqueue(new ProcessStringMessage("request-expiry", __ => ExpireRequests())),
					null, 5000, 5000);
		}

		// Replies to requests made in a session that has ended will never come. Dropped on the receive
		// queue, like expiry, so a pending phonebook search clears DirectorySearchInProgress straight
		// away instead of after its timeout, and old requests don't log "No reply" warnings later.
		private void AbandonPendingRequestsFromAnotherThread(string reason) =>
			_receiveQueue.Enqueue(new ProcessStringMessage("requests-abandon", _ => AbandonPendingRequests(reason)));

		private void AbandonPendingRequests(string reason)
		{
			var pending = _requests.PendingCount();
			if (pending == 0)
				return;

			var searchWasPending = _requests.PendingCount(PhonebookSearchRequest) > 0;
			_requests.Clear();
			this.LogDebug("Dropped {count} pending codec request(s): {reason}", pending, reason);

			if (searchWasPending)
			{
				_searchInProgress = false;
				DirectorySearchInProgress.FireUpdate();
			}
		}

		// Runs on the receive queue, like the replies that complete requests.
		private void ExpireRequests()
		{
			foreach (var expired in _requests.Expire())
			{
				this.LogWarning("No reply from the codec to {kind} request {id} within {seconds} s",
					expired.Value, expired.Key,
					(expired.Value == SyncStatusRequest ? SyncStatusTimeout : RequestTimeout).TotalSeconds);
				Timings.Stop(expired.Value, expired.Key, expired.Value + "Timeout");

				// A reply that never came (or comes after this, and is then read as ordinary feedback, which merges) leaves
				// the peripherals as they were: ask again, a few times, until a current replacement arrives.
				if (expired.Value == PeripheralsStatusRequest && _requests.PendingCount(PeripheralsStatusRequest) == 0
					&& Interlocked.Increment(ref _peripheralsRetries) <= MaxPeripheralsRetries)
				{
					RequestPeripherals(isRetry: true);
				}

				if (expired.Value == PhonebookSearchRequest && _requests.PendingCount(PhonebookSearchRequest) == 0)
				{
					_searchInProgress = false;
					DirectorySearchInProgress.FireUpdate();
				}
			}
		}

		private void FeedFramer(string text)
		{
			try
			{
				_framer.Feed(text);
				if (_framer.InDocument)
					_jsonMessageLastLineUtc = DateTime.UtcNow;
			}
			catch (Exception ex)
			{
				this.LogDebug("Swallowing an exception processing a response:{message}", ex.Message);
				_framer.Reset("exception while framing");
				ResetJsonReceiveState("exception while framing");
			}
		}

		// The framer is only touched from the receive queue, so other threads queue the reset.
		private void ResetFramerFromAnotherThread(string reason) =>
			_receiveQueue.Enqueue(new ProcessStringMessage("framer-reset", _ => _framer.Reset(reason)));

		private void OnFramerDocumentStarted()
		{
			// A JSON line ends a feedback list, as any other non-path line does.
			FinishFeedbackList();

			_jsonMessageLastLineUtc = DateTime.UtcNow;
			_jsonFeedbackMessageIsIncoming = true;
			_jsonMessageStartedAt = _lineReceivedAt;
		}

		private void OnFramerDocument(string document)
		{
			_jsonFeedbackMessageIsIncoming = false;

			// "{}" is the codec's reply to each xFeedback register; there is nothing in it.
			if (document.Trim() == "{}")
				return;

			var parseStartedAt = CodecTimings.Now;
			if (_jsonMessageStartedAt != 0)
				Timings.Record("json.receive", CodecTimings.ElapsedMs(_jsonMessageStartedAt, parseStartedAt));

			// From a session that has already ended (a newer login prompt is queued): dropped before
			// its parsers can queue sync updates.
			if (IsStaleSerialSessionResponse())
			{
				this.LogVerbose("Dropped JSON from an RS-232 session older than a queued login prompt.");
				return;
			}

			_parsingMessageStartedAt = _jsonMessageStartedAt;
			var success = DeserializeResponse(document);
			_parsingMessageStartedAt = 0;
			Timings.RecordSince(success ? "parse.document" : "parse.documentFailed", parseStartedAt);

			if (!success)
				return;

			// JSON can only arrive from a logged-in session in JSON mode. This is what confirms JSON
			// mode, and it also covers a session that was already set up before a program restart,
			// which sends no banner and no echo (#113).
			_loginMessageReceivedTimer?.Stop();
			// Older than a login prompt still queued: that prompt's handler deals with the sync.
			if (!LeaveSerialLoginPrompt("JSON received"))
				return;
			SyncState.JsonMessageReceived();
		}

		private void OnFramerLine(XapiLineKind kind, string line)
		{
			if (kind == XapiLineKind.FeedbackListPath)
			{
				_feedbackListMessageIncoming = true;
				if (_feedbackListMessage == null)
					_feedbackListMessage = new StringBuilder();
				_feedbackListMessage.Append(line).Append(Delimiter);
				RestartFeedbackListQuietTimer();
				return;
			}

			FinishFeedbackList();

			// A login banner means the codec started a new session (e.g. it restarted, or the serial
			// session was reset), so a response that was mid-stream will never finish.
			if (line.IndexOf("login successful", StringComparison.OrdinalIgnoreCase) >= 0)
				ResetJsonReceiveState("codec started a new session");

			if (kind == XapiLineKind.TextModeOutput)
			{
				// Text-mode output (*s, *r, *e, *c, including the "*r Login successful" banner) means a
				// session exists that is not in JSON mode: a new one to set up, or - once JSON mode was
				// confirmed - one the codec restarted, which needs a full re-sync (#113). SyncState
				// turns echo off and requests JSON mode. Any JSON response that was mid-stream will never
				// finish, so the hold on the sync queue is released first.
				ResetJsonReceiveState("codec sent text-mode output");

				_loginMessageReceivedTimer?.Stop();
				// Older than a login prompt still queued: that prompt's handler deals with the sync.
				if (!LeaveSerialLoginPrompt("text-mode output received"))
					return;
				SyncState.TextOutputReceived();
				return;
			}

			// Not over RS-232: at a serial login prompt the codec echoes the poll as the typed username
			// (#115). A serial session with echo on also answers the poll with text-mode output or JSON,
			// which is what starts the sync there.
			if (_serialLogin == null
				&& !SyncState.InitialSyncComplete
				&& line.IndexOf("xstatus systemunit", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				// The plugin's poll echoed back: a session with echo on exists.
				_loginMessageReceivedTimer?.Stop();
				SyncState.LoginMessageReceived();
			}
		}

		private DateTime _lastFeedbackFail = DateTime.MinValue;

		// In JSON mode the xFeedback List reply is a run of "/..." lines with no end marker, so the list
		// was only finished by the next unrelated line, which on a quiet codec can be many seconds later
		// and held up the initial sync (#138). Also finish it once no "/" line has arrived for this long.
		private const long FeedbackListQuietMs = 500;
		private CTimer _feedbackListQuietTimer;

		private void RestartFeedbackListQuietTimer()
		{
			if (_feedbackListQuietTimer == null)
				_feedbackListQuietTimer = new CTimer(OnFeedbackListQuiet, FeedbackListQuietMs);
			else
				_feedbackListQuietTimer.Reset(FeedbackListQuietMs);
		}

		// Finish on the receive queue, so lines already received are processed first and the list
		// state is only ever touched by the receive thread. The message text must not be empty:
		// ProcessStringMessage.Dispatch() silently skips an empty message.
		private const string FeedbackListQuietMessage = "feedback-list-quiet";

		private void OnFeedbackListQuiet(object _) =>
			_receiveQueue.Enqueue(new ProcessStringMessage(FeedbackListQuietMessage, __ => FinishFeedbackList()));

		private void FinishFeedbackList()
		{
			if (!_feedbackListMessageIncoming || _feedbackListMessage == null)
				return;

			_feedbackListMessageIncoming = false;

			var feedbackListString = _feedbackListMessage.ToString();
			_feedbackListMessage = null;

			ProcessFeedbackList(feedbackListString);
		}

		private void ProcessFeedbackList(string data)
		{
			this.LogDebug("Checking feedbacks... last feedback unregistration: {lastFeedbackFail}", _lastFeedbackFail);
			this.LogVerbose("Feedback List:\r\n{data}", data);

			var receivedCount = data.Split('\n').Count();
			var expectedCount = BuildFeedbackRegistrationExpression().Split('\n').Count();
			_lastFeedbackReceivedCount = receivedCount;
			this.LogDebug(
				"ProcessFeedbackList: receivedCount={received}, expectedCount={expected}",
				receivedCount, expectedCount);

			if (receivedCount >= expectedCount)
			{
				StopFeedbackRegistrationRecovery();
				var firstRegistration = !SyncState.FeedbackWasRegistered;
				if (firstRegistration)
					SyncState.FeedbackRegistered();

				// The full status was taken before the registrations were in place (or while they were lost), and the codec
				// sends only changes from here, so a peripheral that changed in that gap would never be seen. Ask now, once.
				if (firstRegistration || Interlocked.Exchange(ref _peripheralsRefreshAfterReregistration, 0) == 1)
					RequestPeripherals();
				return;
			}

			var now = DateTime.Now;
			var timeSinceLastFail = now - _lastFeedbackFail;

			if (timeSinceLastFail < TimeSpan.FromSeconds(30))
			{
				this.LogWarning("Skipping feedback re-registration as we recently failed to register feedbacks: {lastFailTime}", _lastFeedbackFail);
				return;
			}

			_lastFeedbackFail = now;
			Interlocked.Exchange(ref _peripheralsRefreshAfterReregistration, 1);
			this.LogWarning("Codec Feedback Registrations Lost - Registering Feedbacks");
			EnqueueCommand(BuildFeedbackRegistrationExpression());
		}

		public void EnqueueCommand(string command)
		{
			SyncState.AddCommandToQueue(command);
		}

		private void EnqueueCommand(object command)
		{
			var cmd = command as string;
			if (string.IsNullOrEmpty(cmd))
				return;
			SyncState.AddCommandToQueue(cmd);
		}

		internal void SendTextWithoutQueue(string command)
		{
			if (Communication == null)
				return;

			if (string.IsNullOrEmpty(command))
				return;

			// At a serial login prompt anything sent is taken as a username or password (#115).
			if (_serialTransmitBlocked || _atSerialLoginPrompt)
			{
				this.LogVerbose("Not sent, the RS-232 session is at a login prompt: {command}", command);
				return;
			}

			// Normalize mixed CR/LF command separators to the codec delimiter to avoid
			// concatenating multiple commands into a single malformed expression.
			var normalized = command
				.Replace("\r\n", "\n")
				.Replace("\r", "\n")
				.Replace("\n", Delimiter)
				.TrimEnd('\r', '\n');

			if (UsesSerialPort && !FitsSerialLineLimit(normalized))
				return;

			// Writes come from the receive thread, the sync worker and the communication monitor's
			// timer. Without the lock two writes can overlap and their bytes mix on the wire, so the
			// codec gets garbled commands and loses some of them (#123).
			lock (_sendLock)
			{
				// Skip writes while the connection is down or being torn down (always true on RS-232).
				if (!Communication.IsConnected)
					return;

				// Checked again under the lock: a prompt may have been seen while this write waited.
				if (_serialTransmitBlocked)
				{
					this.LogVerbose("Not sent, the RS-232 session is at a login prompt: {command}", command);
					return;
				}

				Communication.SendText(normalized + Delimiter);
			}
		}

		private readonly object _sendLock = new object();

		// ---- RS-232 login (#115, #116) ------------------------------------------------------------
		// With xConfiguration SerialPort LoginRequired: On the serial session drops to a login prompt,
		// where anything sent is taken as a username or password and repeated failures lock the
		// account. At a prompt the plugin stops sending and resets the sync. With a username and
		// password in control.tcpSshProperties it answers the prompts once; without them, or after one
		// rejected attempt, it stays silent and holds the comm monitor in error until the session is
		// logged in again (the "*r Login successful" banner, any text-mode output or JSON) or the
		// program restarts.

		// Several "login:" prompts can arrive back to back (each empty line gets one). The username
		// is sent once the prompts have stopped for this long, so a second copy isn't taken as the
		// password.
		private const int SerialLoginUsernameDelayMs = 500;

		private bool HasSerialLoginCredentials =>
			!string.IsNullOrEmpty(_serialLoginUsername) && !string.IsNullOrEmpty(_serialLoginPassword);

		private void PollCodec(string pollString)
		{
			// The first poll over RS-232 could land on a login prompt left from before a program
			// restart and be typed in as a username. An empty line only shows the prompt again, so
			// send that first and poll a second later.
			if (_serialLogin != null && !_serialWakeProbeSent)
			{
				_serialWakeProbeSent = true;
				lock (_sendLock)
				{
					// Not at a prompt already seen: if a login started on its own, this CR could land
					// after the username and be taken as an empty password.
					if (Communication.IsConnected && !_serialTransmitBlocked && !_atSerialLoginPrompt)
						Communication.SendText("\r");
				}
				_serialWakeProbeTimer = new CTimer(_ => SendTextWithoutQueue(pollString), 1000);
				return;
			}

			SendTextWithoutQueue(pollString);
		}

		// Runs on the receive queue.
		// promptSeq is the prompt number when the port thread saw this signal.
		private void OnSerialLoginSignal(SerialLoginSignal signal, int promptSeq)
		{
			lock (_sendLock)
				_serialLoginSignalsPending--;

			switch (signal)
			{
				case SerialLoginSignal.LoginPrompt:
					EnterSerialLoginPrompt();
					if (!HasSerialLoginCredentials || _serialLoginFailed)
						return;
					// A new "login:" means any username sent earlier was used up by an empty line.
					_serialLoginStep = SerialLoginStep.None;
					// A username send already queued by an earlier prompt's timer can't be cancelled by
					// replacing the timer; it carries its prompt's number and isn't written once a newer
					// prompt has been seen (see SendSerialLoginText).
					ReplaceTimer(ref _serialLoginUsernameTimer, new CTimer(
						_ => _receiveQueue.Enqueue(new ProcessStringMessage("serial login username", __ => SendSerialLoginUsername(promptSeq))),
						SerialLoginUsernameDelayMs));
					return;

				case SerialLoginSignal.PasswordPrompt:
					EnterSerialLoginPrompt();
					if (_serialLoginStep != SerialLoginStep.UsernameSent)
					{
						AbandonUnexpectedPasswordPrompt(promptSeq);
						return;
					}
					// Not written if a newer prompt or result has been seen; its handler decides.
					if (SendSerialLoginText(_serialLoginPassword, promptSeq))
					{
						_serialLoginStep = SerialLoginStep.PasswordSent;
						this.LogDebug("Sent the RS-232 login password.");
					}
					return;

				case SerialLoginSignal.LoginIncorrect:
					if (_serialLoginStep == SerialLoginStep.PasswordSent)
					{
						_serialLoginFailed = true;
						this.LogError(
							"The codec rejected the RS-232 login for user {username}. Check the username and password in control.tcpSshProperties. To avoid locking the account, the plugin won't try again until the program restarts.",
							_serialLoginUsername);
					}
					else if (_serialLoginAbandoned)
					{
						this.LogDebug("The codec rejected the empty password as expected; waiting for login:.");
					}
					else
					{
						this.LogWarning("The codec rejected text sent to its RS-232 login prompt as a login (\"Login incorrect\").");
					}
					_serialLoginStep = SerialLoginStep.None;
					EnterSerialLoginPrompt();
					HoldMonitorIfLoginBlocked();
					return;

				case SerialLoginSignal.AccountLocked:
					_serialLoginFailed = true;
					_serialLoginStep = SerialLoginStep.None;
					this.LogError(
						"The codec has locked its RS-232 login after repeated failed logins. Unlock or reset the account on the codec (or set xConfiguration SerialPort LoginRequired: Off), then restart the program.");
					EnterSerialLoginPrompt();
					HoldMonitorIfLoginBlocked();
					return;
			}
		}

		// Runs on the receive queue.
		private void SendSerialLoginUsername(int promptSeq)
		{
			if (!_atSerialLoginPrompt || _serialLoginFailed || !HasSerialLoginCredentials
				|| _serialLoginStep != SerialLoginStep.None)
				return;

			// Not written if a newer prompt or result has been seen since this login:.
			if (!SendSerialLoginText(_serialLoginUsername, promptSeq))
				return;

			_serialLoginStep = SerialLoginStep.UsernameSent;
			this.LogInformation("Logging in over RS-232 as {username}.", _serialLoginUsername);
		}

		// A Password: prompt this login didn't ask for: left from before a program restart, or a login
		// started by someone else on the codec's serial port. Whatever is sent next is taken as the
		// password, including a pending username. The first time, an empty line is sent to get back to
		// login: (the codec counts one failed login); a second time before a successful login, the
		// plugin stops so it can't add to the failed logins.
		private void AbandonUnexpectedPasswordPrompt(int promptSeq)
		{
			_serialLoginUsernameTimer?.Stop();
			lock (_sendLock)
			{
				// A newer prompt or result is already on its way; its handler decides.
				if (promptSeq != _serialLoginPromptSeq)
					return;
				promptSeq = ++_serialLoginPromptSeq; // drops a username send already queued
			}

			if (!HasSerialLoginCredentials || _serialLoginFailed)
				return; // already held in error; nothing is sent

			if (_serialLoginAbandoned)
			{
				_serialLoginFailed = true;
				this.LogError(
					"The RS-232 session is at a Password: prompt the plugin didn't start, again. To avoid locking the codec account, the plugin won't log in until the program restarts. Check that nothing else uses the codec's serial port, then restart the program.");
				HoldMonitorIfLoginBlocked();
				return;
			}

			// Recorded only once the empty line has gone out: if a newer prompt arrived first, its handler
			// decides, and this one doesn't count towards stopping the login.
			if (!SendSerialLoginText(string.Empty, promptSeq))
				return;

			_serialLoginAbandoned = true;
			this.LogWarning(
				"The RS-232 session is at a Password: prompt the plugin didn't start (left from before a program restart, or another login). Sent an empty line to get back to login:; the codec counts it as one failed login.");
		}

		// Bypasses the prompt gate in SendTextWithoutQueue. The plugin never logs the text; Essentials'
		// Tx stream debugging prints it to the console (see the README).
		// promptSeq is the prompt number the text answers; nothing is written if a newer login signal
		// has been seen on the port thread since. Returns true when the text was written.
		private bool SendSerialLoginText(string text, int promptSeq)
		{
			lock (_sendLock)
			{
				if (promptSeq != _serialLoginPromptSeq || !Communication.IsConnected)
					return false;

				Communication.SendText(text + "\r");
				return true;
			}
		}

		// At a prompt the plugin can't get past (no credentials, a rejected login, a locked account)
		// the device is reported InError at once. While a login with credentials is under way (well
		// under a second) the status is left alone, so a codec reboot or session restart doesn't raise
		// a false alarm.
		private void HoldMonitorIfLoginBlocked()
		{
			if (!_atSerialLoginPrompt || (HasSerialLoginCredentials && !_serialLoginFailed))
				return;

			var monitor = CommunicationMonitor as CiscoCommunicationMonitor;
			if (monitor == null || monitor.IsHeld)
				return;

			monitor.HoldInError();
			this.LogDebug("Communication monitor held in error until the RS-232 session is logged in.");
		}

		private void EnterSerialLoginPrompt()
		{
			if (_atSerialLoginPrompt)
				return;

			_atSerialLoginPrompt = true;

			if (HasSerialLoginCredentials && !_serialLoginFailed)
				this.LogInformation("The RS-232 session is at a login prompt (xConfiguration SerialPort LoginRequired: On); logging in with the control.tcpSshProperties credentials.");
			else if (!_serialLoginFailed)
				this.LogError(
					"The RS-232 session is at a login prompt (xConfiguration SerialPort LoginRequired: On) and no credentials are configured. The plugin has stopped sending to the codec rather than lock out its serial login. Add the codec username and password to control.tcpSshProperties, or set SerialPort LoginRequired to Off on the codec; the plugin re-syncs when the session comes back.");

			ResetJsonReceiveState("serial login prompt");
			AbandonPendingRequestsFromAnotherThread("serial login prompt");
			StopFeedbackRegistrationRecovery();
			SyncState.SessionLost();
			HoldMonitorIfLoginBlocked();
		}

		// True while at a login prompt with a newer login signal seen on the port thread but not yet
		// handled: a response from the codec now is from a session that has already ended.
		private bool IsStaleSerialSessionResponse()
		{
			if (_serialLogin == null || !_atSerialLoginPrompt)
				return false;

			lock (_sendLock)
				return _serialLoginSignalsPending > 0;
		}

		// The sync queue runs in order, so this reset follows any update an old session's response
		// already queued, and none of it carries over into the next session.
		private void ResetSyncAfterStaleSerialResponse()
		{
			SyncState.SessionLost();
		}

		// Runs on the receive queue, before the sync is told about the session. Returns false when the
		// response is older than a login prompt still queued: the caller must not tell the sync about it.
		private bool LeaveSerialLoginPrompt(string reason)
		{
			if (!_atSerialLoginPrompt)
				return true;

			bool newerPromptQueued;
			lock (_sendLock)
			{
				// A prompt the port thread has seen but the queue hasn't handled yet came after this
				// response: keep the gate closed and let its handler run.
				newerPromptQueued = _serialLoginSignalsPending > 0;
				if (!newerPromptQueued)
				{
					_serialTransmitBlocked = false;
					_serialLoginPromptSeq++; // drops a username send already queued
				}
			}

			if (newerPromptQueued)
			{
				ResetSyncAfterStaleSerialResponse();
				return false;
			}

			_atSerialLoginPrompt = false;
			_serialLoginAbandoned = false;
			_serialLoginUsernameTimer?.Stop();
			(CommunicationMonitor as CiscoCommunicationMonitor)?.ReleaseHold();

			if (_serialLoginStep == SerialLoginStep.PasswordSent)
				this.LogInformation("Logged in over RS-232; re-syncing.");
			else
				this.LogInformation("The RS-232 session is logged in again ({reason}); re-syncing.", reason);

			_serialLoginStep = SerialLoginStep.None;

			return true;
		}

		// Over RS-232, RoomOS restarts the serial session when it receives a line longer than
		// 2,048 bytes including the CR LF (#114). SSH accepts longer lines.
		internal const int MaxSerialLineBytes = 2048;

		/// <summary>
		/// True when the codec is controlled over RS-232, where the line limit above applies.
		/// </summary>
		internal bool UsesSerialPort => Communication is ComPortController;

		private bool FitsSerialLineLimit(string command)
		{
			var lines = command.Split(new[] { Delimiter }, StringSplitOptions.None);
			var longest = lines.Max(line => Encoding.UTF8.GetByteCount(line)) + Delimiter.Length;

			if (longest <= MaxSerialLineBytes)
				return true;

			var firstLine = lines[0];
			this.LogError(
				"Command not sent: a line is {length} bytes, over the codec's RS-232 limit of {limit} bytes, which would reset the serial session. Command: {command}",
				longest,
				MaxSerialLineBytes,
				firstLine.Length > 80 ? firstLine.Substring(0, 80) + "..." : firstLine);
			return false;
		}

		public void SendText(string command)
		{
			EnqueueCommand(command);
		}

		private void UpdateLayoutList()
		{
			var layoutData = new List<CodecCommandWithLabel>();
			if (CodecStatus.Status.Video.Layout.CurrentLayouts.AvailableLayouts != null)
			{
				layoutData.AddRange(
					CodecStatus.Status.Video.Layout.CurrentLayouts.AvailableLayouts.Select(
						r => new CodecCommandWithLabel(r.LayoutName.Value, r.LayoutName.Value)
					)
				);
			}
			AvailableLayouts = layoutData;
			AvailableLayoutsFeedback.FireUpdate();
		}

		private void UpdateLayoutList(CiscoCodecStatus.CurrentLayouts layout)
		{
			var layoutData = new List<CodecCommandWithLabel>();
			if (CodecStatus.Status.Video.Layout.CurrentLayouts.AvailableLayouts != null)
			{
				layoutData.AddRange(
					layout.AvailableLayouts.Select(r => new CodecCommandWithLabel(
						r.LayoutName.Value,
						r.LayoutName.Value
					))
				);
			}
			AvailableLayouts = layoutData;
			AvailableLayoutsFeedback.FireUpdate();
		}

		private void UpdateLayoutList(JToken layout)
		{
			if (layout == null)
				return;

			if (!(layout is JArray layoutArray))
				return;

			// Cisco RoomOS marks an item in a list (calls, participants, layouts, etc.) with
			// "ghost": "True" to indicate that item has been removed/is no longer available -
			// these entries only carry an "id" (and the ghost flag), with none of the item's
			// normal data, so they must be skipped rather than treated as incomplete data.
			var layoutData = (
				from o in layoutArray.Children<JObject>()
				where !IsGhostItem(o)
				select o.SelectToken("LayoutName.Value")?.ToString() into name
				where !string.IsNullOrEmpty(name)
				select new CodecCommandWithLabel(name, name)
			).ToList();

			AvailableLayouts = layoutData;
			AvailableLayoutsFeedback.FireUpdate();
		}

		private void UpdateCurrentLayout(JToken layout)
		{
			if (layout == null)
				return;
			CurrentLayout = layout.ToString();
			if (CurrentLayout == string.Empty)
			{
				ClearLayouts();
				return;
			}
			LocalLayoutFeedback.FireUpdate();
		}

		private void ClearLayouts()
		{
			// Clears the plugin's layout state only. The status model mirrors the codec (stage 6d) and is
			// left alone: replacing its CurrentLayouts dropped the ActiveLayout action wired in
			// SetFeedbackActions (#145), and resetting its values fought the next status update.

			AvailableLayouts = new List<CodecCommandWithLabel>();
			AvailableLayoutsFeedback.FireUpdate();
			CurrentLayout = string.Empty;
			LocalLayoutFeedback.FireUpdate();
			OnAvailableLayoutsChanged(new List<CodecCommandWithLabel>());
			OnCurrentLayoutChanged(string.Empty);
		}

		private void RegisterSystemUnitEvents()
		{
			CodecStatus.Status.SystemUnit.SystemUnitSoftware.Firmware.ValueChangedAction += () =>
				ParseFirmwareObject(
					CodecStatus.Status.SystemUnit.SystemUnitSoftware.Firmware.FirmwareValue
				);

			CodecStatus
				.Status
				.SystemUnit
				.SystemUnitSoftware
				.OptionKeys
				.MultiSite
				.ValueChangedAction += () =>
				OnCodecInfoChanged(
					new CodecInfoChangedEventArgs(eCodecInfoChangeType.Multisite)
					{
						MultiSiteOptionIsEnabled = CodecStatus
							.Status
							.SystemUnit
							.SystemUnitSoftware
							.OptionKeys
							.MultiSite
							.BoolValue
					}
				);

			CodecStatus.Status.SystemUnit.Hardware.Module.SerialNumber.ValueChangedAction += () =>
				ParseSerialNumberObject(CodecStatus.Status.SystemUnit.Hardware.Module.SerialNumber);
		}

		private void ParseSystemUnit(JToken systemUnitToken)
		{
			try
			{
				var jToken = systemUnitToken;
				const string softwareDisplayTokenSelector = "Software.DisplayName.Value";
				const string multisiteSelector = "Software.OptionKeys.Multisite.Value";
				const string serialSelector = "Hardware.Module.SerialNumber.Value";

				var firmwareToken = JTokenValidInToken(jToken, softwareDisplayTokenSelector);
				var multisiteToken = JTokenValidInToken(jToken, multisiteSelector);
				var serialToken = JTokenValidInToken(jToken, serialSelector);
				if (firmwareToken != null)
				{
					ParseFirmwareToken(firmwareToken);
				}
				if (multisiteToken != null)
				{
					ParseMultisiteToken(multisiteToken);
				}
				if (serialToken != null)
				{
					ParseSerialToken(serialToken);
				}
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseSystemUnit: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		private void ParseSerialToken(JToken serialToken)
		{
			var serial = serialToken.ToString();
			if (string.IsNullOrEmpty(serial))
				return;

			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.SerialNumber)
				{
					SerialNumber = serial
				}
			);
			if (DeviceInfo == null)
				return;
			DeviceInfo.SerialNumber = serial;
			UpdateDeviceInfo();
		}

		private void ParseMultisiteToken(JToken multisiteToken)
		{
			var multisite = multisiteToken.ToString();
			if (string.IsNullOrEmpty(multisite))
				return;
			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.Multisite)
				{
					MultiSiteOptionIsEnabled = bool.Parse(multisite)
				}
			);
		}

		private void ParseFirmwareToken(JToken firmwareToken)
		{
			var firmware = firmwareToken.ToString();
			if (string.IsNullOrEmpty(firmware))
				return;

			var parts = firmware.Split(' ');
			if (parts.Length <= 1)
				return;
			CodecFirmware = new Version(parts[1]);

			var codecFirmwareString = CodecFirmware.ToString();

			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.Firmware)
				{
					Firmware = codecFirmwareString
				}
			);
			if (DeviceInfo == null)
				return;
			DeviceInfo.FirmwareVersion = codecFirmwareString;
			UpdateDeviceInfo();
			SyncState.InitialSoftwareVersionMessageReceived();
		}

		private void RegisterH323Configuration()
		{
			try
			{
				CodecConfiguration.Configuration.H323.H323Alias.E164.ValueChangedAction += () =>
				{
					var e164 =
						CodecConfiguration.Configuration.H323.H323Alias.E164.Value.NullIfEmpty()
						?? "unknown";
					OnCodecInfoChanged(
						new CodecInfoChangedEventArgs(eCodecInfoChangeType.H323)
						{
							E164Alias = e164,
						}
					);
				};

				CodecConfiguration.Configuration.H323.H323Alias.H323AliasId.ValueChangedAction +=
					() =>
					{
						var h323Id =
							CodecConfiguration.Configuration.H323.H323Alias.H323AliasId.Value.NullIfEmpty()
							?? "unknown";
						OnCodecInfoChanged(
							new CodecInfoChangedEventArgs(eCodecInfoChangeType.H323)
							{
								H323Id = h323Id
							}
						);
					};
			}
			catch (Exception e)
			{
				this.LogError("Caught an exception in RegisterH323Configuration: {message}", e.Message);
				this.LogVerbose(e, "Exception");

			}
		}

		private void RegisterAutoAnswer()
		{
			CodecConfiguration
				.Configuration
				.Conference
				.AutoAnswer
				.AutoAnswerMode
				.ValueChangedAction += () =>
				OnCodecInfoChanged(
					new CodecInfoChangedEventArgs(eCodecInfoChangeType.AutoAnswer)
					{
						AutoAnswerEnabled = CodecConfiguration
							.Configuration
							.Conference
							.AutoAnswer
							.AutoAnswerMode
							.BoolValue
					}
				);
		}

		private void SetPresentationActiveState(bool state)
		{
			_presentationActive = state;
			PresentationActiveFeedback.FireUpdate();
			// The sending-mode feedbacks switch between actual and selected mode on this (#40).
			FirePresentationSendingModeFeedback();
			if (!state)
			{
				SetPresentationSource(0);
			}
		}

		private void SetPresentationSource(int source)
		{
			_presentationSource = (ushort)source;

			PresentationSourceFeedback.FireUpdate();
			ContentInputActiveFeedback.FireUpdate();
			if (_presentationSource == 0)
			{
				ClearLayouts();
				return;
			}
			CodecPollLayouts();

			var inputPort = InputPorts.FirstOrDefault(p => (int)p.FeedbackMatchObject == source);

			if (inputPort == null)
			{
				this.LogWarning("Unable to find input port for {input}", source);

				return;
			}

			CurrentInputPort = inputPort;
		}

		private void SetPresentationSource(string source)
		{
			if (!int.TryParse(source, out var input))
			{
				this.LogError("Unable to parse {source} as integer", source);
				return;
			}

			SetPresentationSource(input);
		}

		private void SetPresentationLocalOnly(bool state)
		{
			_presentationLocalOnly = state;

			PresentationSendingLocalOnlyFeedback.FireUpdate();
			CodecPollLayouts();
		}

		private void SetPresentationLocalRemote(bool state)
		{
			_presentationLocalRemote = state;

			PresentationSendingLocalRemoteFeedback.FireUpdate();
			CodecPollLayouts();
		}

		private void SetPresentationMode(string value)
		{
			var localOnly = value.ToLower() == "localonly";
			var localRemote = value.ToLower() == "localremote";
			var activeState = localOnly || localRemote;

			SetPresentationLocalOnly(localOnly);
			SetPresentationLocalRemote(localRemote);
			SetPresentationActiveState(activeState);
		}

		private void ParseSerialNumberObject(CiscoCodecStatus.SerialNumber serialNumber)
		{
			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.SerialNumber)
				{
					SerialNumber = serialNumber.Value
				}
			);
			if (DeviceInfo == null)
				return;
			DeviceInfo.SerialNumber = serialNumber.Value;
			UpdateDeviceInfo();
		}

		private void ParseFirmwareObject(Version firmware)
		{
			CodecFirmware = firmware;
			var codecFirmwareString = CodecFirmware.ToString();

			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.Firmware)
				{
					Firmware = codecFirmwareString
				}
			);
			if (DeviceInfo == null)
				return;
			DeviceInfo.FirmwareVersion = codecFirmwareString;
			UpdateDeviceInfo();
			SyncState.InitialSoftwareVersionMessageReceived();
		}

		private void RegisterSipEvents()
		{
			CodecStatus.Status.Sip.RegistrationCount.ValueChangedAction += () =>
			{
				if (CodecStatus.Status.Sip.Registrations.Count <= 0)
					return;
				ParseSipObject(CodecStatus.Status.Sip);
			};
		}

		private void RegisterNetworkEvents()
		{
			CodecStatus.Status.NetworkCount.ValueChangedAction += () =>
			{
				this.LogVerbose("CodecStatus.Status.NetworkCount.Value = {value}", CodecStatus.Status.NetworkCount.Value);
				if (CodecStatus.Status.NetworkCount.Value <= 0)
					return;
				ParseNetworkList(CodecStatus.Status.Networks);
			};
		}

		private void RegisterRoomPresetEvents()
		{
			CodecStatus.Status.RoomPresetsChange.ValueChangedAction += () =>
			{
				if (CodecStatus.Status.RoomPresets == null)
				{
					NearEndPresets = (
						new List<CiscoCodecStatus.RoomPreset>().GetGenericPresets<
							CiscoCodecStatus.RoomPreset,
							CodecRoomPreset
						>()
					);
				}
				else
				{
					NearEndPresets = CodecStatus.Status.RoomPresets.GetGenericPresets<
						CiscoCodecStatus.RoomPreset,
						CodecRoomPreset
					>();
				}

				if (Cameras == null || Cameras.Count == 0 || SelectedCamera == null)
				{
					this.LogDebug("Deferring camera preset change notification until cameras are initialized.");
					return;
				}

				CodecRoomPresetsListHasChanged?.Invoke(this, new EventArgs());
			};
		}

		private void ParseNetworkList(IEnumerable<CiscoCodecStatus.Network> networks)
		{
			var myNetwork = networks.FirstOrDefault(i => i.NetworkId == "1");
			if (myNetwork == null)
				return;
			var hostname = myNetwork.Cdp.DeviceId.Value.NullIfEmpty() ?? "Unknown";
			var ipAddress = myNetwork.IPv4.Address.Value.NullIfEmpty() ?? "Unknown";
			var macAddress = myNetwork.Ethernet.MacAddress.Value.NullIfEmpty() ?? "Unknown";

			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.Network)
				{
					IpAddress = ipAddress
				}
			);

			DeviceInfo.HostName = hostname;
			DeviceInfo.IpAddress = ipAddress;
			DeviceInfo.MacAddress = macAddress;
			UpdateDeviceInfo();
		}

		public void ParseSipToken(JToken sipToken)
		{
			try
			{
				if (string.IsNullOrEmpty(sipToken.ToString()))
					return;
				var registrationArrayToken = sipToken.SelectToken("Registration");
				if (!(registrationArrayToken is JArray registrationArray))
					return;

				var sipPhoneNumber = "Unknown";
				var sipUri = "Unknown";

				var registrationItem = registrationArray
					.Children<JObject>()
					.FirstOrDefault(o => o.SelectToken("id").ToString() == "1");

				if (registrationItem != null)
				{
					var registrationUri = (string)registrationItem.SelectToken("URI.Value");
					sipUri = SipAddress.Resolve(registrationUri, _contactSipAddress);
					sipPhoneNumber = SipAddress.PhoneNumber(registrationUri);
				}

				OnCodecInfoChanged(
					new CodecInfoChangedEventArgs(eCodecInfoChangeType.Sip)
					{
						SipPhoneNumber = sipPhoneNumber,
						SipUri = sipUri
					}
				);
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseSipToken: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		private void UpdateCameraAutoModeFeedbacks()
		{
			CameraAutoModeIsOnFeedback.FireUpdate();
			SpeakerTrackStatusOnFeedback.FireUpdate();
			PresenterTrackStatusNameFeedback.FireUpdate();
			PresenterTrackStatusOffFeedback.FireUpdate();
			PresenterTrackStatusFollowFeedback.FireUpdate();
			PresenterTrackStatusBackgroundFeedback.FireUpdate();
			PresenterTrackStatusPersistentFeedback.FireUpdate();
			CameraAutoModeAvailableFeedback.FireUpdate();
			PresenterTrackAvailableFeedback.FireUpdate();
			SpeakerTrackAvailableFeedback.FireUpdate();
		}

		private void ParseWebviewStatusToken(JToken webviewStatusToken)
		{
			try
			{
				if (string.IsNullOrEmpty(webviewStatusToken.ToString()))
					return;
				if (!(webviewStatusToken is JObject webviewStatusObject))
					return;
				var statusToken = webviewStatusObject.SelectToken("Status.Value");
				if (statusToken != null)
				{
					var status = statusToken.ToString().ToLower();
					if (!string.IsNullOrEmpty(status))
					{
						WebViewStatusChanged?.Invoke(this, new WebViewStatusChangedEventArgs(status));
						if (status == "visible")
						{
							WebviewIsVisible = true;
						}
						else if (status == "notvisible")
						{
							WebviewIsVisible = false;
						}
					}
				}
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseWebviewStatusToken: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}


		private void ParseSpeakerTrackToken(JToken speakerTrackToken)
		{
			try
			{
				if (string.IsNullOrEmpty(speakerTrackToken.ToString()))
					return;
				if (!(speakerTrackToken is JObject speakerTrackObject))
					return;
				var availabilityToken = speakerTrackObject.SelectToken("Availability.Value");
				var statusToken = speakerTrackObject.SelectToken("Status.Value");
				if (availabilityToken != null)
					SpeakerTrackAvailability =
						availabilityToken.ToString().ToLower() == "available";
				if (statusToken != null)
					SpeakerTrackStatus = statusToken.ToString().ToLower() == "active";

				UpdateCameraAutoModeFeedbacks();
				UpdateCameraTrackingCapabilities();
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseSpeakerTrackToken: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		private void ParsePresenterTrackToken(JToken presenterTrackToken)
		{
			try
			{
				if (string.IsNullOrEmpty(presenterTrackToken.ToString()))
					return;
				if (!(presenterTrackToken is JObject presenterTrackObject))
					return;
				var availabilityToken = presenterTrackObject.SelectToken("Availability.Value");
				var statusToken = presenterTrackObject.SelectToken("Status.Value");
				if (availabilityToken != null)
					PresenterTrackAvailability =
						availabilityToken.ToString().ToLower() == "available";
				if (statusToken != null)
				{
					var status = statusToken.ToString().ToLower();
					if (!string.IsNullOrEmpty(status))
					{
						PresenterTrackStatusName = status;
						switch (status)
						{
							case ("follow"):
								PresenterTrackStatus = true;
								break;
							case ("background"):
								PresenterTrackStatus = true;
								break;
							case ("persistent"):
								PresenterTrackStatus = true;
								break;
							default:
								PresenterTrackStatus = false;
								break;
						}
					}
				}
				UpdateCameraAutoModeFeedbacks();
				UpdateCameraTrackingCapabilities();
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParsePresenterTrackToken: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		private void ParseNetworkToken(JToken networkToken)
		{
			try
			{
				if (string.IsNullOrEmpty(networkToken.ToString()))
					return;
				if (!(networkToken is JArray networkArray))
					return;
				foreach (var n in networkArray.Children<JObject>())
				{
					if (n.SelectToken("id").ToString() != "1")
						continue;
					var hostname =
						n.SelectToken("Cdp.DeviceId.Value")?.ToString().NullIfEmpty() ?? "Unknown";
					var ipAddress =
						n.SelectToken("IPv4.Address.Value")?.ToString().NullIfEmpty() ?? "Unknown";
					var macAddress =
						n.SelectToken("Ethernet.MacAddress.Value")?.ToString().NullIfEmpty()
						?? "Unknown";
					OnCodecInfoChanged(
						new CodecInfoChangedEventArgs(eCodecInfoChangeType.Network)
						{
							IpAddress = ipAddress
						}
					);

					if (DeviceInfo == null)
						return;
					DeviceInfo.HostName = hostname;
					DeviceInfo.IpAddress = ipAddress;
					DeviceInfo.MacAddress = macAddress;
					UpdateDeviceInfo();
					return;
				}
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseNetworkToken: {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		// The codec's own address from UserInterface/ContactInfo or Webex/Account (#12), used when the SIP
		// registration has no URI.
		private string _contactSipAddress;

		private void ParseSipObject(CiscoCodecStatus.Sip sipObject)
		{
			if (sipObject.Registrations.Count <= 0)
				return;
			var registrationUri = sipObject.Registrations.First().Uri.Value;
			var sipUri = SipAddress.Resolve(registrationUri, _contactSipAddress);
			var sipPhoneNumber = SipAddress.PhoneNumber(registrationUri);
			OnCodecInfoChanged(
				new CodecInfoChangedEventArgs(eCodecInfoChangeType.Sip)
				{
					SipPhoneNumber = sipPhoneNumber,
					SipUri = sipUri
				}
			);
		}

		private void ParseLayoutObject(CiscoCodecStatus.CurrentLayouts layoutObject)
		{
			if (layoutObject != null)
			{
				if (layoutObject.AvailableLayouts != null)
				{
					UpdateLayoutList(layoutObject);
				}
				if (layoutObject.ActiveLayout == null)
					return;
			}
		}

		private void ParseLayoutToken(JToken layoutToken)
		{
			//if ((_presentationLocalOnly || _presentationSource == 0) && (_incomingPresentation == IncomingPresentationStatus.False)) return;
			if (!_IsInPresentation)
			{
				ClearLayouts();
				return;
			}

			if (string.IsNullOrEmpty(layoutToken.ToString()))
				return;
			UpdateCurrentLayout(layoutToken.SelectToken("ActiveLayout.Value"));
			UpdateLayoutList(layoutToken.SelectToken("AvailableLayouts"));
		}

		/// <summary>
		/// Call timings (#129): how long after its JSON message started arriving a call status change
		/// was raised, and dial to connected.
		/// </summary>
		private void RecordCallTimings(CodecActiveCallItem call, eCodecCallStatus previousStatus)
		{
			if (_parsingMessageStartedAt != 0)
				Timings.RecordSince("call.feedbackLatency", _parsingMessageStartedAt);

			if (call != null && call.Status == eCodecCallStatus.Connected && previousStatus != eCodecCallStatus.Connected)
				Timings.Stop("call.dialToConnected");
		}

		private void ParseCallArrayToken(JToken callToken)
		{
			try
			{
				if (!(callToken is JArray callArray))
					return;

				foreach (var item in callArray.Cast<JObject>().Where(item => item != null))
				{
					var callIdToken = CheckJTokenInObject(item, "id");

					if (callIdToken == null)
						continue;

					CodecActiveCallItem callObject = null;

					var callId = callIdToken.ToString();

					var callGhost = IsGhostItem(item);

					if (!callGhost)
					{
						callObject = ParseCallObject(item);

						if (callObject == null)
						{
							this.LogError("callObject parsing failed: {object}", callObject);
							continue;
						}
					}

					var activeCall = ActiveCalls.FirstOrDefault(o => o.Id == callId);


					if (activeCall != null)
					{
						this.LogDebug("Processing active call with id {id}", activeCall.Id);

						var previousStatus = activeCall.Status;

						if (callGhost)
						{
							// The CallDisconnect event normally removes the call first (~70 ms before this ghost on
							// the bench). If it didn't arrive (its feedback registration is one of many, #14), the
							// ghost is the only notice. Before, the call was removed and its status change raised
							// with its last status (e.g. Connected), so Disconnected was never reported (#129, 6f).
							this.LogDebug("Call {id} removed by the codec (ghost) without a CallDisconnect event", activeCall.Id);
							ActiveCalls.Remove(activeCall);
							ListCalls();
							SetSelfViewMode();
							SetNewCallStatusAndFireCallStatusChange(eCodecCallStatus.Disconnected, activeCall);
							RecordCallTimings(activeCall, previousStatus);
							GetCallHistory();
							continue;
						}

						if (callObject != null)
							if (!MergeCallData(activeCall, callObject))
								continue;

						PrintCallItem(activeCall);

						SetSelfViewMode();

						this.LogDebug(
							"On Call ID {id} Status Change - Status == {status}",
							activeCall.Id,
							activeCall.Status
						);

						OnCallStatusChange(activeCall);
						RecordCallTimings(activeCall, previousStatus);

						ListCalls();

						CodecPollLayouts();

						continue;
					}

					if (callGhost)
						continue;

					ActiveCalls.Add(callObject);

					SetSelfViewMode();

					ListCalls();

					this.LogDebug(
							"On Call ID {id} Status Change - Status == {status}",
							callObject.Id,
							callObject.Status
						);

					OnCallStatusChange(callObject);
					RecordCallTimings(callObject, eCodecCallStatus.Unknown);

					CodecPollLayouts();
				}
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParseCallArrayToken - {token}: {message}", callToken, ex.Message);
				this.LogDebug(ex, "Stack Trace: ");
			}
		}

		private void ParseMediaChannelsTokenArray(JToken mediaChannelsTokenArray)
		{
			try
			{
				if (!(mediaChannelsTokenArray is JArray channelArray))
					return;
				var channelStatus = MediaChannelStatus.Unknown;
				foreach (var item in channelArray.Cast<JObject>().Where(item => item != null))
				{
					JToken callIdToken;
					JToken channelToken;

					var callId = item.TryGetValue("id", out callIdToken)
						? callIdToken.ToString()
						: string.Empty;
					if (string.IsNullOrEmpty(callId))
						continue;
					var activeCall = ActiveCalls.FirstOrDefault(o =>
						o.Id.Equals(callId, StringComparison.OrdinalIgnoreCase)
					);
					if (activeCall == null)
						continue;

					if (!item.TryGetValue("Channel", out channelToken))
						continue;
					channelStatus =
						channelStatus | ParseMediaChannelsToken(channelToken, activeCall);
					_incomingPresentation = channelStatus;
					ListCalls();
					if (channelStatus == MediaChannelStatus.Video)
					{
						activeCall.Type = eCodecCallType.Video;
						SetSelfViewMode();
						CodecPollLayouts();
						OnCallStatusChange(activeCall);
					}
					PrintCallItem(activeCall);
				}
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParseMediaChannelsTokenArray: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
			}
		}

		private MediaChannelStatus ParseMediaChannelsToken(
			JToken mediaChannelsToken,
			CodecActiveCallItem call
		)
		{
			try
			{

				var channelStatus = MediaChannelStatus.Unknown;
				var channelToken = mediaChannelsToken;
				if (!(channelToken is JArray channelArray))
				{

					return channelStatus;
				}
				foreach (var jToken in channelArray)
				{
					if (!(jToken is JObject item))
					{
						return channelStatus;
					}

					var channelDirectionToken = CheckJTokenInObject(item, "Direction.Value");
					var channelVideoToken = CheckJTokenInObject(item, "Video");
					var channelAudioToken = CheckJTokenInObject(item, "Audio");

					if (channelVideoToken == null && channelAudioToken == null)
					{
						return _incomingPresentation;
					}

					var channelDirection =
						channelDirectionToken != null
							? channelDirectionToken.ToString()
							: "Unknown";

					channelStatus = channelDirection.Equals(
						"incoming",
						StringComparison.OrdinalIgnoreCase
					)
						? channelStatus | MediaChannelStatus.Incoming
						: channelStatus;
					channelStatus = channelDirection.Equals(
						"outgoing",
						StringComparison.OrdinalIgnoreCase
					)
						? channelStatus | MediaChannelStatus.Outgoing
						: channelStatus;

					channelStatus =
						channelVideoToken != null
							? channelStatus
								| ParseMediaChannelToken(
									channelVideoToken,
									MediaChannelStatus.Video
								)
							: channelStatus;
					channelStatus =
						channelAudioToken != null
							? channelStatus
								| ParseMediaChannelToken(
									channelAudioToken,
									MediaChannelStatus.Audio
								)
							: channelStatus;
				}

				return channelStatus;
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParseMediaChannelsToken: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
				return MediaChannelStatus.Unknown;
			}
		}

		private MediaChannelStatus ParseMediaChannelToken(
			JToken mediaChannelsToken,
			MediaChannelStatus identifier
		)
		{
			try
			{
				var channelStatus = MediaChannelStatus.Unknown;
				var channelToken = mediaChannelsToken;
				if (channelToken == null)
					return channelStatus;

				if (!(channelToken is JObject item))
				{
					return channelStatus;
				}
				//JToken channelRoleToken;

				var protocolPresent = false;

				var channelRoleToken = CheckJTokenInObject(item, "ChannelRole.Value");

				var channelRole =
					channelRoleToken != null ? channelRoleToken.ToString() : string.Empty;

				var protocolToken = CheckJTokenInObject(item, "Protocol.Value");
				if (protocolToken != null)
				{
					protocolPresent = !protocolToken
						.ToString()
						.Equals("off", StringComparison.OrdinalIgnoreCase);
				}

				channelStatus = channelRole.Equals(
					"presentation",
					StringComparison.OrdinalIgnoreCase
				)
					? channelStatus | MediaChannelStatus.Presentation
					: channelStatus;
				channelStatus = channelRole.Equals("main", StringComparison.OrdinalIgnoreCase)
					? channelStatus | MediaChannelStatus.Main
					: channelStatus;
				channelStatus = protocolPresent ? channelStatus | identifier : channelStatus;
				return channelStatus;
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParseMediaChannelToken: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
				return MediaChannelStatus.Unknown;
			}
		}

		private MediaChannelStatus CheckIncomingPresentation(
			string id,
			IEnumerable<CiscoCodecStatus.MediaChannelCall> calls
		)
		{
			var mediaChannelStatus = MediaChannelStatus.Unknown;
			var currentCall = calls.FirstOrDefault(p => p.MediaChannelCallId == id);
			if (currentCall == null)
			{
				return mediaChannelStatus | MediaChannelStatus.None;
			}

			var incomingChannels = currentCall.Channels.Where(x =>
				x.Direction.Value.ToLower() == "incoming"
			);
			if (incomingChannels.Any())
				mediaChannelStatus = mediaChannelStatus | MediaChannelStatus.Incoming;
			var outgoingChannels = currentCall.Channels.Where(x =>
				x.Direction.Value.ToLower() == "outgoing"
			);
			if (outgoingChannels.Any())
				mediaChannelStatus = mediaChannelStatus | MediaChannelStatus.Outgoing;

			mediaChannelStatus = currentCall.Channels.Any(x =>
				x.ChannelVideo.ChannelRole.Value.ToLower() == "presentation"
			)
				? mediaChannelStatus | MediaChannelStatus.Presentation
				: mediaChannelStatus;
			mediaChannelStatus = currentCall.Channels.Any(x =>
				x.ChannelVideo.ChannelRole.Value.ToLower() == "main"
			)
				? mediaChannelStatus | MediaChannelStatus.Main
				: mediaChannelStatus;
			mediaChannelStatus = currentCall.Channels.Any(x =>
				!string.IsNullOrEmpty(x.ChannelVideo.Protocol.Value)
			)
				? mediaChannelStatus | MediaChannelStatus.Video
				: mediaChannelStatus;
			mediaChannelStatus = currentCall.Channels.Any(x =>
				!string.IsNullOrEmpty(x.ChannelAudio.Protocol.Value)
			)
				? mediaChannelStatus | MediaChannelStatus.Audio
				: mediaChannelStatus;

			return mediaChannelStatus;
		}

		private CodecActiveCallItem ParseCallObject(JObject call)
		{
			try
			{
				if (call == null)
					return null;

				var callIdToken = CheckJTokenInObject(call, "id");
				var callId = callIdToken != null ? callIdToken.ToString() : string.Empty;
				if (string.IsNullOrEmpty(callId))
					return null;

				var callStatusToken = CheckJTokenInObject(call, "Status.Value");
				var callStatus =
					(callStatusToken != null) ? callStatusToken.ToString() : string.Empty;

				var callTypeToken = CheckJTokenInObject(call, "CallType.Value");
				var callType =
					callTypeToken != null
						? callTypeToken
							.ToString()
							.Equals("video", StringComparison.OrdinalIgnoreCase)
							? "audio"
							: callTypeToken.ToString()
						: string.Empty;

				var callDirectionToken = CheckJTokenInObject(call, "Direction.Value");
				var callDirection =
					callDirectionToken != null ? callDirectionToken.ToString() : string.Empty;

				var callRemoteNumberToken = CheckJTokenInObject(call, "RemoteNumber.Value");
				var callRemoteNumber =
					callRemoteNumberToken != null ? callRemoteNumberToken.ToString() : string.Empty;

				var callDisplayNameToken = CheckJTokenInObject(call, "DisplayName.Value");
				var callDisplayName =
					callDisplayNameToken != null ? callDisplayNameToken.ToString() : string.Empty;

				var callDurationToken = CheckJTokenInObject(call, "Duration.Value");
				var callDuration =
					callDurationToken != null
						? new TimeSpan(0, 0, int.Parse(callDurationToken.ToString()))
						: new TimeSpan(0, 0, int.MaxValue);

				var callPlacedOnHoldToken = CheckJTokenInObject(call, "PlacedOnHold.Value");
				var callPlacedOnHold =
					callPlacedOnHoldToken != null
					&& callPlacedOnHoldToken
						.ToString()
						.Equals("true", StringComparison.OrdinalIgnoreCase);

				var callStatusEnum = ConvertToStatusEnum(callStatus);

				var callTypeEnum = ConvertToTypeEnum(callType);
				var callDirectionEnum = ConvertToDirectionEnum(callDirection);

				if (callStatusEnum == eCodecCallStatus.OnHold)
				{
					callPlacedOnHold = true;
				}

				var newCallItem = new CodecActiveCallItem()
				{
					Id = callId,
					Status = callStatusEnum,
					Name = callDisplayName,
					Number = callRemoteNumber,
					Type = callTypeEnum,
					Direction = callDirectionEnum,
					Duration = callDuration,
					IsOnHold = callPlacedOnHold
				};

				return newCallItem;
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParseCallObject : {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
				return null;
			}
		}

		public void PrintCallItem(CodecActiveCallItem callData)
		{
			var newLine = CrestronEnvironment.NewLine;
			var sb = new StringBuilder(
				string.Format("New Call Item : ID = {1}{0}", newLine, callData.Id)
			);
			sb.AppendFormat("Status : {0}{1}", callData.Status, newLine);
			sb.AppendFormat("Name : {0}{1}", callData.Name, newLine);
			sb.AppendFormat("Number : {0}{1}", callData.Number, newLine);
			sb.AppendFormat("Type : {0}{1}", callData.Type, newLine);
			sb.AppendFormat("Direction : {0}{1}", callData.Direction, newLine);
			sb.AppendFormat("Duraion : {0}{1}", callData.Duration, newLine);
			sb.AppendFormat("IsOnHold : {0}{1}", callData.IsOnHold, newLine);
			this.LogDebug(sb.ToString());
		}

		public eCodecCallType ConvertToTypeEnum(string s)
		{
			try
			{
				if (string.IsNullOrEmpty(s))
					return eCodecCallType.Unknown;
				return (eCodecCallType)Enum.Parse(typeof(eCodecCallType), s, true);
			}
			catch (Exception ex)
			{
				this.LogError("Unable to parse enum: {message}", ex.Message);

				return eCodecCallType.Unknown;
			}
		}

		public eCodecCallDirection ConvertToDirectionEnum(string s)
		{
			try
			{
				if (string.IsNullOrEmpty(s))
					return eCodecCallDirection.Unknown;
				return (eCodecCallDirection)Enum.Parse(typeof(eCodecCallDirection), s, true);
			}
			catch (Exception ex)
			{
				this.LogError("Unable to parse enum: {message}", ex.Message);
				return eCodecCallDirection.Unknown;
			}
		}

		public eCodecCallStatus ConvertToStatusEnum(string s)
		{
			var stringToProcess = s.Replace("Dialling", "Dialing");

			try
			{
				if (string.IsNullOrEmpty(stringToProcess))
					return eCodecCallStatus.Unknown;
				return (eCodecCallStatus)
					Enum.Parse(typeof(eCodecCallStatus), stringToProcess, true);
			}
			catch (Exception ex)
			{
				this.LogError("Unable to parse {stringToParse}: {message}", stringToProcess, ex.Message);
				this.LogVerbose("Exception", ex);
				return eCodecCallStatus.Unknown;
			}
		}

		public bool MergeCallData(
			CodecActiveCallItem existingCallData,
			CodecActiveCallItem newCallData
		)
		{

			PrintCallItem(existingCallData);
			PrintCallItem(newCallData);
			bool valueChanged = false;

			if (
				existingCallData.Direction != newCallData.Direction
				&& newCallData.Direction != eCodecCallDirection.Unknown
			)
			{
				existingCallData.Direction = newCallData.Direction;
				valueChanged = true;
			}

			if (
				existingCallData.Duration != newCallData.Duration
				&& newCallData.Duration.Seconds != int.MaxValue
			)
			{
				existingCallData.Duration = newCallData.Duration;
				valueChanged = true;
			}

			if (
				!existingCallData.Name.Equals(newCallData.Name, StringComparison.OrdinalIgnoreCase)
				&& !string.IsNullOrEmpty(newCallData.Name)
			)
			{
				existingCallData.Name = newCallData.Name;
				valueChanged = true;
			}

			if (
				!existingCallData.Number.Equals(
					newCallData.Number,
					StringComparison.OrdinalIgnoreCase
				) && !string.IsNullOrEmpty(newCallData.Number)
			)
			{
				existingCallData.Number = newCallData.Number;
				valueChanged = true;
			}

			if (
				existingCallData.Status != newCallData.Status
				&& newCallData.Status != eCodecCallStatus.Unknown
			)
			{
				existingCallData.Status = newCallData.Status;
				existingCallData.IsOnHold = newCallData.IsOnHold;
				valueChanged = true;
			}
			if (
				existingCallData.Type != newCallData.Type
				&& newCallData.Type != eCodecCallType.Unknown
			)
			{
				existingCallData.Type = newCallData.Type;
				valueChanged = true;
			}
			return valueChanged;
		}

		private void ParseRoomPresetList(List<CiscoCodecStatus.RoomPreset> presetList)
		{
			if (presetList.Count == 0)
				return;
			var extantPresets = CodecStatus.Status.RoomPresets;
			if (extantPresets == null || extantPresets.Count == 0)
			{
				CodecStatus.Status.RoomPresets = presetList;
				return;
			}

			var newItems = presetList.Except(CodecStatus.Status.RoomPresets).ToList();
			var updatedItems = CodecStatus
				.Status.RoomPresets.Where(c =>
					presetList.Any(d => c.RoomPresetId == d.RoomPresetId)
				)
				.ToList();
			CodecStatus.Status.RoomPresets = newItems.Concat(updatedItems).ToList();
		}

		private void ParseUserInterfaceEvent(CiscoCodecEvents.UserInterface userInterfaceObject)
		{
			if (userInterfaceObject == null)
				return;

			if (userInterfaceObject.Presentation != null)
			{
				//var _userInterfaceObject = userInterfaceObject.SelectToken("Presentation.ExternalSource.Selected.SourceIdentifier");


				if (RunRouteAction != null && !_externalSourceChangeRequested)
				{
					RunRouteAction(
						userInterfaceObject
							.Presentation
							.ExternalSource
							.Selected
							.SourceIdentifier
							.Value,
						null
					);
				}

				_externalSourceChangeRequested = false;
			}

			if (userInterfaceObject.Extensions != null)
			{
				//Debug.Console(2, this, "Extensions Event");
				try
				{

					this.LogVerbose(
						"*** Got an Extensions Event {0}",
						userInterfaceObject.Extensions
					);

					if (
						userInterfaceObject.Extensions.Widget != null
						&& userInterfaceObject.Extensions.Widget.WidgetAction != null
						&& userInterfaceObject.Extensions.Widget.WidgetAction.Type != null
					)
					{
						this.LogVerbose(
							"*** Got an Extensions Widget Action {0}",
							userInterfaceObject.Extensions.Widget
						);
						UIExtensionsHandler.ParseStatus(userInterfaceObject.Extensions.Widget);
					}

					if (
						userInterfaceObject.Extensions.WidgetEvent != null
						&& userInterfaceObject.Extensions.WidgetEvent.Id != null
					)
					{
						this.LogVerbose(
							"*** Got an Extensions Widget Event {0}",
							userInterfaceObject.Extensions.WidgetEvent
						);

						UIExtensionsHandler.ParseStatus(userInterfaceObject.Extensions.WidgetEvent);
					}

					if (
						userInterfaceObject.Extensions != null
						&& userInterfaceObject.Extensions.Panel != null
					)
					{
						var val = userInterfaceObject.Extensions?.Panel?.Clicked?.PanelId?.Value;
						var msg =
							val == null
								? "*** Got a Null Extensions Panel Event"
								: $"*** Got an Extensions Panel Event {val}";
						this.LogVerbose(msg);

						if (val == null)
							return;

						UiExtensions?.PanelsHandler?.ParseStatus(
							userInterfaceObject.Extensions.Panel
						);

						UiExtensionsHandler?.ParseStatus(
								userInterfaceObject.Extensions.Panel
							);
					}
				}
				catch (Exception e)
				{
					this.LogError(
						"Exception: ParseUserInterfaceEvent.Extensions - {message}",
						e.Message
					);
					this.LogVerbose(e, "Exception");
				}
			}

			if (userInterfaceObject.WebView != null)
			{
				// Build Core WebViewEvent using JSON with only the properties Core expects
				// Core types expect simple strings for Url, not complex objects
				
				string displayUrl = null;
				string displayTitle = null;
				string clearedUrl = null;
				
				if (userInterfaceObject.WebView.Display != null)
				{
					var localDisplay = userInterfaceObject.WebView.Display;
					displayUrl = localDisplay.Url?.Value;
					displayTitle = localDisplay.Title?.Value;

					IsInPwaMode = localDisplay.Target?.WebViewTarget == CiscoCodecEvents.eWebViewTarget.PersistentWebApp;
					WebviewIsVisible = true;

					this.LogDebug("WebView Display parsed: Url={url}, Title={title}", displayUrl, displayTitle);
				}

				if (userInterfaceObject.WebView.Cleared != null)
				{
					var localCleared = userInterfaceObject.WebView.Cleared;
					
					WebviewIsVisible = false;
					
					// Get the URL from tracked event if available
					if (WebViewEvents.TryGetValue(localCleared.Id, out var trackedEvent) && trackedEvent?.Display != null)
					{
						clearedUrl = trackedEvent.Display.Url;
					}
					
					WebViewEvents.Remove(localCleared.Id);
					
					this.LogDebug("WebView Cleared parsed: Id={id}, Url={url}", localCleared.Id, clearedUrl);
				}
				
				// Build JSON for Core WebViewEvent with only string properties
				var jsonBuilder = new System.Text.StringBuilder("{");
				jsonBuilder.Append($"\"Id\":\"{userInterfaceObject.WebView.Id ?? "0"}\"");
				
				if (displayUrl != null || displayTitle != null)
				{
					jsonBuilder.Append(",\"Display\":{");
					if (displayUrl != null) jsonBuilder.Append($"\"Url\":\"{EscapeJsonString(displayUrl)}\"");
					if (displayTitle != null)
					{
						if (displayUrl != null) jsonBuilder.Append(",");
						jsonBuilder.Append($"\"Title\":\"{EscapeJsonString(displayTitle)}\"");
					}
					jsonBuilder.Append("}");
					
					// Store for later cleared events
					var tempJson = $"{{\"Id\":\"{userInterfaceObject.WebView.Id}\",\"Display\":{{\"Url\":\"{EscapeJsonString(displayUrl ?? "")}\"}}}}";
					var storeEvent = JObject.Parse(tempJson).ToObject<PepperDash.Essentials.Core.DeviceTypeInterfaces.WebViewEvent>();
					WebViewEvents[storeEvent.Id] = storeEvent;
				}
				
				if (clearedUrl != null)
				{
					jsonBuilder.Append($",\"Cleared\":{{\"Url\":\"{EscapeJsonString(clearedUrl)}\"}}");
				}
				
				jsonBuilder.Append("}");
				
				var coreWebView = JObject.Parse(jsonBuilder.ToString()).ToObject<PepperDash.Essentials.Core.DeviceTypeInterfaces.WebViewEvent>();
				
				WebViewStatusChanged?.Invoke(this, new WebViewStatusChangedEventArgs(WebviewIsVisible ? "visible": "notvisible", coreWebView));
			}
		}
		
		private string EscapeJsonString(string s)
		{
			if (string.IsNullOrEmpty(s)) return s;
			return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
		}
		
		/// <summary>
		/// Handles webview cleared by command (not from codec feedback).
		/// Fires WebViewStatusChanged so subscribers can handle the close.
		/// </summary>
		private void HandleWebViewClearedByCommand(object sender, PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView.WebViewDisplayClearActionArgs args)
		{
			try
			{
				this.LogDebug("WebView cleared by command, Target={target}", args?.Target ?? "Controller");
				WebviewIsVisible = false;
				
				// Get the URL from any tracked webview event
				string trackedUrl = null;
				if (WebViewEvents.Count > 0)
				{
					var trackedEvent = WebViewEvents.Values.GetEnumerator();
					if (trackedEvent.MoveNext() && trackedEvent.Current?.Display != null)
					{
						trackedUrl = trackedEvent.Current.Display.Url;
						this.LogDebug("Using tracked URL for cleared event: {url}", trackedUrl);
					}
					WebViewEvents.Clear();
				}
				
				// Create a WebViewEvent with Cleared info via JSON deserialization
				var webViewJson = JObject.Parse($"{{\"Cleared\": {{\"Url\": \"{EscapeJsonString(trackedUrl ?? string.Empty)}\"}}}}");
				var webview = webViewJson.ToObject<PepperDash.Essentials.Core.DeviceTypeInterfaces.WebViewEvent>();
				
				WebViewStatusChanged?.Invoke(this, new WebViewStatusChangedEventArgs("notvisible", webview));
			}
			catch (Exception ex)
			{
				this.LogError("Exception in HandleWebViewClearedByCommand: {message}", ex.Message);
			}
		}
		
		/// <summary>
		/// Called from CiscoCodecUserInterface when webview is cleared (Navigator uses a separate ExtensionsHandler)
		/// </summary>
		public void OnWebViewClearedFromUi(PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView.WebViewDisplayClearActionArgs args)
		{
			HandleWebViewClearedByCommand(this, args);
		}

		/// <summary>
		/// Once per program: logs model actions that throw, and builds the model's JSON contracts on a
		/// background thread. Building them on the first status document cost ~630 ms at every
		/// program start on an RMC4 (#129, stage 6a).
		/// </summary>
		private void PrepareStateModel()
		{
			if (System.Threading.Interlocked.Exchange(ref _modelPrepared, 1) == 1)
				return;

			ValueProperty.ActionFailed += (value, ex) =>
			{
				Debug.LogError("Error in codec feedback action for {value}: {message}", value.GetType().Name, ex.Message);
				Debug.LogVerbose(ex, "Stack Trace: ");
			};

			System.Threading.ThreadPool.QueueUserWorkItem(_ =>
			{
				var watch = System.Diagnostics.Stopwatch.StartNew();
				var statusFailed = ModelResolver.Warm<CiscoCodecStatus.Status>();
				var configurationFailed = ModelResolver.Warm<CiscoCodecConfiguration.Configuration>();
				_modelWarmupMs = watch.Elapsed.TotalMilliseconds;
				foreach (var failed in new[] { statusFailed, configurationFailed })
					if (failed != null)
						this.LogWarning("Preparing the codec state model failed (first documents will be slower): {message}", failed.Message);
				this.LogDebug("Codec state model prepared in {ms} ms", Math.Round(_modelWarmupMs));
			});
		}

		/// <summary>Populates the long-lived model from a whole Status or Configuration document.</summary>
		private void PopulateStateModel(JToken documentToken, object model, string documentName)
		{
			var started = CodecTimings.Now;
			try
			{
				CodecJson.PopulateFromToken(documentToken, model, ModelSettings);
			}
			catch (Exception e)
			{
				this.LogError("Error updating the codec {document} model: {message}", documentName, e.Message);
				this.LogVerbose(e, "Exception");
			}
			Timings.RecordSince("model.populate", started);
		}

		private void PopulateObjectWithToken(JToken jToken, string tokenSelector, object target, JsonSerializerSettings settings = null)
		{
			JToken token = null;
			try
			{
				token = JTokenValidInToken(jToken, tokenSelector); // JObject
				if (token == null)
					return;

				// Straight from the parsed token: no ToString() and second parse (#129).
				CodecJson.PopulateFromToken(token, target, settings);
			}
			catch (Exception e)
			{
				this.LogError("Exception: PopulateObjectWithToken {selector} - {message}", tokenSelector, e.Message);
				// The token can be large; keep it out of the error log (#95).
				this.LogDebug("Token String: {tokenString}", token?.ToString());
				this.LogVerbose(e, "Exception");
			}
		}

		private bool AddCamera(uint cameraId, JObject cam, CiscoCamera existingCameraDevice, string serialNumber)
		{
			if (cam == null)
			{
				this.LogWarning("Camera {camId} payload was null. Skipping AddCamera.", cameraId);
				return false;
			}

			// The state model has already added the camera to CameraList (#129, stage 6e).
			this.LogDebug("Camera {camId} is connected.", cameraId);

			CameraConnected?.Invoke(this, new CameraEventArgs(cameraId, serialNumber));

			// if we have a cameras with a matching serial number, set it's parent codec and add it.
			if (existingCameraDevice != null)
			{
				existingCameraDevice.SetParentCodec(this);
				Cameras.Add(existingCameraDevice);
				return true;
			}
			return false;
		}


		private bool RemoveCamera(uint cameraId, CiscoCamera existingCameraDevice)
		{
			try
			{
				this.LogDebug("Camera {camId} is disconnected. existingCameraDevice={device} serial={serial}",
					cameraId,
					existingCameraDevice != null ? existingCameraDevice.Key : "null",
					existingCameraDevice?.SerialNumber ?? "null");

				this.LogDebug("Camera {camId}: RemoveCamera step 1 - removing from CameraList", cameraId);
				CodecStatus.Status.Cameras.CameraList.RemoveAll(c => c.CameraId == cameraId.ToString());

				this.LogDebug("Camera {camId}: RemoveCamera step 2 - Cameras collection is {state}", cameraId, Cameras != null ? $"initialized ({Cameras.Count} items)" : "NULL");
				if (Cameras != null)
				{
					var camerasList = Cameras.OfType<CiscoCamera>().ToList();
					var cameraToRemove = camerasList.FirstOrDefault(c => c.CameraId == cameraId);
					// Before it leaves Cameras: a codec-built camera isn't in DeviceManager, so
					// UpdateCameraBinding can't find it afterwards (#188).
					cameraToRemove?.SetBindingState(CameraBindingState.Disconnected);
					cameraToRemove?.SetParentCodec(null);
					Cameras.Remove(cameraToRemove);
				}

				this.LogDebug("Camera {camId}: firing CameraDisconnected event with serial={serial}", cameraId, existingCameraDevice?.SerialNumber ?? "null");
				CameraDisconnected?.Invoke(this, new CameraEventArgs(cameraId, existingCameraDevice?.SerialNumber));

				return true;
			}
			catch (Exception ex)
			{
				this.LogError("Camera {camId}: RemoveCamera failed: {error}", cameraId, ex.Message);
				this.LogDebug("Camera {camId}: RemoveCamera stack trace: {stack}", cameraId, ex.StackTrace);
				return false;
			}
		}

		/// <summary>
		/// Last known binding state per camera id (slot), so only changes are logged (#188). Kept by
		/// slot rather than on the device: the camera in a wrong slot often has no config device.
		/// </summary>
		private readonly Dictionary<string, CameraBindingState> _cameraBindingStates =
			new Dictionary<string, CameraBindingState>();

		/// <summary>
		/// Works out a camera's binding state from the merged state model, not the incoming entry:
		/// partial feedback often leaves DetectedConnector out. Logs a Warning when a connected camera
		/// becomes unbound and an Information line when it binds again.
		/// </summary>
		private void UpdateCameraBinding(string camId, bool removed, CiscoCamera device)
		{
			CameraBindingState state;
			string connector = null;
			if (removed)
			{
				state = CameraBindingState.Disconnected;
			}
			else
			{
				var status = CodecStatus.Status.Cameras.CameraList.FirstOrDefault(c => c.CameraId == camId);
				connector = status?.DetectedConnector?.Value;
				state = CameraBinding.Evaluate(status?.Connected?.Value, connector);
			}

			// Not enough reported yet: keep what we knew.
			if (state == CameraBindingState.Unknown)
				return;

			// Cameras the codec builds itself (SetUpCamerasFromConfig, or SetUpCameras from a serial)
			// are in Cameras but not in DeviceManager, so the caller's lookup can't find them.
			if (device == null && uint.TryParse(camId, out var slot))
				device = Cameras?.OfType<CiscoCamera>().FirstOrDefault(c => c.CameraId == slot);

			device?.SetBindingState(state);

			_cameraBindingStates.TryGetValue(camId, out var previous);
			_cameraBindingStates[camId] = state;
			if (state == previous)
				return;

			if (state == CameraBindingState.Unbound)
				this.LogWarning(
					"Camera {camId} ({device}) is connected but not bound to a video input (DetectedConnector 0); its video won't come up",
					camId, device?.Key ?? "no device");
			else if (previous == CameraBindingState.Unbound && state == CameraBindingState.Bound)
				this.LogInformation("Camera {camId} ({device}) is bound to video input connector {connector}",
					camId, device?.Key ?? "no device", connector);
		}

		private void ParseStatusObject(JToken statusToken, bool listsEveryPeripheral = false)
		{
			if (statusToken == null || (statusToken.Type == JTokenType.Object && !statusToken.HasValues))
			{
				return;
			}

			var legacyLayoutsToken = statusToken.SelectToken("Video.Layout.LayoutFamily");
			var layoutsToken = statusToken.SelectToken("Video.Layout.CurrentLayouts");
			var selfviewToken = statusToken.SelectToken("Video.Selfview.Mode");
			var mainSourceToken = statusToken.SelectToken("Video.Input.MainVideoSource");
			var mediaChannelsToken = statusToken.SelectToken("MediaChannels.Call");
			var systemUnitToken = statusToken.SelectToken("SystemUnit");
			var cameraToken = statusToken.SelectToken("Cameras.Camera");
			var speakerTrackToken = statusToken.SelectToken("Cameras.SpeakerTrack");
			var presenterTrackToken = statusToken.SelectToken("Cameras.PresenterTrack");
			var networkToken = statusToken.SelectToken("Network");
			var sipToken = statusToken.SelectToken("SIP");
			// A Webex-registered codec has no SIP registration URI; its address is in the contact info (#12).
			// A document that carries the address fields replaces the cached address, including with
			// none; a partial update that doesn't mention them keeps it.
			if (SipAddress.TryGetContactAddress(statusToken, out var contactSipAddress))
				_contactSipAddress = contactSipAddress;
			var conferenceToken = statusToken.SelectToken("Conference");
			var webViewStatusToken = statusToken.SelectToken("UserInterface.WebView");
			var callToken = statusToken.SelectToken("Call");
			var systemUnitStateToken = statusToken.SelectToken("SystemUnit.State");
			var errorToken = JTokenValidInToken(statusToken, "Reason");
			var provisioningToken = statusToken.SelectToken("Provisioning");
			var diagnosticsToken = statusToken.SelectToken("Diagnostics");

			if (errorToken != null)
			{
				var xPath = statusToken.SelectToken("XPath.Value")?.ToString();
				var isWebViewError = xPath != null && xPath.StartsWith(UserInterface.WebView.WebViewDisplay.xStatusPath);
				// Models without SpeakerTrack or PresenterTrack answer "No match on address expression" (#117).
				var isUnsupportedTrackingError = xPath != null
					&& (xPath.StartsWith("Status/Cameras/PresenterTrack") || xPath.StartsWith("Status/Cameras/SpeakerTrack"));

				UiExtensionsHandler?.ParseErrorStatus(statusToken);

				if (isWebViewError)
					this.LogDebug("WebView Status Error (expected when no WebView active): {error}", statusToken.ToString());
				else if (isUnsupportedTrackingError)
					this.LogDebug("Camera tracking not supported on this model: {error}", statusToken.ToString());
				else
					this.LogError("Error in Status Response: {error}", statusToken.ToString());

				return;
			}

			// The long-lived model takes every value; feedbacks wired to it fire on real changes (#129,
			// stage 6d). It replaces the SystemUnit and Audio populates that were the only model updates.
			// The populate below merges cameras into the model's list, so the camera code further down
			// can't use "not in the list" to mean "new camera" any more: it uses this snapshot (#129, stage 6e).
			var camerasBefore = new HashSet<string>(CodecStatus.Status.Cameras.CameraList.Select(c => c.CameraId));

			PopulateStateModel(statusToken, CodecStatus.Status, "status");

			// Connected peripherals (the Navigator): feedback carries only what changed and is merged; a reply that lists
			// every peripheral replaces the list, so one it no longer lists (a panel removed while the session was down,
			// or the session was restarted) cannot stay "Connected".
			var peripheralsToken = statusToken.SelectToken("Peripherals");
			var peripheralsChanged = listsEveryPeripheral
				? _peripherals.Replace(peripheralsToken)
				: _peripherals.Apply(peripheralsToken);
			if (listsEveryPeripheral)
				this.LogDebug("A complete reply lists these peripherals: {peripherals}", DescribePeripherals());
			if (peripheralsChanged)
				RaisePeripheralsChanged();

			// Each area below reads its own token. The whole document is no longer populated into a
			// throwaway Status object first (#129, stage 6): only UserInterface and RoomPreset were read
			// from it, and one bad area threw and stopped every other area from being parsed.
			// Web views as this message lists them. A full status reply lists every web view with its
			// URL; partial feedback has no URL, and the lockout check treats such a message as "can't
			// tell". (Not the merged model: a reply doesn't remove entries it omits.) ModelSettings, so
			// a one-item list sent as a single object is read and ghost entries are dropped.
			var userInterface = new CiscoCodecStatus.UserInterface();
			PopulateObjectWithToken(statusToken, "UserInterface", userInterface, ModelSettings);
			if (userInterface.WebViews != null && userInterface.WebViews.Count > 0)
			{
				UiExtensionsHandler?.ParseStatus(userInterface.WebViews);
			}

			var standbyToken = statusToken.SelectToken("Standby");
			if (standbyToken != null)
			{
				var currentStandbyStatusToken = (string)standbyToken.SelectToken("State.Value");
				if (!string.IsNullOrEmpty(currentStandbyStatusToken))
				{
					switch (currentStandbyStatusToken.ToLower())
					{
						case "standby":
							_standbyState = StandbyState.Standby;
							this.LogInformation("Standby State = Standby");
							break;
						case "enteringstandby":
							_standbyState = StandbyState.EnteringStandby;
							this.LogInformation("Standby State = EnteringStandby");
							break;
						case "off":
							_standbyState = StandbyState.Off;
							this.LogInformation("Standby State = Off");
							break;
						case "halfwake":
							_standbyState = StandbyState.HalfWake;
							this.LogInformation("Standby State = HalfWake");
							break;
						default:
							_standbyState = StandbyState.Unknown;
							this.LogError("Unknown Standby State: {state}", currentStandbyStatusToken);
							break;
					}

					StandbyIsOnFeedback.FireUpdate();
					EnteringStandbyModeFeedback.FireUpdate();
					HalfWakeModeIsOnFeedback.FireUpdate();
				}
			}
			if (legacyLayoutsToken != null && !EnhancedLayouts)
			{
				var localValueToken = (string)legacyLayoutsToken.SelectToken("Local.Value");
				if (!string.IsNullOrEmpty(localValueToken))
				{
					OnAvailableLayoutsChanged(_legacyLayouts);
					ComputeLegacyLayout(localValueToken);
					CurrentLayout = localValueToken;
					OnCurrentLayoutChanged(CurrentLayout);
				}
			}

			if (systemUnitToken != null)
			{
				ParseSystemUnit(systemUnitToken);
			}
			if (cameraToken != null)
			{
				var listWasUpdated = false;
				var cameraInfo = cameraToken.ToObject<List<JObject>>();
				var removedCameraIds = new HashSet<uint>();

				foreach (var cam in cameraInfo)
				{
					var modernId = cam.SelectToken("CameraId")?.ToString();
					var legacyId = cam.SelectToken("id")?.ToString();
					var camId = string.IsNullOrEmpty(modernId) ? legacyId : modernId;
					var serialNumber = cam.SelectToken("SerialNumber.Value")?.ToString();
					var connected = cam.SelectToken("Connected.Value")?.ToString();

					if (string.IsNullOrEmpty(camId))
					{
						continue;
					}

					UInt16.TryParse(camId, out UInt16 camIdInt);

					var existingCamStatus = camerasBefore.Contains(camId)
						? CodecStatus.Status.Cameras.CameraList.FirstOrDefault(c => c.CameraId == camId)
						: null;

					if (string.IsNullOrEmpty(serialNumber))
						serialNumber = existingCamStatus?.SerialNumber?.Value ?? "Unknown";

					var existingCameraDevice = DeviceManager.GetDevices()
						.OfType<CiscoCamera>()
						.FirstOrDefault(c => c.SerialNumber == serialNumber);

					if (existingCameraDevice == null)
					{
						existingCameraDevice = DeviceManager.GetDevices()
							.OfType<CiscoCamera>()
							.FirstOrDefault(c => c.CameraId == camIdInt && c.ParentCodec?.Key == Key);

						if (existingCameraDevice != null)
						{
							serialNumber = existingCameraDevice.SerialNumber ?? serialNumber;
							this.LogDebug("Camera {camId}: resolved device by camera ID: {device} serial={serial}", camId, existingCameraDevice.Key, serialNumber);
						}
					}

					// {"ghost": "True", "id": "2"}: the camera is gone. The model has already dropped it; treat
					// it as disconnected so the device and listeners hear about it. This used to be ignored.
					if (string.Equals(cam.SelectToken("ghost")?.ToString(), "True", StringComparison.OrdinalIgnoreCase))
					{
						this.LogDebug("Camera {camId} was removed by the codec (ghost).", camId);
						existingCameraDevice?.SetOnlineStatus(false);
						listWasUpdated = RemoveCamera(camIdInt, existingCameraDevice);
						removedCameraIds.Add(camIdInt);
						UpdateCameraBinding(camId, true, existingCameraDevice);
						continue;
					}

					var lenses = cam.SelectToken("Lenses");
					if (lenses != null)
					{
						foreach (var lens in lenses.Children<JObject>())
						{
							var ghost = lens.SelectToken("ghost")?.ToString();
							if (ghost != null && bool.TryParse(ghost, out bool isGhost) && isGhost)
							{
								this.LogDebug("Camera {camId} is ghosted.  Removing from Codec.", camId);
								existingCameraDevice?.SetOnlineStatus(false);
								RemoveCamera(camIdInt, existingCameraDevice);
								removedCameraIds.Add(camIdInt);
							}
						}
					}

					if (!removedCameraIds.Contains(camIdInt) && connected != null && connected.Equals("false", StringComparison.OrdinalIgnoreCase))
					{
						this.LogDebug("Camera {camId}: connected=false, calling RemoveCamera with serial={serial} device={device}",
							camId, serialNumber, existingCameraDevice != null ? existingCameraDevice.Key : "null");
						existingCameraDevice?.SetOnlineStatus(false);
						listWasUpdated = RemoveCamera(camIdInt, existingCameraDevice);
						removedCameraIds.Add(camIdInt);
					}
					else if (connected != null && connected.Equals("true", StringComparison.OrdinalIgnoreCase))
					{
						existingCameraDevice?.SetOnlineStatus(true);
						if (existingCamStatus == null)
						{
							this.LogDebug("Camera {camId}: connected=true and new, calling AddCamera with serial={serial}", camId, serialNumber);
							listWasUpdated = AddCamera(camIdInt, cam, existingCameraDevice, serialNumber);
						}
						else
						{
							this.LogDebug("Camera {camId}: connected=true (reconnected), serial={serial} device={device}",
								camId, serialNumber, existingCameraDevice != null ? existingCameraDevice.Key : "null");

							CameraConnected?.Invoke(this, new CameraEventArgs(camIdInt, serialNumber));

							if (existingCameraDevice != null)
							{
								existingCameraDevice.SetParentCodec(this);

								if (Cameras != null && !Cameras.Contains(existingCameraDevice))
									Cameras.Add(existingCameraDevice);
							}

							listWasUpdated = true;
						}
					}

					// After the Connected handling, and for entries without Connected too: a bind
					// or unbind can arrive as DetectedConnector alone.
					UpdateCameraBinding(camId, removedCameraIds.Contains(camIdInt), existingCameraDevice);
				}

				if (listWasUpdated)
				{
					this.LogVerbose(
							"Connected Cameras: {@cameras}",
							CodecStatus.Status.Cameras.CameraList.Count(c =>
								c.Connected?.Value.ToLower() == "true"));

					foreach (var cam in CodecStatus.Status.Cameras.CameraList)
					{
						this.LogVerbose(
							"Camera: {cameraId} connected: {connected} serial: {serialNumber}",
							cam.CameraId, cam.Connected?.Value ?? "false",
							cam.SerialNumber?.Value ?? "--empty---");
					}
				}
			}
			if (speakerTrackToken != null)
			{
				ParseSpeakerTrackToken(speakerTrackToken);
			}
			if (presenterTrackToken != null)
			{
				ParsePresenterTrackToken(presenterTrackToken);
			}
			if (networkToken != null)
			{
				ParseNetworkToken(networkToken);
			}
			if (sipToken != null)
			{
				ParseSipToken(sipToken);
			}
			if (layoutsToken != null)
			{
				ParseLayoutToken(layoutsToken);
			}
			if (selfviewToken != null)
			{
				ParseSelfviewToken(selfviewToken);
			}
			if (conferenceToken != null)
			{
				ParseConferenceToken(conferenceToken);
			}
			if (callToken != null)
			{
				ParseCallArrayToken(callToken);
			}
			if (systemUnitStateToken != null)
			{
				this.LogVerbose("SystemUnit State updated: NumberOfActiveCalls={n} IsAnyCallActive={inCall}",
					CodecStatus?.Status?.SystemUnit?.SystemUnitState?.NumberOfActiveCalls?.Value,
					IsAnyCallActive);
			}
			if (mediaChannelsToken != null)
			{
				ParseMediaChannelsTokenArray(mediaChannelsToken);
			}
			var roomPresets = new List<CiscoCodecStatus.RoomPreset>();
			PopulateObjectWithToken(statusToken, "RoomPreset", roomPresets);
			ParseRoomPresetList(roomPresets);
			if (webViewStatusToken != null)
			{
				ParseWebviewStatusToken(webViewStatusToken[0]);
			}
			if (provisioningToken != null)
			{
				ParseProvisioningToken(provisioningToken);
			}
			if (diagnosticsToken != null)
			{
				ParseDiagnosticsToken(diagnosticsToken);
			}
			if (mainSourceToken != null)
			{
				ParseMainSourceToken(mainSourceToken);
			}

			if (SyncState.InitialStatusMessageWasReceived)
				return;

			SyncState.InitialStatusMessageReceived();

			if (!SyncState.InitialConfigurationMessageWasReceived)
			{
				this.LogDebug("Sending Configuration");
				SendTextWithoutQueue("xConfiguration");

				// Ask for the video input source types on their own as well. They tell us which
				// connectors are cameras, which decides whether a route may start a presentation
				// (see IsCameraConnector). The full dump above nominally carries them, but it is
				// large and arrives in many chunks, so it is not dependable for something a route
				// needs early. This reply is small and lands in one piece, and it reflects the
				// codec's own configuration however it was set - by Essentials, by Control Hub,
				// or by hand - rather than assuming any particular site convention.
				SendTextWithoutQueue("xConfiguration Video Input Connector InputSourceType");
			}
			if (SyncState.FeedbackWasRegistered)
				return;
			this.LogDebug("Sending Feedback");

			// All three go through the command queue, so they are written by one thread in this
			// order. xFeedback List must follow every registration: ProcessFeedbackList counts the
			// registered paths, and a list that overtakes the registrations reads as lost feedback (#123).
			EnqueueCommand(BuildFeedbackRegistrationExpression());
			UIExtensionsHandler.RegisterFeedback();

			this.LogDebug("Requesting xFeedback List to verify registration");
			EnqueueCommand("xFeedback List");

			StartFeedbackRegistrationRecovery();
		}

		private void StartFeedbackRegistrationRecovery()
		{
			if (SyncState.FeedbackWasRegistered || SyncState.InitialSyncComplete)
				return;

			_feedbackRecoveryAttempts = 0;
			if (_feedbackRegistrationRecoveryTimer == null)
				_feedbackRegistrationRecoveryTimer =
					new CTimer(FeedbackRegistrationRecoveryCallback, null, FeedbackRecoveryFastMs);
			else
				_feedbackRegistrationRecoveryTimer.Reset(FeedbackRecoveryFastMs);
		}

		private void StopFeedbackRegistrationRecovery()
		{
			_feedbackRegistrationRecoveryTimer?.Stop();
		}

		private void FeedbackRegistrationRecoveryCallback(object _)
		{
			if (SyncState.FeedbackWasRegistered || SyncState.InitialSyncComplete)
				return; // succeeded elsewhere; let the timer lapse

			_feedbackRecoveryAttempts++;

			SendTextWithoutQueue("xFeedback List");

			var reWarn = _feedbackRecoveryAttempts > FeedbackRecoveryWarnAfter
				&& (_feedbackRecoveryAttempts - FeedbackRecoveryWarnAfter) % FeedbackRecoverySlowReWarnEvery == 0;
			if (_feedbackRecoveryAttempts == FeedbackRecoveryWarnAfter || reWarn)
			{
				var expectedCount = BuildFeedbackRegistrationExpression().Split('\n').Count();
				var received = _lastFeedbackReceivedCount < 0
					? "none (no xFeedback List response)"
					: _lastFeedbackReceivedCount.ToString();
				this.LogWarning(
					"Feedback registration still unverified after {attempts} attempts - received {received} vs expected {expected}; continuing to retry",
					_feedbackRecoveryAttempts, received, expectedCount);
			}

			var nextInterval = _feedbackRecoveryAttempts < FeedbackRecoveryWarnAfter
				? FeedbackRecoveryFastMs
				: FeedbackRecoverySlowMs;
			_feedbackRegistrationRecoveryTimer?.Reset(nextInterval);
		}

		private void ParseDiagnosticsToken(JToken diagnosticsToken)
		{
			if (diagnosticsToken == null)
				return;

			try
			{
				var messagesToken = diagnosticsToken.SelectToken("Message");
				if (messagesToken == null)
					return;

				var messages = messagesToken is JArray
					? messagesToken.Children<JObject>()
					: new[] { messagesToken as JObject }.Where(m => m != null);

				foreach (var message in messages)
				{
					var ghost = message.SelectToken("ghost")?.ToString();
					var isGhost = ghost != null && bool.TryParse(ghost, out var g) && g;

					var type = message.SelectToken("Type.Value")?.ToString() ?? "Unknown";
					var level = message.SelectToken("Level.Value")?.ToString() ?? "Unknown";
					var description = message.SelectToken("Description.Value")?.ToString() ?? string.Empty;
					var references = message.SelectToken("References.Value")?.ToString() ?? string.Empty;

					if (isGhost)
					{
						this.LogDebug(
							"Codec Diagnostic CLEARED - Type={type} Level={level} References='{references}'",
							type, level, references);
						continue;
					}

					var logMessage = "Codec Diagnostic - Type={type} Level={level} Description='{description}' References='{references}'";

					if (level.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
						level.Equals("Critical", StringComparison.OrdinalIgnoreCase))
						this.LogError(logMessage, type, level, description, references);
					else if (level.Equals("Warning", StringComparison.OrdinalIgnoreCase))
						this.LogWarning(logMessage, type, level, description, references);
					else
						this.LogInformation(logMessage, type, level, description, references);
				}
			}
			catch (Exception ex)
			{
				this.LogDebug("Error parsing Diagnostics status: {message}", ex.Message);
			}
		}

		private void ParseMainSourceToken(JToken mainSourceToken)
		{
			if (mainSourceToken == null)
				return;

			if (Cameras == null)
			{
				this.LogDebug("Skipping Main Video Source parse because Cameras collection is not initialized yet.");
				return;
			}

			var mainSourceValueToken = mainSourceToken.SelectToken("Value");
			if (mainSourceValueToken == null)
				return;

			if (!int.TryParse(mainSourceValueToken.ToString(), out int mainSourceValue))
			{
				this.LogDebug("Main Source Value is not an integer: {value}", mainSourceValueToken.ToString());
				return;
			}

			// Cameras null-checked above.

			var camera = Cameras.OfType<CiscoCamera>().FirstOrDefault(c => c.SourceId == mainSourceValue);

			if (camera != null)
			{
				SelectedCamera = camera;

				this.LogDebug("Current Main Video Source Camera set to: {cameraId}", camera.CameraId);
			}
			else
			{
				this.LogDebug("No Camera found for Main Video Source ID: {sourceId}", mainSourceValue);
			}
		}

		private void ParseProvisioningToken(JToken provisioningToken)
		{
			var provisioningStatusToken = provisioningToken.SelectToken("RoomType.Value");

			if (provisioningStatusToken == null)
				return;

			var provisioningStatus = provisioningStatusToken.ToString();

			if (string.IsNullOrEmpty(provisioningStatus))
				return;

			CurrentProvisioningRoomType = provisioningStatus;
		}

		private void ParseSelfviewToken(JToken selfviewToken)
		{
			var selfviewValueToken = selfviewToken.SelectToken("Value");
			if (selfviewValueToken == null)
				return;
			var selfviewValue = selfviewValueToken.ToString();
			if (string.IsNullOrEmpty(selfviewValue))
				return;
			if (CodecStatus.Status.Video.Selfview.SelfViewMode != null)
				CodecStatus.Status.Video.Selfview.SelfViewMode.Value = selfviewValue;
		}

		private void ParseConferenceToken(JToken conferenceToken)
		{
			var ghostToken = JTokenValidInToken(
				conferenceToken,
				"Presentation.LocalInstance[0].ghost"
			);
			if (!ProcessConferencePresentationGhost(ghostToken))
			{
				var sourceToken = JTokenValidInToken(
					conferenceToken,
					"Presentation.LocalInstance[0].Source.Value"
				);
				var sendingModeToken = JTokenValidInToken(
					conferenceToken,
					"Presentation.LocalInstance[0].SendingMode.Value"
				);
				var modeToken = JTokenValidInToken(conferenceToken, "Presentation.Mode.Value");
				if (sourceToken != null)
				{
					SetPresentationSource(sourceToken.ToString());
				}
				if (sendingModeToken != null)
				{
					SetPresentationMode(sendingModeToken.ToString());
				}
				if (modeToken != null)
				{
					if (string.IsNullOrEmpty(modeToken.ToString()))
						return;
					_IsInPresentation = modeToken.ToString().ToLower() != "off";
					CodecPollLayouts();
				}
			}

			WebexPinRequestHandler.ParseAuthenticationRequest(conferenceToken);
			DoNotDisturbHandler.ParseStatus(conferenceToken);

		}

		private bool ProcessConferencePresentationGhost(JToken ghostToken)
		{
			if (ghostToken != null && ghostToken.ToString().ToLower() == "true")
			{
				SetPresentationSource(0);
				SetPresentationLocalOnly(false);
				SetPresentationLocalRemote(false);
				SetPresentationActiveState(false);
				return true;
			}
			return false;
		}

		/// <summary>
		/// Connector ids whose InputSourceType is "camera", from xConfiguration Video Input.
		///
		/// This is the authoritative map of which video inputs are cameras. The camera list built
		/// from xStatus Cameras is not: network-attached PTZ cameras can all report the same
		/// DetectedConnector (observed: two cameras both reporting connector 1), so a camera on
		/// connector 2 would not be recognised.
		/// </summary>
		private readonly HashSet<int> _cameraConnectorIds = new HashSet<int>();

		/// <summary>
		/// Records which video input connectors are configured as cameras. Tolerant of a partial
		/// or absent token - an xConfiguration dump that omits Video.Input leaves the previous
		/// mapping in place rather than clearing it.
		/// </summary>
		private void ParseVideoInputConnectorSourceTypes(JToken connectorsToken)
		{
			if (connectorsToken == null)
				return;

			try
			{
				foreach (var connector in connectorsToken.Children())
				{
					var idToken = connector.SelectToken("id");
					var sourceType = (string)connector.SelectToken("InputSourceType.Value");

					if (idToken == null || string.IsNullOrEmpty(sourceType))
						continue;

					if (!int.TryParse(idToken.ToString(), out var connectorId))
						continue;

					if (sourceType.Equals("camera", StringComparison.OrdinalIgnoreCase))
						_cameraConnectorIds.Add(connectorId);
					else
						_cameraConnectorIds.Remove(connectorId);
				}

				this.LogDebug(
					"Camera-backed video input connectors: {connectors}",
					_cameraConnectorIds.Count == 0 ? "none" : string.Join(",", _cameraConnectorIds)
				);
			}
			catch (Exception e)
			{
				this.LogError(
					"Exception parsing Video Input Connector source types: {message}",
					e.Message
				);
			}
		}

		private void ParseConfigurationObject(JToken configurationToken)
		{
			try
			{
				if (configurationToken == null || (configurationToken.Type == JTokenType.Object && !configurationToken.HasValues))
					return;

				var cameraConfigurationToken = configurationToken.SelectToken("Cameras.Camera");
				if (cameraConfigurationToken != null)
				{
					ParseCameraAssignedSerialFeedback(cameraConfigurationToken);
				}

				ParseVideoInputConnectorSourceTypes(
					configurationToken.SelectToken("Video.Input.Connector")
				);

				PopulateStateModel(configurationToken, CodecConfiguration.Configuration, "configuration");

				if (_serialLogin != null
					&& !HasSerialLoginCredentials
					&& string.Equals((string)configurationToken.SelectToken("SerialPort.LoginRequired.Value"), "On", StringComparison.OrdinalIgnoreCase))
					this.LogWarning(
						"The codec has xConfiguration SerialPort LoginRequired: On and no credentials are configured. The plugin can't log in over RS-232; add the codec username and password to control.tcpSshProperties or set LoginRequired to Off.");

				if (SyncState.InitialConfigurationMessageWasReceived)
					return;
				this.LogVerbose("InitialConfig Received");
				SyncState.InitialConfigurationMessageReceived();
				if (!SyncState.InitialSoftwareVersionMessageWasReceived)
				{
					SendText("xStatus SystemUnit");
				}
			}
			catch (Exception e)
			{
				this.LogError("Exception in ParseConfigurationObject : {message}", e.Message);
				this.LogVerbose(e, "Exception");
			}
		}

		private void ParseCameraAssignedSerialFeedback(JToken cameraConfigurationToken)
		{
			try
			{
				IEnumerable<JToken> cameraTokens;
				if (cameraConfigurationToken.Type == JTokenType.Array)
				{
					cameraTokens = cameraConfigurationToken.Children();
				}
				else
				{
					cameraTokens = new[] { cameraConfigurationToken };
				}

				foreach (var cameraToken in cameraTokens)
				{
					var cameraIdString = cameraToken.SelectToken("id")?.ToString()
						?? cameraToken.SelectToken("CameraId")?.ToString();
					if (!uint.TryParse(cameraIdString, out var cameraId))
					{
						continue;
					}

					var assignedSerial = cameraToken.SelectToken("AssignedSerialNumber.Value")?.ToString();
					if (assignedSerial == null)
					{
						continue;
					}

					this.LogDebug("Camera {cameraId}: assigned serial feedback value '{assignedSerial}'", cameraId, assignedSerial);
					CameraAssignedSerialNumberChanged?.Invoke(this, new CameraEventArgs(cameraId, assignedSerial));
				}
			}
			catch (Exception ex)
			{
				this.LogError("Exception parsing camera assigned serial feedback: {message}", ex.Message);
				this.LogVerbose(ex, "Exception");
			}
		}

		// Shows the result of a search the caller has already matched to its pending request.
		private void ShowSearchResult(
			CiscoCodecExtendedPhonebook.PhonebookSearchResult phonebookSearchResultResponseObject,
			string resultId,
			bool isSearch = true
		)
		{
			try
			{
				var directoryResults = new CodecDirectory();

				var totalRowsValue = phonebookSearchResultResponseObject.ResultInfo?.TotalRows?.Value;
				if (int.TryParse(totalRowsValue, out var totalRows) && totalRows > 0)
					directoryResults =
						CiscoCodecExtendedPhonebook.ConvertCiscoPhonebookToGeneric(
							phonebookSearchResultResponseObject,
							_phonebookUseEmailForWebexContacts
						);

				PrintDirectory(directoryResults);

				DirectoryBrowseHistory.Add(directoryResults);

				OnDirectoryResultReturned(directoryResults);
				if (!isSearch)
					return; // folder contents: no search busy flag or search timing to stop
				_searchInProgress = false;
				DirectorySearchInProgress.FireUpdate();
				Timings.Stop("phonebook.search", resultId);
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ShowSearchResult : {message}\n{stack}", ex.Message, ex.StackTrace);
				this.LogVerbose(ex, "Exception");
			}
		}

		private void ParsePhonebookDirectoryFolders(
			CiscoCodecExtendedPhonebook.PhonebookSearchResult phonebookSearchResultResponseObject
		)
		{
			try
			{
				PhonebookSyncState.InitialPhonebookFoldersReceived();

				PhonebookSyncState.SetPhonebookHasFolders(
					phonebookSearchResultResponseObject.Folder.Count > 0
				);

				if (PhonebookSyncState.PhonebookHasFolders)
				{
					DirectoryRoot.AddFoldersToDirectory(
						CiscoCodecExtendedPhonebook.GetRootFoldersFromSearchResult(
							phonebookSearchResultResponseObject
						)
					);
				}

				// Get the number of contacts in the phonebook
				GetPhonebookContacts();
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParsePhonebookDirectoryFolders : {message}", ex.Message);
				this.LogVerbose(
					ex,
					"Exception"
				);
			}
		}

		private void ParsePhonebookNumberOfContacts(
			CiscoCodecExtendedPhonebook.PhonebookSearchResult phonebookSearchResultResponseObject
		)
		{
			try
			{
				if (PhonebookSyncState == null)
					return;
				var totalRowsValue = phonebookSearchResultResponseObject.ResultInfo?.TotalRows?.Value;
				if (int.TryParse(totalRowsValue, out var totalRows))
					PhonebookSyncState.SetNumberOfContacts(totalRows);
				if (DirectoryRoot == null)
					return;
				DirectoryRoot.AddContactsToDirectory(
					CiscoCodecExtendedPhonebook.GetRootContactsFromSearchResult(
						phonebookSearchResultResponseObject,
						_phonebookUseEmailForWebexContacts
					)
				);
				PhonebookSyncState.PhonebookRootEntriesReceived();
				PrintDirectory(DirectoryRoot);
			}
			catch (Exception ex)
			{
				this.LogError("Exception in ParsePhonebookNumberOfContacts : {message}\n{stack}", ex.Message, ex.StackTrace);
				this.LogVerbose(ex, "Exception");
			}
		}

		private void OnCallDisconnectEvent(JToken callDisconnectToken)
		{
			var callDisconnect = new CiscoCodecEvents.CallDisconnect();
			CodecJson.PopulateFromToken(callDisconnectToken, callDisconnect);
			EvalutateDisconnectEvent(callDisconnect);
		}

		private void OnUserInterfaceEvent(JToken userInterfaceToken)
		{
			var userInterface = new CiscoCodecEvents.UserInterface();
			CodecJson.PopulateFromToken(userInterfaceToken, userInterface);
			ParseUserInterfaceEvent(userInterface);
		}

		private void ParseCallHistoryResponseToken(JToken callHistoryResponseToken)
		{
			if (callHistoryResponseToken == null)
				return;

			var recentsToken =
				callHistoryResponseToken.SelectToken("CallHistoryRecentsResult")
				?? callHistoryResponseToken;

			var status = recentsToken.SelectToken("status")?.ToString();
			if (!string.IsNullOrEmpty(status) && status.Equals("Error", StringComparison.OrdinalIgnoreCase))
			{
				var reason = recentsToken.SelectToken("Reason.Value")?.ToString() ?? "Unknown";
				var xpath = recentsToken.SelectToken("XPath.Value")?.ToString() ?? "Unknown";
				this.LogVerbose(
					"Call history unavailable in current codec state. Reason: {reason}, XPath: {xpath}",
					reason,
					xpath
				);
				return;
			}

			var entriesToken = recentsToken.SelectToken("Entry");
			if (entriesToken == null || (entriesToken.Type == JTokenType.Array && !entriesToken.HasValues))
			{
				this.LogDebug("Call history response had no entries.");
				return;
			}

			var codecCallHistory = recentsToken.ToObject<CiscoCallHistory.CallHistoryRecentsResult>();
			if (codecCallHistory?.Entry == null)
				return;

			CallHistory.ConvertCiscoCallHistoryToGeneric(codecCallHistory.Entry);
		}

		private void ParsePhonebookSearchResultResponse(
			JToken phonebookSearchResultResponseToken,
			string resultId
		)
		{
			try
			{
				// An error response carries no Contact/Folder data, so parsing it yields empty
				// collections and looks identical to "no results" unless the reason is surfaced.
				var resultToken =
					phonebookSearchResultResponseToken.SelectToken("PhonebookSearchResult")
					?? phonebookSearchResultResponseToken;

				// A reply to a pending search (matched by resultId) is a search result, whatever start-up
				// step the phonebook is on. Only replies without one drive the start-up folder and contact
				// steps below. Before, those steps took replies in arrival order, so the tagged start-up
				// search (sent before the untagged folder query) was taken as the folder list and never
				// completed (#109).
				// A folder browse (#146) is shown the same way; only a search clears the search busy flag.
				var isSearchReply = _requests.TryComplete(resultId, out var requestKind);
				var isSearch = isSearchReply && requestKind == PhonebookSearchRequest;

				var status = resultToken.SelectToken("status")?.ToString();
				if (
					!string.IsNullOrEmpty(status)
					&& status.Equals("Error", StringComparison.OrdinalIgnoreCase)
				)
				{
					var reason = resultToken.SelectToken("Reason.Value")?.ToString() ?? "Unknown";
					this.LogError("Phonebook query failed. Reason: {reason}", reason);

					if (isSearch)
						Timings.Stop("phonebook.search", resultId, "phonebook.searchFailed");

					// SearchDirectory raised the busy flag, and only a completion clears it; a failed
					// search has to clear it here or DirectorySearchInProgress latches on.
					if (isSearch)
					{
						_searchInProgress = false;
						DirectorySearchInProgress.FireUpdate();
					}

					return;
				}

				var phonebookSearchResultResponseObject =
					new CiscoCodecExtendedPhonebook.PhonebookSearchResult();
				PopulateObjectWithToken(
					phonebookSearchResultResponseToken,
					"PhonebookSearchResult",
					phonebookSearchResultResponseObject
				);

				if (isSearchReply)
				{
					ShowSearchResult(phonebookSearchResultResponseObject, resultId, isSearch);
					return;
				}

				if (!PhonebookSyncState.InitialPhonebookFoldersWasReceived)
				{
					ParsePhonebookDirectoryFolders(phonebookSearchResultResponseObject);
					// Check if the phonebook has any folders
					return;
				}
				if (!PhonebookSyncState.NumberOfContactsWasReceived)
				{
					ParsePhonebookNumberOfContacts(phonebookSearchResultResponseObject);
					PhonebookSyncState.PhonebookRootEntriesReceived();
					return;
				}

				// Replies without a pending search id (e.g. folder contents, which are requested without
				// a resultId) are not shown as search results, as before.
				this.LogDebug("Phonebook result {resultId} answers no pending search; not shown", resultId ?? "(none)");
			}
			catch (Exception ex)
			{
				this.LogError(
					"Exception in ParsePhonebookSearchResultResponse : {message}\n{stack}", ex.Message, ex.StackTrace);
				this.LogVerbose(ex, "Exception");
			}
		}

		/// <summary>
		/// Registers a handler for one command result type, called with the whole CommandResponse object.
		/// A response whose own status is an error is logged and not handled, as before.
		/// </summary>
		private void OnCommandResult(string resultName, Action<JToken, XapiMessage> handler)
		{
			_dispatcher.On("CommandResponse/" + resultName, (_, message) =>
			{
				var response = message.Root["CommandResponse"];
				if (CommandResponseFailed(response))
					return;
				handler(response, message);
			});
		}

		private bool CommandResponseFailed(JToken commandResponseToken)
		{
			var statusToken = commandResponseToken.SelectToken("status");
			var errorToken = JTokenValidInToken(statusToken, "Reason");
			if (errorToken != null)
			{
				this.LogError("Error in command response: {error}", errorToken.ToString());
				return true;
			}

			return statusToken != null && statusToken.ToString().ToLower() == "error";
		}

		private void OnPresentationStopResult(JToken commandResponseToken)
		{
			var presentationStatus = commandResponseToken.SelectToken("PresentationStopResult.status");
			if (presentationStatus != null && presentationStatus.ToString().ToLower() == "ok")
			{
				_presentationSource = 0;
				ClearLayouts();
			}
		}

		private void ParseBookingsListResultToken(JToken bookingsResponseToken)
		{
			if (bookingsResponseToken == null)
				return;

			var codecBookings = new CiscoExtendedCodecBookings.BookingsListResult();

			PopulateObjectWithToken(bookingsResponseToken, "BookingsListResult", codecBookings);

			if (codecBookings.ResultInfo.TotalRows.Value != "0")
			{
				this.LogVerbose(
					"There are {meetingCount} meetings",
					codecBookings.ResultInfo.TotalRows.Value
				);
				CodecSchedule.Meetings =
					CiscoExtendedCodecBookings.GetGenericMeetingsFromBookingResult(
						codecBookings.BookingsListResultBooking,
						_joinableCooldownSeconds
					);
			}
			else
			{
				this.LogVerbose("There are No Meetings");
				CodecSchedule.Meetings = new List<Meeting>();
			}

			Timings.Stop("bookings.list");

			// A bookings response can arrive while the timers are being stopped or recreated, so the
			// check, create and reset happen under the refresh-timer lock (and never after shutdown).
			lock (_refreshTimerLock)
			{
				if (_refreshTimersDisabled)
					return;

				if (BookingsRefreshTimer == null)
				{
					BookingsRefreshTimer = new CTimer(GetBookings, 90000, 90000);
					this.LogVerbose("BookingsRefresh Was null");
				}
				BookingsRefreshTimer.Reset(90000, 90000);
			}
		}


		private bool DeserializeResponse(string response)
		{
			try
			{
				_dispatcher.Dispatch(response);
				return true;
			}
			catch (JsonReaderException ex)
			{
				this.LogError("Json Error deserializing response from codec: {error} at line number:{lineNumber} line position:{linePosition} ({length} characters; payload logged at Debug)", ex.Message, ex.LineNumber, ex.LinePosition, response.Length);
				this.LogDebug("Response JSON: {response}", response);
				this.LogVerbose(ex, "Stack Trace: ");
				return false;
			}
			catch (Exception ex)
			{
				this.LogError("Error deserializing feedback from codec: {error} ({length} characters; payload logged at Debug)", ex.Message, response.Length);
				this.LogDebug("Response JSON: {response}", response);
				this.LogVerbose(ex, "Stack Trace: ");


				return false;
			}
		}

		private void OnDirectoryResultReturned(CodecDirectory result)
		{
			if (result == null)
			{
				return;
			}

			CurrentDirectoryResultIsNotDirectoryRoot.FireUpdate();

			// Fire event to all subscribed UIs. Isolate faulty subscribers so one bad handler
			// can't bubble an exception back into our phonebook parser or prevent other UIs from updating.
			var handlers = DirectoryResultReturned;
			if (handlers != null)
			{
				foreach (var d in handlers.GetInvocationList())
				{
					var handler = (EventHandler<DirectoryEventArgs>)d;
					try
					{
						handler(
							this,
							new DirectoryEventArgs()
							{
								Directory = result,
								DirectoryIsOnRoot = !CurrentDirectoryResultIsNotDirectoryRoot.BoolValue
							}
						);
					}
					catch (Exception ex)
					{
						this.LogError(
							"Directory subscriber threw ({subscriber}): {message}",
							handler.Method.DeclaringType != null ? handler.Method.DeclaringType.FullName : handler.Method.Name,
							ex.Message
						);
						this.LogVerbose(ex, "Directory subscriber exception");
					}
				}
			}

			PrintDirectory(result);
		}

		private void ComputeLegacyLayout()
		{
			if (EnhancedLayouts)
				return;
			_currentLegacyLayout = _legacyLayouts.FirstOrDefault(l =>
				l.Command.ToLower()
					.Equals(CodecStatus.Status.Video.Layout.LayoutFamily.Local.Value.ToLower())
			);

			if (_currentLegacyLayout != null)
				LocalLayoutFeedback.FireUpdate();
		}

		private void ComputeLegacyLayout(string layoutName)
		{
			if (EnhancedLayouts)
				return;
			_currentLegacyLayout = _legacyLayouts.FirstOrDefault(l =>
				l.Command.ToLower().Equals(layoutName.ToLower())
			);

			if (_currentLegacyLayout != null)
				LocalLayoutFeedback.FireUpdate();
		}

		private string UpdateLayoutsXSig(ICollection<CodecCommandWithLabel> layoutList)
		{
			//Debug.Console(0, this, "UPDATE LAYOUT XSIG!!!");
			var layouts = layoutList;
			var layoutIndex = 1;
			var tokenArray = new XSigToken[layouts.Count];
			if (layouts.Count == 0)
			{
				//Debug.Console(0, this, "NO LAYOUTS IN XSIG!!!");
				var clearBytes = XSigHelpers.ClearOutputs();
				return Encoding
					.GetEncoding(XSigEncoding)
					.GetString(clearBytes, 0, clearBytes.Length);
			}

			foreach (var layout in layouts)
			{
				var arrayIndex = layoutIndex - 1;
				this.LogVerbose("Layout Name : {0}", layout.Label);

				tokenArray[arrayIndex] = new XSigSerialToken(layoutIndex, layout.Label);
				layoutIndex++;
			}

			return GetXSigString(tokenArray);
		}

		private static string GetXSigString(XSigToken[] tokenArray)
		{
			string returnString;
			using (var s = new MemoryStream())
			{
				using (var tw = new XSigTokenStreamWriter(s, true))
				{
					tw.WriteXSigData(tokenArray);
				}

				var xSig = s.ToArray();

				returnString = Encoding.GetEncoding(XSigEncoding).GetString(xSig, 0, xSig.Length);
			}

			return returnString;
		}

		public void CodecPollLayouts()
		{
			EnqueueCommand(
				EnhancedLayouts
					? "xStatus Video Layout CurrentLayouts"
					: "xStatus Video Layout LayoutFamily"
			);
		}

		private void EvalutateDisconnectEvent(CiscoCodecEvents.CallDisconnect callDisconnect)
		{
			if (callDisconnect?.CallId == null)
				return;
			var tempActiveCall = ActiveCalls.FirstOrDefault(c =>
				c.Id.Equals(callDisconnect.CallId.Value)
			);

			if (tempActiveCall == null)
			{
				return;
			}

			this.LogDebug("DISCONNECT CALL {0}!", tempActiveCall.Id);

			ActiveCalls.Remove(tempActiveCall);

			ListCalls();

			SetSelfViewMode();
			// Notify of the call disconnection
			SetNewCallStatusAndFireCallStatusChange(eCodecCallStatus.Disconnected, tempActiveCall);

			GetCallHistory();
		}

		public override void ExecuteSwitch(object selector)
		{
			// Selectors from JSON arrive as long or string, not int (#121).
			if (!RoutingSelector.TryGetInput(selector, out var input))
			{
				this.LogWarning("ExecuteSwitch: selector {selector} ({type}) is not an input number; ignored",
					selector, selector?.GetType().Name ?? "null");
				return;
			}

			// A route targeting a camera-backed connector describes how a camera is physically
			// wired to this codec, not content the room wants presented. Presenting it puts the
			// camera image on the room display in place of the home screen, and (because the
			// presentation is never torn down) holds the codec out of standby. Camera connectors
			// are also typically Visibility: Never, so nothing surfaces on the touch panel to
			// show a share is running or to let anyone stop it.
			if (IsCameraConnector(input))
			{
				this.LogDebug(
					"Route to connector {input} is a camera input; not starting a presentation",
					input
				);
				return;
			}

			SelectPresentationSource(input);

			_presentationSourceKey = selector.ToString();
		}

		/// <summary>
		/// True when <paramref name="connectorId"/> is a video input this codec has a camera on.
		/// Reads the camera list the plugin already builds from xStatus Cameras (see the
		/// SourceId/DetectedConnector wiring), so it needs no extra polling.
		/// </summary>
		private bool IsCameraConnector(int connectorId)
		{
			if (connectorId <= 0)
				return false;

			// Only InputSourceType is trusted here. The camera list built from xStatus Cameras
			// is deliberately not consulted: network-attached PTZ cameras can all report the same
			// DetectedConnector (observed: two cameras both reporting connector 1), which makes it
			// wrong in both directions - it misses real camera connectors and could mark a content
			// input as a camera.
			return _cameraConnectorIds.Contains(connectorId);
		}

		public void ExecuteSwitch(
			object inputSelector,
			object outputSelector,
			eRoutingSignalType signalType
		)
		{
			ExecuteSwitch(inputSelector);
		}

		public string GetCallId()
		{
			string callId = null;

			if (ActiveCalls.Count > 1)
			{
				var lastCallIndex = ActiveCalls.Count - 1;
				callId = ActiveCalls[lastCallIndex].Id;
			}
			else if (ActiveCalls.Count == 1)
				callId = ActiveCalls[0].Id;

			return callId;
		}

		public void GetCallHistory()
		{
			EnqueueCommand("xCommand CallHistory Recents Limit: 20 Order: OccurrenceTime");
		}

		public void GetSchedule()
		{
			GetBookings(null);
		}

		public void GetBookings(object command)
		{
			Timings.Start("bookings.list");
			EnqueueCommand("xCommand Bookings List Days: 1 DayOffset: 0");
		}

		public void CheckCurrentHour(object o)
		{
			if (DateTime.Now.Hour == 2)
			{
				GetPhonebook(null);
				lock (_refreshTimerLock)
				{
					PhonebookRefreshTimer?.Reset(3600000, 3600000);
				}
			}
		}

		/// <summary>Sends the start-up search once, when it is waiting (#109).</summary>
		private void RunStartupSearch(string reason)
		{
			if (System.Threading.Interlocked.Exchange(ref _startupSearchPending, 0) == 0)
				return;
			ReplaceTimer(ref _startupSearchFallback, null);
			this.LogDebug("Sending the start-up phonebook search: {reason}", reason);
			SearchDirectory("");
		}

		public void GetPhonebook(string command)
		{
			PhonebookSyncState.CodecDisconnected();

			DirectoryRoot = new CodecDirectory();

			GetPhonebookFolders();
		}

		private void GetPhonebookFolders()
		{
			// Get Phonebook Folders (determine local/corporate from config, and set results limit)
			EnqueueCommand(
				string.Format(
					"xCommand Phonebook Search PhonebookType: {0} ContactType: Folder",
					_phonebookMode
				)
			);
		}

		private void GetPhonebookContacts()
		{
			// Get Phonebook Folders (determine local/corporate from config, and set results limit)
			EnqueueCommand(
				string.Format(
					"xCommand Phonebook Search PhonebookType: {0} ContactType: Contact Limit: {1}",
					_phonebookMode,
					_phonebookResultsLimit
				)
			);
		}

		private bool _searchInProgress;

		public void SearchDirectory(string searchString)
		{
			this.LogVerbose(
				"_phonebookAutoPopulate = {autoPopulate}, searchString = {searchString}, _lastSeached = {lastSearched}, _phonebookInitialSearch = {initialSearch}",
				_phonebookAutoPopulate ? "true" : "false",
				searchString,
				_lastSearched,
				_phonebookInitialSearch ? "true" : "false"
			);

			if (
				!_phonebookAutoPopulate
				&& searchString == _lastSearched
				&& !_phonebookInitialSearch
			)
				return;

			_searchInProgress = !string.IsNullOrEmpty(searchString);
			var tag = _requests.Begin(PhonebookSearchRequest);
			Timings.Start("phonebook.search", tag);
			StartRequestExpiryTimer();
			EnqueueCommand(
				string.Format(
					"xCommand Phonebook Search SearchString: \"{0}\" PhonebookType: {1} ContactType: Contact Limit: {2} | resultId=\"{3}\"",
					searchString,
					_phonebookMode,
					_phonebookResultsLimit,
					tag
				)
			);
			_lastSearched = searchString;
			_phonebookInitialSearch = false;
			DirectorySearchInProgress.FireUpdate();
		}

		public void GetDirectoryFolderContents(string folderId)
		{
			// Tagged so the reply is shown (#146): untagged replies are only used by the start-up
			// phonebook sync, so folder contents were logged as "answers no pending search" and dropped.
			var tag = _requests.Begin(PhonebookFolderRequest);
			StartRequestExpiryTimer();
			EnqueueCommand(
				string.Format(
					"xCommand Phonebook Search FolderId: {0} PhonebookType: {1} ContactType: Any Limit: {2} | resultId=\"{3}\"",
					folderId,
					_phonebookMode,
					_phonebookResultsLimit,
					tag
				)
			);
		}

		public void GetDirectoryParentFolderContents()
		{
			var currentDirectory = new CodecDirectory();

			if (DirectoryBrowseHistory.Count > 0)
			{
				var lastItemIndex = DirectoryBrowseHistory.Count - 1;
				var parentDirectoryContents = DirectoryBrowseHistory[lastItemIndex];

				DirectoryBrowseHistory.Remove(DirectoryBrowseHistory[lastItemIndex]);

				currentDirectory = parentDirectoryContents;
			}
			else
			{
				currentDirectory = DirectoryRoot;
			}

			OnDirectoryResultReturned(currentDirectory);
		}

		public void SetCurrentDirectoryToRoot()
		{
			DirectoryBrowseHistory.Clear();

			OnDirectoryResultReturned(DirectoryRoot);
		}

		private void PrintDirectory(CodecDirectory directory)
		{
			if (directory == null)
				return;

			foreach (var item in directory.CurrentDirectoryResults)
			{
				if (item is DirectoryFolder)
				{
					this.LogDebug("[+] {0}", item.Name);
				}
				else if (item is DirectoryContact)
				{
					this.LogDebug("{0}", item.Name);
				}
			}
		}

		public override void Dial(string number)
		{
			Timings.Start("call.dialToConnected");
			EnqueueCommand(string.Format("xCommand Dial Number: \"{0}\"", number));
		}

		public override void Dial(string number, string password)
		{
			// Cisco xCommand Dial has no password parameter; PINs are handled via WebexPinRequestHandler.
			Dial(number);
		}

		public override void Dial(Meeting meeting)
		{
			if (EndAllCallsOnMeetingJoin)
				EndAllCalls();
			foreach (Call c in meeting.Calls)
			{
				Dial(c.Number, c.Protocol, c.CallRate, c.CallType, meeting.Id);
			}
		}

		public void Dial(
			string number,
			string protocol,
			string callRate,
			string callType,
			string meetingId
		)
		{
			Timings.Start("call.dialToConnected");
			EnqueueCommand(
				string.Format(
					"xCommand Dial Number: \"{0}\" Protocol: {1} CallRate: {2} CallType: {3} BookingId: {4}",
					number,
					protocol,
					callRate,
					callType,
					meetingId
				)
			);
		}

		public override void EndCall(CodecActiveCallItem activeCall)
		{
			EnqueueCommand(string.Format("xCommand Call Disconnect CallId: {0}", activeCall.Id));
		}


		public override void EndAllCalls()
		{
			foreach (CodecActiveCallItem activeCall in ActiveCalls)
			{
				EnqueueCommand(
					string.Format("xCommand Call Disconnect CallId: {0}", activeCall.Id)
				);
			}
		}

		public override void AcceptCall(CodecActiveCallItem item)
		{
			EnqueueCommand("xCommand Call Accept");
		}

		public override void RejectCall(CodecActiveCallItem item)
		{
			EnqueueCommand("xCommand Call Reject");
		}

		#region IHasCallHold Members

		public void HoldCall(CodecActiveCallItem activeCall)
		{
			EnqueueCommand(string.Format("xCommand Call Hold CallId: {0}", activeCall.Id));
		}

		public void ResumeCall(CodecActiveCallItem activeCall)
		{
			EnqueueCommand(string.Format("xCommand Call Resume CallId: {0}", activeCall.Id));
		}

		public void ResumeAllCalls()
		{
			foreach (
				var codecActiveCallItem in ActiveCalls.Where(codecActiveCallItem =>
					codecActiveCallItem.IsOnHold
				)
			)
			{
				ResumeCall(codecActiveCallItem);
			}
		}

		#endregion

		#region IJoinCalls

		public void JoinCall(CodecActiveCallItem activeCall)
		{
			EnqueueCommand(string.Format("xCommand Call Join CallId: {0}", activeCall.Id));
		}

		public void JoinAllCalls()
		{
			StringBuilder ids = new StringBuilder();

			foreach (var call in ActiveCalls)
			{
				if (call.IsActiveCall)
				{
					ids.Append(string.Format(" CallId: {0}", call.Id));
				}
			}

			if (ids.Length > 0)
			{
				EnqueueCommand(string.Format("xCommand Call Join {0}", ids.ToString()));
			}
		}

		#endregion

		public override void SendDtmf(string s)
		{
			EnqueueCommand(
				string.Format(
					"xCommand Call DTMFSend CallId: {0} DTMFString: \"{1}\"",
					GetCallId(),
					s
				)
			);
		}

		public override void SendDtmf(string s, CodecActiveCallItem activeCall)
		{
			EnqueueCommand(
				string.Format(
					"xCommand Call DTMFSend CallId: {0} DTMFString: \"{1}\"",
					activeCall.Id,
					s
				)
			);
		}

		public void SelectPresentationSource(int source)
		{
			_desiredPresentationSource = source;

			StartSharing();
		}

		public void SetRingtoneVolume(int volume)
		{
			if (volume < 0 || volume > 100)
			{
				this.LogWarning(
					"Cannot set ringtone volume to '{volume}'. Value must be between 0 - 100",
					volume
				);
				return;
			}

			if (volume % 5 != 0)
			{
				this.LogWarning(
					"Cannot set ringtone volume to '{volume}'. Value must be between 0 - 100 and a multiple of 5",
					volume
				);
				return;
			}

			EnqueueCommand(
				string.Format("xConfiguration Audio SoundsAndAlerts RingVolume: {0}", volume)
			);
		}

		public void SelectPresentationSource1()
		{
			SelectPresentationSource(2);
		}

		public void SelectPresentationSource2()
		{
			SelectPresentationSource(3);
		}


		public override void StartSharing()
		{
			if (_desiredPresentationSource <= 0)
				return;

			// LocalRemote asks the codec to send the presentation to the far end. Out of a call
			// there is no far end, so fall back to LocalOnly rather than starting a share the
			// codec has to treat as outgoing.
			var sendingMode = IsInCall
				? PresentationStates
				: eCodecPresentationStates.LocalOnly;

			EnqueueCommand(
				string.Format(
					"xCommand Presentation Start PresentationSource: {0} SendingMode: {1}",
					_desiredPresentationSource,
					sendingMode
				)
			);
		}

		public override void StopSharing()
		{
			_desiredPresentationSource = 0;

			EnqueueCommand("xCommand Presentation Stop");
		}

		public override void PrivacyModeOn()
		{
			EnqueueCommand("xCommand Audio Microphones Mute");
		}

		public override void PrivacyModeOff()
		{
			EnqueueCommand("xCommand Audio Microphones Unmute");
		}

		public override void PrivacyModeToggle()
		{
			EnqueueCommand("xCommand Audio Microphones ToggleMute");
		}

		public override void MuteOff()
		{
			EnqueueCommand("xCommand Audio Volume Unmute");
		}

		public override void MuteOn()
		{
			EnqueueCommand("xCommand Audio Volume Mute");
		}

		public override void MuteToggle()
		{
			EnqueueCommand("xCommand Audio Volume ToggleMute");
		}

		public override void VolumeUp(bool pressRelease)
		{
			EnqueueCommand("xCommand Audio Volume Increase");
		}

		public override void VolumeDown(bool pressRelease)
		{
			EnqueueCommand("xCommand Audio Volume Decrease");
		}

		public override void SetVolume(ushort level)
		{
			var scaledLevel = CrestronEnvironment.ScaleWithLimits(level, 65535, 0, 100, 0);
			EnqueueCommand(string.Format("xCommand Audio Volume Set Level: {0}", scaledLevel));
		}

		public void VolumeSetToDefault()
		{
			EnqueueCommand("xCommand Audio Volume SetToDefault");
		}

		public override void StandbyActivate()
		{
			EnqueueCommand("xCommand Standby Activate");
		}

		public override void StandbyDeactivate()
		{
			EnqueueCommand("xCommand Standby Deactivate");
		}

		public override void LinkToApi(
			BasicTriList trilist,
			uint joinStart,
			string joinMapKey,
			EiscApiAdvanced bridge
		)
		{
			var joinMap = new CiscoCodecJoinMap(joinStart);

			var customJoins = JoinMapHelper.TryGetJoinMapAdvancedForDevice(joinMapKey);

			if (customJoins != null)
			{
				joinMap.SetCustomJoinData(customJoins);
			}

			bridge?.AddJoinMap(Key, joinMap);

			LinkVideoCodecToApi(this, trilist, joinMap);

			LinkCiscoCodecToApi(trilist, joinMap);

			WebexPinRequestHandler.LinkToApi(trilist, joinMap);

			LinkCiscoCodecWebex(trilist, joinMap);

			LinkCiscoCodecZoomConnector(trilist, joinMap);

			UIExtensionsHandler.LinkToApi(trilist, joinMap);
		}

		public void LinkCiscoCodecZoomConnector(BasicTriList trilist, CiscoCodecJoinMap joinMap)
		{
			trilist.SetStringSigAction(joinMap.ZoomMeetingId.JoinNumber, s => ZoomMeetingId = s);
			trilist.SetStringSigAction(
				joinMap.ZoomMeetingPasscode.JoinNumber,
				s => ZoomMeetingPasscode = s
			);
			trilist.SetStringSigAction(
				joinMap.ZoomMeetingCommand.JoinNumber,
				s => ZoomMeetingCommand = s
			);
			trilist.SetStringSigAction(
				joinMap.ZoomMeetingHostKey.JoinNumber,
				s => ZoomMeetingHostKey = s
			);
			trilist.SetStringSigAction(
				joinMap.ZoomMeetingReservedCode.JoinNumber,
				s => ZoomMeetingReservedCode = s
			);
			trilist.SetStringSigAction(
				joinMap.ZoomMeetingDialCode.JoinNumber,
				s => ZoomMeetingDialCode = s
			);
			trilist.SetStringSigAction(joinMap.ZoomMeetingIp.JoinNumber, s => ZoomMeetingIp = s);

			trilist.SetSigTrueAction(joinMap.ZoomMeetingDial.JoinNumber, DialZoom);

			trilist.SetSigTrueAction(
				joinMap.ZoomMeetingClear.JoinNumber,
				() =>
				{
					ZoomMeetingId = string.Empty;
					ZoomMeetingPasscode = string.Empty;
					ZoomMeetingCommand = string.Empty;
					ZoomMeetingHostKey = string.Empty;
					ZoomMeetingReservedCode = string.Empty;
					ZoomMeetingDialCode = string.Empty;
					ZoomMeetingIp = string.Empty;
				}
			);
		}

		private void LinkCiscoCodecWebex(BasicTriList trilist, CiscoCodecJoinMap joinMap)
		{
			trilist.SetStringSigAction(
				joinMap.WebexMeetingNumber.JoinNumber,
				s => WebexMeetingNumber = s
			);
			trilist.SetStringSigAction(
				joinMap.WebexMeetingRole.JoinNumber,
				s => WebexMeetingRole = s
			);
			trilist.SetStringSigAction(
				joinMap.WebexMeetingPin.JoinNumber,
				s => WebexMeetingPin = s
			);

			trilist.SetSigTrueAction(joinMap.WebexDial.JoinNumber, DialWebex);

			trilist.SetSigTrueAction(
				joinMap.WebexDialClear.JoinNumber,
				() =>
				{
					WebexMeetingNumber = string.Empty;
					WebexMeetingRole = string.Empty;
					WebexMeetingPin = string.Empty;
				}
			);
		}

		public void LinkCiscoCodecToApi(BasicTriList trilist, CiscoCodecJoinMap joinMap)
		{
			// Custom commands to codec
			trilist.SetStringSigAction(joinMap.CommandToDevice.JoinNumber, EnqueueCommand);

			var dndCodec = this as IHasDoNotDisturbMode;
			dndCodec.DoNotDisturbModeIsOnFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.ActivateDoNotDisturbMode.JoinNumber]
			);

			trilist.SetSigFalseAction(
				joinMap.ActivateDoNotDisturbMode.JoinNumber,
				dndCodec.ActivateDoNotDisturbMode
			);
			trilist.SetSigFalseAction(
				joinMap.DeactivateDoNotDisturbMode.JoinNumber,
				dndCodec.DeactivateDoNotDisturbMode
			);
			trilist.SetSigFalseAction(
				joinMap.ToggleDoNotDisturbMode.JoinNumber,
				dndCodec.ToggleDoNotDisturbMode
			);
			trilist.SetSigFalseAction(joinMap.CameraPresetRecall.JoinNumber, CiscoRoomPresetRecall);

			trilist.SetSigFalseAction(
				joinMap.DialActiveMeeting.JoinNumber,
				() =>
				{
					if (_currentMeeting == null)
						return;
					this.LogDebug(
						"Active Meeting Selected  > _Id: {id}, Title: {title}",
						_currentMeeting.Id,
						_currentMeeting.Title
					);
					Dial(_currentMeeting);
				}
			);

			var halfwakeCodec = this as IHasHalfWakeMode;
			halfwakeCodec.StandbyIsOnFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.ActivateStandby.JoinNumber]
			);
			halfwakeCodec.StandbyIsOnFeedback.LinkComplementInputSig(
				trilist.BooleanInput[joinMap.DeactivateStandby.JoinNumber]
			);
			halfwakeCodec.HalfWakeModeIsOnFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.ActivateHalfWakeMode.JoinNumber]
			);
			halfwakeCodec.EnteringStandbyModeFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.EnteringStandbyMode.JoinNumber]
			);

			trilist.SetSigFalseAction(
				joinMap.ActivateStandby.JoinNumber,
				halfwakeCodec.StandbyActivate
			);
			trilist.SetSigFalseAction(
				joinMap.DeactivateStandby.JoinNumber,
				halfwakeCodec.StandbyDeactivate
			);
			trilist.SetSigFalseAction(
				joinMap.ActivateHalfWakeMode.JoinNumber,
				halfwakeCodec.HalfwakeActivate
			);

			CameraTrackingCapabilitiesChanged += (sender, args) =>
			{
				switch (CameraTrackingCapabilities)
				{
					case eCameraTrackingCapabilities.None:
						{
							trilist.SetBool(joinMap.SpeakerTrackAvailable.JoinNumber, false);
							trilist.SetBool(joinMap.PresenterTrackAvailable.JoinNumber, false);
							trilist.SetBool(joinMap.CameraSupportsAutoMode.JoinNumber, false);
							break;
						}
					case eCameraTrackingCapabilities.PresenterTrack:
						{
							trilist.SetBool(joinMap.SpeakerTrackAvailable.JoinNumber, false);
							trilist.SetBool(joinMap.PresenterTrackAvailable.JoinNumber, true);
							trilist.SetBool(joinMap.CameraSupportsAutoMode.JoinNumber, true);
							break;
						}
					case eCameraTrackingCapabilities.SpeakerTrack:
						{
							trilist.SetBool(joinMap.SpeakerTrackAvailable.JoinNumber, true);
							trilist.SetBool(joinMap.PresenterTrackAvailable.JoinNumber, false);
							trilist.SetBool(joinMap.CameraSupportsAutoMode.JoinNumber, true);
							break;
						}
					case eCameraTrackingCapabilities.Both:
						{
							trilist.SetBool(joinMap.SpeakerTrackAvailable.JoinNumber, true);
							trilist.SetBool(joinMap.PresenterTrackAvailable.JoinNumber, true);
							trilist.SetBool(joinMap.CameraSupportsAutoMode.JoinNumber, true);
							break;
						}
				}
			};

			AvailableLayoutsChanged += (sender, args) =>
			{
				var layouts = args.AvailableLayouts;

				this.LogDebug("There are {count} layouts", layouts.Count);

				var clearBytes = XSigHelpers.ClearOutputs();

				trilist.SetString(
					joinMap.AvailableLayoutsFb.JoinNumber,
					Encoding.GetEncoding(XSigEncoding).GetString(clearBytes, 0, clearBytes.Length)
				);

				var availableLayoutsXSig = UpdateLayoutsXSig(layouts);

				trilist.SetString(joinMap.AvailableLayoutsFb.JoinNumber, availableLayoutsXSig);
			};

			CurrentLayoutChanged += (sender, args) =>
			{
				var currentLayout = args.CurrentLayout;

				this.LogVerbose(
					"CurrentLayout == {layout}",
					currentLayout == string.Empty ? "None" : currentLayout
				);

				trilist.SetString(joinMap.CurrentLayoutStringFb.JoinNumber, currentLayout);
			};

			CodecInfoChanged += (sender, args) =>
			{
				if (args.InfoChangeType == eCodecInfoChangeType.Unknown)
					return;
				switch (args.InfoChangeType)
				{
					case eCodecInfoChangeType.Network:
						trilist.SetString(joinMap.DeviceIpAddresss.JoinNumber, args.IpAddress);
						break;
					case eCodecInfoChangeType.Sip:
						trilist.SetString(joinMap.SipPhoneNumber.JoinNumber, args.SipPhoneNumber);
						trilist.SetString(joinMap.SipUri.JoinNumber, args.SipUri);
						break;
					case eCodecInfoChangeType.H323:
						trilist.SetString(joinMap.E164Alias.JoinNumber, args.E164Alias);
						trilist.SetString(joinMap.H323Id.JoinNumber, args.H323Id);
						break;
					case eCodecInfoChangeType.Multisite:
						trilist.SetBool(
							joinMap.MultiSiteOptionIsEnabled.JoinNumber,
							args.MultiSiteOptionIsEnabled
						);
						break;
					case eCodecInfoChangeType.AutoAnswer:
						trilist.SetBool(
							joinMap.AutoAnswerEnabled.JoinNumber,
							args.AutoAnswerEnabled
						);
						break;
				}
			};

			AvailableLayoutsFeedback.LinkInputSig(
				trilist.StringInput[joinMap.AvailableLayoutsFb.JoinNumber]
			);

			trilist.SetStringSigAction(joinMap.SelectLayout.JoinNumber, LayoutSet);

			trilist.SetSigTrueAction(joinMap.ResumeAllCalls.JoinNumber, ResumeAllCalls);

			// Ringtone volume
			trilist.SetUShortSigAction(
				joinMap.RingtoneVolume.JoinNumber,
				(u) => SetRingtoneVolume(u)
			);
			RingtoneVolumeFeedback.LinkInputSig(
				trilist.UShortInput[joinMap.RingtoneVolume.JoinNumber]
			);

			// Presentation SourceValueProperty
			trilist.SetUShortSigAction(
				joinMap.PresentationSource.JoinNumber,
				(u) => SelectPresentationSource(u)
			);
			PresentationSourceFeedback.LinkInputSig(
				trilist.UShortInput[joinMap.PresentationSource.JoinNumber]
			);
			ContentInputActiveFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.SourceShareStart.JoinNumber]
			);
			ContentInputActiveFeedback.LinkComplementInputSig(
				trilist.BooleanInput[joinMap.SourceShareEnd.JoinNumber]
			);

			trilist.SetSigTrueAction(
				joinMap.PresentationLocalOnly.JoinNumber,
				SetPresentationLocalOnly
			);
			trilist.SetSigTrueAction(
				joinMap.PresentationLocalRemote.JoinNumber,
				SetPresentationLocalRemote
			);
			trilist.SetSigTrueAction(
				joinMap.PresentationLocalRemoteToggle.JoinNumber,
				SetPresentationLocalRemoteToggle
			);

			PresentationViewDefaultFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationViewDefault.JoinNumber]
			);
			PresentationViewMinimizedFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationViewMinimized.JoinNumber]
			);
			PresentationViewMaximizedFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationViewMaximized.JoinNumber]
			);

			trilist.SetSigTrueAction(
				joinMap.PresentationViewDefault.JoinNumber,
				PresentationViewDefaultSet
			);
			trilist.SetSigTrueAction(
				joinMap.PresentationViewMinimized.JoinNumber,
				PresentationViewMinimizedzedSet
			);
			trilist.SetSigTrueAction(
				joinMap.PresentationViewMaximized.JoinNumber,
				PresentationViewMaximizedSet
			);

			PresentationSendingLocalOnlyFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationLocalOnly.JoinNumber]
			);
			PresentationSendingLocalRemoteFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationLocalRemote.JoinNumber]
			);

			//PresenterTrackAvailableFeedback.LinkInputSig(trilist.BooleanInput[joinMap.PresenterTrackEnabled.JoinNumber]);

			PresenterTrackStatusOffFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresenterTrackOff.JoinNumber]
			);
			PresenterTrackStatusFollowFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresenterTrackFollow.JoinNumber]
			);
			PresenterTrackStatusBackgroundFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresenterTrackBackground.JoinNumber]
			);
			PresenterTrackStatusPersistentFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresenterTrackPersistent.JoinNumber]
			);

			trilist.SetSigTrueAction(joinMap.PresenterTrackOff.JoinNumber, PresenterTrackOff);
			trilist.SetSigTrueAction(joinMap.PresenterTrackFollow.JoinNumber, PresenterTrackFollow);
			trilist.SetSigTrueAction(
				joinMap.PresenterTrackBackground.JoinNumber,
				PresenterTrackBackground
			);
			trilist.SetSigTrueAction(
				joinMap.PresenterTrackPersistent.JoinNumber,
				PresenterTrackPersistent
			);

			SpeakerTrackStatusOnFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.SpeakerTrackOn.JoinNumber]
			);
			SpeakerTrackStatusOnFeedback.LinkComplementInputSig(
				trilist.BooleanInput[joinMap.SpeakerTrackOff.JoinNumber]
			);

			trilist.SetSigTrueAction(joinMap.SpeakerTrackOn.JoinNumber, SpeakerTrackOn);
			trilist.SetSigTrueAction(joinMap.SpeakerTrackOff.JoinNumber, SpeakerTrackOff);
			trilist.SetSigTrueAction(
				joinMap.SpeakerTrackToggle.JoinNumber,
				() =>
				{
					if (SpeakerTrackStatusOnFeedback.BoolValue)
					{
						SpeakerTrackOff();
					}
					else
					{
						SpeakerTrackOn();
					}
				}
			);

			DirectorySearchInProgress.LinkInputSig(
				trilist.BooleanInput[joinMap.DirectorySearchBusy.JoinNumber]
			);
			PresentationActiveFeedback.LinkInputSig(
				trilist.BooleanInput[joinMap.PresentationActive.JoinNumber]
			);

			CodecSchedule.MeetingEventChange += (sender, args) =>
			{
				if (args.ChangeType != eMeetingEventChangeType.Unknown)
				{
					UpdateMeetingsListEnhanced(this, trilist, joinMap);
				}
			};

			MinuteChanged += (sender, args) =>
			{
				if (args.EventTime == DateTime.MinValue)
					return;
				_scheduleCheckLast = args.EventTime;
				UpdateMeetingsListEnhanced(this, trilist, joinMap);
			};
		}

		private void UpdateMeetingsListEnhanced(
			IHasScheduleAwareness codec,
			BasicTriList trilist,
			CiscoCodecJoinMap joinMap
		)
		{
			var currentTime = DateTime.Now;
			const string boilerplate1 = "Available for ";
			const string boilerplate2 = "Next meeting in ";

			_currentMeetings = codec
				.CodecSchedule.Meetings.Where(m =>
					m.StartTime >= currentTime || m.EndTime >= currentTime
				)
				.ToList();

			trilist.SetUshort(joinMap.MeetingCount.JoinNumber, (ushort)_currentMeetings.Count);

			if (_currentMeetings.Count == 0)
			{
				trilist.SetBool(joinMap.CodecAvailable.JoinNumber, true);
				trilist.SetBool(joinMap.CodecMeetingBannerActive.JoinNumber, false);
				trilist.SetBool(joinMap.CodecMeetingBannerWarning.JoinNumber, false);
				trilist.SetString(
					joinMap.AvailableTimeRemaining.JoinNumber,
					boilerplate1 + "the rest of the day."
				);
				trilist.SetString(joinMap.TimeToNextMeeting.JoinNumber, "No Meetings Scheduled");
				trilist.SetString(
					joinMap.ActiveMeetingDataXSig.JoinNumber,
					UpdateActiveMeetingXSig(null)
				);
				trilist.SetUshort(joinMap.TotalMinutesUntilMeeting.JoinNumber, 0);
				trilist.SetUshort(joinMap.HoursUntilMeeting.JoinNumber, 0);
				trilist.SetUshort(joinMap.MinutesUntilMeeting.JoinNumber, 0);
				return;
			}

			var upcomingMeeting = _currentMeetings.FirstOrDefault(x =>
				x.StartTime >= currentTime && x.EndTime >= currentTime
			);
			var currentMeeting = _currentMeetings.FirstOrDefault(x =>
				x.StartTime - x.MeetingWarningMinutes <= currentTime && x.EndTime >= currentTime
			);
			var warningBanner =
				upcomingMeeting != null
				&& upcomingMeeting.StartTime - currentTime <= upcomingMeeting.MeetingWarningMinutes;

			_currentMeeting = currentMeeting;
			trilist.SetBool(joinMap.CodecAvailable.JoinNumber, currentMeeting == null);
			trilist.SetBool(
				joinMap.CodecMeetingBannerActive.JoinNumber,
				currentMeeting != null && currentMeeting.Joinable
			);
			trilist.SetBool(joinMap.CodecMeetingBannerWarning.JoinNumber, warningBanner);
			var availabilityMessage = string.Empty;
			var nextMeetingMessage = string.Empty;

			double totalMinutesRemainingAvailable = 0;
			var hoursRemainingAvailable = 0;
			var minutesRemainingAvailable = 0;

			if (upcomingMeeting != null)
			{
				this.LogDebug("Upcoming Meeting StartTime = {0}", upcomingMeeting.StartTime.ToString());
				this.LogDebug("Upcoming Meeting EndTime = {0}", upcomingMeeting.EndTime.ToString());
				var timeRemainingAvailable = upcomingMeeting.StartTime - currentTime;
				hoursRemainingAvailable = timeRemainingAvailable.Hours;
				minutesRemainingAvailable = timeRemainingAvailable.Minutes;
				totalMinutesRemainingAvailable = timeRemainingAvailable.TotalMinutes;
				var hoursPlural = hoursRemainingAvailable > 1;
				var hoursPresent = hoursRemainingAvailable > 0;
				var minutesPlural = minutesRemainingAvailable > 1;
				var minutesPresent = minutesRemainingAvailable > 0;
				var hourString = string.Format(
					"{0} {1}",
					hoursRemainingAvailable,
					hoursPlural ? "hours" : "hour"
				);
				var minuteString = string.Format(
					"{0}{1} {2}",
					hoursPresent ? " and " : string.Empty,
					minutesRemainingAvailable,
					minutesPlural ? "minutes" : "minute"
				);
				var messageBase = string.Format(
					"{0}{1}",
					hoursPresent ? hourString : string.Empty,
					minutesPresent ? minuteString : string.Empty
				);

				if (totalMinutesRemainingAvailable > 0)
				{
					availabilityMessage = string.Format("{0}{1}.", boilerplate1, messageBase);
					nextMeetingMessage = string.Format("{0}{1}.", boilerplate2, messageBase);
				}
				else
				{
					availabilityMessage = "Unavailable";
					nextMeetingMessage = "Next meeting starts soon.";
				}
			}

			trilist.SetString(
				joinMap.ActiveMeetingDataXSig.JoinNumber,
				UpdateActiveMeetingXSig(currentMeeting)
			);
			trilist.SetUshort(
				joinMap.TotalMinutesUntilMeeting.JoinNumber,
				(ushort)(totalMinutesRemainingAvailable > 0 ? totalMinutesRemainingAvailable : 0)
			);
			trilist.SetUshort(
				joinMap.HoursUntilMeeting.JoinNumber,
				(ushort)hoursRemainingAvailable
			);
			trilist.SetUshort(
				joinMap.MinutesUntilMeeting.JoinNumber,
				(ushort)minutesRemainingAvailable
			);
			trilist.SetString(joinMap.AvailableTimeRemaining.JoinNumber, availabilityMessage);
			trilist.SetString(joinMap.TimeToNextMeeting.JoinNumber, nextMeetingMessage);
		}

		public void SetPresentationLocalOnly()
		{
			PresentationStates = eCodecPresentationStates.LocalOnly;
			if (_presentationActive)
				StartSharing();
			else
				FirePresentationSendingModeFeedback();
		}

		public void SetPresentationLocalRemote()
		{
			PresentationStates = eCodecPresentationStates.LocalRemote;
			if (_presentationActive)
				StartSharing();
			else
				FirePresentationSendingModeFeedback();
		}

		// Out of a presentation the feedbacks show the selected mode (#40).
		private void FirePresentationSendingModeFeedback()
		{
			PresentationSendingLocalOnlyFeedback.FireUpdate();
			PresentationSendingLocalRemoteFeedback.FireUpdate();
		}

		public void SetPresentationLocalRemoteToggle()
		{
			if (PresentationStates == eCodecPresentationStates.LocalRemote)
			{
				SetPresentationLocalOnly();
				return;
			}
			SetPresentationLocalRemote();
		}

		public void Reboot()
		{
			EnqueueCommand("xCommand SystemUnit Boot Action: Restart");
		}

		private void SetSelfViewMode()
		{
			if (!IsInCall)
			{
				SelfViewModeOff();
			}
			else
			{
				if (ShowSelfViewByDefault)
					SelfViewModeOn();
				else
					SelfViewModeOff();
			}
		}

		private void OnAvailableLayoutsChanged(List<CodecCommandWithLabel> availableLayouts)
		{
			if (availableLayouts == null)
				return;
			var handler = AvailableLayoutsChanged;
			if (handler == null)
				return;
			handler(
				this,
				new AvailableLayoutsChangedEventArgs() { AvailableLayouts = availableLayouts }
			);
		}

		/// <summary>
		/// Sets CameraTrackingCapabilities and SupportsCameraAutoMode from the parsed availability and
		/// raises CameraTrackingCapabilitiesChanged when they change (#117).
		/// </summary>
		private void UpdateCameraTrackingCapabilities()
		{
			var args = new CameraTrackingCapabilitiesArgs(SpeakerTrackAvailability, PresenterTrackAvailability);
			if (args.CameraTrackingCapabilites == CameraTrackingCapabilities)
				return;

			CameraTrackingCapabilities = args.CameraTrackingCapabilites;
			SupportsCameraAutoMode = CameraTrackingCapabilities != eCameraTrackingCapabilities.None;
			this.LogInformation("Camera tracking capabilities: {capabilities}", CameraTrackingCapabilities);

			CameraTrackingCapabilitiesChanged?.Invoke(this, args);
		}

		private void OnCurrentLayoutChanged(string currentLayout)
		{
			if (string.IsNullOrEmpty(currentLayout))
				return;
			var handler = CurrentLayoutChanged;
			if (handler == null)
				return;
			handler(this, new CurrentLayoutChangedEventArgs() { CurrentLayout = currentLayout });
		}

		public void SelfViewModeOn()
		{
			EnqueueCommand("xCommand Video Selfview Set Mode: On");
		}

		public void SelfViewModeOnForMonitor(string monitorRole, bool fullScreen)
		{
			EnqueueCommand($"xCommand Video Selfview Set Mode: On OnMonitorRole: {monitorRole} FullscreenMode: {(fullScreen ? "On" : "Off")}");
		}

		public void SelfViewModeOff()
		{
			var monitorRole = config.SelfViewDefaultMonitorRole != null ?
				$" MonitorRole: {config.SelfViewDefaultMonitorRole}" : string.Empty;
			EnqueueCommand($"xCommand Video Selfview Set Mode: Off{monitorRole}");
		}

		public void SelfViewModeToggle()
		{
			var mode = string.Empty;

			mode = CodecStatus.Status.Video.Selfview.SelfViewMode.BoolValue ? "Off" : "On";

			EnqueueCommand(string.Format("xCommand Video Selfview Set Mode: {0}", mode));
		}

		public void SelfviewPipPositionSet(CodecCommandWithLabel position)
		{
			EnqueueCommand(
				string.Format(
					"xCommand Video Selfview Set Mode: On PIPPosition: {0}",
					position.Command
				)
			);
		}

		public void SelfviewPipPositionToggle()
		{
			if (_currentSelfviewPipPosition != null)
			{
				var nextPipPositionIndex =
					SelfviewPipPositions.IndexOf(_currentSelfviewPipPosition) + 1;

				if (nextPipPositionIndex >= SelfviewPipPositions.Count)
					// Check if we need to loop back to the first item in the list
					nextPipPositionIndex = 0;

				SelfviewPipPositionSet(SelfviewPipPositions[nextPipPositionIndex]);
			}
		}

		public void LayoutSet(CodecCommandWithLabel layout)
		{
			if (layout == null)
			{
				this.LogWarning("Unable to Recall Layout - Null CodecCommandWithLabel Object Sent");
				return;
			}
			EnqueueCommand(
				string.Format("xCommand Video Layout SetLayout LayoutName: \"{0}\"", layout.Command)
			);
			if (!EnhancedLayouts)
			{
				OnCurrentLayoutChanged(layout.Label);
			}
		}

		public void LayoutSet(string layout)
		{
			if (string.IsNullOrEmpty(layout))
			{
				this.LogWarning("Unable to Recall Layout - Null string Sent");
				return;
			}
			EnqueueCommand(
				string.Format("xCommand Video Layout SetLayout LayoutName: \"{0}\"", layout)
			);

			if (!EnhancedLayouts)
			{
				OnCurrentLayoutChanged(layout);
			}
		}

		public void LocalLayoutToggle()
		{
			if (CurrentLayout == null)
				return;
			var nextLocalLayoutIndex =
				AvailableLayouts.IndexOf(
					AvailableLayouts.FirstOrDefault(l => l.Label.Equals(CurrentLayout))
				) + 1;

			if (nextLocalLayoutIndex >= AvailableLayouts.Count)
				// Check if we need to loop back to the first item in the list
				nextLocalLayoutIndex = 0;
			if (AvailableLayouts[nextLocalLayoutIndex] == null)
				return;
			LayoutSet(AvailableLayouts[nextLocalLayoutIndex]);
		}

		public void LocalLayoutToggleSingleProminent()
		{
			if (string.IsNullOrEmpty(CurrentLayout))
				return;
			if (CurrentLayout != "Prominent")
				LayoutSet(AvailableLayouts.FirstOrDefault(l => l.Label.Equals("Prominent")));
			else
				LayoutSet(AvailableLayouts.FirstOrDefault(l => l.Label.Equals("Single")));
		}

		public void MinMaxLayoutToggle()
		{
			if (PresentationViewMaximizedFeedback.BoolValue)
			{
				PresentationViewMinimizedzedSet();
				return;
			}
			PresentationViewMaximizedSet();
		}

		public void PresentationViewDefaultSet()
		{
			_currentPresentationView = "Default";

			EnqueueCommand(
				string.Format(
					"xCommand Video PresentationView Set View: {0}",
					_currentPresentationView
				)
			);
			PresentationViewFeedbackGroup.FireUpdate();
		}

		public void PresentationViewMinimizedzedSet()
		{
			_currentPresentationView = "Minimized";

			EnqueueCommand(
				string.Format(
					"xCommand Video PresentationView Set View: {0}",
					_currentPresentationView
				)
			);
			PresentationViewFeedbackGroup.FireUpdate();
		}

		public void PresentationViewMaximizedSet()
		{
			_currentPresentationView = "Maximized";

			EnqueueCommand(
				string.Format(
					"xCommand Video PresentationView Set View: {0}",
					_currentPresentationView
				)
			);
			PresentationViewFeedbackGroup.FireUpdate();
		}

		private void ComputeSelfviewPipStatus()
		{
			_currentSelfviewPipPosition = SelfviewPipPositions.FirstOrDefault(p =>
				p.Command.ToLower()
					.Equals(CodecStatus.Status.Video.Selfview.PipPosition.Value.ToLower())
			);

			if (_currentSelfviewPipPosition != null)
				SelfviewIsOnFeedback.FireUpdate();
		}

		public void RemoveCallHistoryEntry(CodecCallHistory.CallHistoryEntry entry)
		{
			// A recents entry groups consecutive calls to the same number, so delete them all (#5). The
			// parameter is DeleteConsecutiveDuplicates; AcknowledgeConsecutiveDuplicates belongs to
			// AcknowledgeMissedCall, and the codec rejected every delete with a ParameterError.
			EnqueueCommand(
				string.Format(
					"xCommand CallHistory DeleteEntry CallHistoryId: {0} DeleteConsecutiveDuplicates: True",
					entry.OccurrenceHistoryId
				)
			);
		}

		private void OnCallHistoryDeleteEntryResult(JToken response)
		{
			// The codec reports a rejected delete inside the result, which CommandResponseFailed doesn't see.
			var status = (string)response.SelectToken("CallHistoryDeleteEntryResult.status");
			if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
			{
				this.LogWarning("The codec did not delete the call history entry: {status}", status ?? "no status");
				return;
			}

			GetCallHistory();
		}

		private void OnExtensionsSetResult(JToken response)
		{
			// The codec reports a rejected panel set inside the result and saves none of the panels,
			// so the Navigator shows no custom controls (#177).
			if (ExtensionsResultIsOk(response, "ExtensionsSetResult", out var status, out var reason))
				return;

			this.LogError("The codec rejected the UI Extensions panels: {status}. Reason: {reason}", status, reason);
		}

		// Panel Save and Panel Remove are used when the extensions' updateMode is "save" (#223). The codec
		// names these replies without the Extensions prefix (RoomOS 27.2).
		private void OnExtensionsPanelSaveResult(JToken response)
		{
			if (ExtensionsResultIsOk(response, "PanelSaveResult", out var status, out var reason))
				return;

			this.LogError("The codec rejected a UI Extensions panel: {status}. Reason: {reason}", status, reason);
		}

		private void OnExtensionsPanelRemoveResult(JToken response)
		{
			if (ExtensionsResultIsOk(response, "PanelRemoveResult", out var status, out var reason))
				return;

			// RoomOS 27.2 answers OK even when the panel does not exist, so anything else is a real failure.
			this.LogError("The codec did not remove the Classroom panel: {status}. Reason: {reason}", status, reason);
		}

		private static bool ExtensionsResultIsOk(JToken response, string resultName, out string status, out string reason)
		{
			var result = response.SelectToken(resultName);
			status = (string)result?.SelectToken("status") ?? "no status";
			reason = result?.SelectToken("Reason.Value")?.ToString()
				?? result?.SelectToken("Reason")?.ToString()
				?? "Unknown";
			return string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase);
		}

		#region IHasCameraSpeakerTrack

		public void CameraAutoModeToggle()
		{
			if (!CameraAutoModeIsOnFeedback.BoolValue)
			{
				CameraAutoModeOn();
				return;
			}
			CameraAutoModeOff();
		}

		public void CameraAutoModeOn()
		{
			switch (CameraTrackingCapabilities)
			{
				case eCameraTrackingCapabilities.None:
					{
						this.LogInformation("Camera Auto Mode Unavailable");
						break;
					}
				case eCameraTrackingCapabilities.PresenterTrack:
					{
						PresenterTrackFollow();
						break;
					}
				case eCameraTrackingCapabilities.SpeakerTrack:
					{
						SpeakerTrackOn();
						break;
					}
				case eCameraTrackingCapabilities.Both:
					{
						if (PreferredTrackingMode == eCameraTrackingCapabilities.SpeakerTrack)
						{
							SpeakerTrackOn();
							break;
						}
						PresenterTrackFollow();
						break;
					}
			}
		}

		public void CameraAutoModeOff()
		{
			switch (CameraTrackingCapabilities)
			{
				case eCameraTrackingCapabilities.None:
					{
						this.LogInformation("Camera Auto Mode Unavailable");
						break;
					}
				case eCameraTrackingCapabilities.PresenterTrack:
					{
						PresenterTrackOff();
						break;
					}
				case eCameraTrackingCapabilities.SpeakerTrack:
					{
						SpeakerTrackOff();
						break;
					}
				case eCameraTrackingCapabilities.Both:
					{
						if (PreferredTrackingMode == eCameraTrackingCapabilities.SpeakerTrack)
						{
							SpeakerTrackOff();
							break;
						}
						PresenterTrackOff();
						break;
					}
			}
		}

		public void SpeakerTrackOn()
		{
			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras SpeakerTrack Activate");
		}

		public void SpeakerTrackOff()
		{
			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras SpeakerTrack Deactivate");
		}

		#endregion

		public void PresenterTrackOff()
		{
			if (!PresenterTrackAvailability)
			{
				this.LogInformation("Presenter Track is Unavailable on this Codec");
				return;
			}
			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras PresenterTrack Set Mode: Off");
		}

		public void PresenterTrackFollow()
		{
			if (!PresenterTrackAvailability)
			{
				this.LogInformation("Presenter Track is Unavailable on this Codec");
				return;
			}
			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras PresenterTrack Set Mode: Follow");
		}

		public void PresenterTrackBackground()
		{
			if (!PresenterTrackAvailability)
			{
				this.LogInformation("Presenter Track is Unavailable on this Codec");
				return;
			}

			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras PresenterTrack Set Mode: Background");
		}

		public void PresenterTrackPersistent()
		{
			if (!PresenterTrackAvailability)
			{
				this.LogInformation("Presenter Track is Unavailable on this Codec");
				return;
			}
			if (CameraIsOffFeedback.BoolValue)
			{
				CameraMuteOff();
			}

			EnqueueCommand("xCommand Cameras PresenterTrack Set Mode: Persistent");
		}

		/// <summary>
		/// Sets each Cisco camera device online or offline from the status camera list. The camera's
		/// status arrives in the full xStatus, before the devices exist, so the connect handling in
		/// ParseStatusObject had no device to update and camera1 stayed offline (#153).
		/// </summary>
		private void SetCameraOnlineStatusFromStatus()
		{
			var cameraList = CodecStatus.Status.Cameras.CameraList;
			foreach (var camera in Cameras.OfType<CiscoCamera>())
			{
				var status = cameraList.FirstOrDefault(c => c.CameraId == camera.CameraId.ToString());
				var online = string.Equals(status?.Connected?.Value, "True", StringComparison.OrdinalIgnoreCase);
				camera.SetOnlineStatus(online);
				// Same reason for the binding state (#188): reports before the device existed had no device to set.
				camera.SetBindingState(CameraBinding.Evaluate(status?.Connected?.Value, status?.DetectedConnector?.Value));
				this.LogDebug("Camera {key} (id {id}) online: {online} binding: {binding}",
					camera.Key, camera.CameraId, online, camera.BindingState);
			}
		}

		private void SetUpCameras(List<CameraInfo> cameraInfo)
		{
			// Add the internal camera
			Cameras = new List<IHasCameraControls>();

			var camCount = cameraInfo.Count;
			this.LogDebug("Setting up cameras from info: {info}",
				JsonConvert.SerializeObject(cameraInfo, Formatting.Indented));

			// No reported cameras: fall back to the integrated camera
			if (camCount == 0)
			{
				AddFallbackCamera(null);
			}
			else
			{
				if (CodecStatus.Status.Cameras.CameraList == null)
					return;
				foreach (var item in CodecStatus.Status.Cameras.CameraList)
				{
					var cam = item;
					var connectedValue = cam.Connected?.Value;
					if (connectedValue != null && connectedValue.Equals("false", StringComparison.OrdinalIgnoreCase))
					{
						this.LogDebug("Camera {id} is Disconnected", cam.CameraId);
						continue;
					}
					this.LogDebug("Camera {id} is Connected", cam.CameraId);

					var camId = uint.Parse(item.CameraId);
					var camInfo = cameraInfo.FirstOrDefault(c => c.CameraNumber == camId);
					var name = string.Format("Camera {0}", camId);
					var sourceId =
						(camInfo != null && camInfo.SourceId > 0) ? (uint)camInfo.SourceId : camId;
					if (camInfo != null)
					{
						name = camInfo.Name;
					}

					var existingCameras = DeviceManager.AllDevices.OfType<CiscoCamera>();

					var itemSerial = item.SerialNumber?.Value;
					var existingCamera = !string.IsNullOrEmpty(itemSerial)
						? existingCameras.FirstOrDefault(c => c.SerialNumber == itemSerial)
						: null;

					// Fallback: match by camera ID if serial not available
					if (existingCamera == null)
					{
						existingCamera = existingCameras.FirstOrDefault(c => c.CameraId == camId && c.ParentCodec?.Key == Key);
					}

					if (existingCamera != null)
					{
						existingCamera.SetParentCodec(this);
						if (uint.TryParse(item.CameraId, out var id))
						{
							existingCamera.SetCameraId(Convert.ToUInt16(id));
						}

						if (Cameras.Contains(existingCamera))
						{
							this.LogDebug("Camera {id} already exists in camera list, skipping add", existingCamera.CameraId);
						}
						else
						{
							this.LogDebug("Adding existing camera to camera list: {key}", existingCamera.Key);
							Cameras.Add(existingCamera);
						}

						continue;
					}

					// if there's a serial number in this response, but no existing camera with a matching serial number
					// create a new camera and add it to the Cameras collection
					if (!string.IsNullOrEmpty(itemSerial))
					{
						this.LogInformation(
							"Camera with Serial Number {serial} is connected but not found in existing devices. Adding new camera.",
							item.SerialNumber.Value
						);
						var key = string.Format("{0}-camera{1}", Key, camId);
						var camera = new CiscoCamera(key, name, this, camId, sourceId);

						if (cam.Capabilities != null)
						{
							camera.SetCapabilites(cam.Capabilities.Options.Value);
						}

						this.LogDebug("Adding Camera {id}", camera.CameraId);
						Cameras.Add(camera);
					}

					// can't add devices to DeviceManager after activation. commenting out
					// if (existingCamera == null)
					// {
					// 	DeviceManager.AddDevice(camera);
					// }
				}

				// No reported camera matched a camera device or had a serial number to create one from
				if (Cameras.Count == 0)
				{
					AddFallbackCamera(cameraInfo[0]);
				}
			}

			// Add the far end camera
			var farEndCamera = new CiscoFarEndCamera(Key + "-cameraFar", "Far End", this);
			this.LogDebug("Adding camera to camera list: {key}", farEndCamera.Key);

			Cameras.Add(farEndCamera);

			var existingFarEndCamera = DeviceManager.GetDeviceForKey(farEndCamera.Key);

			if (existingFarEndCamera == null)
			{
				DeviceManager.AddDevice(farEndCamera);
			}

			SelectedCameraFeedback = new StringFeedback(() => SelectedCamera.Key);

			ControllingFarEndCameraFeedback = new BoolFeedback(
				() => SelectedCamera is IAmFarEndCamera
			);

			NearEndPresets = new List<CodecRoomPreset>(15);

			FarEndRoomPresets = new List<CodecRoomPreset>(15);

			// Add the far end presets
			for (var i = 1; i <= FarEndRoomPresets.Capacity; i++)
			{
				var label = string.Format("Far End Preset {0}", i);
				FarEndRoomPresets.Add(new CodecRoomPreset(i, label, true, false));
			}

			SelectedCamera = Cameras.First();
			SetCameraOnlineStatusFromStatus();
			SelectCamera(SelectedCamera.Key); // call the method to select the camera and ensure the feedbacks get updated.

			if (NearEndPresets != null)
			{
				CodecRoomPresetsListHasChanged?.Invoke(this, EventArgs.Empty);
			}
		}

		/// <summary>
		/// Adds a near-end camera for the first reported camera, or for the integrated camera 1 when
		/// <paramref name="info"/> is null.
		/// </summary>
		private void AddFallbackCamera(CameraInfo info)
		{
			var (cameraId, sourceId) = FallbackCamera.Resolve(info?.CameraNumber, info?.SourceId ?? 0);
			var camera = new CiscoCamera(
				string.Format("{0}-camera{1}", Key, cameraId),
				"Near End",
				this,
				cameraId,
				sourceId
			);

			// Try to get the capabilities from the codec
			var status = CodecStatus.Status.Cameras.CameraList?.FirstOrDefault(c =>
				c != null && c.CameraId == cameraId.ToString(CultureInfo.InvariantCulture)
			);
			if (status?.Capabilities != null)
			{
				camera.SetCapabilites(status.Capabilities.Options.Value);
			}

			Cameras.Add(camera);
			this.LogDebug("Adding camera to camera list: {key} (id {id}, source {sourceId})", camera.Key, cameraId, sourceId);

			if (DeviceManager.GetDeviceForKey(camera.Key) == null)
			{
				DeviceManager.AddDevice(camera);
			}
		}

		private void SetUpCamerasFromConfig(List<CameraInfo> cameraInfo)
		{
			if (cameraInfo == null)
				throw new ArgumentNullException("cameraInfo");

			// Add the internal camera
			Cameras = new List<IHasCameraControls>();

			var camCount = cameraInfo.Count;
			this.LogDebug("THERE ARE {count} CAMERAS", camCount);

			if (camCount == 0)
			{
				var internalCamera = new CiscoCamera(Key + "-camera1", "Near End", this, 1);

				if (camCount > 0 && CodecStatus.Status.Cameras.CameraList.Count > 0)
				{
					// Try to get the capabilities from the codec
					if (
						CodecStatus.Status.Cameras.CameraList[0] != null
						&& CodecStatus.Status.Cameras.CameraList[0].Capabilities != null
					)
					{
						internalCamera.SetCapabilites(
							CodecStatus.Status.Cameras.CameraList[0].Capabilities.Options.Value
						);
					}
				}

				Cameras.Add(internalCamera);
				//DeviceManager.AddDevice(internalCamera);
			}
			else
			{
				foreach (var item in cameraInfo)
				{
					var cam = item;
					var sourceId = (cam.SourceId > 0) ? (uint)cam.SourceId : (uint)cam.CameraNumber;
					var key = string.Format("{0}-camera{1}", Key, cam.CameraNumber);
					var camera = new CiscoCamera(
						key,
						cam.Name ?? string.Empty,
						this,
						(uint)cam.CameraNumber,
						sourceId
					);
					this.LogDebug("Adding Camera {id}", camera.CameraId);
					Cameras.Add(camera);
				}
			}

			// Add the far end camera
			var farEndCamera = new CiscoFarEndCamera(Key + "-cameraFar", "Far End", this);
			Cameras.Add(farEndCamera);

			SelectedCameraFeedback = new StringFeedback(() => SelectedCamera.Key);

			ControllingFarEndCameraFeedback = new BoolFeedback(
				() => SelectedCamera is IAmFarEndCamera
			);

			NearEndPresets = new List<CodecRoomPreset>(15);

			FarEndRoomPresets = new List<CodecRoomPreset>(15);

			// Add the far end presets
			for (var i = 1; i <= FarEndRoomPresets.Capacity; i++)
			{
				var label = string.Format("Far End Preset {0}", i);
				FarEndRoomPresets.Add(new CodecRoomPreset(i, label, true, false));
			}

			SelectedCamera = Cameras.First();
			SetCameraOnlineStatusFromStatus();
			SelectCamera(SelectedCamera.Key); // call the method to select the camera and ensure the feedbacks get updated.

			if (NearEndPresets != null)
			{
				CodecRoomPresetsListHasChanged?.Invoke(this, EventArgs.Empty);
			}
		}

		public void SetCodecProvisionMode(string mode)
		{
			this.LogDebug("Setting the codec provision mode to {mode}", mode);

			EnqueueCommand($"xCommand Provisioning RoomType Activate Name: {mode}");
		}

		#region ICiscoCodecCameraConfig Members



		public void SetCameraName(uint videoConnectorId, string name)
		{
			this.LogDebug("Setting the name of video connector {id} to {name}", videoConnectorId, name);
			EnqueueCommand($"xConfiguration Video Input Connector[{videoConnectorId}]  Name: \"{name}\"");
		}



		public void SetInputSourceType(uint videoConnectorId, eCiscoCodecInputSourceType sourceType)
		{
			this.LogDebug("Setting the source type of video connector {id} to {sourceType}", videoConnectorId, sourceType);

			// Record it here as well as parsing it back from xConfiguration. Deployments commonly
			// declare their camera inputs through this setter (config activation actions), and
			// reading the value back out of the full configuration dump is neither immediate nor
			// guaranteed - the dump is large, chunked, and may land after the first route runs.
			// Knowing it at the moment we set it removes that dependency entirely.
			if (sourceType.ToString().Equals("camera", StringComparison.OrdinalIgnoreCase))
				_cameraConnectorIds.Add((int)videoConnectorId);
			else
				_cameraConnectorIds.Remove((int)videoConnectorId);

			EnqueueCommand($"xConfiguration Video Input Connector[{videoConnectorId}]  InputSourceType: {sourceType}");
		}

		#endregion

		#region IHasCodecCameras Members

		public event EventHandler<CameraSelectedEventArgs<IHasCameraControls>> CameraSelected;

		public List<IHasCameraControls> Cameras { get; private set; } = new List<IHasCameraControls>();

		public StringFeedback SelectedCameraFeedback { get; private set; }

		private IHasCameraControls _selectedCamera;

		public IHasCameraControls SelectedCamera
		{
			get { return _selectedCamera; }
			private set
			{
				_selectedCamera = value;
				// The status parse can add a camera and select it from MainVideoSource before
				// SetUpCameras creates these feedbacks; SetUpCameras fires them once it does.
				SelectedCameraFeedback?.FireUpdate();
				ControllingFarEndCameraFeedback?.FireUpdate();
				if (CameraIsOffFeedback.BoolValue)
					CameraMuteOff();
				CameraSelected?.Invoke(this, new CameraSelectedEventArgs<IHasCameraControls>(SelectedCamera));
			}
		}

		public void SelectCamera(string key)
		{
			if (Cameras == null || Cameras.Count == 0)
			{
				this.LogWarning("No cameras are available to select.");
				return;
			}

			var camera = Cameras.OfType<CiscoCamera>().FirstOrDefault(c =>
				c.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
			);

			if (camera == null)
			{
				this.LogDebug("Unable to select camera with key: '{key}'", key);
				return;
			}

			this.LogDebug("Selected Camera with key: '{key}'", camera.Key);
			SelectedCamera = camera;

			if (!CameraSourceId.IsValid(camera.SourceId))
			{
				this.LogWarning("Camera '{key}' has no video source id; not changing the main video source", camera.Key);
				return;
			}

			EnqueueCommand(
				string.Format(
					"xCommand Video Input SetMainVideoSource SourceId: {0}",
					camera.SourceId
				)
			);
		}

		public CameraBase FarEndCamera { get; private set; }

		public BoolFeedback ControllingFarEndCameraFeedback { get; private set; }

		#endregion

		#region IHasCameraPresets Members

		public event EventHandler<EventArgs> CodecRoomPresetsListHasChanged;

		public List<CodecRoomPreset> NearEndPresets { get; private set; }

		public List<CodecRoomPreset> FarEndRoomPresets { get; private set; }

		public void CodecRoomPresetSelect(int preset)
		{
			Debug.LogInformation(
				this,
				"Selecting Preset: {0}",
				preset
			);
			if (SelectedCamera is IAmFarEndCamera)
				SelectFarEndPreset(preset);
			else
			{
				_selectedPreset = preset;
				CiscoRoomPresetRecall();

			}
		}

		public void CiscoRoomPresetRecall()
		{
			if (_selectedPreset < 1)
				return;
			EnqueueCommand(
				string.Format("xCommand RoomPreset Activate PresetId: {0}", _selectedPreset)
			);
			_selectedPreset = 0;
		}

		public void CodecRoomPresetStore(int preset, string description)
		{
			if (_selectedPreset < 1)
				return;
			EnqueueCommand(
				string.Format(
					"xCommand RoomPreset Store PresetId: {0} Description: \"{1}\" Type: All",
					preset,
					description
				)
			);
			_selectedPreset = 0;
		}

		#endregion

		public void SelectFarEndPreset(int preset)
		{
			EnqueueCommand(
				string.Format(
					"xCommand Call FarEndControl RoomPreset Activate CallId: {0} PresetId: {1}",
					GetCallId(),
					preset
				)
			);
		}

		#region IHasExternalSourceSwitching Members

		public bool ExternalSourceListEnabled { get; private set; }

		public string ExternalSourceInputPort { get; private set; }

		public bool BrandingEnabled { get; private set; }
		private string _brandingUrl;
		private bool _sendMcUrl;

		public void AddExternalSource(
			string connectorId,
			string key,
			string name,
			Devices.Common.VideoCodec.Cisco.eExternalSourceType type
		)
		{
			int id;
			if (string.Equals(connectorId, "hdmiin1", StringComparison.OrdinalIgnoreCase))
			{
				id = 1;
			}
			else if (string.Equals(connectorId, "hdmiin2", StringComparison.OrdinalIgnoreCase))
			{
				id = 2;
			}
			else if (string.Equals(connectorId, "hdmiin3", StringComparison.OrdinalIgnoreCase))
			{
				id = 3;
			}
			else if (string.Equals(connectorId, "hdmiin4", StringComparison.OrdinalIgnoreCase))
			{
				id = 4;
			}
			else if (string.Equals(connectorId, "hdmiin5", StringComparison.OrdinalIgnoreCase))
			{
				id = 5;
			}
			else
			{
				id = 2;
			}
			EnqueueCommand(
				string.Format(
					"xCommand UserInterface Presentation ExternalSource Add ConnectorId: {0} SourceIdentifier: \"{1}\" Name: \"{2}\" Type: {3}",
					id,
					key,
					name,
					type.ToString()
				)
			);
			// SendText(string.Format("xCommand UserInterface Presentation ExternalSource State Set SourceIdentifier: \"{0}\" State: Ready", key));
			this.LogVerbose("Adding ExternalSource {connectorId} {name}", connectorId, name);
		}

		public void SetExternalSourceState(
			string key,
			Devices.Common.VideoCodec.Cisco.eExternalSourceMode mode
		)
		{
			EnqueueCommand(
				string.Format(
					"xCommand UserInterface Presentation ExternalSource State Set SourceIdentifier: \"{0}\" State: {1}",
					key,
					mode.ToString()
				)
			);
		}

		public void ClearExternalSources()
		{
			EnqueueCommand("xCommand UserInterface Presentation ExternalSource RemoveAll");
		}

		public void SetSelectedSource(string key)
		{
			EnqueueCommand(
				string.Format(
					"xCommand UserInterface Presentation ExternalSource Select SourceIdentifier: {0}",
					key
				)
			);
			_externalSourceChangeRequested = true;
		}

		public Action<string, string> RunRouteAction { private get; set; }

		#endregion

		#region ExternalDevices



		#endregion

		#region IHasCameraOff Members

		public BoolFeedback CameraIsOffFeedback { get; private set; }

		public void CameraOff()
		{
			CameraMuteOn();
		}

		#endregion

		public BoolFeedback CameraIsMutedFeedback { get; private set; }

		public void CameraMuteOn()
		{
			EnqueueCommand("xCommand Video Input MainVideo Mute");
		}

		public void CameraMuteOff()
		{
			EnqueueCommand("xCommand Video Input MainVideo Unmute");
		}

		public void CameraMuteToggle()
		{
			if (CameraIsMutedFeedback.BoolValue)
				CameraMuteOff();
			else
				CameraMuteOn();
		}

		#region IHasDoNotDisturbMode Members


		#endregion

		#region IHasHalfWakeMode Members

		public BoolFeedback HalfWakeModeIsOnFeedback { get; private set; }

		public BoolFeedback EnteringStandbyModeFeedback { get; private set; }

		public void HalfwakeActivate()
		{
			EnqueueCommand("xCommand Standby Halfwake");
		}

		#endregion


		public DeviceInfo DeviceInfo { get; private set; }

		public event DeviceInfoChangeHandler DeviceInfoChanged;

		public void UpdateDeviceInfo()
		{
			var args = new DeviceInfoEventArgs(DeviceInfo);

			var raiseEvent = DeviceInfoChanged;

			if (raiseEvent == null)
				return;
			raiseEvent(this, args);
		}

		public void OnCodecInfoChanged(CodecInfoChangedEventArgs args)
		{
			var handler = CodecInfoChanged;
			if (handler == null)
				return;
			handler(this, args);
		}

		public void ActivateDoNotDisturbMode()
		{
			DoNotDisturbHandler.ActivateDoNotDisturbMode();
		}

		public void DeactivateDoNotDisturbMode()
		{
			DoNotDisturbHandler.DeactivateDoNotDisturbMode();
		}

		public void ToggleDoNotDisturbMode()
		{
			DoNotDisturbHandler.ToggleDoNotDisturbMode();
		}

		public BoolFeedback DoNotDisturbModeIsOnFeedback
		{
			get { return DoNotDisturbHandler.DoNotDisturbModeIsOnFeedback; }
		}

		public StringFeedback WidgetEventFeedback
		{
			get { return UIExtensionsHandler.WidgetEventFeedback; }
		}

		#region IHasPhoneDialing Members

		public StringFeedback CallerIdNameFeedback { get; private set; }

		public StringFeedback CallerIdNumberFeedback { get; private set; }

		public void DialPhoneCall(string number)
		{
			EnqueueCommand(string.Format("xCommand Dial Number: \"{0}\" CallType: Audio", number));
		}

		public void EndPhoneCall()
		{
			var phoneCall = ActiveCalls.FirstOrDefault(o => o.Type == eCodecCallType.Audio);
			if (phoneCall != null)
				EndCall(phoneCall);
		}

		public BoolFeedback PhoneOffHookFeedback { get; private set; }
		/// <summary>
		/// Gets or sets the CurrentSourceInfoKey
		/// </summary>
		public string CurrentSourceInfoKey { get; set; }

		/// <summary>
		/// Gets or sets the current source information for the display.
		/// </summary>
		public SourceListItem CurrentSourceInfo
		{
			get
			{
				return currentSourceInfo;
			}
			set
			{
				if (value == currentSourceInfo) return;
				currentSourceInfo = value;
			}
		}
		private SourceListItem currentSourceInfo;

		#region ICurrentSources Members

		public Dictionary<eRoutingSignalType, IRoutingSource> CurrentSources { get; } = new Dictionary<eRoutingSignalType, IRoutingSource>
		{
			{ eRoutingSignalType.Audio, null },
			{ eRoutingSignalType.Video, null },
		};

		public Dictionary<eRoutingSignalType, string> CurrentSourceKeys { get; } = new Dictionary<eRoutingSignalType, string>
		{
			{ eRoutingSignalType.Audio, string.Empty },
			{ eRoutingSignalType.Video, string.Empty },
		};

		public event EventHandler<PepperDash.Essentials.Core.Routing.CurrentSourcesChangedEventArgs> CurrentSourcesChanged;

		public void SetCurrentSource(eRoutingSignalType signalType, IRoutingSource sourceDevice)
		{
			foreach (eRoutingSignalType type in Enum.GetValues(typeof(eRoutingSignalType)))
			{
				var flag = Convert.ToInt32(type);
				if (flag == 0 || (flag & (flag - 1)) != 0) continue;
				if (!signalType.HasFlag(type)) continue;

				CurrentSources.TryGetValue(type, out var previous);
				CurrentSources[type] = sourceDevice;
				CurrentSourceKeys[type] = sourceDevice?.Key;
				CurrentSourcesChanged?.Invoke(this, new PepperDash.Essentials.Core.Routing.CurrentSourcesChangedEventArgs(type, previous, sourceDevice));
			}
		}

		#endregion
		public void SendDtmfToPhone(string digit)
		{
			var phoneCall = ActiveCalls.FirstOrDefault(o => o.Type == eCodecCallType.Audio);
			if (phoneCall != null)
				SendDtmf(digit, phoneCall);
		}

		#endregion

		public void ShowWebView(string url, string mode, string title, string target)
		{
			// target is OSD. Doesn't need any special handling;
			if (target == "OSD")
			{
				var uriSuccess = Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri);

				if (!uri.IsAbsoluteUri)
				{
					this.LogError("Invalid URL provided for WebView: {url}. Must be absolute URL, IE https://roomos.cisco.com", url);
					return;
				}
				var uwvd = new PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView.WebViewDisplay { Url = url, Mode = mode, Title = title, Target = target };
				EnqueueCommand(uwvd.xCommand());

				return;
			}

			var navigator = DeviceManager.AllDevices.OfType<NavigatorController>().FirstOrDefault(n => n.Parent.Key == Key);

			if (navigator == null)
			{
				this.LogError("No NavigatorController found for key: {key}", Key);
				return;
			}

			var config = new WebViewDisplayConfig
			{
				Url = url,
				Mode = mode,
				Title = title,
				Target = target
			};

			navigator.ShowWebViewOsd(url, config);
		}

		public void HideWebView()
		{
			EnqueueCommand($"xCommand UserInterface WebView Clear Target:OSD{CiscoCodec.Delimiter}");
		}

		public void SendNavigatorsToPwaUrl(string url)
		{
			var navigators = DeviceManager.AllDevices.OfType<NavigatorController>().Where(n => n.Parent.Key == Key);

			foreach (var navigator in navigators)
			{
				navigator.EnterPwaMode(url);
			}
		}

		public void ExitNavigatorsPwaMode()
		{
			var navigators = DeviceManager.AllDevices.OfType<NavigatorController>().Where(n => n.Parent.Key == Key);

			foreach (var navigator in navigators)
			{
				navigator.ExitPwaMode();
			}
		}

		public void ShowEmergencyMessage(string url)
		{
			string mode = config.Emergency.UiWebViewDisplay.Mode;
			string title = config.Emergency.UiWebViewDisplay.Title;
			string target = config.Emergency.UiWebViewDisplay.Target;
			string urlPath = url + config.Emergency.MobileControlPath;
			PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView.WebViewDisplay uwvd = new PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.WebView.WebViewDisplay { Url = urlPath, Mode = mode, Title = title, Target = target };
			EnqueueCommand(uwvd.xCommand());
		}

		public void HideEmergencyMessage()
		{
			EnqueueCommand($"xCommand UserInterface WebView Clear Target:OSD{Delimiter}");
		}
	}

	public class CodecProvisionMode
	{
		public const string Briefing = "Briefing";
		public const string Classroom = "Classroom";
		public const string Standard = "Standard";
		public const string PresenterAndAudience = "PresenterAndAudience";
	}
}
