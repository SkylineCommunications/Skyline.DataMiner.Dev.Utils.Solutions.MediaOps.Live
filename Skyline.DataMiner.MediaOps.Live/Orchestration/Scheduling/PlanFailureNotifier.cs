namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;

	/// <summary>
	/// Delivers recorded orchestration failures to MediaOps.PLAN at least once.
	/// A failure stays pending until MediaOps.PLAN confirmed it, or until it no longer needs delivery.
	/// Only the notification is retried, never the orchestration.
	/// </summary>
	internal sealed class PlanFailureNotifier
	{
		internal const int DefaultBatchSize = 50;

		internal static readonly TimeSpan MinRetryDelay = TimeSpan.FromMinutes(1);

		internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

		private readonly OrchestrationEventRepository _repository;
		private readonly IMediaOpsPlanHelper _planHelper;
		private readonly Dictionary<Guid, PendingPlanNotification> _failedDeliveries = new Dictionary<Guid, PendingPlanNotification>();
		private int _acknowledged;

		internal PlanFailureNotifier(OrchestrationEventRepository repository, IMediaOpsPlanHelper planHelper)
		{
			_repository = repository ?? throw new ArgumentNullException(nameof(repository));
			_planHelper = planHelper ?? throw new ArgumentNullException(nameof(planHelper));
		}

		internal enum DeliveryOutcome
		{
			/// <summary>
			/// The failure was delivered, or no longer needs delivery.
			/// </summary>
			Acknowledged,

			/// <summary>
			/// Delivery did not succeed; it is attempted again later.
			/// </summary>
			Failed,

			/// <summary>
			/// The observed notification is no longer pending: another run handled it, or a newer failure replaced it.
			/// </summary>
			Skipped,
		}

		internal static TimeSpan GetRetryDelay(int failedAttempts)
		{
			int exponent = Math.Max(0, Math.Min(failedAttempts - 1, 16));
			double minutes = MinRetryDelay.TotalMinutes * Math.Pow(2, exponent);
			return minutes >= MaxRetryDelay.TotalMinutes ? MaxRetryDelay : TimeSpan.FromMinutes(minutes);
		}

		/// <summary>
		/// Attempts delivery of the notifications that are due, oldest due first, and reports the deliveries of this notifier
		/// together with what is still pending.
		/// </summary>
		internal MissedOrchestrationCheckResult DeliverDue(DateTimeOffset now, int batchSize = DefaultBatchSize)
		{
			if (batchSize <= 0)
			{
				throw new ArgumentOutOfRangeException(nameof(batchSize));
			}

			if (!_repository.CanStorePlanNotifications())
			{
				return new MissedOrchestrationCheckResult(0, Array.Empty<PendingPlanNotification>(), 0, null);
			}

			List<PendingPlanNotification> due = _repository.GetEventsWithPendingPlanNotification()
				.Where(x => x.EventState == EventState.Failed || x.EventState == EventState.Completed)
				.Select(x => x.PendingPlanNotification)
				.Where(x => (x.NextAttempt ?? DateTimeOffset.MinValue) <= now)
				.OrderBy(x => x.NextAttempt ?? DateTimeOffset.MinValue)
				.ThenBy(x => x.Created ?? DateTimeOffset.MinValue)
				.ThenBy(x => x.EventId)
				.Take(batchSize)
				.ToList();

			foreach (PendingPlanNotification notification in due)
			{
				Deliver(notification, now, out _);
			}

			List<PendingPlanNotification> pending = _repository.GetEventsWithPendingPlanNotification()
				.Select(x => x.PendingPlanNotification)
				.ToList();

			return new MissedOrchestrationCheckResult(
				_acknowledged,
				_failedDeliveries.Values.ToList(),
				pending.Count,
				pending.Count == 0 ? null : pending.Min(x => x.Created ?? now));
		}

		/// <summary>
		/// Attempts delivery of one recorded failure. Errors are recorded on the notification instead of thrown.
		/// </summary>
		internal DeliveryOutcome Deliver(PendingPlanNotification observed, DateTimeOffset now, out PendingPlanNotification remaining)
		{
			if (observed == null)
			{
				throw new ArgumentNullException(nameof(observed));
			}

			DeliveryOutcome outcome = TryDeliver(observed, now, out remaining);
			if (outcome == DeliveryOutcome.Acknowledged)
			{
				_acknowledged++;
				_failedDeliveries.Remove(observed.EventId);
			}
			else if (outcome == DeliveryOutcome.Failed)
			{
				_failedDeliveries[observed.EventId] = remaining ?? observed;
			}

			return outcome;
		}

		private DeliveryOutcome TryDeliver(PendingPlanNotification observed, DateTimeOffset now, out PendingPlanNotification remaining)
		{
			remaining = null;
			try
			{
				// Order delivery with the executing retry's normal PLAN update; an older in-flight call
				// must not arrive after a newer result has already been confirmed and cleared.
				if (!_repository.TryOwnExecution(observed.EventId, TimeSpan.FromMinutes(1), out var guard))
				{
					return DeliveryOutcome.Skipped;
				}

				using (guard)
				{
					return DeliverOwned(observed, now, out remaining);
				}
			}
			catch (Exception exception)
			{
				remaining = new PendingPlanNotification(observed.EventId, observed.Occurrence, observed.Created, observed.NextAttempt, observed.Attempts, exception.Message);
				return DeliveryOutcome.Failed;
			}
		}

		private DeliveryOutcome DeliverOwned(PendingPlanNotification observed, DateTimeOffset now, out PendingPlanNotification remaining)
		{
			remaining = null;
			string error;
			try
			{
				OrchestrationEvent current = _repository.Read(observed.EventId);
				var pending = current?.PendingPlanNotification;
				if (pending == null || pending.Occurrence != observed.Occurrence || pending.NextAttempt > now)
				{
					return DeliveryOutcome.Skipped;
				}

				if (current.EventState != EventState.Failed && current.EventState != EventState.Completed)
				{
					return DeliveryOutcome.Skipped;
				}

				PlanReportResult result = Report(current);
				if (result.Outcome != PlanReportOutcome.Retry)
				{
					return TryAcknowledge(observed, current) ? DeliveryOutcome.Acknowledged : DeliveryOutcome.Skipped;
				}

				error = result.Message;
			}
			catch (Exception exception)
			{
				error = exception.Message;
			}

			try
			{
				remaining = TryRecordFailedAttempt(observed, now, error);
			}
			catch (Exception persistenceError)
			{
				// Keep the stored marker intact, but report both errors to the operator.
				remaining = new PendingPlanNotification(observed.EventId, observed.Occurrence, observed.Created, observed.NextAttempt, observed.Attempts,
					$"{error} (Could not save the delivery attempt: {persistenceError.Message})");
			}

			return DeliveryOutcome.Failed;
		}

		private PlanReportResult Report(OrchestrationEvent current)
		{
			if (_planHelper is IPlanFailureReporter reporter)
			{
				return reporter.ReportFailure(current);
			}

			current.SendPlanJobStateUpdate(_planHelper);
			return PlanReportResult.Retry("The configured PLAN helper cannot confirm delivery. Run the check with the MediaOps.PLAN reporting adapter.");
		}

		// Delivery is at least once: when this run stops between the delivery and this write, the failure is delivered again,
		// which MediaOps.PLAN handles as an update of the same error.
		private bool TryAcknowledge(PendingPlanNotification observed, OrchestrationEvent reported)
		{
			return _repository.UpdateIf(observed.EventId, current =>
			{
				if (current.PendingPlanNotification?.Occurrence != observed.Occurrence ||
					current.EventState != reported.EventState || current.FailureInfo != reported.FailureInfo)
				{
					return false;
				}

				current.ClearPlanNotification();
				return true;
			}) != null;
		}

		private PendingPlanNotification TryRecordFailedAttempt(PendingPlanNotification observed, DateTimeOffset now, string error)
		{
			return _repository.UpdateIf(observed.EventId, current =>
			{
				var pending = current.PendingPlanNotification;
				if (pending?.Occurrence != observed.Occurrence)
				{
					return false;
				}

				current.RecordPlanNotificationAttempt(now + GetRetryDelay(pending.Attempts + 1), error);
				return true;
			})?.PendingPlanNotification;
		}
	}
}
