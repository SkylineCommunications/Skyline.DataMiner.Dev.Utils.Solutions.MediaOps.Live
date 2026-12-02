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
		public void MissedInitialEvents_SlidingWindowFailsOverdueEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var ev = SaveEvent(api, out _);
			var now = DateTimeOffset.UtcNow;
			ev.EventTime = now.AddMinutes(-10);
			repository.CreateOrUpdate(ev);

			api.Orchestration.SyncCurrentSlidingWindow(now, api.GetMediaOpsPlanHelper());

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
		public void MissedInitialEvents_ProcessesEveryPageAndPersistsBeforeReportingFailures()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repository = new OrchestrationEventRepository(api);
			var template = SaveEvent(api, out _);
			var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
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

			var exception = Assert.ThrowsExactly<AggregateException>(() => new OrchestrationCleanup(repository).FailMissedInitialEvents(now, planHelper.Object));

			Assert.HasCount(101, exception.InnerExceptions);
			Assert.IsTrue(events.All(e => repository.Read(e.ID).EventState == EventState.Failed));
			planHelper.Verify(x => x.UpdateJobState(It.IsAny<OrchestrationEvent>()), Times.Exactly(101));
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
