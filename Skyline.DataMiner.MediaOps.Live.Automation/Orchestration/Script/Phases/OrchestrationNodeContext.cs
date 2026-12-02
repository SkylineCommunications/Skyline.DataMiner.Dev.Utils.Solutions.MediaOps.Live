namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases
{
	using System;

	/// <summary>
	/// The node the orchestration runs for, with its values.
	/// Its ID, label and orchestration script name are <see langword="null"/> when the script does not run for a node of an event.
	/// </summary>
	public sealed class OrchestrationNodeContext : OrchestrationEventNode
	{
		private readonly OrchestrationNodeValues _values;

		internal OrchestrationNodeContext(string id, string label, OrchestrationNodeValues values, string orchestrationScriptName = null)
			: base(id, label, orchestrationScriptName)
		{
			_values = values ?? throw new ArgumentNullException(nameof(values));
		}

		/// <summary>
		/// Gets the read-only values of this node, kept for the lifetime of the job.
		/// </summary>
		/// <remarks>Reading a value throws an <see cref="InvalidOperationException"/> when the script does not run for a node of an event.</remarks>
		public IOrchestrationValues Values => _values.Values;

		/// <summary>
		/// Gets the writable values of this node, kept for the lifetime of the job.
		/// </summary>
		/// <remarks>Reading or writing a value throws an <see cref="InvalidOperationException"/> when the script does not run for a node of an event.</remarks>
		public IOrchestrationWritableValues WritableValues => _values.WritableValues;

		/// <summary>
		/// Gets a read-only view on the values of another node of the job.
		/// </summary>
		/// <param name="node">The ID or label of a node of the current event, or the ID of a node of another event of the job.</param>
		/// <returns>The values of that node.</returns>
		public IOrchestrationValues ForNode(string node) => _values.ForNode(node);
	}
}
