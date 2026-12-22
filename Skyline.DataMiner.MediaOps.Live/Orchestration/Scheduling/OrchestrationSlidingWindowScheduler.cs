namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;
	using System.Linq;
	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net.Async;
	using Skyline.DataMiner.Net.Exceptions;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;

	internal class OrchestrationSlidingWindowScheduler
	{
		internal const string MissedEventsTaskName = "MediaOps Live - Check missed orchestration events";
		internal const string MissedEventsMode = "missed-events";

		private readonly OrchestrationScheduler _scheduler;
		private readonly OrchestrationEventRepository _repository;
		private readonly OrchestrationCleanup _orchestrationCleanup;

		internal OrchestrationSlidingWindowScheduler(OrchestrationEventRepository repository, TimeSpan timeSpanFuture) : this (repository, TimeSpan.FromMinutes(0), timeSpanFuture)
		{
		}

		internal OrchestrationSlidingWindowScheduler(OrchestrationEventRepository repository, TimeSpan timeSpanPast, TimeSpan timeSpanFuture)
			: this(repository, timeSpanPast, timeSpanFuture, DateTimeOffset.UtcNow)
		{
		}

		internal OrchestrationSlidingWindowScheduler(OrchestrationEventRepository repository, TimeSpan timeSpanPast, TimeSpan timeSpanFuture, DateTimeOffset windowBaseTime)
		{
			_orchestrationCleanup = new OrchestrationCleanup(repository);
			_scheduler = new OrchestrationScheduler(repository.Connection);
			_repository = repository;

			TimeSpanPast = timeSpanPast;
			TimeSpanFuture = timeSpanFuture;
			WindowBaseTime = windowBaseTime;
		}

		public void SyncSchedulerWithWindow(IMediaOpsPlanHelper planHelper = null)
		{
			var rearmError = RemoveEventsBeforeWindow(planHelper);
			CreateOrUpdateAllEventsInWindow();
			if (rearmError != null)
			{
				throw rearmError;
			}
		}

		private AggregateException RemoveEventsBeforeWindow(IMediaOpsPlanHelper planHelper)
		{
			AggregateException rearmError = null;
			if (planHelper != null)
			{
				_orchestrationCleanup.FailMissedInitialEvents(WindowBaseTime, planHelper, deferDelivery: true);
			}

			_orchestrationCleanup.CleanupSchedulerTasksBeforeTime(WindowStartTime);

			// A missed resume is not kept until it falls before the window: its event would stay in Configuring all that time.
			if (planHelper != null)
			{
				rearmError = _orchestrationCleanup.FailMissedResumes(WindowBaseTime, planHelper, deferDelivery: true);
				_orchestrationCleanup.FailInterruptedExecutions(WindowBaseTime);
				new PlanFailureNotifier(_repository, planHelper).DeliverDue(WindowBaseTime);
			}

			_orchestrationCleanup.CleanupResumeTasksBeforeTime(WindowStartTime);
			return rearmError;
		}

		private void CreateOrUpdateAllEventsInWindow()
		{
			List<OrchestrationEvent> orchestrationEvents = _repository.GetOrchestrationEventsInTimeRange(WindowBaseTime.UtcDateTime, WindowEndTime.UtcDateTime).ToList();
			_scheduler.CreateOrUpdateEventScheduling(orchestrationEvents);
			_repository.CreateOrUpdate(orchestrationEvents);
		}

		public void ScheduleEvents(IEnumerable<OrchestrationEvent> events)
		{
			List<OrchestrationEvent> allEvents = events.ToList();
			List<OrchestrationEvent> eventsInWindow = allEvents.Where(e => e.EventTime > WindowBaseTime && e.EventTime <= WindowEndTime).ToList();

			// An event that no longer falls inside the window must not keep its scheduled task, for example when it was
			// moved into the past to be executed immediately.
			_scheduler.DeleteEventTasks(allEvents.Except(eventsInWindow));

			_scheduler.CreateOrUpdateEventScheduling(eventsInWindow);
		}

		public void DeleteEvents(IEnumerable<OrchestrationEvent> events)
		{
			_scheduler.DeleteEventTasks(events);
		}

		private List<SchedulerTask> GetSchedulerTasks()
		{
			GetInfoMessage getSchedulerTaskInfoMessage = new GetInfoMessage(InfoType.SchedulerTasks);

			AsyncProgress progress = _repository.Connection.Async.Launch(getSchedulerTaskInfoMessage);

			AsyncResponseEvent result = progress.WaitForAsyncResponse(5 * 60);

			if (result == null || !result.Messages.Any())
			{
				throw new DataMinerException("Scheduler task information could not be retrieved");
			}

			if (result.Failure != null)
			{
				throw result.Failure;
			}

			GetSchedulerTasksResponseMessage getSchedulerTasksResponse = (GetSchedulerTasksResponseMessage)result.Messages.FirstOrDefault();

			if (getSchedulerTasksResponse == null)
			{
				throw new InvalidOperationException("Scheduler task could not be retrieved.");
			}

			return getSchedulerTasksResponse.Tasks.Cast<SchedulerTask>().ToList();
		}

		public void SetupSchedulerTasks()
		{
			_scheduler.UpgradeUpcomingTasks();
			new OrchestrationResumeScheduler(_repository.Connection).UpgradeUpcomingTasks();
			List<SchedulerTask> tasks = GetSchedulerTasks();
			IDms dms = _repository.Connection.GetDms();

			SetupSchedulerTask(dms, tasks, Constants.OrchestrationSlidingWindowSchedulerTaskNaming, Constants.SlidingWindowSchedulerExecutionFrequencyInMinutes, null);
			SetupSchedulerTask(dms, tasks, MissedEventsTaskName, 1, MissedEventsMode);
		}

		private static void SetupSchedulerTask(IDms dms, List<SchedulerTask> tasks, string name, int frequencyMinutes, string mode)
		{
			SchedulerTask existingTask = tasks.FirstOrDefault(task => task.TaskName == name);
			if (existingTask == null)
			{
				dms.GetAgents().First().Scheduler.CreateTask(GenerateSchedulerTaskData(name, frequencyMinutes, mode));
				return;
			}

			// A task created before the script declared its Mode parameter cannot start, because DataMiner requires a value for every script parameter.
			if (!HasModeParameter(existingTask))
			{
				dms.GetAgent(existingTask.HandlingDMA).Scheduler.UpdateTask(GenerateSchedulerTaskData(existingTask.Id, name, frequencyMinutes, existingTask.Enabled, mode));
			}
		}

		private static bool HasModeParameter(SchedulerTask task)
		{
			return task.Actions != null && task.Actions.Any(action =>
				action.ActionType == SchedulerActionType.Automation
				&& action.ScriptInstance?.ScriptName == Constants.OrchestrationSlidingWindowSchedulerScriptName
				&& action.ScriptInstance.ParameterIdToValue != null
				&& action.ScriptInstance.ParameterIdToValue.OfType<AutomationScriptInstanceInfo>().Any(parameter => parameter.Key == 2 && !String.IsNullOrWhiteSpace(parameter.Value)));
		}

		internal static object[] GenerateSchedulerTaskData(string name, int frequencyMinutes, string mode)
		{
			return GenerateSchedulerTaskData(null, name, frequencyMinutes, true, mode);
		}

		private static object[] GenerateSchedulerTaskData(int? taskId, string name, int frequencyMinutes, bool enabled, string mode)
		{
			return
			[
				new object[] { GenerateGeneralInfoTaskData(taskId, name, frequencyMinutes, enabled) },
				new object[] { GenerateActionsTaskData(mode) },
				new object[] { },
			];
		}

		private static string[] GenerateGeneralInfoTaskData(int? taskId, string name, int frequencyMinutes, bool enabled)
		{
			List<string> generalInfo = taskId.HasValue ? [taskId.Value.ToString(CultureInfo.InvariantCulture)] : [];
			generalInfo.AddRange(
			[
				name,
				string.Empty,
				string.Empty,
				"00:00:00",
				"daily",
				frequencyMinutes.ToString(CultureInfo.InvariantCulture),
				string.Empty,
				name,
				enabled ? "TRUE" : "FALSE",
				string.Empty,
				string.Empty,
			]);

			return generalInfo.ToArray();
		}

		private static string[] GenerateActionsTaskData(string mode)
		{
			return
			[
				"automation",
				Constants.OrchestrationSlidingWindowSchedulerScriptName,

				// The script requires its Mode parameter, so the default mode is passed as "no value" rather than omitted.
				$"PARAMETER:2:{mode ?? Constants.NoScriptParameterValue}",
				"CHECKSETS:FALSE",
				"DEFER:TRUE",
			];
		}

		private TimeSpan TimeSpanPast { get; }

		private TimeSpan TimeSpanFuture { get; }

		private DateTimeOffset WindowBaseTime { get; }

		private DateTimeOffset WindowEndTime => WindowBaseTime + TimeSpanFuture;

		private DateTimeOffset WindowStartTime => WindowBaseTime - TimeSpanPast;
	}
}
