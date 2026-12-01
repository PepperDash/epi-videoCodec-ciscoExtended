using System.Collections.Generic;
using Newtonsoft.Json;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Config
{
	/// <summary>
	/// Configuration settings for the Navigator.
	/// </summary>
	public class NavigatorConfig : UserInterfaceConfig
	{
		/// <summary>
		/// The default room key for the navigator.
		/// </summary>
		[JsonProperty("defaultRoomKey")]
		public string DefaultRoomKey { get; set; }

		[JsonProperty("useDirectServer")]
		public bool UseDirectServer { get; set; }

		/// <summary>
		/// How many touch panels with the Controller role (Navigators) the room has. The Navigator is online only
		/// while every Controller panel the codec lists is connected and at least this many are listed, so a panel
		/// the codec has dropped from its list still counts as missing. Defaults to 1.
		/// </summary>
		[JsonProperty("expectedControllerPanels")]
		public int? ExpectedControllerPanels { get; set; }

		/// <summary>
		/// Configuration for lockout settings for room combining.
		/// Used as the default lockout for the navigator in Room Combination Scenarios.
		/// </summary>
		[JsonProperty("lockout")]
		public Lockout Lockout { get; set; }

		/// <summary>
		/// List of custom lockouts for the navigator.
		/// Each lockout can have its own mobile control path, UI web view display settings,
		/// poll interval, device key, feedback key, and lock on false behavior.
		/// This allows for flexible lockout configurations based on different conditions or requirements.
		/// </summary>
		[JsonProperty("customLockouts")]
		public List<Lockout> CustomLockouts { get; set; }

	}
}
