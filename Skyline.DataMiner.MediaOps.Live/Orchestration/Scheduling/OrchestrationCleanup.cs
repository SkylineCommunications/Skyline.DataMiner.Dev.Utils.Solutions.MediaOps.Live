namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;

	/// <summary>
	/// This class contains all logic to remove unnecessary objects from past orchestration events.
	/// </summary>
	internal class OrchestrationCleanup
	{
		/// <summary>
		/// How long after its time a resume is still expected to start. It covers the delay of the scheduler and of starting the script;
		/// a resumed execution clears its resume as soon as it starts.
		/// </summary>
		internal static readonly TimeSpan MissedResumeGrace = TimeSpan.FromMinutes(5);

		internal static readonly TimeSpan MissedInitialEventGrace = TimeSpan.FromMinutes(5);

		private readonly OrchestrationScheduler _scheduler;
		private readonly OrchestrationEventRepository _repository;

		/// <summary>
		/// Initializes a new instance of the <see cref="OrchestrationCleanup"/> class.
		/// </summary>
		/// <param name="repository">Repository object needed for DOM updates.</param>
		internal OrchestrationCleanup(OrchestrationEventRepository repository)
		{
			_scheduler = new OrchestrationScheduler(repository.Connection);
			_repository = repository;
		}

		/// <summary>
		/// Cleanup all past scheduler orchestration tasks and remove the task reference from events.
		/// </summary>
		/// <param name="time">The reference time.</param>
		internal void CleanupSchedulerTasksBeforeTime(DateTimeOffset time)
		{
			OrchestrationSchedulerTask[] tasksToRemove = _scheduler.GetEventTasksBeforeTime(time).ToArray();
			if (!tasksToRemove.Any())
			{
				return;
			}

			ICollection<ScheduledTaskId> deletedTaskIds = _scheduler.DeleteTasks(tasksToRemove.Select(t => t.ScheduledTaskId).ToArray());
			UpdateEvents(tasksToRemove.Where(t => deletedTaskIds.Contains(t.ScheduledTaskId)));
		}

		/// <summary>
		/// Removes the past resume tasks that no node waits for anymore, for example because the resumed execution failed before it removed its task.
		/// </summary>
		/// <param name="time">The reference time.</param>
		internal void CleanupResumeTasksBeforeTime(DateTimeOffset time)
		{
			var resumeScheduler = new OrchestrationResumeScheduler(_repository.Connection);

			foreach (IGrouping<Guid, ScheduledTaskId> tasksOfEvent in resumeScheduler.GetResumeTasksBefore(time).GroupBy(x => x.Value, x => x.Key))
			{
				HashSet<ScheduledTaskId> referenced = _repository.NodePhases.GetPendingResumes(tasksOfEvent.Key)
					.Select(x => x.ResumeSchedulerReference)
					.ToHashSet();

				foreach (ScheduledTaskId taskId in tasksOfEvent.Where(x => !referenced.Contains(x)))
				{
					resumeScheduler.DeleteResumeTask(taskId);
				}
			}
		}

		/// <summary>
		/// Fails confirmed events that are still overdue after the scheduler and script startup grace period.
		/// </summary>
		internal void FailMissedInitialEvents(DateTimeOffset now, IMediaOpsPlanHelper planHelper, PlanFailureNotifier notifier = null)
		{
			if (planHelper == null)
			{
				throw new ArgumentNullException(nameof(planHelper));
			}

			DateTimeOffset cutoff = now - MissedInitialEventGrace;
			// Materialize before updating: changing the filter while paging can skip remaining candidates.
			List<OrchestrationEvent> candidates = _repository.GetOverdueConfirmedCandidates(cutoff, 100)
				.SelectMany(page => page)
				.ToList();
			FailMissedInitialEvents(candidates, cutoff, planHelper, notifier);
		}

		internal void FailMissedInitialEvents(IEnumerable<OrchestrationEvent> candidates, DateTimeOffset cutoff, IMediaOpsPlanHelper planHelper, PlanFailureNotifier notifier = null)
		{
			DateTimeOffset now = cutoff + MissedInitialEventGrace;
			notifier = notifier ?? new PlanFailureNotifier(_repository, planHelper);
			var notificationErrors = new List<Exception>();

			foreach (OrchestrationEvent candidate in candidates)
			{
				OrchestrationEvent failed = FailMissedInitialEvent(candidate, cutoff, now);
				if (failed == null)
				{
					continue;
				}

				NotifyPlan(failed, now, notifier, planHelper, notificationErrors);
			}

			if (notificationErrors.Count > 0)
			{
				throw new AggregateException("One or more missed orchestration events could not be reported to MediaOps.PLAN.", notificationErrors);
			}
		}

		internal OrchestrationEvent FailMissedInitialEvent(OrchestrationEvent candidate, DateTimeOffset cutoff)
		{
			return FailMissedInitialEvent(candidate, cutoff, cutoff + MissedInitialEventGrace);
		}

		internal OrchestrationEvent FailMissedInitialEvent(OrchestrationEvent candidate, DateTimeOffset cutoff, DateTimeOffset now)
		{
			OrchestrationEvent current = _repository.Read(candidate.ID);
			if (current == null || current.EventState != EventState.Confirmed || !current.EventTime.HasValue || current.EventTime != candidate.EventTime || current.EventTime >= cutoff)
			{
				return null;
			}

			current.InternalSetState(EventState.Failed);
			current.AppendFailureInfo($"The orchestration event scheduled for {current.EventTime:u} was still Confirmed after five minutes. A DataMiner Agent outage or delayed execution may have prevented it from starting; verify the cause before retrying.");
			MarkPlanNotificationPending(current, now);
			_repository.CreateOrUpdate(current);
			return current;
		}

		/// <summary>
		/// Fails the events of which a node still waits for a resume that was due more than <see cref="MissedResumeGrace"/> ago.
		/// A resumed execution clears the resume when it starts, so such a resume never ran, for example because its agent was down.
		/// </summary>
		/// <param name="now">The reference time.</param>
		/// <param name="planHelper">The MediaOps.PLAN helper to report the failed events to.</param>
		/// <param name="excludedEventIds">Events to leave alone, because the caller resumes them itself.</param>
		internal void FailMissedResumes(DateTimeOffset now, IMediaOpsPlanHelper planHelper, ICollection<Guid> excludedEventIds = null)
		{
			if (planHelper == null)
			{
				throw new ArgumentNullException(nameof(planHelper));
			}

			var resumeScheduler = new OrchestrationResumeScheduler(_repository.Connection);
			var notifier = new PlanFailureNotifier(_repository, planHelper);
			var notificationErrors = new List<Exception>();

			foreach (IGrouping<Guid, OrchestrationNodePhases> missedOfEvent in _repository.NodePhases.GetOverdueResumes(now - MissedResumeGrace).GroupBy(x => x.EventReference.ID))
			{
				if (excludedEventIds != null && excludedEventIds.Contains(missedOfEvent.Key))
				{
					continue;
				}

				var failures = new List<string>();

				foreach (OrchestrationNodePhases missed in missedOfEvent)
				{
					// Another execution can have taken over or failed this resume since it was read.
					if (!_repository.NodePhases.TryClearResume(missed))
					{
						continue;
					}

					failures.Add($"The orchestration of node '{missed.NodeId}' was not resumed: the resume that was due at {missed.ResumeTime:u} did not run.");
					resumeScheduler.DeleteResumeTask(missed.ResumeSchedulerReference);
				}

				if (failures.Count == 0)
				{
					continue;
				}

				OrchestrationEvent orchestrationEvent = _repository.Read(missedOfEvent.Key);
				if (orchestrationEvent?.EventState != EventState.Configuring)
				{
					continue;
				}

				orchestrationEvent.InternalSetState(EventState.Failed);
				foreach (string failure in failures)
				{
					orchestrationEvent.AppendFailureInfo(failure);
				}

				if (orchestrationEvent.ActualStartTime != null)
				{
					orchestrationEvent.OrchestrationDuration = DateTimeOffset.UtcNow - orchestrationEvent.ActualStartTime;
				}

				MarkPlanNotificationPending(orchestrationEvent, now);
				_repository.CreateOrUpdate(orchestrationEvent);
				NotifyPlan(orchestrationEvent, now, notifier, planHelper, notificationErrors);
			}

			if (notificationErrors.Count > 0)
			{
				throw new AggregateException("One or more missed resumes could not be reported to MediaOps.PLAN.", notificationErrors);
			}
		}

		// The notification is saved together with the failure, so it survives when this run stops before delivering it.
		private void MarkPlanNotificationPending(OrchestrationEvent failed, DateTimeOffset now)
		{
			if (failed.EventType != EventType.Other && _repository.CanStorePlanNotifications())
			{
				failed.MarkPlanNotificationPending(now);
			}
		}

		private static void NotifyPlan(OrchestrationEvent failed, DateTimeOffset now, PlanFailureNotifier notifier, IMediaOpsPlanHelper planHelper, ICollection<Exception> notificationErrors)
		{
			PendingPlanNotification pending = failed.PendingPlanNotification;
			if (pending != null)
			{
				// A failed delivery stays pending and is retried by the missed-events check.
				notifier.Deliver(pending, now, out _);
				return;
			}

			// Without the stored notification (setup not yet run after an upgrade), the delivery is attempted once, as before.
			try
			{
				failed.SendPlanJobStateUpdate(planHelper);
			}
			catch (Exception exception)
			{
				notificationErrors.Add(new InvalidOperationException($"Could not report missed orchestration event '{failed.ID}' to MediaOps.PLAN.", exception));
			}
		}

		private void UpdateEvents(IEnumerable<OrchestrationSchedulerTask> removedTasks)
		{
			if (!removedTasks.Any())
			{
				return;
			}

			HashSet<ScheduledTaskId> removedTaskIds = removedTasks.Select(t => t.ScheduledTaskId).ToHashSet();
			IEnumerable<Guid> eventsFromTasksToRemove = removedTasks.SelectMany(task => task.OrchestrationEventIds);
			ORFilterElement<DomInstance> filter = new ORFilterElement<DomInstance>(eventsFromTasksToRemove.Select(id => FilterElementFactory.Create(DomInstanceExposers.Id, Comparer.Equals, id)).ToArray());
			List<OrchestrationEvent> pastEvents = _repository.ReadDom(filter).ToList();
			foreach (var pastEvent in pastEvents)
			{
				if (removedTaskIds.Contains(pastEvent.SchedulerReference))
					pastEvent.SchedulerReference = null;
			}

			_repository.CreateOrUpdate(pastEvents);
		}
	}
}