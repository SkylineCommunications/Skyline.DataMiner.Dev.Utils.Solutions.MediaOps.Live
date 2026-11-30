namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling
{
	using System;
	using System.Collections.Generic;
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
			RemoveEventsBeforeWindow(planHelper);
			CreateOrUpdateAllEventsInWindow();
		}

		private void RemoveEventsBeforeWindow(IMediaOpsPlanHelper planHelper)
		{
			_orchestrationCleanup.CleanupSchedulerTasksBeforeTime(WindowStartTime);

			// A missed resume is not kept until it falls before the window: its event would stay in Configuring all that time.
			if (planHelper != null)
			{
				_orchestrationCleanup.FailMissedResumes(WindowBaseTime, planHelper);
			}

			_orchestrationCleanup.CleanupResumeTasksBeforeTime(WindowStartTime);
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

		private bool SchedulerTaskExists()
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

			return getSchedulerTasksResponse.Tasks.ToArray().Any(task => ((SchedulerTask)task).TaskName == Constants.OrchestrationSlidingWindowSchedulerTaskNaming);
		}

		public void SetupSchedulerTasks()
		{
			if (SchedulerTaskExists())
			{
				return;
			}

			IDms dms = _repository.Connection.GetDms();

			IDma dma = dms.GetAgents().First();

			dma.Scheduler.CreateTask(GenerateSchedulerTaskData());
		}

		private static object[] GenerateSchedulerTaskData()
		{
			return
			[
				new object[] { GenerateGeneralInfoTaskData() },
				new object[] { GenerateActionsTaskData() },
				new object[] { },
			];
		}

		private static string[] GenerateGeneralInfoTaskData()
		{
			return
			[
				Constants.OrchestrationSlidingWindowSchedulerTaskNaming,
				string.Empty,
				string.Empty,
				"00:00:00",
				"daily",
				$"{Constants.SlidingWindowSchedulerExecutionFrequencyInMinutes}",
				string.Empty,
				Constants.OrchestrationSlidingWindowSchedulerTaskNaming,
				"TRUE",
				string.Empty,
				string.Empty,
			];
		}

		private static string[] GenerateActionsTaskData()
		{
			return
			[
				"automation",
				Constants.OrchestrationSlidingWindowSchedulerScriptName,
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
