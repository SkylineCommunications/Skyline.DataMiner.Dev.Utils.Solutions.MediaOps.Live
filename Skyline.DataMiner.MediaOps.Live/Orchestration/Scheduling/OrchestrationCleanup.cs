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

			var tasks = resumeScheduler.GetResumeTasksBefore(time);
			foreach (var task in tasks.Except(_repository.NodePhases.GetReferencedResumeTasks(tasks)))
			{
				resumeScheduler.DeleteResumeTask(task);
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
		internal AggregateException FailMissedResumes(DateTimeOffset now, IMediaOpsPlanHelper planHelper, ICollection<Guid> excludedEventIds = null, bool deferDelivery = false)
		{
			if (planHelper == null)
			{
				throw new ArgumentNullException(nameof(planHelper));
			}

			var resumeScheduler = new OrchestrationResumeScheduler(_repository.Connection);
			bool recorded = false;
			var rearmErrors = new List<Exception>();

			var candidates = _repository.NodePhases.GetOverdueResumes(now - MissedResumeGrace).Select(x => x.EventReference.ID).Distinct();
			if (excludedEventIds == null)
			{
				// The periodic checks also recover recent dispatches and discard obsolete receipts.
				candidates = candidates.Union(_repository.GetEventsWithDeferredResumes());
			}

			foreach (Guid eventId in candidates.ToList())
			{
				if (excludedEventIds != null && excludedEventIds.Contains(eventId))
				{
					continue;
				}

				if (!_repository.TryOwnExecution(eventId, TimeSpan.FromMinutes(1), out var guard))
				{
					continue;
				}

				using var ownership = guard;
				var pending = _repository.NodePhases.GetPendingResumes(eventId);
				var missedResumes = pending.Where(x => x.ResumeTime < now - MissedResumeGrace).ToList();
				HashSet<string> observed = null;
				var deferred = new List<OrchestrationNodePhases>();
				var saved = _repository.UpdateIf(eventId, orchestrationEvent =>
				{
					// Classify against the latest delivery receipts under the same short write lease
					// as the dispatcher. Do not hold it while talking to Scheduler.
					observed = orchestrationEvent.DeferredResumes;
					if (orchestrationEvent.EventState != EventState.Draft && orchestrationEvent.EventState != EventState.Confirmed)
					{
						missedResumes.RemoveAll(x => observed.Contains(x.ResumeOccurrence));
						// A checker can stop after publishing a successor but before acknowledging it.
						// Leave its receipt and its one-shot alone while it is still in the future.
						observed.ExceptWith(pending.Where(x => x.ResumeTime > DateTimeOffset.UtcNow).Select(x => x.ResumeOccurrence));
						deferred.AddRange(pending.Where(x => observed.Contains(x.ResumeOccurrence)));
					}

					if (missedResumes.Count == 0 || orchestrationEvent.EventState != EventState.Configuring)
					{
						return false;
					}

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
					return true;
				});
				recorded |= saved?.PendingPlanNotification != null;

				// Keep the evidence discoverable until both the failure and its notification have been saved.
				foreach (var missed in missedResumes)
				{
					if (_repository.NodePhases.TryClearResume(missed))
					{
						resumeScheduler.DeleteResumeTask(missed.ResumeSchedulerReference);
					}
				}

				var replacements = new List<OrchestrationNodePhases>();
				foreach (var resume in deferred)
				{
					try
					{
						RearmDeferredResume(eventId, resume, replacements);
					}
					catch (Exception ex) when (!(ex is OperationCanceledException))
					{
						// Keep this receipt retryable without preventing other nodes or jobs from recovering.
						observed.Remove(resume.ResumeOccurrence);
						rearmErrors.Add(new InvalidOperationException($"Could not rearm event '{eventId}', node '{resume.NodeId}' on Agent {resume.ResumeSchedulerReference.DmaId}: {ex.Message}", ex));
					}
				}

				// A failed handoff retains its receipt. A consumed or replaced phase no longer matches it.
				if (observed?.Count > 0)
				{
					_repository.UpdateIf(eventId, current =>
					{
						var receipts = current.DeferredResumes;
						receipts.ExceptWith(observed);
						// If publishing the reference was slow, the successor may already have fired
						// against the old reference. Keep it eligible for another check in that case.
						var dueBefore = DateTimeOffset.UtcNow + OrchestrationEventExecutionHelper.ResumeDueMargin;
						receipts.ExceptWith(replacements.Where(x => x.ResumeTime > dueBefore).Select(x => x.ResumeOccurrence));
						current.DeferredResumes = receipts;
						return true;
					});
				}
			}

			if (recorded && !deferDelivery)
			{
				new PlanFailureNotifier(_repository, planHelper).DeliverDue(now);
			}

			return rearmErrors.Count == 0 ? null : new AggregateException("Some phase resumes could not be rearmed; they will be retried.", rearmErrors);
		}

		private void RearmDeferredResume(Guid eventId, OrchestrationNodePhases observed, List<OrchestrationNodePhases> replacements)
		{
			var current = _repository.NodePhases.GetNodePhases(eventId, observed.NodeId);
			if (current?.ResumeOccurrence != observed.ResumeOccurrence)
			{
				return;
			}

			var oldTask = current.ResumeSchedulerReference;
			var scheduler = new OrchestrationResumeScheduler(_repository.Connection, oldTask.DmaId);
			// Scheduler has second precision. Use the same timestamp for the task, phase and receipt.
			var retryTime = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 15);
			var dispatchId = Guid.NewGuid();
			current.ResumeSchedulerReference = scheduler.ScheduleResume(eventId, dispatchId, retryTime);
			current.ResumeDispatchId = dispatchId;
			current.ResumeTime = retryTime;

			// Protect either side of the handoff if the checker stops between the two DOM writes.
			_repository.UpdateIf(eventId, ev =>
			{
				var receipts = ev.DeferredResumes;
				receipts.Add(current.ResumeOccurrence);
				ev.DeferredResumes = receipts;
				return true;
			});
			replacements.Add(_repository.NodePhases.Update(current));
			// The old one-shot is spent. Normal orphan cleanup checks what still owns its ID
			// before deleting it; Scheduler may already have reused that ID.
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