namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper
{
	using Newtonsoft.Json;

	internal class OrchestrationScriptResult
	{
		[JsonProperty]
		public string[] ErrorMessages { get; set; }

		[JsonProperty]
		public bool HadError { get; set; }

		// The script did not run because another execution already orchestrates the same node of the event.
		[JsonProperty]
		public bool IsSkipped { get; set; }

		// The script ended on a long wait of a phase and continues in a scheduled resume, so its orchestration is not done yet.
		[JsonProperty]
		public bool IsSuspended { get; set; }

		[JsonProperty]
		public string SuspensionInfo { get; set; }
	}
}
