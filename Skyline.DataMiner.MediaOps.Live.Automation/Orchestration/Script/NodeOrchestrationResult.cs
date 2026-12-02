namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script
{
	/// <summary>
	/// The outcome of orchestrating a node from a global orchestration script.
	/// </summary>
	public sealed class NodeOrchestrationResult
	{
		private NodeOrchestrationResult(string nodeId, NodeOrchestrationState state, string message)
		{
			NodeId = nodeId;
			State = state;
			Message = message;
		}

		/// <summary>
		/// Gets the ID of the node.
		/// </summary>
		public string NodeId { get; }

		/// <summary>
		/// Gets the state of the node.
		/// </summary>
		public NodeOrchestrationState State { get; }

		/// <summary>
		/// Gets the explanation of the state: why the node failed or was skipped, or when a suspended node resumes.
		/// <see langword="null"/> when there is none.
		/// </summary>
		public string Message { get; }

		/// <summary>
		/// Gets a value indicating whether the orchestration of the node is done.
		/// </summary>
		public bool IsCompleted => State == NodeOrchestrationState.Completed;

		/// <summary>
		/// Gets a value indicating whether the orchestration of the node is not done yet because it waits on a phase.
		/// It continues later, so anything that needs the node to be done must wait for it.
		/// </summary>
		public bool IsSuspended => State == NodeOrchestrationState.Suspended;

		/// <summary>
		/// Gets a value indicating whether the orchestration of the node failed.
		/// </summary>
		public bool IsFailed => State == NodeOrchestrationState.Failed;

		internal static NodeOrchestrationResult NotExecuted(string nodeId) => new NodeOrchestrationResult(nodeId, NodeOrchestrationState.NotExecuted, null);

		internal static NodeOrchestrationResult Completed(string nodeId) => new NodeOrchestrationResult(nodeId, NodeOrchestrationState.Completed, null);

		internal static NodeOrchestrationResult Suspended(string nodeId, string message) => new NodeOrchestrationResult(nodeId, NodeOrchestrationState.Suspended, message);

		internal static NodeOrchestrationResult Skipped(string nodeId, string reason) => new NodeOrchestrationResult(nodeId, NodeOrchestrationState.Skipped, reason);

		internal static NodeOrchestrationResult Failed(string nodeId, string reason) => new NodeOrchestrationResult(nodeId, NodeOrchestrationState.Failed, reason);
	}
}
