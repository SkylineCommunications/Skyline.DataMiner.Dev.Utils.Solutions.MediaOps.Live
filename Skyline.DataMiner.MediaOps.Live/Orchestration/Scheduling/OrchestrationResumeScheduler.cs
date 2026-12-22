namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;
	using System.Linq;

	using Newtonsoft.Json;

	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Messages;

	/// <summary>
	/// Schedules the tasks that resume a node orchestration that is waiting on a phase.
	/// </summary>
	/// <remarks>
	/// Each task passes one dispatch ID and the scheduled UTC ticks to the regular orchestration script.
	/// Resume tasks use their own description, so they are not grouped with initial event tasks.
	/// </remarks>
	internal sealed class OrchestrationResumeScheduler
	{
		internal const string ResumeTaskNaming = "MediaOps Live Orchestration Resume";

		private readonly IConnection _connection;
		private readonly Lazy<IDms> _dms;
		private readonly int? _localAgentId;

		internal OrchestrationResumeScheduler(IConnection connection, int? localAgentId = null)
		{
			_connection = connection ?? throw new ArgumentNullException(nameof(connection));
			_dms = new Lazy<IDms>(() => connection.GetDms());
			_localAgentId = localAgentId;
		}

		/// <summary>
		/// Creates a task on the agent of the connection.
		/// </summary>
		/// <returns>The ID of the created task.</returns>
		internal ScheduledTaskId ScheduleResume(Guid eventId, Guid dispatchId, DateTimeOffset resumeTime)
			=> CreateResumeTask(eventId, dispatchId, resumeTime);

		// Earlier Live.Automation binaries call this signature and cannot persist a dispatch ID.
		internal ScheduledTaskId ScheduleResume(Guid eventId, DateTimeOffset resumeTime)
			=> CreateResumeTask(eventId, null, resumeTime);

		private ScheduledTaskId CreateResumeTask(Guid eventId, Guid? dispatchId, DateTimeOffset resumeTime)
		{
			int agentId = _localAgentId ?? _connection.ServerDetails.AgentID;
			int taskId = _dms.Value.GetAgent(agentId).Scheduler.CreateTask(GenerateTaskData(eventId, dispatchId, resumeTime));

			return new ScheduledTaskId(agentId, taskId);
		}

		internal void DeleteResumeTask(ScheduledTaskId taskId)
		{
			if (taskId == null)
			{
				return;
			}

			// A task that no longer exists is fine: it already ran or was removed.
			_dms.Value.GetAgent(taskId.DmaId).Scheduler.DeleteTask(taskId.TaskId);
		}

		/// <summary>
		/// Gets the resume tasks that were due before the given time, including legacy event-only tasks.
		/// </summary>
		internal IReadOnlyCollection<ScheduledTaskId> GetResumeTasksBefore(DateTimeOffset time)
		{
			var tasks = new List<ScheduledTaskId>();

			foreach (SchedulerTask task in OrchestrationScheduler.LoadSchedulerTasks(_connection))
			{
				if (task.Description != ResumeTaskNaming
					|| new DateTimeOffset(DateTime.SpecifyKind(task.StartTime, DateTimeKind.Local)) >= time
					|| !HasResumeTarget(task))
				{
					continue;
				}

				tasks.Add(new ScheduledTaskId(task.HandlingDMA, task.Id));
			}

			return tasks;
		}

		private static bool HasResumeTarget(SchedulerTask task)
		{
			var action = task.Actions?.FirstOrDefault(x => x.ActionType == SchedulerActionType.Automation && x.ScriptInstance?.ScriptName == Constants.OrchestrationScriptName);
			var target = action?.ScriptInstance.ParameterIdToValue?.OfType<AutomationScriptInstanceInfo>().FirstOrDefault(p => p.Key == 2);
			if (String.IsNullOrEmpty(target?.Value))
			{
				return false;
			}

			try
			{
				var ids = JsonConvert.DeserializeObject<List<Guid>>(target.Value);
				return ids?.Count > 0 && ids[0] != Guid.Empty;
			}
			catch (JsonException)
			{
				return false;
			}
		}

		private static object[] GenerateTaskData(Guid eventId, Guid? dispatchId, DateTimeOffset resumeTime)
		{
			DateTime localTime = resumeTime.LocalDateTime;
			var action = new List<string>
			{
				"automation",
				Constants.OrchestrationScriptName,
				$"PARAMETER:2:{JsonConvert.SerializeObject(new[] { dispatchId ?? eventId })}",

				// The script requires parameter 3. Without a dispatch ID it carries no scheduled time, so the event ID in parameter 2 keeps its legacy event-wide handling.
				$"PARAMETER:3:{(dispatchId.HasValue ? resumeTime.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture) : Constants.OrchestrationScriptNoScheduledTime)}",
				"CHECKSETS:FALSE",
				"DEFER:TRUE",
			};

			return
			[
				new object[]
				{
					new[]
					{
						$"{ResumeTaskNaming} {eventId} {localTime:yyyy-MM-dd_HH:mm:ss}",
						localTime.ToString("yyyy-MM-dd"),
						localTime.AddDays(1).ToString("yyyy-MM-dd"),
						localTime.ToString("HH:mm:ss"),
						"once",
						"1",
						String.Empty,
						ResumeTaskNaming,
						"TRUE",
						String.Empty,
						String.Empty,
					},
				},
				new object[] { action.ToArray() },
				new object[] { },
			];
		}
	}
}
