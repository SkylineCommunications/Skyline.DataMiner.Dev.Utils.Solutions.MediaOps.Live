namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tests.Automation.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Threading.Tasks;

	using Moq;
	using Newtonsoft.Json;

	using Skyline.DataMiner.Automation;
	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting;

	using OrchestrationScriptInput = Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Objects.OrchestrationScriptInput;

	[TestClass]
	public sealed class OrchestrationEventRetryTests
	{
		private const string NodeId = "node-a";

		[TestMethod]
		public void ScheduledEvents_ArrivingAfterGraceFailWithoutExecutingAndCanBeRetried()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			var scheduledTime = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			ev.EventTime = scheduledTime;
			repository.CreateOrUpdate(ev);

			api.Orchestration.ExecuteScheduledEvents([ev.ID], scheduledTime, scheduledTime.AddMinutes(6), api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void ScheduledEvents_AtGraceBoundaryExecuteNormally()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			var scheduledTime = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			ev.EventTime = scheduledTime;
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);

			api.Orchestration.ExecuteScheduledEvents([ev.ID], scheduledTime, scheduledTime.AddMinutes(5), api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void ScheduledEvents_ChangedOccurrenceOrFailedEventIsNotExecuted()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var rescheduled = SaveEvent(api, out _);
			var failed = SaveEvent(api, out _);
			var scheduledTime = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			rescheduled.EventTime = scheduledTime.AddMinutes(1);
			failed.EventTime = scheduledTime;
			failed.InternalSetState(EventState.Failed);
			repository.CreateOrUpdate(new[] { rescheduled, failed });

			api.Orchestration.ExecuteScheduledEvents([rescheduled.ID, failed.ID], scheduledTime, scheduledTime, api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Confirmed, GetEvent(api, rescheduled.ID).EventState);
			Assert.AreEqual(EventState.Failed, GetEvent(api, failed.ID).EventState);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void ScheduledEvents_DeletedAfterDispatchLoad_IsNotRecreatedOrExecuted()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var start = SaveEvent(api, out _);
			var stop = SaveEvent(api, out _);
			start.EventType = EventType.Start;
			stop.EventType = EventType.Stop;
			stop.JobInfoReference = start.JobInfoReference;
			stop.EventTime = start.EventTime;
			repository.CreateOrUpdate(new[] { start, stop });
			var helper = new Mock<IMediaOpsPlanHelper>();
			helper.Setup(x => x.UpdateJobState(It.Is<OrchestrationEvent>(e => e.ID == start.ID)))
				.Callback(() => repository.Delete(stop));

			// Both configurations are loaded together, but Stop starts only after Start finishes.
			Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.ExecuteScheduledEvents(
				[start.ID, stop.ID], start.EventTime.Value, start.EventTime.Value, helper.Object));

			Assert.IsNull(repository.Read(stop.ID));
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void ManualDispatch_CanStillCreateANewEvent()
		{
			var api = new MediaOpsLiveSimulation().Api;
			var ev = new OrchestrationEventConfiguration
			{
				Name = "Manual event",
				EventType = EventType.Other,
				EventTime = DateTimeOffset.UtcNow,
				JobInfoReference = SaveEvent(api, out _).JobInfoReference,
			};

			api.Orchestration.ExecuteEventsNow(new[] { ev }, api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, new OrchestrationEventRepository(api).Read(ev.ID).EventState);
		}

		[TestMethod]
		public void ScheduledEvents_TooEarlyTaskIsRejected()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			var scheduledTime = ev.EventTime.Value;

			Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.ExecuteScheduledEvents(
				[ev.ID], scheduledTime, scheduledTime.AddSeconds(-6), api.GetMediaOpsPlanHelper()));

			Assert.AreEqual(EventState.Confirmed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void ScheduledEvents_ExplicitImmediateExecutionStillRunsAnOverdueEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			ev.EventTime = DateTimeOffset.UtcNow.AddMinutes(-10);
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedScheduledEvents_CanBeCheckedWithoutSynchronizingTheWindow()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			ev.EventTime = DateTimeOffset.UtcNow.AddMinutes(-10);
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);

			api.Orchestration.FailMissedScheduledEvents(api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedInitialEvents_ReusedSlidingWindowChecksTheCurrentTime()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			var now = DateTimeOffset.UtcNow;
			var helper = new Live.Orchestration.OrchestrationHelper(api.SlcOrchestrationHelper, api, () => now);
			ev.EventTime = now;
			repository.CreateOrUpdate(ev);

			helper.SyncCurrentSlidingWindow(api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Confirmed, repository.Read(ev.ID).EventState);
			now = now.AddMinutes(6);
			helper.SyncCurrentSlidingWindow(api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedInitialEvents_FailsOnlyOverdueConfirmedEventsAndNotifiesOnce()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var missed = SaveEvent(api, out _);
			var withinGrace = SaveEvent(api, out _);
			var completed = SaveEvent(api, out _);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			missed.EventTime = now.AddMinutes(-6);
			missed.EventType = EventType.PrerollStart;
			withinGrace.EventTime = now.AddMinutes(-5);
			completed.EventTime = now.AddMinutes(-6);
			completed.InternalSetState(EventState.Completed);
			repository.CreateOrUpdate(new[] { missed, withinGrace, completed });
			var planHelper = new Mock<IMediaOpsPlanHelper>();
			var cleanup = new OrchestrationCleanup(repository);

			cleanup.FailMissedInitialEvents(now, planHelper.Object);
			cleanup.FailMissedInitialEvents(now, planHelper.Object);

			var stored = GetEvent(api, missed.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			StringAssert.Contains(stored.FailureInfo, "DataMiner Agent outage or delayed execution");
			Assert.AreEqual(EventState.Confirmed, GetEvent(api, withinGrace.ID).EventState);
			Assert.AreEqual(EventState.Completed, GetEvent(api, completed.ID).EventState);
			planHelper.Verify(x => x.UpdateJobState(It.Is<OrchestrationEvent>(e => e.ID == missed.ID && e.EventState == EventState.Failed)), Times.Once);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedInitialEvents_StaleCandidateDoesNotFailChangedOrRescheduledEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			ev.EventTime = now.AddMinutes(-10);
			repository.CreateOrUpdate(ev);
			var candidate = repository.Read(ev.ID);
			ev.EventTime = now.AddMinutes(-9);
			repository.CreateOrUpdate(ev);
			var cleanup = new OrchestrationCleanup(repository);

			Assert.IsNull(cleanup.FailMissedInitialEvent(candidate, now.AddMinutes(-5)));
			Assert.AreEqual(EventState.Confirmed, repository.Read(ev.ID).EventState);
			candidate = repository.Read(ev.ID);
			ev.InternalSetState(EventState.Configuring);
			repository.CreateOrUpdate(ev);
			Assert.IsNull(cleanup.FailMissedInitialEvent(candidate, now.AddMinutes(-5)));
			Assert.AreEqual(EventState.Configuring, repository.Read(ev.ID).EventState);
		}

		[TestMethod]
		public void MissedInitialEvents_CanBeRetriedExplicitly()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			var now = DateTimeOffset.UtcNow;
			ev.EventTime = now.AddMinutes(-10);
			repository.CreateOrUpdate(ev);

			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedInitialEvents_PlanUnavailable_KeepsEveryFailurePendingUntilTheCheckDeliversIt()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var template = SaveEvent(api, out _);
			var now = DateTimeOffset.UtcNow;
			var events = Enumerable.Range(0, 101).Select(i => new OrchestrationEvent
			{
				Name = $"Missed {i}",
				EventType = EventType.PrerollStart,
				EventState = EventState.Confirmed,
				EventTime = now.AddHours(-1),
				JobInfoReference = template.JobInfoReference,
			}).ToList();
			repository.CreateOrUpdate(events);
			var planHelper = new Mock<IMediaOpsPlanHelper>();
			planHelper.Setup(x => x.UpdateJobState(It.IsAny<OrchestrationEvent>()))
				.Throws(new InvalidOperationException("Plan unavailable"));

			var firstRun = api.Orchestration.FailMissedScheduledEvents(planHelper.Object);

			Assert.IsTrue(events.All(e => repository.Read(e.ID).EventState == EventState.Failed));
			var pending = events.Select(e => repository.Read(e.ID).PendingPlanNotification).ToList();
			Assert.AreEqual(101, firstRun.Pending);
			Assert.HasCount(50, firstRun.FailedDeliveries);
			Assert.AreEqual(51, pending.Count(x => x.Attempts == 0));
			Assert.AreEqual(50, pending.Count(x => x.Attempts == 1 && x.LastError == "Plan unavailable"));
			planHelper.Verify(x => x.UpdateJobState(It.IsAny<OrchestrationEvent>()), Times.Exactly(50));

			var reporter = new FakePlanReporter();
			var notifier = new PlanFailureNotifier(repository, reporter);
			var result = notifier.DeliverDue(now.AddMinutes(1));

			Assert.AreEqual(PlanFailureNotifier.DefaultBatchSize, result.Delivered);
			Assert.AreEqual(101 - PlanFailureNotifier.DefaultBatchSize, result.Pending);
			Assert.AreEqual(firstRun.OldestPending, result.OldestPending);
			Assert.IsEmpty(result.FailedDeliveries);
			Assert.HasCount(PlanFailureNotifier.DefaultBatchSize, reporter.Reported);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedEventsCheck_ReportsFailedDeliveriesAndBacksOffUntilPlanConfirms()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = DateTimeOffset.UtcNow;
			var ev = SaveMissedEvent(api, repository, now);
			var reporter = new FakePlanReporter { Result = PlanReportResult.Retry("Job is locked.") };

			var result = api.Orchestration.FailMissedScheduledEvents(reporter);

			Assert.AreEqual(EventState.Failed, repository.Read(ev.ID).EventState);
			var failed = result.FailedDeliveries.Single();
			Assert.AreEqual(ev.ID, failed.EventId);
			Assert.AreEqual(1, failed.Attempts);
			Assert.AreEqual("Job is locked.", failed.LastError);
			Assert.AreEqual(1, result.Pending);
			Assert.AreEqual(0, result.Delivered);

			var notifier = new PlanFailureNotifier(repository, reporter);
			Assert.AreEqual(0, notifier.DeliverDue(failed.NextAttempt.Value.AddSeconds(-1)).FailedDeliveries.Count, "Expected no attempt before the retry is due.");
			notifier.DeliverDue(failed.NextAttempt.Value);
			var second = repository.Read(ev.ID).PendingPlanNotification;
			Assert.AreEqual(2, second.Attempts);
			Assert.AreEqual(failed.NextAttempt.Value + TimeSpan.FromMinutes(2), second.NextAttempt);
			Assert.AreEqual(failed.Occurrence, second.Occurrence);

			reporter.Result = PlanReportResult.Delivered();
			var delivered = new PlanFailureNotifier(repository, reporter).DeliverDue(second.NextAttempt.Value);

			Assert.AreEqual(1, delivered.Delivered);
			Assert.AreEqual(0, delivered.Pending);
			Assert.IsNull(delivered.OldestPending);
			Assert.IsNull(repository.Read(ev.ID).PendingPlanNotification);
			Assert.AreEqual(3, reporter.Reported.Count(x => x == ev.ID));
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void MissedEventsCheck_OverlappingCheckHonorsStoredBackoff()
		{
			var api = new MediaOpsLiveSimulation().Api;
			var repository = new OrchestrationEventRepository(api);
			var now = DateTimeOffset.UtcNow;
			var ev = SaveMissedEvent(api, repository, now);
			var reporter = new FakePlanReporter { Result = PlanReportResult.Retry("PLAN unavailable") };
			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, reporter, deferDelivery: true);
			var observed = repository.Read(ev.ID).PendingPlanNotification;

			new PlanFailureNotifier(repository, reporter).Deliver(observed, now, out var postponed);
			var overlapping = new PlanFailureNotifier(repository, reporter).Deliver(observed, now, out _);

			Assert.AreEqual(PlanFailureNotifier.DeliveryOutcome.Skipped, overlapping);
			Assert.HasCount(1, reporter.Reported);
			var stored = repository.Read(ev.ID).PendingPlanNotification;
			Assert.AreEqual(1, stored.Attempts);
			Assert.AreEqual(postponed.NextAttempt, stored.NextAttempt);
		}

		[TestMethod]
		public void MissedEventsCheck_RetryDelayDoublesUpToOneHour()
		{
			Assert.AreEqual(TimeSpan.FromMinutes(1), PlanFailureNotifier.GetRetryDelay(1));
			Assert.AreEqual(TimeSpan.FromMinutes(32), PlanFailureNotifier.GetRetryDelay(6));
			Assert.AreEqual(TimeSpan.FromHours(1), PlanFailureNotifier.GetRetryDelay(7));
			Assert.AreEqual(TimeSpan.FromHours(1), PlanFailureNotifier.GetRetryDelay(int.MaxValue));
		}

		[TestMethod]
		public void MissedEventsCheck_OneUndeliverableFailure_DoesNotBlockTheOthers()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			var broken = SaveMissedEvent(api, repository, now);
			var healthy = SaveMissedEvent(api, repository, now);
			var reporter = new FakePlanReporter { Throws = broken.ID };

			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, reporter);

			Assert.IsNull(repository.Read(healthy.ID).PendingPlanNotification);
			var pending = repository.Read(broken.ID).PendingPlanNotification;
			Assert.IsNotNull(pending);
			StringAssert.Contains(pending.LastError, "Unknown job");
		}

		[TestMethod]
		public void MissedEventsCheck_NotApplicableFailure_IsAcknowledged()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			var ev = SaveMissedEvent(api, repository, now);
			var reporter = new FakePlanReporter { Result = PlanReportResult.NotApplicable("MediaOps.PLAN is not installed.") };

			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, reporter);

			Assert.AreEqual(EventState.Failed, repository.Read(ev.ID).EventState);
			Assert.IsNull(repository.Read(ev.ID).PendingPlanNotification);
		}

		[TestMethod]
		public void MissedEventsCheck_FailureOfAnEventWithoutPlanJobState_IsNotKept()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			var ev = SaveMissedEvent(api, repository, now, EventType.Other);
			var reporter = new FakePlanReporter { Result = PlanReportResult.Retry("Plan unavailable") };

			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, reporter);

			Assert.AreEqual(EventState.Failed, repository.Read(ev.ID).EventState);
			Assert.IsNull(repository.Read(ev.ID).PendingPlanNotification);
			Assert.AreEqual(0, new PlanFailureNotifier(repository, reporter).DeliverDue(now.AddHours(1)).Pending);
		}

		[TestMethod]
		public void MissedEventsCheck_FailureRecordedBeforeTheUpgrade_IsNotReportedAgain()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			MarkFailed(api, ev.ID, "The scheduled execution did not start.");
			var reporter = new FakePlanReporter();

			var result = new PlanFailureNotifier(repository, reporter).DeliverDue(DateTimeOffset.UtcNow);

			Assert.AreEqual(0, result.Pending);
			Assert.IsEmpty(reporter.Reported);
		}

		[TestMethod]
		public void MissedEventsCheck_RetryInProgressRetainsNotificationForItsTerminalFailure()
		{
			var api = new MediaOpsLiveSimulation().Api;
			var repository = new OrchestrationEventRepository(api);
			var now = DateTimeOffset.UtcNow;
			var ev = SaveEvent(api, out _, "Script_Fail");
			ev.EventType = EventType.PrerollStart;
			ev.EventTime = now.AddMinutes(-10);
			repository.CreateOrUpdate(ev);
			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, new FakePlanReporter { Result = PlanReportResult.Retry("offline") });
			api.Orchestration.RetryEventsInBackground([ev.ID]);
			var reporter = new FakePlanReporter();
			var notifier = new PlanFailureNotifier(repository, reporter);
			Assert.AreEqual(1, notifier.DeliverDue(now.AddMinutes(2)).Pending);
			Assert.IsEmpty(reporter.Reported);

			api.Orchestration.ExecuteBackgroundRetries([ev.ID], api.GetMediaOpsPlanHelper());
			var failed = repository.Read(ev.ID);
			Assert.AreEqual(EventState.Failed, failed.EventState);
			Assert.AreEqual(0, notifier.DeliverDue(now.AddMinutes(3)).Pending);
			Assert.AreEqual(EventState.Failed, reporter.LastState);
			Assert.AreEqual(failed.FailureInfo, reporter.LastFailure);
		}

		[TestMethod]
		public void InterruptedExecution_OnlyFailsAnUnownedConfiguringEventOutsideGrace()
		{
			var api = new MediaOpsLiveSimulation().Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveMissedEvent(api, repository, DateTimeOffset.UtcNow);
			SetEventState(api, ev.ID, EventState.Configuring);
			var stored = repository.Read(ev.ID);
			var cleanup = new OrchestrationCleanup(repository);
			var afterGrace = stored.LastModified.AddMinutes(6);
			cleanup.FailInterruptedExecutions(stored.LastModified.AddMinutes(5));
			Assert.AreEqual(EventState.Configuring, repository.Read(ev.ID).EventState);
			Assert.IsTrue(repository.TryOwnExecution(ev.ID, TimeSpan.FromMinutes(1), out var guard));
			using (guard)
			{
				cleanup.FailInterruptedExecutions(afterGrace);
				Assert.AreEqual(EventState.Configuring, repository.Read(ev.ID).EventState);
			}

			cleanup.FailInterruptedExecutions(afterGrace);
			var failed = repository.Read(ev.ID);
			Assert.AreEqual(EventState.Failed, failed.EventState);
			Assert.IsNotNull(failed.PendingPlanNotification);
			StringAssert.Contains(failed.FailureInfo, "interrupted");
		}

		[TestMethod]
		public void MissedEventsCheck_DuringScriptExecutionCannotFailTheClaimedEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveMissedEvent(api, repository, DateTimeOffset.UtcNow);
			var candidate = repository.Read(ev.ID);
			EventState? observed = null;
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = _ =>
			{
				var cleanup = new OrchestrationCleanup(repository);
				var later = DateTimeOffset.UtcNow.AddMinutes(10);
				cleanup.FailMissedInitialEvent(candidate, later.AddMinutes(-5));
				cleanup.FailInterruptedExecutions(later);
				observed = repository.Read(ev.ID).EventState;
				return null;
			};

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Configuring, observed);
			Assert.AreEqual(EventState.Completed, repository.Read(ev.ID).EventState);
			Assert.IsNull(repository.Read(ev.ID).PendingPlanNotification);
		}

		[TestMethod]
		public void MissedEventsCheck_RetriedEvent_NoLongerReportsTheOldFailure()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = DateTimeOffset.UtcNow;
			var ev = SaveMissedEvent(api, repository, now);
			var unavailable = new FakePlanReporter { Result = PlanReportResult.Retry("Plan unavailable") };
			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, unavailable);

			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());
			var reporter = new FakePlanReporter();
			var result = new PlanFailureNotifier(repository, reporter).DeliverDue(now.AddHours(1));

			Assert.AreEqual(EventState.Completed, repository.Read(ev.ID).EventState);
			Assert.AreEqual(1, result.Delivered);
			Assert.AreEqual(0, result.Pending);
			CollectionAssert.AreEqual(new[] { ev.ID }, reporter.Reported);
			Assert.AreEqual(EventState.Completed, reporter.LastState);
		}

		[TestMethod]
		public void MissedEventsCheck_StaleCopyOfTheEvent_NeitherDropsNorRestoresThePendingFailure()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			var ev = SaveMissedEvent(api, repository, now);
			var copyBeforeFailure = repository.Read(ev.ID);
			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, new FakePlanReporter { Result = PlanReportResult.Retry("Plan unavailable") });
			var copyWhilePending = repository.Read(ev.ID);

			copyBeforeFailure.Name = "Renamed";
			Assert.ThrowsExactly<InvalidOperationException>(() => repository.CreateOrUpdate(copyBeforeFailure));
			Assert.AreEqual(EventState.Failed, repository.Read(ev.ID).EventState);
			Assert.IsNotNull(repository.Read(ev.ID).PendingPlanNotification, "A copy read before the failure dropped the pending notification.");

			new PlanFailureNotifier(repository, new FakePlanReporter()).DeliverDue(now.AddHours(1));
			copyWhilePending.Name = "Renamed again";
			repository.CreateOrUpdate(copyWhilePending);
			Assert.IsNull(repository.Read(ev.ID).PendingPlanNotification, "A copy read while pending restored a delivered notification.");
		}

		[TestMethod]
		public void MissedEventsCheck_NotificationOfAnEarlierFailure_DoesNotAcknowledgeANewerOne()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
			var ev = SaveMissedEvent(api, repository, now);
			new OrchestrationCleanup(repository).FailMissedInitialEvents(now, new FakePlanReporter { Result = PlanReportResult.Retry("Plan unavailable") });
			var earlier = repository.Read(ev.ID).PendingPlanNotification;
			var current = repository.Read(ev.ID);
			current.MarkPlanNotificationPending(now.AddMinutes(1));
			repository.CreateOrUpdate(current);
			var reporter = new FakePlanReporter();

			var outcome = new PlanFailureNotifier(repository, reporter).Deliver(earlier, now.AddMinutes(2), out _);

			Assert.AreEqual(PlanFailureNotifier.DeliveryOutcome.Skipped, outcome);
			Assert.IsEmpty(reporter.Reported);
			Assert.AreEqual(current.PendingPlanNotification.Occurrence, repository.Read(ev.ID).PendingPlanNotification.Occurrence);
		}

		[TestMethod]
		public void OrchestrationEventRetry_FailedEvent_RunsAgainAndCompletes()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			MarkFailed(api, ev.ID, "Phase 'spin-up' failed: Encoder offline.");
			int executedBefore = CountNodeScriptExecutions(simulation, resume: false);

			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Completed, stored.EventState);
			Assert.IsTrue(String.IsNullOrEmpty(stored.FailureInfo), stored.FailureInfo);
			Assert.AreEqual(executedBefore + 1, CountNodeScriptExecutions(simulation, resume: false));
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: true));
		}

		[TestMethod]
		public async Task OrchestrationEventRetry_Async_RunsTheFailedEventAgainAndCompletes()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			MarkFailed(api, ev.ID, "Phase 'spin-up' failed: Encoder offline.");
			int executedBefore = CountNodeScriptExecutions(simulation, resume: false);

			await api.Orchestration.RetryEventsAsync([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(executedBefore + 1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void OrchestrationEventRetry_InBackground_HandsTheEventOffAndRejectsASecondRetry()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			MarkFailed(api, ev.ID, "Phase 'spin-up' failed: Encoder offline.");
			int runsBefore = CountNodeScriptExecutions(simulation, resume: false);

			api.Orchestration.RetryEventsInBackground([ev.ID]);

			var handedOff = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Configuring, handedOff.EventState);
			Assert.IsTrue(String.IsNullOrEmpty(handedOff.FailureInfo), handedOff.FailureInfo);
			Assert.AreEqual(runsBefore, CountNodeScriptExecutions(simulation, resume: false), "Expected the retry not to run in the caller.");

			var launched = simulation.Dms.ExecutedScripts.Single(x => x.ScriptName == Constants.OrchestrationRetryScriptName);
			Assert.Contains("DEFER:TRUE", launched.Options.Sa);
			Assert.Contains(
				option => option.StartsWith($"PARAMETERBYNAME:{Constants.OrchestrationScriptEventIdsParameter}:") && option.Contains(ev.ID.ToString()),
				launched.Options.Sa);
			Assert.DoesNotContain(
				option => option.StartsWith($"PARAMETERBYNAME:{Constants.OrchestrationScriptScheduledTicksParameter}:"),
				launched.Options.Sa,
				"The retry script does not declare the scheduled ticks parameter.");

			var second = Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.RetryEventsInBackground([ev.ID]));
			StringAssert.Contains(second.Message, "is Configuring and cannot be retried");
			Assert.HasCount(1, simulation.Dms.ExecutedScripts.Where(x => x.ScriptName == Constants.OrchestrationRetryScriptName));
		}

		[TestMethod]
		public void OrchestrationEventRetry_InBackground_WhenEventIsLocked_DoesNotHandOffAndCanBeRetriedLater()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			MarkFailed(api, ev.ID, "The scheduled execution did not start.");
			Assert.IsTrue(PhaseExecutionGuard.TryAcquireEvent(api.Connection, TimeSpan.FromMinutes(1), null, ev.ID, out var guard));

			using (guard)
			{
				var exception = Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.RetryEventsInBackground([ev.ID]));
				StringAssert.Contains(exception.Message, ev.ID.ToString());
				Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
				Assert.AreEqual("The scheduled execution did not start.", GetEvent(api, ev.ID).FailureInfo);
				Assert.IsEmpty(simulation.Dms.ExecutedScripts.Where(x => x.ScriptName == Constants.OrchestrationRetryScriptName));
			}

			api.Orchestration.RetryEventsInBackground([ev.ID]);

			Assert.AreEqual(EventState.Configuring, GetEvent(api, ev.ID).EventState);
			Assert.HasCount(1, simulation.Dms.ExecutedScripts.Where(x => x.ScriptName == Constants.OrchestrationRetryScriptName));
			api.Orchestration.ExecuteBackgroundRetries([ev.ID], api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void OrchestrationEventRetry_InBackground_LaterWriteFailureRestoresEarlierClaims()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ids = new[] { SaveEvent(api, out _).ID, SaveEvent(api, out _).ID };
			foreach (var id in ids)
			{
				MarkFailed(api, id, $"Failure for {id}");
			}

			var last = api.Orchestration.GetEventConfigurationsById(ids).Last();
			Assert.IsTrue(PhaseExecutionGuard.TryAcquireEvent(api.Connection, TimeSpan.FromMinutes(1), null, last.ID, "OrchestrationWrite", out var held));
			using (held)
			{
				Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.RetryEventsInBackground(ids));
			}

			foreach (var id in ids)
			{
				var stored = GetEvent(api, id);
				Assert.AreEqual(EventState.Failed, stored.EventState);
				Assert.AreEqual($"Failure for {id}", stored.FailureInfo);
			}

			Assert.IsEmpty(simulation.Dms.ExecutedScripts.Where(x => x.ScriptName == Constants.OrchestrationRetryScriptName));
		}

		[TestMethod]
		public void OrchestrationEventRetry_InBackground_WhenOneEventIsLocked_ReleasesTheOtherLocks()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var events = new[] { SaveEvent(api, out _), SaveEvent(api, out _) }.OrderBy(x => x.ID).ToArray();
			foreach (var ev in events)
			{
				MarkFailed(api, ev.ID, "Missed.");
			}

			Assert.IsTrue(PhaseExecutionGuard.TryAcquireEvent(api.Connection, TimeSpan.FromMinutes(1), null, events[1].ID, out var held));
			using (held)
			{
				Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.RetryEventsInBackground(events.Select(x => x.ID)));
				Assert.IsTrue(PhaseExecutionGuard.TryAcquireEvent(api.Connection, TimeSpan.FromMinutes(1), null, events[0].ID, out var released));
				released.Dispose();
			}

			Assert.AreEqual(EventState.Failed, GetEvent(api, events[0].ID).EventState);
			Assert.AreEqual(EventState.Failed, GetEvent(api, events[1].ID).EventState);
			Assert.IsEmpty(simulation.Dms.ExecutedScripts.Where(x => x.ScriptName == Constants.OrchestrationRetryScriptName));
		}

		[TestMethod]
		public void OrchestrationEventRetry_BackgroundRetries_RunTheHandedOffEventAndSkipTheOthers()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var handedOff = SaveEvent(api, out _);
			var notHandedOff = SaveEvent(api, out _);
			api.Orchestration.ExecuteEventsNow([handedOff.ID, notHandedOff.ID], api.GetMediaOpsPlanHelper());
			MarkFailed(api, handedOff.ID, "Encoder offline.");
			api.Orchestration.RetryEventsInBackground([handedOff.ID]);
			int runsBefore = CountNodeScriptExecutions(simulation, resume: false);

			api.Orchestration.ExecuteBackgroundRetries([handedOff.ID, notHandedOff.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, handedOff.ID).EventState);
			Assert.AreEqual(EventState.Completed, GetEvent(api, notHandedOff.ID).EventState);
			Assert.AreEqual(runsBefore + 1, CountNodeScriptExecutions(simulation, resume: false), "Expected only the handed-off event to run.");
		}

		[TestMethod]
		public void OrchestrationEventRetry_KeepsTheFirstActualStartTime()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			var firstStart = GetEvent(api, ev.ID).ActualStartTime;

			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.IsNotNull(firstStart);
			Assert.AreEqual(firstStart, GetEvent(api, ev.ID).ActualStartTime);
		}

		[TestMethod]
		public void OrchestrationEventRetry_NodeScriptThatFailsAgain_FailsTheEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _, script: "Script_Fail");
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);

			api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			Assert.IsFalse(String.IsNullOrEmpty(stored.FailureInfo));
		}

		[TestMethod]
		[DataRow("Script_Success", EventState.Completed)]
		[DataRow("Script_Fail", EventState.Failed)]
		public void OrchestrationEventExecution_PlanNotificationFails_KeepsTheOrchestrationResult(string script, EventState expectedState)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _, script);
			ev.EventType = EventType.PrerollStart;
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);
			var planHelper = new Mock<IMediaOpsPlanHelper>();
			planHelper.Setup(x => x.UpdateJobState(It.IsAny<OrchestrationEvent>()))
				.Throws(new InvalidOperationException("Plan unavailable"));

			var exception = Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.ExecuteEventsNow([ev.ID], planHelper.Object));

			Assert.AreEqual("Plan unavailable", exception.Message);
			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(expectedState, stored.EventState);
			if (expectedState == EventState.Failed)
			{
				Assert.IsFalse(String.IsNullOrEmpty(stored.FailureInfo));
			}
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public async Task OrchestrationEventExecution_StaleSnapshotOfFailedEvent_DoesNotExecuteIt(bool asynchronous)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var missed = SaveEvent(api, out _);
			var healthy = SaveEvent(api, out _);
			var missedTask = missed.SchedulerReference;
			MarkFailed(api, missed.ID, "The scheduled execution did not start.");
			var planHelper = api.GetMediaOpsPlanHelper();

			InvalidOperationException exception;
			if (asynchronous)
			{
				exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
					() => api.Orchestration.ExecuteEventsNowAsync([missed, healthy], planHelper));
			}
			else
			{
				exception = Assert.ThrowsExactly<InvalidOperationException>(
					() => api.Orchestration.ExecuteEventsNow([missed, healthy], planHelper));
			}

			StringAssert.Contains(exception.Message, missed.ID.ToString());
			var stored = GetEvent(api, missed.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			Assert.AreEqual("The scheduled execution did not start.", stored.FailureInfo);
			Assert.AreEqual(missedTask, stored.SchedulerReference);
			Assert.AreEqual(EventState.Completed, GetEvent(api, healthy.ID).EventState);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: false));

			api.Orchestration.RetryEvents([missed.ID], planHelper);

			Assert.AreEqual(EventState.Completed, GetEvent(api, missed.ID).EventState);
			Assert.AreEqual(2, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		[DataRow(EventState.Draft)]
		[DataRow(EventState.Confirmed)]
		[DataRow(EventState.Configuring)]
		[DataRow(EventState.Cancelled)]
		public void OrchestrationEventRetry_EventThatIsNotCompletedOrFailed_Throws(EventState state)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);
			SetEventState(api, ev.ID, state);

			var exception = Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.RetryEvents([ev.ID], api.GetMediaOpsPlanHelper()));

			StringAssert.Contains(exception.Message, $"is {state} and cannot be retried");
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: false));
		}

		[TestMethod]
		public void OrchestrationEventPhases_ReadingAnEvent_ExposesThePhasesOfAllNodes()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out string jobReference);
			var now = DateTimeOffset.UtcNow;

			var transport = api.Orchestration.NodePhases.GetOrCreateNodePhases(ev.JobInfoReference.Value.ID, ev.ID, "node-b");
			transport.Phases.Add(new OrchestrationPhaseStatus { Key = "configure", Order = 1, State = PhaseState.Failed, Message = "Encoder offline.", LastUpdated = now, Started = now, Ended = now });
			transport.Phases.Add(new OrchestrationPhaseStatus { Key = "spin-up", Order = 0, State = PhaseState.Completed, LastUpdated = now, Started = now, Ended = now });
			api.Orchestration.NodePhases.CreateOrUpdate(transport);

			var encoder = api.Orchestration.NodePhases.GetOrCreateNodePhases(ev.JobInfoReference.Value.ID, ev.ID, NodeId);
			encoder.Phases.Add(new OrchestrationPhaseStatus { Key = "go-live", Order = 0, State = PhaseState.InProgress, Message = "Starting.", LastUpdated = now, Started = now });
			api.Orchestration.NodePhases.CreateOrUpdate(encoder);

			var fromEvent = api.Orchestration.GetEventPhases(new[] { ev.ID })[ev.ID];
			var fromJobEvent = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference).OrchestrationEvents.Single();
			var fromJob = api.Orchestration.GetEventPhases(new[] { fromJobEvent.ID })[fromJobEvent.ID];

			foreach (var phases in new[] { fromEvent, fromJob })
			{
				CollectionAssert.AreEqual(new[] { "node-a/go-live", "node-b/spin-up", "node-b/configure" }, phases.Select(x => $"{x.NodeId}/{x.Key}").ToArray());

				var failed = phases.Single(x => x.Key == "configure");
				Assert.AreEqual(PhaseState.Failed, failed.State);
				Assert.AreEqual("Encoder offline.", failed.Message);
				Assert.AreEqual(1, failed.Order);

				var inProgress = phases.Single(x => x.Key == "go-live");
				Assert.AreEqual(PhaseState.InProgress, inProgress.State);
				Assert.AreEqual("Starting.", inProgress.Message);
				Assert.IsNull(inProgress.Ended);
			}
		}

		[TestMethod]
		public void OrchestrationEventPhases_EventWithoutPhases_IsEmpty()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEvent(api, out _);

			Assert.IsEmpty(api.Orchestration.GetEventPhases(new[] { ev.ID })[ev.ID]);
			Assert.IsEmpty(api.Orchestration.GetEventPhases(new[] { Guid.NewGuid() }).Values.Single());
		}

		[TestMethod]
		public void OrchestrationScript_FailedPhase_ReportsTheReasonWithoutAStackTrace()
		{
			var script = new FailingScript();

			var output = script.OnRequestScriptInfoRequest(Mock.Of<IEngine>(), CreatePerformOrchestrationRequest());

			Assert.AreEqual("Phase 'spin-up' failed: Encoder offline.", output.Data[OrchestrationScriptConstants.ScriptOutputError]);
		}

		[TestMethod]
		public void OrchestrationScript_UnexpectedException_KeepsTheDetails()
		{
			var script = new CrashingScript();

			var output = script.OnRequestScriptInfoRequest(Mock.Of<IEngine>(), CreatePerformOrchestrationRequest());

			StringAssert.Contains(output.Data[OrchestrationScriptConstants.ScriptOutputError], typeof(NotSupportedException).FullName);
		}

		private static RequestScriptInfoInput CreatePerformOrchestrationRequest()
		{
			return new RequestScriptInfoInput
			{
				Data = new Dictionary<string, string>
				{
					[OrchestrationScriptConstants.OrchestrationScriptActionRequestScriptInfoKey] = nameof(OrchestrationScriptAction.PerformOrchestration),
					[OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey] = JsonConvert.SerializeObject(new OrchestrationScriptInput()),
				},
			};
		}

		private static OrchestrationEventConfiguration SaveEvent(MediaOpsLiveApi api, out string jobReference, string script = "Script_Success")
		{
			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Cloud Event",
				Configuration =
				{
					NodeConfigurations =
					{
						new NodeConfiguration { NodeId = NodeId, NodeLabel = "Encoder", OrchestrationScriptName = script },
					},
				},
			};

			jobReference = Guid.NewGuid().ToString();
			var job = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(jobReference);
			job.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(job);

			return ev;
		}

		private static OrchestrationEventConfiguration SaveMissedEvent(MediaOpsLiveApi api, OrchestrationEventRepository repository, DateTimeOffset now, EventType eventType = EventType.PrerollStart)
		{
			var ev = SaveEvent(api, out _);
			ev.EventType = eventType;
			ev.EventTime = now.AddMinutes(-10);
			repository.CreateOrUpdate(ev);
			return ev;
		}

		private static void MarkFailed(MediaOpsLiveApi api, Guid eventId, string failureInfo)
		{
			var ev = GetEvent(api, eventId);
			ev.InternalSetState(EventState.Failed);
			ev.FailureInfo = failureInfo;
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);
		}

		private static void SetEventState(MediaOpsLiveApi api, Guid eventId, EventState state)
		{
			var ev = GetEvent(api, eventId);
			ev.InternalSetState(state);
			new OrchestrationEventRepository(api).CreateOrUpdate(ev);
		}

		private static OrchestrationEventConfiguration GetEvent(MediaOpsLiveApi api, Guid eventId)
		{
			return api.Orchestration.GetEventConfigurationsById([eventId]).Single();
		}

		private static int CountNodeScriptExecutions(MediaOpsLiveSimulation simulation, bool resume)
		{
			return simulation.Dms.ExecutedScripts
				.Where(x => x.ScriptName == "Script_Success")
				.Select(x => x.CustomEntryPoint?.Parameters?.OfType<RequestScriptInfoInput>().FirstOrDefault()?.Data)
				.Count(data => data != null
					&& data.TryGetValue(OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey, out var input)
					&& input.Contains(OrchestrationScriptInternalInput.ResumeMetadataKey) == resume);
		}

		private sealed class FakePlanReporter : IMediaOpsPlanHelper, IPlanFailureReporter
		{
			public PlanReportResult Result { get; set; } = PlanReportResult.Delivered();

			public Guid? Throws { get; set; }

			public List<Guid> Reported { get; } = new List<Guid>();

			public EventState LastState { get; private set; }

			public string LastFailure { get; private set; }

			public void UpdateJobState(OrchestrationEvent orchestrationEvent) => throw new NotSupportedException();

			public PlanReportResult ReportFailure(OrchestrationEvent orchestrationEvent)
			{
				Reported.Add(orchestrationEvent.ID);
				LastState = orchestrationEvent.EventState;
				LastFailure = orchestrationEvent.FailureInfo;
				if (orchestrationEvent.ID == Throws)
				{
					throw new InvalidOperationException("Unknown job.");
				}

				return Result;
			}
		}

		private sealed class FailingScript : OrchestrationScript
		{
			public override IEnumerable<OrchestrationPhase> GetPhases()
			{
				yield return Phase.Execute("spin-up", _ => PhaseStatus.Failed("Encoder offline."));
			}

			public override IEnumerable<IOrchestrationParameters> GetParameters() => Array.Empty<IOrchestrationParameters>();
		}

		private sealed class CrashingScript : OrchestrationScript
		{
			public override void Orchestrate(IEngine engine) => throw new NotSupportedException("Unexpected.");

			public override IEnumerable<IOrchestrationParameters> GetParameters() => Array.Empty<IOrchestrationParameters>();
		}
	}
}
