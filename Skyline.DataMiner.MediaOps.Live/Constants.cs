namespace Skyline.DataMiner.Solutions.MediaOps.Live
{
	/// <summary>
	/// Contains static fields used in MediaOps Live solution.
	/// </summary>
	public static class Constants
	{
		/// <summary>
		/// Gets the name of the MediaOps.LIVE package.
		/// </summary>
		public static string AppPackageName => "MediaOps.Live-Package";

		/// <summary>
		/// Gets the name of the MediaOps Live mediation protocol.
		/// </summary>
		public static string MediationProtocolName => "Skyline MediaOps Mediation";

		/// <summary>
		/// The name of the main MediaOps Live Orchestration script.
		/// </summary>
		public const string OrchestrationScriptName = "ORC-AS-EventOrchestration";

		/// <summary>
		/// The name of the script that runs the retries that were handed off with <c>RetryEventsInBackground</c>.
		/// It has the same <see cref="OrchestrationScriptEventIdsParameter"/> parameter as <see cref="OrchestrationScriptName"/>.
		/// </summary>
		public const string OrchestrationRetryScriptName = "ORC-AS-EventRetry";

		/// <summary>
		/// The name of the <see cref="OrchestrationScriptName"/> script parameter that carries the orchestration event IDs to execute, serialized as a JSON array of GUIDs.
		/// </summary>
		public const string OrchestrationScriptEventIdsParameter = "Event ID";

		/// <summary>
		/// The name of the <see cref="OrchestrationScriptName"/> script parameter (ID 3) that carries the original scheduled time as UTC ticks.
		/// The script requires a value, so launches without a scheduled time pass <see cref="OrchestrationScriptNoScheduledTime"/>.
		/// </summary>
		internal const string OrchestrationScriptScheduledTicksParameter = "Scheduled UTC ticks";

		/// <summary>
		/// The value of <see cref="OrchestrationScriptScheduledTicksParameter"/> for a launch without scheduled time.
		/// A required script parameter cannot be passed empty or as whitespace.
		/// </summary>
		internal const string OrchestrationScriptNoScheduledTime = "/";

		/// <summary>
		/// The name of the MediaOps Live Sliding Window scheduling script.
		/// </summary>
		public const string OrchestrationSlidingWindowSchedulerScriptName = "ORC-AS-SlidingWindowScheduler";

		/// <summary>
		/// Default naming for the orchestration tasks.
		/// </summary>
		public const string OrchestrationTaskNaming = "MediaOps Live Orchestration Event";

		/// <summary>
		/// Default naming for the orchestration tasks.
		/// </summary>
		public const string OrchestrationSlidingWindowSchedulerTaskNaming = "MediaOps Live - Schedule upcoming events";

		/// <summary>
		/// The time range towards the future for which events will be created by the sliding window scheduler.
		/// </summary>
		public const int SchedulerSlidingWindowRangeHours_Future = 12;

		/// <summary>
		/// The time range in which events will be kept (not deleted) by the sliding window scheduler.
		/// </summary>
		public const int SchedulerSlidingWindowRangeHours_Past = 1;

		/// <summary>
		/// The max amount of orchestration events that will be allowed to be created by the sliding window scheduler.
		/// </summary>
		public const int SchedulerMaxTotalOrchestrationEvents = 3000;

		/// <summary>
		/// The sliding window scheduler will be executed every x hours.
		/// </summary>
		public const int SlidingWindowSchedulerExecutionFrequencyInMinutes = 360;
	}
}
