namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration
{
	using System;
	using System.Collections.Generic;

	/// <summary>
	/// The outcome of a check for missed orchestration events and of the delivery of their failures to MediaOps.PLAN.
	/// </summary>
	public sealed class MissedOrchestrationCheckResult
	{
		internal MissedOrchestrationCheckResult(int delivered, IReadOnlyList<PendingPlanNotification> failedDeliveries, int pending, DateTimeOffset? oldestPending)
		{
			Delivered = delivered;
			FailedDeliveries = failedDeliveries ?? throw new ArgumentNullException(nameof(failedDeliveries));
			Pending = pending;
			OldestPending = oldestPending;
		}

		/// <summary>
		/// Gets the number of failures that were delivered to MediaOps.PLAN, or that do not need delivery, during this check.
		/// </summary>
		public int Delivered { get; }

		/// <summary>
		/// Gets the failures of which delivery was attempted during this check and did not succeed. They are retried later.
		/// </summary>
		public IReadOnlyList<PendingPlanNotification> FailedDeliveries { get; }

		/// <summary>
		/// Gets the number of failures still waiting for delivery after this check, including the ones not yet due for a retry.
		/// </summary>
		public int Pending { get; }

		/// <summary>
		/// Gets the moment the oldest failure still waiting for delivery was recorded, or <see langword="null"/> when none are waiting.
		/// </summary>
		public DateTimeOffset? OldestPending { get; }
	}
}
