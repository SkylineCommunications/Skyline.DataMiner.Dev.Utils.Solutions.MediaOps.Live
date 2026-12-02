namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases
{
	using System;

	/// <summary>
	/// A phase that performs work, identified by a key that is unique within the orchestration script.
	/// A phase does not change once it is created: <see cref="WithStatus"/>, <see cref="PollEvery"/> and <see cref="Timeout"/> return a new phase.
	/// </summary>
	public sealed class ExecutionPhase : OrchestrationPhase
	{
		internal ExecutionPhase(string key, Func<OrchestrationPhaseContext, PhaseStatus> execute)
		{
			if (String.IsNullOrWhiteSpace(key))
			{
				throw new ArgumentException("The key of a phase cannot be empty.", nameof(key));
			}

			Key = key;
			ExecuteMethod = execute ?? throw new ArgumentNullException(nameof(execute));
		}

		private ExecutionPhase(ExecutionPhase source)
		{
			Key = source.Key;
			ExecuteMethod = source.ExecuteMethod;
			StatusMethod = source.StatusMethod;
			PollingInterval = source.PollingInterval;
			TimeoutDuration = source.TimeoutDuration;
		}

		/// <summary>
		/// Gets the key of the phase.
		/// </summary>
		public string Key { get; }

		internal Func<OrchestrationPhaseContext, PhaseStatus> ExecuteMethod { get; }

		internal Func<OrchestrationPhaseContext, PhaseStatus> StatusMethod { get; private set; }

		internal TimeSpan? PollingInterval { get; private set; }

		internal TimeSpan? TimeoutDuration { get; private set; }

		/// <summary>
		/// Declares the method that reports the actual state of the phase. It is called before the phase is executed,
		/// on every trigger and retrigger of the event, and must be cheap and free of side effects.
		/// Without a status method, a phase is executed unless it was recorded as completed.
		/// While the status method reports that the phase is in progress, it is polled until the phase is completed or failed,
		/// see <see cref="PollEvery"/> and <see cref="Timeout"/>.
		/// </summary>
		/// <param name="status">The status method.</param>
		/// <returns>A new phase with the status method; this phase is not changed.</returns>
		public ExecutionPhase WithStatus(Func<OrchestrationPhaseContext, PhaseStatus> status)
		{
			if (status == null)
			{
				throw new ArgumentNullException(nameof(status));
			}

			return new ExecutionPhase(this) { StatusMethod = status };
		}

		/// <summary>
		/// Sets the interval at which the status method is polled while it reports that the phase is in progress. Defaults to 10 seconds.
		/// Only applies to a phase with a status method, and not when a wait phase is defined for this phase: that wait then does the polling.
		/// </summary>
		/// <param name="interval">The polling interval.</param>
		/// <returns>A new phase with the polling interval; this phase is not changed.</returns>
		public ExecutionPhase PollEvery(TimeSpan interval)
		{
			if (interval <= TimeSpan.Zero)
			{
				throw new ArgumentOutOfRangeException(nameof(interval), "The polling interval must be positive.");
			}

			return new ExecutionPhase(this) { PollingInterval = interval };
		}

		/// <summary>
		/// Sets how long the status method is polled before the phase is marked as failed. Defaults to 10 minutes.
		/// Only applies to a phase with a status method, and not when a wait phase is defined for this phase: that wait then does the polling.
		/// </summary>
		/// <param name="timeout">The timeout.</param>
		/// <returns>A new phase with the timeout; this phase is not changed.</returns>
		public ExecutionPhase Timeout(TimeSpan timeout)
		{
			if (timeout <= TimeSpan.Zero)
			{
				throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive.");
			}

			return new ExecutionPhase(this) { TimeoutDuration = timeout };
		}

		/// <inheritdoc/>
		public override string ToString()
		{
			return $"Phase '{Key}'";
		}
	}
}
