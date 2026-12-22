namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tests
{
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.Advanced;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting.Simulation;

	[TestClass]
	public class MediaOps_LiveApi_Tests_OrchestrationScheduler
	{
		[TestMethod]
		public void SetupSchedulerTasks_CreatesSeparateMinuteCheckAndIsIdempotent()
		{
			var simulation = new MediaOpsLiveSimulation();

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();
			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var tasks = simulation.Dms.GetAllDmsSchedulerTasks().ToList();
			Assert.HasCount(2, tasks);
			var check = tasks.Single(t => t.TaskName == OrchestrationSlidingWindowScheduler.MissedEventsTaskName);
			Assert.AreEqual("1", check.RepetitionInterval);
			var action = check.Actions.Single().ScriptInstance;
			Assert.AreEqual(Constants.OrchestrationSlidingWindowSchedulerScriptName, action.ScriptName);
			Assert.AreEqual("missed-events", ((AutomationScriptInstanceInfo)action.ParameterIdToValue[0]).Value);
			var window = tasks.Single(t => t.TaskName == Constants.OrchestrationSlidingWindowSchedulerTaskNaming);
			Assert.AreEqual("360", window.RepetitionInterval);
			var windowParameter = (AutomationScriptInstanceInfo)window.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<object>().Single();
			Assert.AreEqual(2, windowParameter.Key);
			Assert.AreEqual(Constants.NoScriptParameterValue, windowParameter.Value);
		}

		[TestMethod]
		public void SetupSchedulerTasks_UpgradesExistingTaskWithoutModeParameter()
		{
			var simulation = new MediaOpsLiveSimulation();
			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();
			var window = simulation.Dms.GetAllDmsSchedulerTasks().Single(t => t.TaskName == Constants.OrchestrationSlidingWindowSchedulerTaskNaming);

			// Mirrors the task created by an earlier version, which did not pass the Mode parameter.
			object[] legacyData = OrchestrationSlidingWindowScheduler.GenerateSchedulerTaskData(window.TaskName, 360, null);
			var legacyGeneralInfo = new List<string> { window.Id.ToString() };
			legacyGeneralInfo.AddRange((string[])((object[])legacyData[0])[0]);
			legacyGeneralInfo[9] = "FALSE";
			legacyData[0] = new object[] { legacyGeneralInfo.ToArray() };
			legacyData[1] = new object[] { ((string[])((object[])legacyData[1])[0]).Where(option => !option.StartsWith("PARAMETER:")).ToArray() };
			simulation.Dms.CreateConnection().HandleMessage(new SetSchedulerInfoMessage
			{
				DataMinerID = window.HandlingAgentId,
				What = 2,
				Info = Int32.MaxValue,
				Ppsa = new PPSA(legacyData),
			});
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks().Single(t => t.Id == window.Id).Actions.Single().ScriptInstance.ParameterIdToValue);

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var tasks = simulation.Dms.GetAllDmsSchedulerTasks().ToList();
			Assert.HasCount(2, tasks);
			var upgraded = tasks.Single(t => t.TaskName == window.TaskName);
			Assert.AreEqual(window.Id, upgraded.Id);
			Assert.AreEqual("360", upgraded.RepetitionInterval);
			Assert.IsFalse(upgraded.IsEnabled);
			var parameter = (AutomationScriptInstanceInfo)upgraded.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<object>().Single();
			Assert.AreEqual(2, parameter.Key);
			Assert.AreEqual(Constants.NoScriptParameterValue, parameter.Value);
		}

		[TestMethod]
		public void SetupSchedulerTasks_AddsMinuteCheckWhenExistingWindowTaskIsPresent()
		{
			var simulation = new MediaOpsLiveSimulation();
			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();
			var check = simulation.Dms.GetAllDmsSchedulerTasks().Single(t => t.TaskName == OrchestrationSlidingWindowScheduler.MissedEventsTaskName);
			var window = simulation.Dms.GetAllDmsSchedulerTasks().Single(t => t.TaskName == Constants.OrchestrationSlidingWindowSchedulerTaskNaming);
			simulation.Dms.Agents[check.HandlingAgentId].Scheduler.Tasks.Remove(check.Id);

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var tasks = simulation.Dms.GetAllDmsSchedulerTasks().ToList();
			Assert.HasCount(2, tasks);
			Assert.AreEqual(window.Id, tasks.Single(t => t.TaskName == window.TaskName).Id);
			Assert.HasCount(1, tasks.Where(t => t.TaskName == OrchestrationSlidingWindowScheduler.MissedEventsTaskName));
		}

		[TestMethod]
		public void ScheduledTask_ContainsOriginalUtcOccurrence()
		{
			var scheduledTime = new DateTimeOffset(2026, 12, 1, 15, 30, 0, TimeSpan.FromHours(2));
			var task = new OrchestrationSchedulerTask(scheduledTime, [Guid.NewGuid()]);

			object[] data = task.GenerateSchedulerTaskData();
			var action = (string[])((object[])data[1])[0];

			CollectionAssert.Contains(action, $"PARAMETER:3:{scheduledTime.UtcDateTime.Ticks}");
		}

		[TestMethod]
		public void SetupSchedulerTasks_UpgradesFutureLegacyTaskWithoutChangingItsEventIds()
		{
			var simulation = new MediaOpsLiveSimulation();
			var job = simulation.Api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			job.OrchestrationEvents.Add(new OrchestrationEvent
			{
				Name = "Legacy",
				EventType = EventType.Other,
				EventState = EventState.Confirmed,
				EventTime = DateTimeOffset.UtcNow.AddHours(1),
			});
			simulation.Api.Orchestration.SaveOrchestrationJob(job);
			var task = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			var parameters = task.Actions.Single().ScriptInstance.ParameterIdToValue;
			parameters.Remove(parameters.Cast<AutomationScriptInstanceInfo>().Single(x => x.Key == 3));

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var upgraded = simulation.Dms.GetAllDmsSchedulerTasks().Single(x => x.Id == task.Id && x.HandlingAgentId == task.HandlingAgentId);
			CollectionAssert.AreEquivalent(task.GetOrchestrationSchedulingInputList(), upgraded.GetOrchestrationSchedulingInputList());
			var timestamp = upgraded.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<AutomationScriptInstanceInfo>().Single(x => x.Key == 3);
			Assert.AreEqual(job.OrchestrationEvents.Single().EventTime.Value.UtcDateTime.Ticks.ToString(), timestamp.Value);
		}

		[TestMethod]
		public void SetupSchedulerTasks_DoesNotUpdateDueLegacyTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var job = simulation.Api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			job.OrchestrationEvents.Add(new OrchestrationEvent
			{
				Name = "Legacy",
				EventType = EventType.Other,
				EventState = EventState.Confirmed,
				EventTime = DateTimeOffset.UtcNow.AddHours(1),
			});
			simulation.Api.Orchestration.SaveOrchestrationJob(job);
			var task = MakeTaskDue(simulation);
			var parameters = task.Actions.Single().ScriptInstance.ParameterIdToValue;
			parameters.Remove(parameters.Cast<AutomationScriptInstanceInfo>().Single(x => x.Key == 3));

			simulation.Api.Orchestration.SetupSlidingWindowSchedulerTasks();

			var unchanged = simulation.Dms.GetAllDmsSchedulerTasks().Single(x => x.Id == task.Id && x.HandlingAgentId == task.HandlingAgentId);
			Assert.IsFalse(unchanged.Actions.Single().ScriptInstance.ParameterIdToValue.Cast<AutomationScriptInstanceInfo>().Any(x => x.Key == 3));
			CollectionAssert.AreEquivalent(task.GetOrchestrationSchedulingInputList(), unchanged.GetOrchestrationSchedulingInputList());
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void SaveConfigurationPreservingOverdueEvent_DoesNotModifyIt(bool failedAfterRead)
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var job = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			var overdue = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow.AddHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Keep",
			};
			var upcoming = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow.AddHours(2),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Update",
			};
			job.OrchestrationEvents.Add(overdue);
			job.OrchestrationEvents.Add(upcoming);
			api.Orchestration.SaveOrchestrationJobConfiguration(job);

			var repository = new OrchestrationEventRepository(api);
			var stored = repository.Read([overdue.ID])[overdue.ID];
			stored.EventTime = DateTimeOffset.UtcNow.AddMinutes(-10);
			repository.CreateOrUpdate([stored]);
			var update = api.Orchestration.GetOrchestrationJobConfiguration(job.JobId);
			update.OrchestrationEvents.Single(e => e.ID == overdue.ID).Name = "Do not save";
			update.OrchestrationEvents.Single(e => e.ID == upcoming.ID).Name = "Updated";
			if (failedAfterRead)
			{
				stored.InternalSetState(EventState.Failed);
				repository.CreateOrUpdate([stored]);
			}

			api.Orchestration.SaveOrchestrationJobConfigurationPreservingEvents(update, [overdue.ID]);

			var result = api.Orchestration.GetOrchestrationJobConfiguration(job.JobId);
			var preserved = result.OrchestrationEvents.Single(e => e.ID == overdue.ID);
			Assert.AreEqual("Keep", preserved.Name);
			Assert.AreEqual(stored.EventTime, preserved.EventTime);
			Assert.AreEqual(failedAfterRead ? EventState.Failed : EventState.Confirmed, preserved.EventState);
			Assert.AreEqual(stored.SchedulerReference, preserved.SchedulerReference);
			Assert.IsNull(preserved.ActualStartTime);
			Assert.AreEqual("Updated", result.OrchestrationEvents.Single(e => e.ID == upcoming.ID).Name);
			Assert.AreEqual(0, GetLaunchCount(simulation));
		}

		[TestMethod]
		public void SaveConfigurationPreservingEvents_RejectsAnUnsavedEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var job = simulation.Api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			var newEvent = new OrchestrationEventConfiguration { Name = "Unsaved", EventType = EventType.Other };
			job.OrchestrationEvents.Add(newEvent);

			Assert.ThrowsExactly<ArgumentException>(() =>
				simulation.Api.Orchestration.SaveOrchestrationJobConfigurationPreservingEvents(job, [newEvent.ID]));
		}

		[TestMethod]
		public void SaveConfigurationPreservingEvents_RejectsAnEventFromAnotherJob()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var originalJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			var ev = new OrchestrationEventConfiguration { Name = "Existing", EventType = EventType.Other, EventTime = DateTimeOffset.UtcNow.AddHours(1) };
			originalJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(originalJob);
			var otherJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			otherJob.OrchestrationEvents.Add(ev);

			Assert.ThrowsExactly<ArgumentException>(() => api.Orchestration.SaveOrchestrationJobConfigurationPreservingEvents(otherJob, [ev.ID]));
			Assert.AreEqual(originalJob.JobInfo.ID, api.Orchestration.GetOrchestrationJobConfiguration(originalJob.JobId).OrchestrationEvents.Single().JobInfoReference.Value.ID);
		}

		[TestMethod]
		public void SaveConfigurationPreservingEvents_StillRejectsANewOverdueConfirmedEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;
			var job = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			var preserved = new OrchestrationEventConfiguration { Name = "Existing", EventType = EventType.Other, EventTime = DateTimeOffset.UtcNow.AddHours(1) };
			job.OrchestrationEvents.Add(preserved);
			api.Orchestration.SaveOrchestrationJobConfiguration(job);
			job.OrchestrationEvents.Add(new OrchestrationEventConfiguration
			{
				Name = "New overdue",
				EventType = EventType.Other,
				EventState = EventState.Confirmed,
				EventTime = DateTimeOffset.UtcNow.AddMinutes(-1),
			});

			Assert.ThrowsExactly<InvalidOperationException>(() => api.Orchestration.SaveOrchestrationJobConfigurationPreservingEvents(job, [preserved.ID]));
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ConfirmedEventIsScheduled()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			var utcScheduledTime = simulation.Dms.GetAllDmsSchedulerTasks().First().StartTime.ToUniversalTime();

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.Contains(ev.ID, simulation.Dms.GetAllDmsSchedulerTasks().First().GetOrchestrationSchedulingInputList());
			Assert.AreEqual(ev.EventTime, utcScheduledTime);

			Assert.Contains(orchestrationJob.OrchestrationEvents.First().SchedulerReference.DmaId, simulation.Dms.Agents.Keys);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_DraftEventIsNotScheduled()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Draft,
				EventType = EventType.Other,
				Name = "Test Event Draft",
			});
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_CancelledEventIsNotScheduled()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Cancelled,
				EventType = EventType.Other,
				Name = "Test Event Cancelled",
			});
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ConfirmedEventMovedIntoThePastIsUnscheduled()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			// An event that is moved into the past to be executed immediately must not keep the task it was scheduled with.
			ev.EventTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
			ev.EventState = EventState.Draft;

			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.IsNull(ev.SchedulerReference);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ConfirmedEventMovedOutOfTheWindowIsUnscheduled()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			// The sliding window only schedules the near future, so an event moved beyond it is scheduled again later.
			ev.EventTime = DateTimeOffset.UtcNow + TimeSpan.FromDays(7);

			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.IsNull(ev.SchedulerReference);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_RecordsTheHandOff()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			// The launched script is deferred, so the hand-off must be persisted for callers that synchronize in the meantime.
			var storedEvent = api.Orchestration.GetOrchestrationJob(orchestrationJob.JobId).OrchestrationEvents.Single();

			Assert.IsNotNull(storedEvent.ActualStartTime);
			Assert.IsNull(storedEvent.SchedulerReference);
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_CancelConfirmedEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			ev.EventState = EventState.Cancelled;

			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.IsNull(ev.SchedulerReference);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_DeleteConfirmedEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			api.Orchestration.DeleteJob(orchestrationJob);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNow()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent()
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			api.Orchestration.ExecuteEventsNow([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Completed, ev.EventState);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNowWithSuccessfulScripts()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
				GlobalOrchestrationScript = "Script_Success",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			api.Orchestration.ExecuteEventsNow([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Completed, ev.EventState);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNowWithFailedScripts()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
				GlobalOrchestrationScript = "Script_Fail",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			api.Orchestration.ExecuteEventsNow([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Failed, ev.EventState);
		}

		[TestMethod]
		public async Task MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNowAsync()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent()
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			await api.Orchestration.ExecuteEventsNowAsync([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Completed, ev.EventState);
		}

		[TestMethod]
		public async Task MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNowAsyncWithSuccessfulScripts()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
				GlobalOrchestrationScript = "Script_Success",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			await api.Orchestration.ExecuteEventsNowAsync([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Completed, ev.EventState);
		}

		[TestMethod]
		public async Task MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteNowAsyncWithFailedScripts()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
				GlobalOrchestrationScript = "Script_Fail",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			var planHelper = api.GetMediaOpsPlanHelper();
			await api.Orchestration.ExecuteEventsNowAsync([ev], planHelper);

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(EventState.Failed, ev.EventState);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_Reschedule()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var hourFromNow = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
			var ev = new OrchestrationEvent
			{
				EventTime = hourFromNow,
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			var utcScheduledTime = simulation.Dms.GetAllDmsSchedulerTasks().First().StartTime.ToUniversalTime();

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(ev.EventTime, utcScheduledTime);

			var twoHoursForNow = DateTimeOffset.UtcNow + TimeSpan.FromHours(2);
			ev.EventTime = twoHoursForNow;
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			utcScheduledTime = simulation.Dms.GetAllDmsSchedulerTasks().First().StartTime.ToUniversalTime();

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.AreEqual(ev.EventTime, utcScheduledTime);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_RescheduleBetweenExistingTimeStamps()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var hourFromNow = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
			var twoHourFromNow = hourFromNow + TimeSpan.FromHours(1);

			var ev = new OrchestrationEvent
			{
				EventTime = hourFromNow,
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};
			var ev2 = new OrchestrationEvent
			{
				EventTime = hourFromNow,
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};
			var ev3 = new OrchestrationEvent
			{
				EventTime = twoHourFromNow,
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			orchestrationJob.OrchestrationEvents.Add(ev2);
			orchestrationJob.OrchestrationEvents.Add(ev3);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(2, simulation.Dms.GetAllDmsSchedulerTasks());

			List<SimulatedSchedulerTask> tasksInTimeOrder = simulation.Dms.GetAllDmsSchedulerTasks().OrderBy(task => task.StartTime).ToList();

			Assert.Contains(ev.ID, tasksInTimeOrder[0].GetOrchestrationSchedulingInputList());
			Assert.Contains(ev2.ID, tasksInTimeOrder[0].GetOrchestrationSchedulingInputList());
			Assert.Contains(ev3.ID, tasksInTimeOrder[1].GetOrchestrationSchedulingInputList());

			ev2.EventTime = twoHourFromNow;
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(2, simulation.Dms.GetAllDmsSchedulerTasks());

			tasksInTimeOrder = simulation.Dms.GetAllDmsSchedulerTasks().OrderBy(task => task.StartTime).ToList();

			Assert.Contains(ev2.ID, tasksInTimeOrder[1].GetOrchestrationSchedulingInputList());
			Assert.DoesNotContain(ev2.ID, tasksInTimeOrder[0].GetOrchestrationSchedulingInputList());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_CleanupPastScheduledEvent()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var jobReference = Guid.NewGuid().ToString();
			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Past Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.IsNotNull(ev.SchedulerReference);

			// Advance the cleanup window base time 2 hours into the future so that the event's
			// scheduled time (UtcNow + 30 min) falls before the window start (base - 1 h = UtcNow + 1 h).
			api.Orchestration.SyncCurrentSlidingWindow(DateTimeOffset.UtcNow + TimeSpan.FromHours(2));

			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());

			var reloadedJob = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			Assert.IsNull(reloadedJob.OrchestrationEvents.First().SchedulerReference);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_LaunchesDeferredScript()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			var ev = new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Test Event Confirmed",
			};

			var orchestrationJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
			orchestrationJob.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJob(orchestrationJob);

			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks());

			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			var launchedScript = simulation.Dms.ExecutedScripts.SingleOrDefault(script => script.ScriptName == Constants.OrchestrationScriptName);
			Assert.IsNotNull(launchedScript, "Expected the orchestration script to be launched as a deferred task.");

			var options = launchedScript.Options.Sa;

			// The launch must be deferred (fire-and-forget) and carry the event IDs to orchestrate.
			Assert.Contains("DEFER:TRUE", options);
			Assert.Contains(
				option => option.StartsWith($"PARAMETERBYNAME:{Constants.OrchestrationScriptEventIdsParameter}:") && option.Contains(ev.ID.ToString()),
				options,
				"Expected the launched script to receive the event ID as a parameter.");

			// The script requires the scheduled ticks parameter, which cannot be empty; "/" means the events execute now.
			Assert.Contains($"PARAMETERBYNAME:{Constants.OrchestrationScriptScheduledTicksParameter}:/", options);

			// The future scheduler task must be removed so the event is not executed again when the task would trigger.
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());

			// Fire-and-forget: the deferred script handles execution, so the event is not completed synchronously by the caller.
			Assert.AreEqual(EventState.Confirmed, ev.EventState);
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_EmptyGuidThrows()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			Assert.Throws<ArgumentException>(() => api.Orchestration.ExecuteEventsNowInBackground(new List<Guid> { Guid.Empty }));

			Assert.DoesNotContain(
				script => script.ScriptName == Constants.OrchestrationScriptName,
				simulation.Dms.ExecutedScripts,
				"No orchestration script should be launched when the event IDs are invalid.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_EmptyDoesNotLaunchScript()
		{
			var simulation = new MediaOpsLiveSimulation();
			var api = simulation.Api;

			api.Orchestration.ExecuteEventsNowInBackground(new List<Guid>());

			Assert.DoesNotContain(
				script => script.ScriptName == Constants.OrchestrationScriptName,
				simulation.Dms.ExecutedScripts,
				"No orchestration script should be launched when there are no events to execute.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_EventWhoseTaskIsDue_IsLeftToItsTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);

			var dueTask = MakeTaskDue(simulation);

			MakeDueAndExecuteInBackground(simulation, jobReference);

			Assert.AreEqual(0, GetLaunchCount(simulation), "Expected an event that its scheduler task executes not to be launched a second time.");
			Assert.AreSame(dueTask, simulation.Dms.GetAllDmsSchedulerTasks().Single(), "Expected the due task not to be updated or deleted, as that makes the scheduler run it again.");

			var storedEvent = simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.Single();
			Assert.AreEqual(storedEvent.EventTime, storedEvent.ActualStartTime, "Expected the event to be marked as started at its scheduled time, so the event order stays valid.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNow_SharedNearlyDueTask_IsNotUpdated()
		{
			var simulation = new MediaOpsLiveSimulation();
			var events = SaveJobWithConfirmedEvents(simulation.Api, Guid.NewGuid().ToString(), 2, atSameTime: true);

			// An update this close to the task's time can reach the scheduler after the task already started.
			var dueTask = MakeTaskDue(simulation, TimeSpan.FromSeconds(2));

			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			api.Orchestration.ExecuteEventsNow([events[0].ID], api.GetMediaOpsPlanHelper());

			Assert.AreSame(dueTask, simulation.Dms.GetAllDmsSchedulerTasks().Single(), "Expected the nearly due task not to be updated.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_Scheduling_DueTime_CreatesOneNewTaskInsteadOfUpdatingTheDueTask()
		{
			var simulation = new MediaOpsLiveSimulation();
			SaveJobWithConfirmedEvents(simulation.Api, Guid.NewGuid().ToString(), 1);

			var dueTask = MakeTaskDue(simulation);
			var dueTime = new DateTimeOffset(dueTask.StartTime);

			// Events that still need scheduling at a due time, for example after the save validation took long.
			var events = new List<OrchestrationEvent>
			{
				new() { EventTime = dueTime, EventState = EventState.Confirmed, EventType = EventType.Other, Name = "Test Event A" },
				new() { EventTime = dueTime, EventState = EventState.Confirmed, EventType = EventType.Other, Name = "Test Event B" },
			};

			new OrchestrationScheduler(simulation.Dms.CreateConnection()).CreateOrUpdateEventScheduling(events);

			var tasks = simulation.Dms.GetAllDmsSchedulerTasks().ToList();
			Assert.Contains(dueTask, tasks, "Expected the due task not to be updated.");
			Assert.HasCount(2, tasks, "Expected the events to share one new task, so they keep running in event type order.");
			CollectionAssert.AreEquivalent(events.Select(e => e.ID).ToList(), tasks.Single(task => !ReferenceEquals(task, dueTask)).GetOrchestrationSchedulingInputList());
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_Scheduling_EventInDueTaskWithoutReference_IsNotScheduledAgain()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 2, atSameTime: true);

			var dueTask = MakeTaskDue(simulation);

			var ev = simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.First();
			ev.EventTime = new DateTimeOffset(dueTask.StartTime);
			ev.SchedulerReference = null;

			new OrchestrationScheduler(simulation.Dms.CreateConnection()).CreateOrUpdateEventScheduling([ev]);

			Assert.AreSame(dueTask, simulation.Dms.GetAllDmsSchedulerTasks().Single(), "Expected no other task for an event that a task already contains.");
			Assert.AreEqual(new ScheduledTaskId(dueTask.HandlingAgentId, dueTask.Id), ev.SchedulerReference, "Expected the reference to the owning task to be restored.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_CachedDueTaskThatWasDeleted_IsLaunched()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);
			var dueTask = MakeTaskDue(simulation);

			// Loads the task list of this API instance while the due task still exists.
			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			SaveJobWithConfirmedEvents(api, Guid.NewGuid().ToString(), 1, firstEventTime: DateTimeOffset.UtcNow + TimeSpan.FromHours(2));

			simulation.Dms.Agents[dueTask.HandlingAgentId].Scheduler.Tasks.Remove(dueTask.Id);

			var job = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			var ev = job.OrchestrationEvents.Single();
			ev.EventTime = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
			ev.EventState = EventState.Draft;
			api.Orchestration.SaveOrchestrationJob(job);

			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			Assert.AreEqual(1, GetLaunchCount(simulation), "Expected the event to be launched, as the cached due task no longer exists.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_TaskCreatedAfterTheTaskListWasLoaded_IsFound()
		{
			var simulation = new MediaOpsLiveSimulation();

			// Loads the task list of this API instance before the event below is scheduled by another instance.
			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			SaveJobWithConfirmedEvents(api, Guid.NewGuid().ToString(), 1, firstEventTime: DateTimeOffset.UtcNow + TimeSpan.FromHours(2));

			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);

			var job = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			var ev = job.OrchestrationEvents.Single();
			ev.EventTime = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
			ev.EventState = EventState.Draft;
			api.Orchestration.SaveOrchestrationJob(job);

			Assert.IsNull(simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.Single().ActualStartTime, "Expected the event not to be marked as started by a task that was only missing from the cached task list.");

			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			Assert.AreEqual(1, GetLaunchCount(simulation), "Expected the event to be launched, as its future task was found and removed.");
			Assert.HasCount(1, simulation.Dms.GetAllDmsSchedulerTasks(), "Expected only the task of the other job to remain.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNow_SharedDueTask_IsNotUpdated()
		{
			var simulation = new MediaOpsLiveSimulation();
			var events = SaveJobWithConfirmedEvents(simulation.Api, Guid.NewGuid().ToString(), 2, atSameTime: true);

			var dueTask = MakeTaskDue(simulation);

			// Mirrors the orchestration script that the due task launched.
			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			api.Orchestration.ExecuteEventsNow([events[0].ID], api.GetMediaOpsPlanHelper());

			Assert.AreSame(dueTask, simulation.Dms.GetAllDmsSchedulerTasks().Single(), "Expected the due task not to be updated, as that makes the scheduler run it again.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_EventWhoseTaskNoLongerExists_IsLaunched()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);

			var task = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			simulation.Dms.Agents[task.HandlingAgentId].Scheduler.Tasks.Remove(task.Id);

			MakeDueAndExecuteInBackground(simulation, jobReference);

			Assert.AreEqual(1, GetLaunchCount(simulation), "Expected an event without a task to be launched.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_ExecuteEventsNowInBackground_EventWhoseTaskIsNotDue_IsLaunchedOnce()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);

			var (api, ev) = MakeDueAndExecuteInBackground(simulation, jobReference);
			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			Assert.AreEqual(1, GetLaunchCount(simulation), "Expected an event whose task is not due yet to be launched exactly once.");
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());

			var storedEvent = simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.Single();
			Assert.AreEqual(storedEvent.EventTime, storedEvent.ActualStartTime, "Expected the hand-off to be recorded at the scheduled time, so the event order stays consistent.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_Scheduling_EventMovedAwayFromItsDueTask_IsNotScheduledAgain()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);

			var dueTask = MakeTaskDue(simulation);

			var ev = simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.Single();
			ev.EventTime = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);

			new OrchestrationScheduler(simulation.Dms.CreateConnection()).CreateOrUpdateEventScheduling([ev]);

			Assert.AreSame(dueTask, simulation.Dms.GetAllDmsSchedulerTasks().Single(), "Expected no other task, as the due task executes the event.");
			Assert.AreEqual(new ScheduledTaskId(dueTask.HandlingAgentId, dueTask.Id), ev.SchedulerReference, "Expected the reference to the due task to be kept.");
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_EventExecutedByItsDueTask_CanBeConfirmedAgain()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			var events = SaveJobWithConfirmedEvents(simulation.Api, jobReference, 1);
			MakeTaskDue(simulation);

			// Mirrors the orchestration script that the due task launched.
			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			api.Orchestration.ExecuteEventsNow([events[0].ID], api.GetMediaOpsPlanHelper());

			var job = simulation.Api.Orchestration.GetOrchestrationJob(jobReference);
			var ev = job.OrchestrationEvents.Single();
			ev.EventState = EventState.Confirmed;
			ev.EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(2);
			simulation.Api.Orchestration.SaveOrchestrationJob(job);

			Assert.HasCount(2, simulation.Dms.GetAllDmsSchedulerTasks(), "Expected a new task next to the task that already executed the event.");
			Assert.IsTrue(simulation.Dms.GetAllDmsSchedulerTasks().Any(task => new DateTimeOffset(task.StartTime) == ev.EventTime && task.GetOrchestrationSchedulingInputList().Contains(ev.ID)));
		}

		[TestMethod]
		public void MediaOps_LiveApi_Tests_OrchestrationScheduler_Scheduling_StaleCachedTaskContents_DoNotOverrideTheReference()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobReference = Guid.NewGuid().ToString();
			var events = SaveJobWithConfirmedEvents(simulation.Api, jobReference, 2, atSameTime: true);
			var originalTime = events[0].EventTime.Value;

			// Loads the task list of this scheduler while both events share the task.
			var scheduler = new OrchestrationScheduler(simulation.Dms.CreateConnection());
			scheduler.CreateOrUpdateEventScheduling([new OrchestrationEvent { EventTime = originalTime + TimeSpan.FromHours(2), EventState = EventState.Confirmed, EventType = EventType.Other, Name = "Other Event" }]);

			// Another API instance moves the first event to its own task.
			var job = simulation.Api.Orchestration.GetOrchestrationJob(jobReference);
			job.OrchestrationEvents.Single(e => e.ID == events[0].ID).EventTime = originalTime + TimeSpan.FromMinutes(30);
			simulation.Api.Orchestration.SaveOrchestrationJob(job);

			var ev = simulation.Api.Orchestration.GetOrchestrationJob(jobReference).OrchestrationEvents.Single(e => e.ID == events[0].ID);
			ev.EventTime = originalTime;
			scheduler.CreateOrUpdateEventScheduling([ev]);

			var owningTask = simulation.Dms.GetAllDmsSchedulerTasks().Single(task => task.GetOrchestrationSchedulingInputList().Contains(ev.ID));
			Assert.AreEqual(originalTime, new DateTimeOffset(owningTask.StartTime), "Expected the event to be back in the task at its original time only.");
			Assert.AreEqual(new ScheduledTaskId(owningTask.HandlingAgentId, owningTask.Id), ev.SchedulerReference);
		}

		// Moves the single scheduler task to a time around now, like a task that the scheduler is about to run or is running.
		private static SimulatedSchedulerTask MakeTaskDue(MediaOpsLiveSimulation simulation, TimeSpan? offset = null)
		{
			var task = simulation.Dms.GetAllDmsSchedulerTasks().Single();
			var dueTask = new OrchestrationSchedulerTask(DateTimeOffset.UtcNow + (offset ?? TimeSpan.FromSeconds(-1)), task.GetOrchestrationSchedulingInputList())
			{
				ScheduledTaskId = new ScheduledTaskId(task.HandlingAgentId, task.Id),
			};

			simulation.Dms.CreateConnection().HandleMessage(new SetSchedulerInfoMessage
			{
				DataMinerID = task.HandlingAgentId,
				What = 2,
				Info = Int32.MaxValue,
				Ppsa = new PPSA(dueTask.GenerateSchedulerTaskData()),
			});

			return simulation.Dms.GetAllDmsSchedulerTasks().Single();
		}

		// Mirrors a caller that finds the event due, puts it in Draft and executes it immediately, as MediaOps Plan does.
		private static (MediaOpsLiveApi Api, OrchestrationEvent Event) MakeDueAndExecuteInBackground(MediaOpsLiveSimulation simulation, string jobReference)
		{
			// A new API instance has no cached tasks, like the script that performs the synchronization.
			var api = new MediaOpsLiveApi(simulation.Dms.CreateConnection());
			var job = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			var ev = job.OrchestrationEvents.Single();

			ev.EventTime = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
			ev.EventState = EventState.Draft;
			api.Orchestration.SaveOrchestrationJob(job);

			api.Orchestration.ExecuteEventsNowInBackground([ev]);

			return (api, ev);
		}

		private static int GetLaunchCount(MediaOpsLiveSimulation simulation)
		{
			return simulation.Dms.ExecutedScripts.Count(script => script.ScriptName == Constants.OrchestrationScriptName);
		}

		private static List<OrchestrationEvent> SaveJobWithConfirmedEvents(MediaOpsLiveApi api, string jobReference, int count, bool atSameTime = false, DateTimeOffset? firstEventTime = null)
		{
			var job = api.Orchestration.GetOrCreateNewOrchestrationJob(jobReference);
			var baseTime = firstEventTime ?? DateTimeOffset.UtcNow + TimeSpan.FromHours(1);

			for (int i = 0; i < count; i++)
			{
				job.OrchestrationEvents.Add(new OrchestrationEvent
				{
					EventTime = atSameTime ? baseTime : baseTime + TimeSpan.FromMinutes(i),
					EventState = EventState.Confirmed,
					EventType = EventType.Other,
					Name = $"Test Event {i}",
				});
			}

			api.Orchestration.SaveOrchestrationJob(job);

			return job.OrchestrationEvents.ToList();
		}
	}
}