namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script
{
	/// <summary>
	/// The state of a node after its orchestration script was run from a global orchestration script.
	/// </summary>
	public enum NodeOrchestrationState
	{
		/// <summary>
		/// The orchestration script of the node was not run: the node has no orchestration script,
		/// or the calling script doesn't run as the global script of an event.
		/// </summary>
		NotExecuted,

		/// <summary>
		/// The orchestration of the node is done.
		/// </summary>
		Completed,

		/// <summary>
		/// The orchestration of the node is not done yet: it waits on a phase and continues later, in a scheduled resume.
		/// </summary>
		Suspended,

		/// <summary>
		/// The orchestration script of the node was not run because another execution is orchestrating the node for this event.
		/// </summary>
		Skipped,

		/// <summary>
		/// The orchestration of the node failed.
		/// </summary>
		Failed,
	}
}
