namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Runtime.ExceptionServices;
	using System.Text.RegularExpressions;
	using System.Threading;
	using System.Threading.Tasks;

	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Profiles;
	using Skyline.DataMiner.Net.ToolsSpace.Collections;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Take;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Tools;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;

	using Connection = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration.Connection;
	using Level = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement.Level;
	using LevelMapping = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration.LevelMapping;
	using ParameterValue = Skyline.DataMiner.Net.Profiles.ParameterValue;

	internal class OrchestrationEventExecutionHelper
	{
		// A resume task can fire slightly before the stored resume time.
		internal static readonly TimeSpan ResumeDueMargin = TimeSpan.FromSeconds(5);

		private readonly MediaOpsLiveApi _api;
		private readonly IMediaOpsPlanHelper _planHelper;
		private readonly OrchestrationSettings _settings;
		private readonly NodePhasesRepository _nodePhasesRepository;
		private readonly OrchestrationEventRepository _events;
		private readonly ConcurrentHashSet<Guid> _eventsWithSkippedNodes = new();

		internal OrchestrationEventExecutionHelper(MediaOpsLiveApi api, IMediaOpsPlanHelper planHelper, OrchestrationSettings settings)
		{
			_api = api ?? throw new ArgumentNullException(nameof(api));
			_planHelper = planHelper ?? throw new ArgumentNullException(nameof(planHelper));
			_settings = settings ?? new OrchestrationSettings();
			_nodePhasesRepository = new NodePhasesRepository(api);
			_events = new OrchestrationEventRepository(api);
		}

		internal void ExecuteEventsNow(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, PerformanceTracker performanceTracker)
		{
			ExecuteEventsNowAsync(orchestrationEvents, performanceTracker).GetAwaiter().GetResult();
		}

		internal async Task ExecuteEventsNowAsync(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker))
			{
				// Only Draft and Confirmed events are executed. Events that already started are only revisited
				// to resume the nodes that wait for a scheduled resume.
				var eventsToExecute = orchestrationEvents
					.Where(e => e.EventState == EventState.Draft || e.EventState == EventState.Confirmed)
					.ToList();

				var eventsToResume = orchestrationEvents
					.Except(eventsToExecute)
					.ToList();

				if (eventsToExecute.Any())
				{
					await ExecuteEventsAsync(eventsToExecute, performanceTracker);
				}

				if (eventsToResume.Any())
				{
					await ResumeEventsAsync(eventsToResume, performanceTracker);
				}

				FailMissedResumesOfOtherEvents(orchestrationEvents);
			}
		}

		// The sliding window sync only runs every few hours, so every orchestration run also looks for resumes that never ran.
		private void FailMissedResumesOfOtherEvents(IEnumerable<OrchestrationEventConfiguration> handledEvents)
		{
			try
			{
				// The events of this run are left out: their due resumes were just run, also the late ones.
				var error = new OrchestrationCleanup(_events)
					.FailMissedResumes(DateTimeOffset.UtcNow, _planHelper, new HashSet<Guid>(handledEvents.Select(x => x.ID)));
				if (error != null)
				{
					_api.Logger?.Error(error.Message, error);
				}
			}
			catch (Exception)
			{
				// Best effort: this must never fail the events of this run. The next run and the sliding window sync try again.
			}
		}

		/// <summary>
		/// Runs events that already ran again, as a whole. Node scripts with phases continue where they stopped.
		/// </summary>
		internal void RetryEventsNow(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, PerformanceTracker performanceTracker)
		{
			RetryEventsNowAsync(orchestrationEvents, performanceTracker).GetAwaiter().GetResult();
		}

		/// <inheritdoc cref="RetryEventsNow"/>
		internal async Task RetryEventsNowAsync(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker))
			{
				List<OrchestrationEventConfiguration> events = orchestrationEvents.ToList();
				if (events.Any())
				{
					await ExecuteEventsAsync(events, performanceTracker, retry: true);
				}
			}
		}

		private async Task ExecuteEventsAsync(List<OrchestrationEventConfiguration> eventConfigurations, PerformanceTracker performanceTracker, bool retry = false)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteEventsAsync)))
			using (var taskScheduler = new MediaOpsTaskScheduler())
			{
				var jobTasks = new List<Task>();

				foreach (var groupedByJob in eventConfigurations.GroupBy(x => x.JobInfoReference))
				{
					var jobTask = Task.Factory.StartNew(
						() => ExecuteJobEventsAsync(groupedByJob, taskScheduler, performanceTracker, retry),
						CancellationToken.None,
						TaskCreationOptions.None,
						taskScheduler).Unwrap();

					jobTasks.Add(jobTask);
				}

				await Task.WhenAll(jobTasks);
			}
		}

		private async Task ExecuteJobEventsAsync(IEnumerable<OrchestrationEventConfiguration> eventConfigurations, MediaOpsTaskScheduler taskScheduler, PerformanceTracker performanceTracker, bool retry)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteJobEventsAsync)))
			{
				var groupedAndSortedEvents = eventConfigurations
					.GroupBy(x => x.EventType)
					.OrderBy(x => x.Key, OrchestrationJob.EventTypeOrderComparer)
					.ToList();

				foreach (var jobEvents in groupedAndSortedEvents)
				{
					var jobEventTasks = new List<Task>();

					foreach (var jobEvent in jobEvents)
					{
						var jobEventTask = Task.Factory.StartNew(
							() => ExecuteJobEventAsync(jobEvent, taskScheduler, performanceTracker, retry),
							CancellationToken.None,
							TaskCreationOptions.None,
							taskScheduler).Unwrap();

						jobEventTasks.Add(jobEventTask);
					}

					await Task.WhenAll(jobEventTasks);
				}
			}
		}

		// A script may orchestrate multiple nodes; the connection timeout is not an upper bound on the whole run.
		private TimeSpan ExecutionTimeout => _settings.Timeout > TimeSpan.FromHours(1) ? _settings.Timeout : TimeSpan.FromHours(1);

		private PhaseExecutionGuard OwnExecution(OrchestrationEvent orchestrationEvent)
		{
			if (!_events.TryOwnExecution(orchestrationEvent.ID, ExecutionTimeout, out var guard, TimeSpan.FromMinutes(1)))
			{
				throw new InvalidOperationException($"Event '{orchestrationEvent.ID}' is already being executed or checked.");
			}

			return guard;
		}

		private async Task ExecuteJobEventAsync(OrchestrationEventConfiguration orchestrationEvent, MediaOpsTaskScheduler taskScheduler, PerformanceTracker performanceTracker, bool retry)
		{
			using (OwnExecution(orchestrationEvent))
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteJobEventAsync)))
			{
				var current = _events.Read(orchestrationEvent.ID);
				if (current != null && (current.EventState != orchestrationEvent.EventState || current.EventTime != orchestrationEvent.EventTime))
				{
					throw new InvalidOperationException($"Event '{orchestrationEvent.ID}' changed before execution and was not started.");
				}

				var loaded = new LoadedEventState(orchestrationEvent);
				SetConfiguringState(orchestrationEvent, retry);

				try
				{
					if (orchestrationEvent.HasGlobalOrchestrationScript)
					{
						ExecuteGlobalOrchestrationScriptEvent(orchestrationEvent, performanceTracker);
					}
					else if (orchestrationEvent.HasScripts)
					{
						await ExecuteNodeScriptsEventAsync(orchestrationEvent, taskScheduler, performanceTracker);
					}
					else if (orchestrationEvent.HasConnections)
					{
						await ExecuteConnectionsOnlyEventAsync(orchestrationEvent, performanceTracker);
					}
					else
					{
						// No scripts or connections, mark as completed right away
					}
				}
				catch (Exception ex)
				{
					orchestrationEvent.InternalSetState(EventState.Failed);
					orchestrationEvent.AppendFailureInfo($"An unexpected error occurred during orchestration: {ex.Message}");
				}
				finally
				{
					SaveOrchestrationResult(orchestrationEvent, loaded, performanceTracker);
				}
			}
		}

		private void ExecuteGlobalOrchestrationScriptEvent(OrchestrationEventConfiguration orchestrationEventConfiguration, PerformanceTracker performanceTracker, bool resume = false)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker))
			{
				IEnumerable<OrchestrationScriptArgument> addedInputParams = new OrchestrationScriptInternalInput(orchestrationEventConfiguration.ID, OrchestrationLevel.Global, resume: resume).ToMetadataArguments();
				IReadOnlyDictionary<string, OrchestrationNodePhases> pendingResumes = GetPendingResumesByNode(orchestrationEventConfiguration.ID);

				OrchestrationScriptResult globalScriptResult = ExecuteOrchestrationScript(
					orchestrationEventConfiguration.GlobalOrchestrationScript,
					orchestrationEventConfiguration.GlobalOrchestrationScriptArguments.Union(addedInputParams).ToList(),
					orchestrationEventConfiguration.Profile,
					performanceTracker);

				// A resumed global script continues where it stopped, so it leaves the nodes it orchestrated before alone: they keep their resume.
				foreach (OrchestrationNodePhases pendingResume in pendingResumes.Values.Where(x => !resume || x.NodeId == OrchestrationNodePhases.GlobalNodeId))
				{
					CancelUnhandledResume(pendingResume);
				}

				if (globalScriptResult.HadError)
				{
					orchestrationEventConfiguration.InternalSetState(EventState.Failed);
					orchestrationEventConfiguration.AppendFailureInfo($"Error during global orchestration: {String.Join("\n", globalScriptResult.ErrorMessages)}");
				}
			}
		}

		private async Task ExecuteNodeScriptsEventAsync(OrchestrationEventConfiguration orchestrationEvent, MediaOpsTaskScheduler taskScheduler, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteNodeScriptsEventAsync)))
			{
				var tasks = new List<Task>();

				if (orchestrationEvent.HasConnections)
				{
					var connectionsTask = ExecuteConnectionsAsync(orchestrationEvent, performanceTracker);
					tasks.Add(connectionsTask);
				}

				var nodeScriptsTask = ExecuteNodesConfigurationAsync(orchestrationEvent, taskScheduler, performanceTracker);
				tasks.Add(nodeScriptsTask);

				await Task.WhenAll(tasks);
			}
		}

		private async Task ExecuteConnectionsOnlyEventAsync(OrchestrationEventConfiguration orchestrationEvent, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteConnectionsOnlyEventAsync)))
			{
				await ExecuteConnectionsAsync(orchestrationEvent, performanceTracker);
			}
		}

		private void SetConfiguringState(OrchestrationEventConfiguration orchestrationEvent, bool retry)
		{
			orchestrationEvent.InternalSetState(EventState.Configuring);

			if (retry)
			{
				orchestrationEvent.FailureInfo = null;

				// The first start is kept: the order of the events of a job is validated on it.
				orchestrationEvent.ActualStartTime ??= DateTimeOffset.UtcNow;
			}
			else
			{
				orchestrationEvent.ActualStartTime = DateTimeOffset.UtcNow;
			}

			// A due task keeps its reference until the event runs; once it runs, a new confirmation must schedule it again.
			orchestrationEvent.SchedulerReference = null;

			if (orchestrationEvent.WasPersisted || retry)
			{
				_events.Update(orchestrationEvent);
			}
			else
			{
				_events.Create(orchestrationEvent);
			}
		}

		private void SaveOrchestrationResult(OrchestrationEventConfiguration orchestrationEventConfiguration, LoadedEventState loaded, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker))
			{
				KeepConcurrentFailure(orchestrationEventConfiguration, loaded);

				if (orchestrationEventConfiguration.EventState != EventState.Failed)
				{
					// The execution that owns a skipped node saves the result once that node is done.
					if (_eventsWithSkippedNodes.Contains(orchestrationEventConfiguration.ID))
					{
						return;
					}

					// The event stays Configuring while a node waits for a resume; the last resume completes it.
					if (HasPendingResumes(orchestrationEventConfiguration))
					{
						_events.Update(orchestrationEventConfiguration);
						return;
					}
				}

				CompleteEvent(orchestrationEventConfiguration);
			}
		}

		// Executions of the same event can run at the same time, for example the resumes of two waiting nodes, and an event is saved as a whole.
		// A failure another execution saved after this one loaded the event must therefore not be overwritten.
		private void KeepConcurrentFailure(OrchestrationEventConfiguration orchestrationEvent, LoadedEventState loaded)
		{
			OrchestrationEvent stored = _events.Read(orchestrationEvent.ID);

			if (stored == null
				|| stored.EventState != EventState.Failed
				|| (loaded.State == EventState.Failed && stored.FailureInfo == loaded.FailureInfo))
			{
				return;
			}

			orchestrationEvent.InternalSetState(EventState.Failed);

			string current = orchestrationEvent.FailureInfo ?? String.Empty;
			foreach (string failure in (stored.FailureInfo ?? String.Empty).Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries))
			{
				if (!current.Contains(failure))
				{
					orchestrationEvent.AppendFailureInfo(failure);
				}
			}
		}

		private void CompleteEvent(OrchestrationEventConfiguration orchestrationEventConfiguration)
		{
			if (orchestrationEventConfiguration.ActualStartTime != null)
			{
				orchestrationEventConfiguration.OrchestrationDuration = DateTimeOffset.UtcNow - orchestrationEventConfiguration.ActualStartTime;
			}

			if (orchestrationEventConfiguration.EventState != EventState.Failed)
			{
				orchestrationEventConfiguration.InternalSetState(EventState.Completed);
			}

			_events.Update(orchestrationEventConfiguration);

			orchestrationEventConfiguration.SendPlanJobStateUpdate(_planHelper);
		}

		private bool HasPendingResumes(OrchestrationEventConfiguration orchestrationEventConfiguration)
		{
			if (!orchestrationEventConfiguration.HasGlobalOrchestrationScript && !orchestrationEventConfiguration.HasScripts)
			{
				return false;
			}

			return _nodePhasesRepository.GetPendingResumes(orchestrationEventConfiguration.ID).Any();
		}

		private async Task ResumeEventsAsync(List<OrchestrationEventConfiguration> eventConfigurations, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ResumeEventsAsync)))
			using (var taskScheduler = new MediaOpsTaskScheduler())
			{
				foreach (OrchestrationEventConfiguration orchestrationEvent in eventConfigurations)
				{
					var due = GetDueResumes(orchestrationEvent.ID);
					if (due.Count == 0)
					{
						continue;
					}

					using (OwnExecution(orchestrationEvent))
					{
						// Manual and legacy event-only calls cannot attest to delivery of any particular one-shot.
						var current = _events.Read(orchestrationEvent.ID);
						if (current != null && current.EventState != EventState.Draft && current.EventState != EventState.Confirmed)
						{
							await ResumeEventAsync(orchestrationEvent, taskScheduler, performanceTracker);
						}
					}
				}
			}
		}

		internal void ResumeDispatchedPhase(OrchestrationNodePhases dispatched, PerformanceTracker tracker)
		{
			Guid eventId = dispatched.EventReference.ID;
			OrchestrationEventConfiguration orchestrationEvent;
			using (var guard = OwnOrDeferResume(eventId, dispatched))
			{
				if (guard == null)
				{
					return;
				}

				orchestrationEvent = _api.Orchestration.GetEventConfigurationsById(new[] { eventId }).SingleOrDefault();
				if (orchestrationEvent == null)
				{
					return;
				}

				using var scheduler = new MediaOpsTaskScheduler();
				ResumeEventAsync(orchestrationEvent, scheduler, tracker, dispatched.ResumeDispatchId).GetAwaiter().GetResult();
			}

			FailMissedResumesOfOtherEvents(new[] { orchestrationEvent });
		}

		private PhaseExecutionGuard OwnOrDeferResume(Guid eventId, OrchestrationNodePhases dispatched)
		{
			PhaseExecutionGuard guard = null;
			_events.UpdateIf(eventId, current =>
			{
				if (current.EventState == EventState.Draft || current.EventState == EventState.Confirmed ||
					_events.TryOwnExecution(eventId, ExecutionTimeout, out guard))
				{
					return false;
				}

				if (!_events.CanStoreDeferredResumes())
				{
					throw new InvalidOperationException("Run MediaOps Live setup before deferring a busy event's resume: the Deferred Resumes field is missing.");
				}

				var pending = current.DeferredResumes;
				if (!pending.Add(dispatched.ResumeOccurrence))
				{
					return false;
				}

				current.DeferredResumes = pending;
				return true;
			});
			return guard;
		}

		private async Task ResumeEventAsync(OrchestrationEventConfiguration orchestrationEvent, MediaOpsTaskScheduler taskScheduler, PerformanceTracker performanceTracker, Guid? dispatchId = null)
		{
			List<OrchestrationNodePhases> dueResumes = GetDueResumes(orchestrationEvent.ID, dispatchId);

			if (!dueResumes.Any())
			{
				return;
			}

			EventState stateBefore = orchestrationEvent.EventState;
			var loaded = new LoadedEventState(orchestrationEvent);

			try
			{
				OrchestrationNodePhases globalResume = dueResumes.FirstOrDefault(x => x.NodeId == OrchestrationNodePhases.GlobalNodeId);
				if (globalResume != null && orchestrationEvent.HasGlobalOrchestrationScript)
				{
					ExecuteGlobalOrchestrationScriptEvent(orchestrationEvent, performanceTracker, resume: true);

					// The global script can orchestrate nodes that were due as well. Those took over their resume and must not run a second time.
					dueResumes = GetDueResumes(orchestrationEvent.ID, dispatchId);
				}
				else if (globalResume != null)
				{
					CancelResume(globalResume);
					orchestrationEvent.InternalSetState(EventState.Failed);
					orchestrationEvent.AppendFailureInfo("The global orchestration script could not be resumed because it is no longer configured.");
				}

				var nodes = new List<NodeConfiguration>();

				foreach (OrchestrationNodePhases resume in dueResumes.Where(x => x.NodeId != OrchestrationNodePhases.GlobalNodeId))
				{
					NodeConfiguration node = orchestrationEvent.Configuration?.NodeConfigurations
						.FirstOrDefault(x => x.NodeId == resume.NodeId && !String.IsNullOrEmpty(x.OrchestrationScriptName));

					if (node != null)
					{
						nodes.Add(node);
						continue;
					}

					CancelResume(resume);
					orchestrationEvent.InternalSetState(EventState.Failed);
					orchestrationEvent.AppendFailureInfo($"The orchestration of node '{resume.NodeId}' could not be resumed: the node no longer has an orchestration script in this event.");
				}

				await ExecuteNodeScriptsAsync(orchestrationEvent, nodes, resume: true, taskScheduler, performanceTracker);
			}
			catch (Exception ex)
			{
				orchestrationEvent.InternalSetState(EventState.Failed);
				orchestrationEvent.AppendFailureInfo($"An unexpected error occurred while resuming the orchestration: {ex.Message}");
			}

			if (stateBefore != EventState.Configuring)
			{
				// Only an event that is still being orchestrated changes state; the failure info is kept.
				KeepConcurrentFailure(orchestrationEvent, loaded);
				orchestrationEvent.InternalSetState(stateBefore);
				_events.Update(orchestrationEvent);
				return;
			}

			SaveOrchestrationResult(orchestrationEvent, loaded, performanceTracker);
		}

		private void CancelResume(OrchestrationNodePhases nodePhases)
		{
			// The node is read again: a resume that another execution took over or cleared in the meantime is left alone, with its task.
			if (_nodePhasesRepository.TryClearResume(nodePhases))
			{
				new OrchestrationResumeScheduler(_api.Connection).DeleteResumeTask(nodePhases.ResumeSchedulerReference);
			}
		}

		private List<OrchestrationNodePhases> GetDueResumes(Guid eventId, Guid? dispatchId = null)
		{
			DateTimeOffset dueBefore = DateTimeOffset.UtcNow + ResumeDueMargin;

			return _nodePhasesRepository.GetPendingResumes(eventId)
				.Where(x => dispatchId.HasValue ? x.ResumeDispatchId == dispatchId : x.ResumeTime == null || x.ResumeTime <= dueBefore)
				.ToList();
		}

		private IReadOnlyDictionary<string, OrchestrationNodePhases> GetPendingResumesByNode(Guid eventId)
		{
			return _nodePhasesRepository.GetPendingResumes(eventId).ToDictionary(x => x.NodeId);
		}

		private sealed class LoadedEventState
		{
			public LoadedEventState(OrchestrationEvent orchestrationEvent)
			{
				State = orchestrationEvent.EventState;
				FailureInfo = orchestrationEvent.FailureInfo;
			}

			public EventState State { get; }

			public string FailureInfo { get; }
		}

		// A script that takes over a resume replaces or clears it; one that is left unchanged would otherwise stay behind, for example when the script failed to start.
		private void CancelUnhandledResume(OrchestrationNodePhases before)
		{
			CancelResume(before);
		}

		internal void ExecuteConnections(OrchestrationEventConfiguration orchestrationEvent, PerformanceTracker performanceTracker)
		{
			ExecuteConnectionsAsync(orchestrationEvent, performanceTracker).GetAwaiter().GetResult();
		}

		/// <summary>
		/// Connects or disconnects (depending on the event type) only the given connections of the event, and reports the failures
		/// instead of changing the state of the event.
		/// </summary>
		/// <returns>One message per connection that failed; empty when all connections succeeded.</returns>
		internal IReadOnlyList<string> ExecuteConnections(OrchestrationEventConfiguration orchestrationEvent, IList<Connection> connections, PerformanceTracker performanceTracker)
		{
			return ExecuteConnectionsCoreAsync(orchestrationEvent, connections, performanceTracker).GetAwaiter().GetResult();
		}

		private async Task ExecuteConnectionsAsync(OrchestrationEventConfiguration orchestrationEvent, PerformanceTracker performanceTracker)
		{
			if (!orchestrationEvent.HasConnections)
			{
				return;
			}

			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteConnectionsAsync)))
			{
				IReadOnlyList<string> failures = await ExecuteConnectionsCoreAsync(orchestrationEvent, orchestrationEvent.Configuration.Connections.ToList(), performanceTracker);

				foreach (string failure in failures)
				{
					orchestrationEvent.InternalSetState(EventState.Failed);
					orchestrationEvent.AppendFailureInfo(failure);
				}
			}
		}

		private async Task<IReadOnlyList<string>> ExecuteConnectionsCoreAsync(OrchestrationEventConfiguration orchestrationEvent, IList<Connection> connections, PerformanceTracker performanceTracker)
		{
			var failures = new List<string>();

			try
			{
				if (orchestrationEvent.IsConnectEvent)
				{
					var results = await ExecuteConnectionsAndReturnResultsAsync(orchestrationEvent, connections, performanceTracker);

					foreach (var result in results.Where(r => !r.IsSuccessful))
					{
						var source = result.Request.Source.Name;
						var destination = result.Request.Destination.Name;

						failures.Add($"Could not connect {source} to {destination}");
					}
				}

				if (orchestrationEvent.IsDisconnectEvent)
				{
					var results = await ExecuteDisconnectionsAndReturnResultsAsync(orchestrationEvent, connections, performanceTracker);

					foreach (var result in results.Where(r => !r.IsSuccessful))
					{
						var destination = result.Request.Destination.Name;

						failures.Add($"Could not disconnect from {destination}");
					}
				}
			}
			catch (Exception e)
			{
				failures.Add($"Error during connection operations: {e.Message}");
			}

			return failures;
		}

		private async Task<ICollection<VsgDisconnectResult>> ExecuteDisconnectionsAndReturnResultsAsync(OrchestrationEventConfiguration orchestrationEvent, IList<Connection> disconnects, PerformanceTracker performanceTracker)
		{
			if (disconnects.Count == 0)
			{
				return [];
			}

			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteDisconnectionsAndReturnResultsAsync)))
			{
				List<VsgDisconnectRequest> requests = [];
				List<VirtualSignalGroup> virtualSignalGroupsToUnlock = [];

				HashSet<Guid> allInvolvedVsgIds = [];
				HashSet<int> allInvolvedLevelNumbers = [];

				foreach (Connection connection in disconnects)
				{
					if (connection.DestinationVsg.HasValue)
					{
						allInvolvedVsgIds.Add(connection.DestinationVsg.Value.ID);
					}

					if (connection.LevelMappings != null)
					{
						foreach (LevelMapping connectionLevelMapping in connection.LevelMappings)
						{
							allInvolvedLevelNumbers.Add(connectionLevelMapping.Destination.Number);
						}
					}
				}

				IDictionary<Guid, VirtualSignalGroup> allInvolvedVsgs = _api.VirtualSignalGroups.Read(allInvolvedVsgIds);

				if (allInvolvedVsgIds.Count != allInvolvedVsgs.Count)
				{
					throw new InvalidOperationException("One or more Virtual Signal Groups involved in the connections could not be found.");
				}

				ORFilterElement<Level> filter = new(allInvolvedLevelNumbers.Select(number => LevelExposers.Number.Equal(number)).ToArray());
				List<Level> allInvolvedLevels = _api.Levels.Read(filter).ToList();

				foreach (Connection connection in disconnects.Where(x => x.HasDestination()))
				{
					VirtualSignalGroup dstVirtualSignalGroup = allInvolvedVsgs[connection.DestinationVsg.Value.ID];
					virtualSignalGroupsToUnlock.Add(dstVirtualSignalGroup);

					ICollection<ApiObjectReference<Level>> levels = null;

					if (connection.LevelMappings != null && connection.LevelMappings.Any())
					{
						// Skipping an unknown level could leave the list empty, which means "disconnect all levels".
						levels = connection.LevelMappings
							.Select(map => allInvolvedLevels.FirstOrDefault(level => level.Number == map.Destination.Number)
								?? throw new InvalidOperationException($"Level with number '{map.Destination.Number}' could not be found."))
							.Select(level => level.Reference)
							.Distinct()
							.ToList();
					}

					requests.Add(new VsgDisconnectRequestWithMetadata(dstVirtualSignalGroup, levels)
					{
						MetaData = orchestrationEvent,
						Timeout = _settings.Timeout,
					});
				}

				// Perform disconnects
				ICollection<VsgDisconnectResult> results = null;
				Exception disconnectException = null;

				try
				{
					var takeHelper = _api.GetConnectionHandler();
					results = await takeHelper.DisconnectAsync(
						requests,
						performanceTracker,
						new() { WaitForCompletion = true, BypassLockValidation = true });
				}
				catch (Exception ex)
				{
					disconnectException = ex;
				}

				Exception unlockException = null;
				Exception clearJobInfoException = null;

				try
				{
					// Unlock all involved VSGs after disconnect
					_api.VirtualSignalGroups.UnlockVirtualSignalGroups(virtualSignalGroupsToUnlock);
				}
				catch (Exception ex)
				{
					unlockException = ex;
				}

				try
				{
					// Clear the stored job info from the destination VSGs (post-roll cleanup)
					_api.VirtualSignalGroups.ClearJobInfo(virtualSignalGroupsToUnlock);
				}
				catch (Exception ex)
				{
					clearJobInfoException = ex;
				}

				var postRollExceptions = new[] { disconnectException, unlockException, clearJobInfoException }.Where(e => e != null).ToArray();
				if (postRollExceptions.Length > 1)
				{
					throw new AggregateException("One or more post-roll operations failed.", postRollExceptions);
				}
				else if (postRollExceptions.Length == 1)
				{
					ExceptionDispatchInfo.Capture(postRollExceptions[0]).Throw();
				}

				// Return results
				return results;
			}
		}

		private async Task<ICollection<VsgConnectionResult>> ExecuteConnectionsAndReturnResultsAsync(OrchestrationEventConfiguration orchestrationEvent, IList<Connection> connections, PerformanceTracker performanceTracker)
		{
			if (connections.Count == 0)
			{
				return [];
			}

			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteConnectionsAndReturnResultsAsync)))
			{
				List<VsgConnectionRequest> requests = [];
				List<VirtualSignalGroupLockRequest> lockRequests = [];
				List<VirtualSignalGroupJobInfoRequest> jobInfoRequests = [];

				HashSet<Guid> allInvolvedVsgIds = [];
				HashSet<int> allInvolvedLevelNumbers = [];

				foreach (Connection connection in connections)
				{
					if (connection.SourceVsg.HasValue)
					{
						allInvolvedVsgIds.Add(connection.SourceVsg.Value.ID);
					}

					if (connection.DestinationVsg.HasValue)
					{
						allInvolvedVsgIds.Add(connection.DestinationVsg.Value.ID);
					}

					if (connection.LevelMappings != null)
					{
						foreach (LevelMapping connectionLevelMapping in connection.LevelMappings)
						{
							allInvolvedLevelNumbers.Add(connectionLevelMapping.Source.Number);
							allInvolvedLevelNumbers.Add(connectionLevelMapping.Destination.Number);
						}
					}
				}

				IDictionary<Guid, VirtualSignalGroup> allInvolvedVsgs = _api.VirtualSignalGroups.Read(allInvolvedVsgIds);

				if (allInvolvedVsgIds.Count != allInvolvedVsgs.Count)
				{
					throw new InvalidOperationException("One or more Virtual Signal Groups involved in the connections could not be found.");
				}

				ORFilterElement<Level> filter = new(allInvolvedLevelNumbers.Select(number => LevelExposers.Number.Equal(number)).ToArray());
				List<Level> allInvolvedLevels = _api.Levels.Read(filter).ToList();

				OrchestrationJobInfo jobInfo = orchestrationEvent.GetJobInfo(_api)
					?? throw new InvalidOperationException($"No job info found for orchestration event with ID '{orchestrationEvent.ID}'.");

				foreach (Connection connection in connections.Where(x => x.HasDestination()))
				{
					VirtualSignalGroup dstVirtualSignalGroup = allInvolvedVsgs[connection.DestinationVsg.Value.ID];

					lockRequests.Add(new VirtualSignalGroupLockRequest(
						dstVirtualSignalGroup,
						"Orchestration Engine",
						$"Locked for job '{(!String.IsNullOrEmpty(jobInfo.JobName) ? jobInfo.JobName : jobInfo.JobReference)}'",
						jobInfo.JobReference,
						orchestrationEvent.EventTime));

					jobInfoRequests.Add(new VirtualSignalGroupJobInfoRequest(
						dstVirtualSignalGroup,
						jobInfo.JobReference,
						jobInfo.JobName,
						jobInfo.JobDescription));

					if (!connection.HasSource())
					{
						continue;
					}

					VirtualSignalGroup srcVirtualSignalGroup = allInvolvedVsgs[connection.SourceVsg.Value.ID];

					ICollection<Take.LevelMapping> levelMappings = null;

					if (connection.LevelMappings != null && connection.LevelMappings.Any())
					{
						levelMappings = connection.LevelMappings
							.Select(map => new Take.LevelMapping(
								allInvolvedLevels.FirstOrDefault(level => level.Number == map.Source.Number),
								allInvolvedLevels.FirstOrDefault(level => level.Number == map.Destination.Number)))
							.ToList();
					}

					requests.Add(new VsgConnectionRequestWithMetadata(srcVirtualSignalGroup, dstVirtualSignalGroup, levelMappings)
					{
						MetaData = orchestrationEvent,
						Timeout = _settings.Timeout,
					});
				}

				// Lock all involved VSGs before connecting
				_api.VirtualSignalGroups.LockVirtualSignalGroups(lockRequests);

				// Store job info on the destination VSGs (persisted independently of the lock state)
				_api.VirtualSignalGroups.SetJobInfo(jobInfoRequests);

				// Perform connections
				var takeHelper = _api.GetConnectionHandler();

				var results = await takeHelper.TakeAsync(
					requests,
					performanceTracker,
					new() { WaitForCompletion = true, BypassLockValidation = true });

				// Return results
				return results;
			}
		}

		private async Task ExecuteNodesConfigurationAsync(OrchestrationEventConfiguration orchestrationEventConfiguration, TaskScheduler taskScheduler, PerformanceTracker performanceTracker)
		{
			using (performanceTracker = new PerformanceTracker(performanceTracker, nameof(OrchestrationEventExecutionHelper), nameof(ExecuteNodesConfigurationAsync)))
			{
				IEnumerable<NodeConfiguration> nodes = orchestrationEventConfiguration.Configuration.NodeConfigurations
					.Where(x => !String.IsNullOrEmpty(x.OrchestrationScriptName));

				await ExecuteNodeScriptsAsync(orchestrationEventConfiguration, nodes, resume: false, taskScheduler, performanceTracker);
			}
		}

		private async Task ExecuteNodeScriptsAsync(OrchestrationEventConfiguration orchestrationEventConfiguration, IEnumerable<NodeConfiguration> nodes, bool resume, TaskScheduler taskScheduler, PerformanceTracker performanceTracker)
		{
			ConcurrentHashSet<string> errors = new();
			IReadOnlyDictionary<string, OrchestrationNodePhases> pendingResumes = GetPendingResumesByNode(orchestrationEventConfiguration.ID);

			try
			{
				List<Task> nodeOrchestrationTasks = [];

				foreach (NodeConfiguration nodeConfiguration in nodes)
				{
					Task nodeOrchestrationTask = Task.Factory.StartNew(
						() =>
						{
							IEnumerable<OrchestrationScriptArgument> addedInputParams = new OrchestrationScriptInternalInput(orchestrationEventConfiguration.ID, OrchestrationLevel.Node, nodeConfiguration.NodeId, resume).ToMetadataArguments();

							OrchestrationScriptResult nodeScriptResult = ExecuteOrchestrationScript(
								nodeConfiguration.OrchestrationScriptName,
								nodeConfiguration.OrchestrationScriptArguments.Union(addedInputParams).ToList(),
								nodeConfiguration.Profile,
								performanceTracker);

							if (pendingResumes.TryGetValue(nodeConfiguration.NodeId, out OrchestrationNodePhases pendingResume))
							{
								CancelUnhandledResume(pendingResume);
							}

							if (nodeScriptResult.IsSkipped)
							{
								_eventsWithSkippedNodes.TryAdd(orchestrationEventConfiguration.ID);
							}

							if (nodeScriptResult.HadError)
							{
								errors.TryAdd($"\nError during orchestration for node {DescribeNode(nodeConfiguration)}: " +
									$"{String.Join("\n", nodeScriptResult.ErrorMessages)}");
							}
						},
						CancellationToken.None,
						TaskCreationOptions.None,
						taskScheduler);

					nodeOrchestrationTasks.Add(nodeOrchestrationTask);
				}

				await Task.WhenAll(nodeOrchestrationTasks);
			}
			finally
			{
				if (errors.Count > 0)
				{
					orchestrationEventConfiguration.InternalSetState(EventState.Failed);
					orchestrationEventConfiguration.AppendFailureInfo($"Errors occurred during node orchestration: {String.Join("\n", errors)}");
				}
			}
		}

		private static string DescribeNode(NodeConfiguration nodeConfiguration)
		{
			return !String.IsNullOrWhiteSpace(nodeConfiguration.NodeLabel) ? $"'{nodeConfiguration.NodeLabel}'" : nodeConfiguration.NodeId;
		}

		private OrchestrationScriptResult ExecuteOrchestrationScript(string scriptName, ICollection<OrchestrationScriptArgument> arguments, OrchestrationProfile profile, PerformanceTracker performanceTracker)
		{
			using (new PerformanceTracker(performanceTracker))
			{
				return ExecuteOrchestrationScript(_api.Connection, scriptName, arguments, profile);
			}
		}

		internal static OrchestrationScriptResult ExecuteOrchestrationScript(IConnection connection, string scriptName, ICollection<OrchestrationScriptArgument> arguments, OrchestrationProfile profile)
		{
			try
			{
				IDms dms = connection.GetDms();
				IDmsAutomationScript script = dms.GetScript(scriptName);

				if (!OrchestrationScriptInfoHelper.IsValidOrchestrationScript(script))
				{
					throw new InvalidOperationException($"The script '{scriptName}' is not a valid orchestration script.");
				}

				var scriptParams = PrepareScriptParams(dms, script, arguments, profile);
				var scriptDummies = PrepareScriptDummies(dms, script, arguments);

				ExecuteScriptResponseMessage result;

				try
				{
					// First try to execute with the entry point
					var input = new OrchestrationScriptInput(
						profile.Values.ToDictionary(value => value.Name, value => value.Value.Type == ParameterValue.ValueType.Double ? (object)value.Value.DoubleValue : value.Value.StringValue),
						profile.Instance)
					{
						InputValues = profile.GetInputValues().ToDictionary(),
					};

					foreach (OrchestrationScriptArgument orchestrationScriptArgument in arguments.Where(arg => arg.Type == OrchestrationScriptArgumentType.Metadata))
					{
						input.Metadata.Add(orchestrationScriptArgument.Name, orchestrationScriptArgument.Value);
					}

					result = OrchestrationAutomationHelper.ExecuteOrchestrationScript(connection, scriptName, scriptParams, scriptDummies, input);
				}
				catch (ScriptExecutionFailedException ex) when (OrchestrationAutomationHelper.IsMissingEntryPointError(ex))
				{
					// If the script does not contain the expected entry point, try executing without it for backward compatibility with older scripts.
					result = OrchestrationAutomationHelper.ExecuteScript(connection, scriptName, scriptParams, scriptDummies);
				}

				return ProcessOrchestrationScriptResult(result);
			}
			catch (Exception ex)
			{
				return new OrchestrationScriptResult
				{
					ErrorMessages = [ex.Message],
					HadError = true,
				};
			}
		}

		private static OrchestrationScriptResult ProcessOrchestrationScriptResult(ExecuteScriptResponseMessage result)
		{
			if (result.EntryPointResult?.Result is RequestScriptInfoOutput scriptOutput
				&& scriptOutput.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string errors))
			{
				return new OrchestrationScriptResult
				{
					ErrorMessages = [errors],
					HadError = true,
				};
			}

			if (result.EntryPointResult?.Result is RequestScriptInfoOutput skippedOutput
				&& skippedOutput.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputSkipped, out string skipReason))
			{
				return new OrchestrationScriptResult
				{
					ErrorMessages = [skipReason],
					IsSkipped = true,
				};
			}

			string suspensionInfo = null;
			bool isSuspended = result.EntryPointResult?.Result is RequestScriptInfoOutput suspendedOutput
				&& suspendedOutput.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputSuspended, out suspensionInfo);

			return new OrchestrationScriptResult
			{
				ErrorMessages = result.ErrorMessages,
				HadError = result.HadError || result.ErrorMessages.Any(),
				IsSuspended = isSuspended,
				SuspensionInfo = suspensionInfo,
			};
		}

		private static List<DmsAutomationScriptParamValue> PrepareScriptParams(
			IDms dms,
			IDmsAutomationScript script,
			IEnumerable<OrchestrationScriptArgument> orchestrationScriptArguments,
			OrchestrationProfile profile)
		{
			ProfileHelper profileHelper = new ProfileHelper(dms.Communication.SendMessages);

			Lazy<ProfileInstance> profileInstance = new(() =>
			{
				ProfileInstance instance = profileHelper.ProfileInstances.Read(ProfileInstanceExposers.Name.Equal(profile.Instance)).FirstOrDefault();
				if (instance == null)
				{
					throw new InvalidOperationException($"No profile instance found with name '{profile.Instance}'");
				}

				return instance;
			});

			List<DmsAutomationScriptParamValue> scriptParams = [];

			foreach (IDmsAutomationScriptParameter requiredParameter in script.Parameters)
			{
				OrchestrationScriptArgument matchingArgument = orchestrationScriptArguments.FirstOrDefault(arg => arg.Name == requiredParameter.Description && arg.Type == OrchestrationScriptArgumentType.Parameter);
				if (matchingArgument != null)
				{
					scriptParams.Add(new DmsAutomationScriptParamValue(matchingArgument.Name, matchingArgument.Value));
					continue;
				}

				var profileParameter = profile.Values.FirstOrDefault(value => value.Name == requiredParameter.Description);
				if (profileParameter != null)
				{
					scriptParams.Add(new DmsAutomationScriptParamValue(profileParameter.Name, GetProfileParameterValue(profileParameter.Value).ToString()));
					continue;
				}

				var profileInstanceParameter = profileInstance.Value.Values.FirstOrDefault(value => value.Parameter.Name == requiredParameter.Description);
				if (profileInstanceParameter?.Value != null)
				{
					scriptParams.Add(new DmsAutomationScriptParamValue(profileInstanceParameter.Parameter.Name, GetProfileParameterValue(profileInstanceParameter.Value).ToString()));
					continue;
				}

				if (profileInstanceParameter != null && TryGetUsageValue(profileInstanceParameter, out object usageValue))
				{
					scriptParams.Add(new DmsAutomationScriptParamValue(profileInstanceParameter.Parameter.Name, usageValue.ToString()));
					continue;
				}

				throw new InvalidOperationException($"Missing required script parameter: {requiredParameter.Description}");
			}

			return scriptParams;
		}

		// Capability and capacity parameters store their value in a usage value instead of Value.
		private static bool TryGetUsageValue(ProfileParameterEntry entry, out object value)
		{
			value = entry.CapabilityUsageValue?.RequiredDiscreet ?? entry.CapabilityUsageValue?.RequiredString;
			if (value != null)
			{
				return true;
			}

			if (entry.CapacityUsageValue != null)
			{
				value = (double)entry.CapacityUsageValue.DecimalQuantity;
				return true;
			}

			return false;
		}

		private static object GetProfileParameterValue(ParameterValue value)
		{
			if (value.Type == ParameterValue.ValueType.Double)
			{
				return value.DoubleValue;
			}
			else
			{
				return value.StringValue;
			}
		}

		private static List<DmsAutomationScriptDummyValue> PrepareScriptDummies(
			IDms dms,
			IDmsAutomationScript script,
			IEnumerable<OrchestrationScriptArgument> orchestrationScriptArguments)
		{
			List<DmsAutomationScriptDummyValue> scriptDummies = [];

			foreach (IDmsAutomationScriptDummy requiredDummy in script.Dummies)
			{
				OrchestrationScriptArgument matchingArgument = orchestrationScriptArguments.FirstOrDefault(arg => arg.Name == requiredDummy.Description && arg.Type == OrchestrationScriptArgumentType.Element);

				if (matchingArgument == null)
				{
					throw new InvalidOperationException($"Missing required script dummy: {requiredDummy.Description}");
				}

				if (matchingArgument.Value.Contains("/")) // By ID
				{
					string[] splitId = matchingArgument.Value.Split('/');
					int dmaId = Convert.ToInt32(splitId[0]);
					int elementId = Convert.ToInt32(splitId[1]);
					scriptDummies.Add(new DmsAutomationScriptDummyValue(matchingArgument.Name, new DmsElementId(dmaId, elementId)));
				}
				else // By Name
				{
					IDmsElement element = dms.GetElement(matchingArgument.Value);
					scriptDummies.Add(new DmsAutomationScriptDummyValue(matchingArgument.Name, element.DmsElementId));
				}
			}

			return scriptDummies;
		}
	}
}
