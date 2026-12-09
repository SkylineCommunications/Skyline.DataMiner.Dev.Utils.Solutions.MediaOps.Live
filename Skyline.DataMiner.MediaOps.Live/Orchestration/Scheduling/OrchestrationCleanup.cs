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
		internal void FailMissedInitialEvents(DateTimeOffset now, IMediaOpsPlanHelper planHelper, bool deferDelivery = false)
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
			FailMissedInitialEvents(candidates, cutoff, planHelper, deferDelivery);
		}

		internal void FailMissedInitialEvents(IEnumerable<OrchestrationEvent> candidates, DateTimeOffset cutoff, IMediaOpsPlanHelper planHelper, bool deferDelivery = false)
		{
			DateTimeOffset now = cutoff + MissedInitialEventGrace;
			bool recorded = false;
			foreach (OrchestrationEvent candidate in candidates)
			{
				recorded |= FailMissedInitialEvent(candidate, cutoff, now)?.PendingPlanNotification != null;
			}

			if (recorded && !deferDelivery)
			{
				new PlanFailureNotifier(_repository, planHelper).DeliverDue(now);
			}
		}

		internal OrchestrationEvent FailMissedInitialEvent(OrchestrationEvent candidate, DateTimeOffset cutoff)
		{
			return FailMissedInitialEvent(candidate, cutoff, cutoff + MissedInitialEventGrace);
		}

		internal OrchestrationEvent FailMissedInitialEvent(OrchestrationEvent candidate, DateTimeOffset cutoff, DateTimeOffset now)
		{
			if (!_repository.TryOwnExecution(candidate.ID, TimeSpan.FromMinutes(1), out var guard))
			{
				return null;
			}

			using var ownership = guard;
			return _repository.UpdateIf(candidate.ID, current =>
			{
				if (current.EventState != EventState.Confirmed || !current.EventTime.HasValue || current.EventTime != candidate.EventTime || current.EventTime >= cutoff)
				{
					return false;
				}

				current.InternalSetState(EventState.Failed);
				current.AppendFailureInfo($"The orchestration event scheduled for {current.EventTime:u} was still Confirmed after five minutes. A DataMiner Agent outage or delayed execution may have prevented it from starting; verify the cause before retrying.");
				MarkPlanNotificationPending(current, now);
				return true;
			});
		}

		internal void FailInterruptedExecutions(DateTimeOffset now)
		{
			var cutoff = now - MissedInitialEventGrace;
			foreach (var candidate in _repository.GetInterruptedCandidates(cutoff).ToList())
			{
				if (!_repository.TryOwnExecution(candidate.ID, TimeSpan.FromMinutes(1), out var guard))
				{
					continue;
				}

				using (guard)
				{
					_repository.UpdateIf(candidate.ID, current =>
					{
						if (current.EventState != EventState.Configuring || current.LastModified >= cutoff || _repository.NodePhases.GetPendingResumes(candidate.ID).Count != 0)
						{
							return false;
						}

						current.InternalSetState(EventState.Failed);
						current.AppendFailureInfo("Orchestration was interrupted: the event was left Configuring without an active execution or a pending resume. Verify its outcome before retrying.");
						MarkPlanNotificationPending(current, now);
						return true;
					});
				}
			}
		}

		/// <summary>
		/// Fails the events of which a node still waits for a resume that was due more than <see cref="MissedResumeGrace"/> ago.
		/// A resumed execution clears the resume when it starts, so such a resume never ran, for example because its agent was down.
		/// </summary>
		/// <param name="now">The reference time.</param>
		/// <param name="planHelper">The MediaOps.PLAN helper to report the failed events to.</param>
		/// <param name="excludedEventIds">Events to leave alone, because the caller resumes them itself.</param>
		/// <param name="deferDelivery">Record failures for the caller's single shared delivery batch.</param>
		internal void FailMissedResumes(DateTimeOffset now, IMediaOpsPlanHelper planHelper, ICollection<Guid> excludedEventIds = null, bool deferDelivery = false)
		{
			if (planHelper == null)
			{
				throw new ArgumentNullException(nameof(planHelper));
			}

			var resumeScheduler = new OrchestrationResumeScheduler(_repository.Connection);
			bool recorded = false;

			foreach (IGrouping<Guid, OrchestrationNodePhases> missedOfEvent in _repository.NodePhases.GetOverdueResumes(now - MissedResumeGrace).GroupBy(x => x.EventReference.ID))
			{
				if (excludedEventIds != null && excludedEventIds.Contains(missedOfEvent.Key))
				{
					continue;
				}

				if (!_repository.TryOwnExecution(missedOfEvent.Key, TimeSpan.FromMinutes(1), out var guard))
				{
					continue;
				}

				using var ownership = guard;
				var missedResumes = _repository.NodePhases.GetPendingResumes(missedOfEvent.Key)
					.Where(x => x.ResumeTime < now - MissedResumeGrace).ToList();
				if (missedResumes.Count == 0)
				{
					continue;
				}

				OrchestrationEvent orchestrationEvent = _repository.Read(missedOfEvent.Key);
				if (orchestrationEvent?.EventState == EventState.Configuring)
				{
					orchestrationEvent.InternalSetState(EventState.Failed);
					foreach (var missed in missedResumes)
					{
						orchestrationEvent.AppendFailureInfo($"The orchestration of node '{missed.NodeId}' was not resumed: the resume that was due at {missed.ResumeTime:u} did not run.");
					}

					if (orchestrationEvent.ActualStartTime != null)
					{
						orchestrationEvent.OrchestrationDuration = now - orchestrationEvent.ActualStartTime;
					}

					MarkPlanNotificationPending(orchestrationEvent, now);
					_repository.CreateOrUpdate(orchestrationEvent);
					recorded |= orchestrationEvent.PendingPlanNotification != null;
				}

				// Keep the evidence discoverable until both the failure and its notification have been saved.
				foreach (var missed in missedResumes)
				{
					if (_repository.NodePhases.TryClearResume(missed))
					{
						resumeScheduler.DeleteResumeTask(missed.ResumeSchedulerReference);
					}
				}
			}

			if (recorded && !deferDelivery)
			{
				new PlanFailureNotifier(_repository, planHelper).DeliverDue(now);
			}
		}

		// The notification is saved together with the failure, so it survives when this run stops before delivering it.
		private void MarkPlanNotificationPending(OrchestrationEvent failed, DateTimeOffset now)
		{
			if (failed.EventType == EventType.Other)
			{
				return;
			}

			if (!_repository.CanStorePlanNotifications())
			{
				throw new InvalidOperationException("Run MediaOps Live setup before checking missed events: the PLAN notification fields are missing.");
			}

			failed.MarkPlanNotificationPending(now);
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