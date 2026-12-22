namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tests.Automation.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;
	using System.Linq;

	using Moq;
	using Newtonsoft.Json;

	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting.Simulation;

	[TestClass]
	public sealed class OrchestrationPhaseResumeTests
	{
		private const string NodeId = "node-a";
		private const int LocalAgentId = 123;

		private readonly FakeClock _clock = new FakeClock();
		private readonly Guid _jobInfoId = Guid.NewGuid();
		private readonly Guid _eventId = Guid.NewGuid();

		[TestMethod]
		public void OrchestrationPhaseResume_LongPollingInterval_SuspendsInsteadOfHoldingTheThread()
		{
			var sleeps = new List<TimeSpan>();
			var phases = CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromSeconds(15));
			var runner = new PhaseRunner(phases, Context(), sleep: sleeps.Add, now: _clock.Now, canSuspend: true);
			var start = _clock.Now();

			var result = runner.Run();

			Assert.IsTrue(result.IsSuccess);
			Assert.IsTrue(result.IsSuspended);
			Assert.IsEmpty(sleeps);
			Assert.AreEqual(1, result.SuspendedAt.PhaseIndex);
			Assert.AreEqual(start, result.SuspendedAt.WaitStarted);
			Assert.AreEqual(start.AddSeconds(15), result.ResumeTime);
			Assert.AreEqual("configure", result.WaitingPhaseKey);
			Assert.AreEqual("Waiting on phase 'spin-up'.", runner.Statuses["configure"].Message);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ShortPollingInterval_HoldsTheThread()
		{
			int polls = 0;
			var sleeps = new List<TimeSpan>();
			var phases = CreateCloudPhases(spinUpStatus: () => ++polls < 3 ? PhaseStatus.InProgress() : PhaseStatus.Completed(), pollEvery: TimeSpan.FromSeconds(5));
			var runner = new PhaseRunner(phases, Context(), sleep: d => { sleeps.Add(d); _clock.Advance(d); }, now: _clock.Now, canSuspend: true);

			var result = runner.Run();

			Assert.IsFalse(result.IsSuspended);
			Assert.IsTrue(result.IsSuccess);
			Assert.IsNotEmpty(sleeps);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_RemainingTimeoutBelowThreshold_HoldsTheThread()
		{
			var sleeps = new List<TimeSpan>();
			var phases = CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromSeconds(30), timeout: TimeSpan.FromMinutes(1));
			var runner = new PhaseRunner(phases, Context(), sleep: d => { sleeps.Add(d); _clock.Advance(d); }, now: _clock.Now, canSuspend: true);

			// The wait started 52 seconds ago, so only 8 seconds remain until the timeout.
			var result = runner.Run(new ResumePoint(1, _clock.Now().AddSeconds(-52)));

			Assert.IsFalse(result.IsSuspended);
			Assert.AreEqual(TimeSpan.FromSeconds(8), sleeps.Single());
			StringAssert.Contains(result.FailureMessage, "did not complete within '1 minute'");
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumePoint_ContinuesAtTheWaitWithoutRevisitingEarlierPhases()
		{
			int spinUps = 0;
			int initStatusCalls = 0;
			bool configured = false;
			var phases = new OrchestrationPhase[]
			{
				Phase.Execute("init", _ => PhaseStatus.InProgress()).WithStatus(_ => { initStatusCalls++; return PhaseStatus.InProgress(); }),
				Phase.Execute("spin-up", _ => { spinUps++; return PhaseStatus.InProgress(); }).WithStatus(_ => PhaseStatus.Completed()),
				Phase.WaitFor("spin-up").PollEvery(TimeSpan.FromSeconds(15)),
				Phase.Execute("configure", _ => { configured = true; return PhaseStatus.Completed(); }),
			};

			var result = new PhaseRunner(phases, Context(), sleep: _clock.Advance, now: _clock.Now, canSuspend: true).Run(new ResumePoint(2, _clock.Now()));

			Assert.IsTrue(result.IsSuccess);
			Assert.AreEqual(0, spinUps);
			Assert.AreEqual(0, initStatusCalls);
			Assert.IsTrue(configured);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_TimeoutSpansExecutions()
		{
			var phases = CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromSeconds(15), timeout: TimeSpan.FromMinutes(30));

			var result = new PhaseRunner(phases, Context(), sleep: _clock.Advance, now: _clock.Now, canSuspend: true)
				.Run(new ResumePoint(1, _clock.Now().AddMinutes(-31)));

			Assert.AreEqual("Phase 'spin-up' did not complete within '30 minutes'.", result.FailureMessage);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumePointThatIsNoWait_WalksAllPhases()
		{
			bool spunUp = false;
			var phases = new OrchestrationPhase[]
			{
				Phase.Execute("spin-up", _ => { spunUp = true; return PhaseStatus.Completed(); }),
			};

			new PhaseRunner(phases, Context(), sleep: _clock.Advance, now: _clock.Now, canSuspend: true).Run(new ResumePoint(0, _clock.Now()));

			Assert.IsTrue(spunUp);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_Suspension_SchedulesAResumeTaskAndStoresTheResumePoint()
		{
			var simulation = new MediaOpsLiveSimulation();
			var phases = CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromMinutes(1));

			var result = Run(simulation, phases, resume: false);

			Assert.IsTrue(result.IsSuspended);

			var task = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			Assert.AreEqual(OrchestrationResumeScheduler.ResumeTaskNaming, task.Description);
			Assert.AreEqual(LocalAgentId, task.HandlingAgentId);

			var stored = simulation.Api.Orchestration.NodePhases.GetNodePhases(_eventId, NodeId);
			Assert.AreEqual(new ScheduledTaskId(LocalAgentId, task.Id), stored.ResumeSchedulerReference);
			var payload = (AutomationScriptInstanceInfo)task.Actions.Single().ScriptInstance.ParameterIdToValue[0];
			Assert.AreEqual(stored.ResumeDispatchId, JsonConvert.DeserializeObject<List<Guid>>(payload.Value).Single());
			Assert.AreEqual(1, stored.ResumePhaseIndex);
			Assert.AreEqual(_clock.Now(), stored.WaitStarted);
			Assert.AreEqual(_clock.Now().AddMinutes(1), stored.ResumeTime);
			Assert.HasCount(1, simulation.Api.Orchestration.NodePhases.GetPendingResumes(_eventId));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_Resume_ContinuesAtTheWaitAndClearsTheSuspension()
		{
			var simulation = new MediaOpsLiveSimulation();
			int spinUps = 0;
			PhaseStatus spinUpStatus = PhaseStatus.InProgress();
			var phases = new OrchestrationPhase[]
			{
				Phase.Execute("spin-up", _ => { spinUps++; return PhaseStatus.InProgress(); }).WithStatus(_ => spinUps == 0 ? PhaseStatus.NotStarted() : spinUpStatus),
				Phase.WaitFor("spin-up").PollEvery(TimeSpan.FromMinutes(1)),
				Phase.Execute("configure", _ => PhaseStatus.Completed()),
			};

			Assert.IsTrue(Run(simulation, phases, resume: false).IsSuspended);

			_clock.Advance(TimeSpan.FromMinutes(1));
			spinUpStatus = PhaseStatus.Completed();
			var result = Run(simulation, phases, resume: true);

			Assert.IsTrue(result.IsSuccess);
			Assert.IsFalse(result.IsSuspended);
			Assert.AreEqual(1, spinUps);
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());

			var stored = simulation.Api.Orchestration.NodePhases.GetNodePhases(_eventId, NodeId);
			Assert.IsNull(stored.ResumeSchedulerReference);
			Assert.IsNull(stored.ResumePhaseIndex);
			Assert.AreEqual(PhaseState.Completed, stored.Phases.Single(x => x.Key == "configure").State);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_SuspendAgain_ReplacesTheResumeTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var phases = CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromMinutes(1));

			Run(simulation, phases, resume: false);
			var firstTask = simulation.Dms.GetAllDmsSchedulerTasks().Single();

			_clock.Advance(TimeSpan.FromMinutes(1));
			Run(simulation, phases, resume: true);

			var secondTask = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			Assert.AreEqual(firstTask.StartTime.AddMinutes(1), secondTask.StartTime);
			Assert.AreEqual(_clock.Now().AddMinutes(-1), simulation.Api.Orchestration.NodePhases.GetNodePhases(_eventId, NodeId).WaitStarted, "Expected the wait to keep its original start, so the timeout spans executions.");
		}

		[TestMethod]
		public void OrchestrationPhaseResume_RetriggerThatIsNoResume_StartsFromTheFirstPhase()
		{
			var simulation = new MediaOpsLiveSimulation();
			int spinUpStatusCalls = 0;
			var phases = CreateCloudPhases(spinUpStatus: () => { spinUpStatusCalls++; return PhaseStatus.InProgress(); }, pollEvery: TimeSpan.FromMinutes(1));

			Run(simulation, phases, resume: false);
			int callsAfterFirstRun = spinUpStatusCalls;

			Run(simulation, phases, resume: false);

			Assert.IsTrue(spinUpStatusCalls > callsAfterFirstRun + 1, "Expected the status of 'spin-up' to be evaluated as a phase again, not only by the wait.");
			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ScriptChangedWhileSuspended_WalksAllPhasesFromTheFirstOne()
		{
			var simulation = new MediaOpsLiveSimulation();
			Run(simulation, CreateCloudPhases(spinUpStatus: () => PhaseStatus.InProgress(), pollEvery: TimeSpan.FromMinutes(1)), resume: false);

			bool validated = false;
			var changedPhases = new List<OrchestrationPhase>(CreateCloudPhases(spinUpStatus: () => PhaseStatus.Completed(), pollEvery: TimeSpan.FromMinutes(1)));
			changedPhases.Insert(0, Phase.Execute("validate", _ => { validated = true; return PhaseStatus.Completed(); }));

			var result = Run(simulation, changedPhases, resume: true);

			Assert.IsTrue(result.IsSuccess);
			Assert.IsTrue(validated);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumeTaskData_TargetsTheDispatchId()
		{
			var simulation = new MediaOpsLiveSimulation();
			var scheduler = new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId);

			var dispatchId = Guid.NewGuid();
			scheduler.ScheduleResume(_eventId, dispatchId, DateTimeOffset.Now.AddMinutes(5));

			var task = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			var action = task.Actions.Single();
			Assert.AreEqual(Constants.OrchestrationScriptName, action.ScriptInstance.ScriptName);
			StringAssert.Contains(((AutomationScriptInstanceInfo)action.ScriptInstance.ParameterIdToValue[0]).Value, dispatchId.ToString());
			Assert.IsEmpty(task.GetOrchestrationSchedulingInputList(), "Expected the sliding window scheduler not to treat a resume task as an event task.");
		}

		[TestMethod]
		public void OrchestrationPhaseResume_LegacyResumeTaskData_PassesNoScheduledTime()
		{
			var simulation = new MediaOpsLiveSimulation();
			var scheduler = new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId);

			scheduler.ScheduleResume(_eventId, DateTimeOffset.Now.AddMinutes(5));

			var parameters = simulation.Dms.GetAllDmsSchedulerTasks().Single().Actions.Single().ScriptInstance.ParameterIdToValue.Cast<AutomationScriptInstanceInfo>().ToList();
			StringAssert.Contains(parameters.Single(p => p.Key == 2).Value, _eventId.ToString());
			Assert.AreEqual("/", parameters.Single(p => p.Key == 3).Value, "Expected the required scheduled ticks parameter to carry no scheduled time, keeping the legacy event-wide resume.");
		}

		[TestMethod]
		public void SetupSchedulerTasks_UpgradesPendingLegacyResumeTaskInPlace()
		{
			var simulation = new MediaOpsLiveSimulation();
			var original = ScheduleResumeWithoutTicks(simulation, DateTimeOffset.Now.AddMinutes(5));

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var upgraded = GetResumeTask(simulation);
			Assert.AreNotSame(original, upgraded);
			Assert.AreEqual(original.Id, upgraded.Id);
			Assert.AreEqual(original.HandlingAgentId, upgraded.HandlingAgentId);
			Assert.AreEqual(original.TaskName, upgraded.TaskName);
			Assert.AreEqual(original.StartTime, upgraded.StartTime);
			Assert.IsTrue(upgraded.IsEnabled);
			Assert.AreEqual($"[\"{_eventId}\"]", GetParameter(upgraded, 2));
			Assert.AreEqual("/", GetParameter(upgraded, 3));

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();
			Assert.AreSame(upgraded, GetResumeTask(simulation), "Expected an upgraded task not to be updated again.");
		}

		[TestMethod]
		public void SetupSchedulerTasks_DoesNotUpdateDueLegacyResumeTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var original = ScheduleResumeWithoutTicks(simulation, DateTimeOffset.Now.AddSeconds(2));

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			Assert.AreSame(original, GetResumeTask(simulation));
		}

		[TestMethod]
		public void SetupSchedulerTasks_DoesNotUpdateDispatchResumeTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId).ScheduleResume(_eventId, Guid.NewGuid(), DateTimeOffset.Now.AddMinutes(5));
			var original = GetResumeTask(simulation);

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			Assert.AreSame(original, GetResumeTask(simulation));
		}

		private SimulatedSchedulerTask ScheduleResumeWithoutTicks(MediaOpsLiveSimulation simulation, DateTimeOffset resumeTime)
		{
			new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId).ScheduleResume(_eventId, resumeTime);
			var task = GetResumeTask(simulation);
			var parameters = task.Actions.Single().ScriptInstance.ParameterIdToValue;
			parameters.Remove(parameters.Cast<AutomationScriptInstanceInfo>().Single(p => p.Key == 3));
			return task;
		}

		private static SimulatedSchedulerTask GetResumeTask(MediaOpsLiveSimulation simulation)
			=> simulation.Dms.GetAllDmsSchedulerTasks().Single(t => t.Description == OrchestrationResumeScheduler.ResumeTaskNaming);

		private static string GetParameter(SimulatedSchedulerTask task, int id)
			=> task.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<AutomationScriptInstanceInfo>().Single(p => p.Key == id).Value;

		[TestMethod]
		public void OrchestrationPhaseResume_InitialExecution_KeepsTheEventConfiguringWhileANodeWaits()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SimulateNodeScript(simulation, ev, suspends: _ => true);

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Configuring, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_InitialExecutionWithoutWaitingNodes_CompletesTheEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_DueResume_RunsTheNodeScriptWithTheResumeIntent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SimulateNodeScript(simulation, ev, suspends: resume => !resume);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			MakeResumeDue(api, ev.ID);
			int executedBefore = CountNodeScriptExecutions(simulation, resume: true);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(executedBefore + 1, CountNodeScriptExecutions(simulation, resume: true));
			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		[DataRow(0, false)]
		[DataRow(10, false)]
		[DataRow(10, true)]
		public void OrchestrationPhaseResume_BusyEventRearmsDeliveredResumeWithoutRestartingWait(int minutesOverdue, bool firedTaskRemoved)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repo = new OrchestrationEventRepository(api);
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			var agent = simulation.Dms.GetOrCreateAgent(LocalAgentId + 1);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(-minutesOverdue), agentId: agent.DmaId);
			var original = repo.NodePhases.GetPendingResumes(ev.ID).Single();
			var fired = GetResumeTasks(simulation).Single();
			var staleEvent = repo.Read(ev.ID);
			var plan = api.GetMediaOpsPlanHelper();

			Assert.IsTrue(repo.TryOwnExecution(ev.ID, TimeSpan.FromHours(1), out var guard));
			using (guard)
			{
				Dispatch(simulation, fired);
				Dispatch(simulation, fired);
				repo.Update(staleEvent);
				api.Orchestration.FailMissedScheduledEvents(plan);
				Assert.AreEqual(original.ResumeSchedulerReference, repo.NodePhases.GetPendingResumes(ev.ID).Single().ResumeSchedulerReference);
				Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: true));
				if (firedTaskRemoved)
				{
					agent.Scheduler.Tasks.Remove(original.ResumeSchedulerReference.TaskId);
				}
			}

			api.Orchestration.FailMissedScheduledEvents(plan);
			api.Orchestration.FailMissedScheduledEvents(plan);
			var rearmed = repo.NodePhases.GetPendingResumes(ev.ID).Single();
			var task = GetResumeTasks(simulation).Single(x => x.StartTime > original.ResumeTime.Value.LocalDateTime.AddSeconds(1));
			Assert.AreEqual(EventState.Configuring, repo.Read(ev.ID).EventState);
			Assert.AreEqual(agent.DmaId, task.HandlingAgentId);
			Assert.AreEqual(new ScheduledTaskId(agent.DmaId, task.Id), rearmed.ResumeSchedulerReference);
			Assert.AreEqual(original.WaitStarted, rearmed.WaitStarted);
			Assert.AreEqual(original.ResumePhaseIndex, rearmed.ResumePhaseIndex);
			Assert.IsTrue(rearmed.ResumeTime > original.ResumeTime);
			HasTimes([task.StartTime], rearmed.ResumeTime.Value);

			SimulateNodeScript(simulation, ev, suspends: _ => false);
			Dispatch(simulation, fired);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: true));
			Dispatch(simulation, task);
			Dispatch(simulation, task);
			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: true));
			Assert.AreEqual(EventState.Completed, repo.Read(ev.ID).EventState);
			new OrchestrationCleanup(repo).CleanupResumeTasksBeforeTime(DateTimeOffset.UtcNow);
			Assert.IsEmpty(GetResumeTasks(simulation));
		}

		[TestMethod]
		[DataRow(true)]
		[DataRow(false)]
		public void OrchestrationPhaseResume_DispatchDoesNotProtectAnotherMissedNodeOfTheSameEvent(bool busy)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repo = new OrchestrationEventRepository(api);
			var ev = SaveEventWithNodeScript(api);
			var plan = api.GetMediaOpsPlanHelper();
			SetEventState(api, ev.ID, EventState.Configuring);
			var overdue = DateTimeOffset.UtcNow.AddMinutes(-10);
			SuspendNode(simulation, ev, overdue);
			var fired = GetResumeTasks(simulation).Single();
			SuspendNode(simulation, ev, overdue, "never-fired");
			if (busy)
			{
				Assert.IsTrue(repo.TryOwnExecution(ev.ID, TimeSpan.FromHours(1), out var guard));
				using (guard)
				{
					Dispatch(simulation, fired);
				}
			}
			else
			{
				SimulateNodeScript(simulation, ev, suspends: _ => false);
				Dispatch(simulation, fired);
			}

			api.Orchestration.FailMissedScheduledEvents(plan);
			var stored = repo.Read(ev.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			Assert.AreEqual($"The orchestration of node 'never-fired' was not resumed: the resume that was due at {overdue:u} did not run.", stored.FailureInfo);
			CollectionAssert.AreEqual(busy ? new[] { NodeId } : Array.Empty<string>(), repo.NodePhases.GetPendingResumes(ev.ID).Select(x => x.NodeId).ToArray());
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void OrchestrationPhaseResume_UnavailableAgentRetainsReceiptWithoutBlockingOtherJobs(bool slidingWindow)
		{
			const int unavailableAgent = 54321;
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repo = new OrchestrationEventRepository(api);
			var blocked = SaveEventWithNodeScript(api);
			SetEventState(api, blocked.ID, EventState.Configuring);
			SuspendNode(simulation, blocked, DateTimeOffset.UtcNow.AddMinutes(-10));
			var fired = GetResumeTasks(simulation).Single();
			var wait = repo.NodePhases.GetPendingResumes(blocked.ID).Single();
			// Its payload reached Automation, but its original Scheduler is not reachable by the checker.
			wait.ResumeSchedulerReference = new ScheduledTaskId(unavailableAgent, fired.Id);
			repo.NodePhases.Update(wait);
			Assert.IsTrue(repo.TryOwnExecution(blocked.ID, TimeSpan.FromHours(1), out var guard));
			using (guard)
			{
				Dispatch(simulation, fired);
			}

			var other = SaveEventWithNodeScript(api);
			other.EventType = EventType.PrerollStart;
			other.EventTime = DateTimeOffset.UtcNow.AddMinutes(-10);
			if (slidingWindow)
			{
				other.InternalSetState(EventState.Configuring);
			}

			repo.Update(other);
			var plan = new Mock<IMediaOpsPlanHelper>();
			var error = Assert.ThrowsExactly<AggregateException>(() =>
			{
				if (slidingWindow)
				{
					api.Orchestration.SyncCurrentSlidingWindow(DateTimeOffset.UtcNow.AddMinutes(6), plan.Object);
				}
				else
				{
					api.Orchestration.FailMissedScheduledEvents(plan.Object);
				}
			});
			StringAssert.Contains(error.InnerExceptions.Single().Message, $"Agent {unavailableAgent}");
			Assert.AreEqual(EventState.Failed, repo.Read(other.ID).EventState);
			plan.Verify(x => x.UpdateJobState(It.Is<OrchestrationEvent>(e => e.ID == other.ID)), Times.Once);
			Assert.AreEqual(EventState.Configuring, repo.Read(blocked.ID).EventState);
			Assert.Contains(wait.ResumeOccurrence, repo.Read(blocked.ID).DeferredResumes);

			simulation.Dms.GetOrCreateAgent(unavailableAgent);
			api.Orchestration.FailMissedScheduledEvents(plan.Object);
			var replacement = repo.NodePhases.GetPendingResumes(blocked.ID).Single();
			Assert.AreNotEqual(wait.ResumeDispatchId, replacement.ResumeDispatchId);
			Assert.AreEqual(unavailableAgent, replacement.ResumeSchedulerReference.DmaId);
			Assert.IsEmpty(repo.Read(blocked.ID).DeferredResumes);
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void OrchestrationPhaseResume_BlockedDispatchDoesNotRearmConsumedOrReplacedResume(bool replace)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var repo = new OrchestrationEventRepository(api);
			var ev = SaveEventWithNodeScript(api);
			var plan = api.GetMediaOpsPlanHelper();
			SetEventState(api, ev.ID, EventState.Configuring);
			var nextTime = DateTimeOffset.UtcNow;
			SuspendNode(simulation, ev, nextTime);
			var fired = GetResumeTasks(simulation).Single();

			Assert.IsTrue(repo.TryOwnExecution(ev.ID, TimeSpan.FromHours(1), out var guard));
			using (guard)
			{
				Dispatch(simulation, fired);
				ClearResume(simulation, ev.ID);
				if (replace)
				{
					SuspendNode(simulation, ev, nextTime);
				}
			}

			api.Orchestration.FailMissedScheduledEvents(plan);
			Dispatch(simulation, fired);
			Assert.IsEmpty(repo.Read(ev.ID).DeferredResumes);
			HasTimes(GetResumeTasks(simulation).Select(x => x.StartTime).ToList(), replace ? [nextTime] : []);
			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: true));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumedNodeScriptThatFails_RemovesItsResumeTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api, out _, script: "Script_Fail");
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));
			MakeResumeDue(api, ev.ID);

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			Assert.IsEmpty(GetResumeTasks(simulation));
			Assert.IsEmpty(api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_NodeScriptThatDoesNotTakeOverItsResume_RemovesTheResume()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.IsEmpty(GetResumeTasks(simulation));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_GlobalScriptThatDoesNotTakeOverAResume_RemovesTheResume()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api, out _, globalScript: "Script_Success");
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
			Assert.IsEmpty(GetResumeTasks(simulation));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_SlidingWindow_RemovesPastResumeTasksThatNoNodeWaitsFor()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			var scheduler = new OrchestrationResumeScheduler(api.Connection, LocalAgentId);
			var now = DateTimeOffset.Now;

			scheduler.ScheduleResume(ev.ID, Guid.NewGuid(), now.AddHours(-3));
			SuspendNode(simulation, ev, now.AddHours(-2));
			scheduler.ScheduleResume(ev.ID, Guid.NewGuid(), now.AddMinutes(30));

			api.Orchestration.SyncCurrentSlidingWindow();

			var remaining = GetResumeTasks(simulation).Select(x => x.StartTime).OrderBy(x => x).ToList();
			HasTimes(remaining, now.AddHours(-2), now.AddMinutes(30));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_SlidingWindowWithPlanHelper_FailsTheEventOfAResumeThatNeverRan()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			var resumeTime = DateTimeOffset.UtcNow.AddHours(-2);
			SuspendNode(simulation, ev, resumeTime);

			api.Orchestration.SyncCurrentSlidingWindow(api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			Assert.AreEqual($"The orchestration of node '{NodeId}' was not resumed: the resume that was due at {resumeTime:u} did not run.", stored.FailureInfo);
			Assert.IsNotNull(stored.OrchestrationDuration);
			Assert.IsEmpty(GetResumeTasks(simulation));
			Assert.IsEmpty(api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_SlidingWindowWithPlanHelper_KeepsAResumeThatCanStillStart()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			var checkTime = DateTimeOffset.UtcNow.AddMinutes(10);
			SuspendNode(simulation, ev, checkTime.AddMinutes(-2));

			api.Orchestration.SyncCurrentSlidingWindow(checkTime, api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Configuring, GetEvent(api, ev.ID).EventState);
			Assert.HasCount(1, GetResumeTasks(simulation));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_SlidingWindowWithPlanHelper_FailsAMissedResumeBeforeItLeavesTheWindow()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(-10));

			api.Orchestration.SyncCurrentSlidingWindow(api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			Assert.IsEmpty(api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_PlanNotificationFails_KeepsTheMissedResumeFailurePendingForTheCheck()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			ev.EventType = EventType.PrerollStart;
			ev.InternalSetState(EventState.Configuring);
			new Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration.OrchestrationEventRepository(api).CreateOrUpdate(ev);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(-10));
			var staleWriter = GetEvent(api, ev.ID);

			var planHelper = new Mock<IMediaOpsPlanHelper>();
			planHelper.Setup(x => x.UpdateJobState(It.IsAny<OrchestrationEvent>()))
				.Throws(new InvalidOperationException("Plan unavailable"));

			api.Orchestration.SyncCurrentSlidingWindow(planHelper.Object);

			Assert.AreEqual(EventState.Failed, GetEvent(api, ev.ID).EventState);
			StringAssert.Contains(GetEvent(api, ev.ID).FailureInfo, "did not run");
			Assert.IsEmpty(api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
			var repository = new Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration.OrchestrationEventRepository(api);
			Assert.ThrowsExactly<InvalidOperationException>(() => repository.CreateOrUpdate(staleWriter));
			Assert.AreEqual(EventState.Failed, repository.Read(ev.ID).EventState);
			Assert.AreEqual("Plan unavailable", repository.Read(ev.ID).PendingPlanNotification.LastError);

			planHelper.Reset();
			var result = new Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling.PlanFailureNotifier(repository, planHelper.Object)
				.DeliverDue(DateTimeOffset.UtcNow.AddMinutes(2));

			Assert.AreEqual(1, result.Pending);
			Assert.AreEqual(0, result.Delivered);
			StringAssert.Contains(result.FailedDeliveries.Single().LastError, "cannot confirm delivery");
			planHelper.Verify(x => x.UpdateJobState(It.Is<OrchestrationEvent>(e => e.ID == ev.ID && e.EventState == EventState.Failed)), Times.Once);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ExecutingAnotherEvent_FailsTheEventOfAResumeThatNeverRan()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var missed = SaveEventWithNodeScript(api);
			SetEventState(api, missed.ID, EventState.Configuring);
			SuspendNode(simulation, missed, DateTimeOffset.UtcNow.AddMinutes(-10));
			var other = SaveEventWithNodeScript(api);

			api.Orchestration.ExecuteEventsNow([other.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(EventState.Completed, GetEvent(api, other.ID).EventState);
			var stored = GetEvent(api, missed.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			StringAssert.Contains(stored.FailureInfo, "did not run");
			Assert.IsEmpty(GetResumeTasks(simulation));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_LateResumeOfTheExecutedEvent_IsRunInsteadOfFailed()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(-10));
			SimulateNodeScript(simulation, ev, suspends: _ => false);

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(1, CountNodeScriptExecutions(simulation, resume: true));
			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_NodeOwnedByAnotherExecution_LeavesTheEventToThatExecution()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));
			MakeResumeDue(api, ev.ID);

			// The owning execution already took over the resume, so this one is stopped by the guard.
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = _ =>
			{
				ClearResume(simulation, ev.ID);
				return new Dictionary<string, string> { [Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.OrchestrationScriptConstants.ScriptOutputSkipped] = "Already being executed." };
			};

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Configuring, stored.EventState);
			Assert.IsTrue(String.IsNullOrEmpty(stored.FailureInfo), stored.FailureInfo);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_FailureSavedByAConcurrentExecution_IsKept()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));
			MakeResumeDue(api, ev.ID);

			// While this node runs, the resume of another node fails the event.
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = _ =>
			{
				ClearResume(simulation, ev.ID);

				var concurrent = GetEvent(api, ev.ID);
				concurrent.InternalSetState(EventState.Failed);
				concurrent.AppendFailureInfo("Node 'other' failed.");
				new Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration.OrchestrationEventRepository(api).CreateOrUpdate(concurrent);

				return null;
			};

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			StringAssert.Contains(stored.FailureInfo, "Node 'other' failed.");
		}

		[TestMethod]
		public void OrchestrationPhaseResume_GlobalResumeThatHandlesANode_DoesNotResumeThatNodeAgain()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api, out _, globalScript: "Script_Success");
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5), OrchestrationNodePhases.GlobalNodeId);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));
			MakeResumeDue(api, ev.ID, OrchestrationNodePhases.GlobalNodeId);
			MakeResumeDue(api, ev.ID);

			int nodeResumes = 0;
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = metadata =>
			{
				if (metadata[OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey] == nameof(OrchestrationLevel.Node))
				{
					nodeResumes++;
					return null;
				}

				// The resumed global script orchestrates the node, which takes over its own resume.
				ClearResume(simulation, ev.ID, OrchestrationNodePhases.GlobalNodeId);
				ClearResume(simulation, ev.ID);
				return null;
			};

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(0, nodeResumes, "Expected the node not to be resumed after the global script already orchestrated it.");
			Assert.AreEqual(EventState.Completed, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_GlobalResume_KeepsTheResumeOfANodeThatStillWaits()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api, out _, globalScript: "Script_Success");
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5), OrchestrationNodePhases.GlobalNodeId);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));
			MakeResumeDue(api, ev.ID, OrchestrationNodePhases.GlobalNodeId);

			// The resumed global script continues after the node it already orchestrated, so it does not touch the resume of that node.
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = _ =>
			{
				ClearResume(simulation, ev.ID, OrchestrationNodePhases.GlobalNodeId);
				return null;
			};

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(NodeId, api.Orchestration.NodePhases.GetPendingResumes(ev.ID).Single().NodeId);
			Assert.HasCount(1, GetResumeTasks(simulation));
			Assert.AreEqual(EventState.Configuring, GetEvent(api, ev.ID).EventState, "Expected the event to wait for the node that still has to resume.");
		}

		private static void ClearResume(MediaOpsLiveSimulation simulation, Guid eventId, string nodeId = NodeId)
		{
			var repository = simulation.Api.Orchestration.NodePhases;
			var nodePhases = repository.GetNodePhases(eventId, nodeId);

			new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId).DeleteResumeTask(nodePhases.ResumeSchedulerReference);
			nodePhases.ResumeSchedulerReference = null;
			nodePhases.ResumePhaseIndex = null;
			nodePhases.ResumeTime = null;
			nodePhases.WaitStarted = null;
			repository.CreateOrUpdate(nodePhases);
		}

		private static void HasTimes(IReadOnlyList<DateTime> times, params DateTimeOffset[] expected)
		{
			Assert.HasCount(expected.Length, times);
			for (int i = 0; i < expected.Length; i++)
			{
				Assert.IsTrue(Math.Abs((times[i] - expected[i].LocalDateTime).TotalSeconds) < 1, $"Expected a task at {expected[i].LocalDateTime}, found {times[i]}.");
			}
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumeThatIsNotDue_DoesNotRunTheNodeScript()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			SimulateNodeScript(simulation, ev, suspends: _ => true);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			Assert.AreEqual(0, CountNodeScriptExecutions(simulation, resume: true));
			Assert.AreEqual(EventState.Configuring, GetEvent(api, ev.ID).EventState);
		}

		[TestMethod]
		public void OrchestrationPhaseResume_ResumeOfANodeThatLeftTheEvent_FailsTheEventAndRemovesTheResume()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api);
			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());
			SetEventState(api, ev.ID, EventState.Configuring);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5), nodeId: "removed-node");
			MakeResumeDue(api, ev.ID, "removed-node");

			api.Orchestration.ExecuteEventsNow([ev.ID], api.GetMediaOpsPlanHelper());

			var stored = GetEvent(api, ev.ID);
			Assert.AreEqual(EventState.Failed, stored.EventState);
			StringAssert.Contains(stored.FailureInfo, "'removed-node' could not be resumed");
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks().Where(x => x.Description == OrchestrationResumeScheduler.ResumeTaskNaming));
			Assert.IsEmpty(api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
		}

		[TestMethod]
		public void OrchestrationPhaseResume_DeletingTheJob_RemovesThePendingResumeTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var ev = SaveEventWithNodeScript(api, out string jobReference);
			SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5));

			api.Orchestration.DeleteJob(api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference));

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks().Where(x => x.Description == OrchestrationResumeScheduler.ResumeTaskNaming));
		}

		private PhaseRunResult Run(MediaOpsLiveSimulation simulation, IReadOnlyCollection<OrchestrationPhase> phases, bool resume)
		{
			var store = new NodePhasesStatusStore(simulation.Api.Orchestration.NodePhases, _jobInfoId, _eventId, NodeId, phases, _clock.Now);
			var scheduler = new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId);

			return NodePhasesExecution.Run(phases, Context(), store, scheduler, _eventId, resume, null, _clock.Advance, _clock.Now);
		}

		private static OrchestrationPhase[] CreateCloudPhases(Func<PhaseStatus> spinUpStatus, TimeSpan pollEvery, TimeSpan? timeout = null)
		{
			var wait = Phase.WaitFor("spin-up").PollEvery(pollEvery);
			if (timeout.HasValue)
			{
				wait = wait.Timeout(timeout.Value);
			}

			return new OrchestrationPhase[]
			{
				Phase.Execute("spin-up", _ => PhaseStatus.InProgress()).WithStatus(_ => spinUpStatus()),
				wait,
				Phase.Execute("configure", _ => PhaseStatus.Completed()),
			};
		}

		private static OrchestrationEventConfiguration SaveEventWithNodeScript(MediaOpsLiveApi api)
		{
			return SaveEventWithNodeScript(api, out _);
		}

		private static OrchestrationEventConfiguration SaveEventWithNodeScript(MediaOpsLiveApi api, out string jobReference, string script = "Script_Success", string globalScript = null)
		{
			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Cloud Event",
				GlobalOrchestrationScript = globalScript,
				Configuration =
				{
					NodeConfigurations =
					{
						new NodeConfiguration { NodeId = NodeId, NodeLabel = "Transport", OrchestrationScriptName = script },
					},
				},
			};

			jobReference = Guid.NewGuid().ToString();
			var job = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(jobReference);
			job.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(job);

			return ev;
		}

		// Stands in for a node script with phases: it takes over any pending resume and, when asked, suspends on a long wait.
		private static void SimulateNodeScript(MediaOpsLiveSimulation simulation, OrchestrationEvent ev, Func<bool, bool> suspends)
		{
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = metadata =>
			{
				string nodeId = metadata[OrchestrationScriptInternalInput.NodeIdMetadataKey];
				var repository = simulation.Api.Orchestration.NodePhases;
				var nodePhases = repository.GetOrCreateNodePhases(ev.JobInfoReference.Value.ID, ev.ID, nodeId);

				new OrchestrationResumeScheduler(simulation.Api.Connection, LocalAgentId).DeleteResumeTask(nodePhases.ResumeSchedulerReference);
				nodePhases.ResumeSchedulerReference = null;
				nodePhases.ResumePhaseIndex = null;
				nodePhases.ResumeTime = null;
				nodePhases.WaitStarted = null;
				repository.CreateOrUpdate(nodePhases);

				if (suspends(metadata.ContainsKey(OrchestrationScriptInternalInput.ResumeMetadataKey)))
				{
					SuspendNode(simulation, ev, DateTimeOffset.UtcNow.AddMinutes(5), nodeId);
				}

				return null;
			};
		}

		private static List<SimulatedSchedulerTask> GetResumeTasks(MediaOpsLiveSimulation simulation)
		{
			return simulation.Dms.GetAllDmsSchedulerTasks().Where(x => x.Description == OrchestrationResumeScheduler.ResumeTaskNaming).ToList();
		}

		// Follow the same parameter contract as ORC-AS-EventOrchestration, using the scheduled
		// time as the check clock when the test advances to a future successor.
		private static void Dispatch(MediaOpsLiveSimulation simulation, SimulatedSchedulerTask task)
		{
			var inputs = task.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<AutomationScriptInstanceInfo>().ToDictionary(p => p.Key, p => p.Value);
			var targets = JsonConvert.DeserializeObject<List<Guid>>(inputs[2]);
			var time = new DateTimeOffset(Int64.Parse(inputs[3], CultureInfo.InvariantCulture), TimeSpan.Zero);
			var now = DateTimeOffset.UtcNow;
			simulation.Api.Orchestration.ExecuteScheduledEvents(targets, time, time > now ? time : now, simulation.Api.GetMediaOpsPlanHelper());
		}

		// Stands in for a node script that suspended on a long wait.
		private static void SuspendNode(MediaOpsLiveSimulation simulation, OrchestrationEvent ev, DateTimeOffset resumeTime, string nodeId = NodeId, int agentId = LocalAgentId)
		{
			var repository = simulation.Api.Orchestration.NodePhases;
			var nodePhases = repository.GetOrCreateNodePhases(ev.JobInfoReference.Value.ID, ev.ID, nodeId);

			nodePhases.ResumePhaseIndex = 1;
			nodePhases.WaitStarted = DateTimeOffset.UtcNow;
			nodePhases.ResumeTime = resumeTime;
			var dispatchId = Guid.NewGuid();
			nodePhases.ResumeSchedulerReference = new OrchestrationResumeScheduler(simulation.Api.Connection, agentId).ScheduleResume(ev.ID, dispatchId, resumeTime);
			nodePhases.ResumeDispatchId = dispatchId;
			repository.CreateOrUpdate(nodePhases);
		}

		private static void MakeResumeDue(MediaOpsLiveApi api, Guid eventId, string nodeId = NodeId)
		{
			var nodePhases = api.Orchestration.NodePhases.GetNodePhases(eventId, nodeId);
			nodePhases.ResumeTime = DateTimeOffset.UtcNow;
			api.Orchestration.NodePhases.CreateOrUpdate(nodePhases);
		}

		private static void SetEventState(MediaOpsLiveApi api, Guid eventId, EventState state)
		{
			var ev = GetEvent(api, eventId);
			ev.InternalSetState(state);
			new Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration.OrchestrationEventRepository(api).CreateOrUpdate(ev);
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
					&& data.TryGetValue(Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey, out var input)
					&& input.Contains(OrchestrationScriptInternalInput.ResumeMetadataKey) == resume);
		}

		private static OrchestrationPhaseContext Context() => new OrchestrationPhaseContext(null);

		private sealed class FakeClock
		{
			private DateTimeOffset _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

			public DateTimeOffset Now() => _now;

			public void Advance(TimeSpan duration) => _now += duration;
		}
	}
}
