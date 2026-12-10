namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;

	/// <summary>
	/// Persists the phase statuses of one node for one event on its <see cref="OrchestrationNodePhases"/> DOM instance.
	/// </summary>
	/// <remarks>
	/// The instance is also written from outside the execution that owns the node, for example when a resume is cancelled or missed.
	/// Every write therefore reads the instance again and applies only what changed, so those changes are not overwritten with what this execution loaded earlier.
	/// DOM has no conditional update: a change made between that read and the write is still lost.
	/// </remarks>
	internal sealed class NodePhasesStatusStore : IPhaseStatusStore
	{
		private readonly NodePhasesRepository _repository;
		private readonly Guid _eventId;
		private readonly string _nodeId;
		private readonly List<string> _declaredKeys;
		private readonly string _layoutFingerprint;
		private readonly string _storedLayoutFingerprint;
		private readonly Func<DateTimeOffset> _now;
		private OrchestrationNodePhases _nodePhases;

		internal NodePhasesStatusStore(
			NodePhasesRepository repository,
			Guid jobInfoId,
			Guid eventId,
			string nodeId,
			IEnumerable<OrchestrationPhase> phases,
			Func<DateTimeOffset> now = null)
		{
			_repository = repository ?? throw new ArgumentNullException(nameof(repository));
			_eventId = eventId;
			_nodeId = nodeId;

			List<OrchestrationPhase> phaseList = phases?.ToList() ?? throw new ArgumentNullException(nameof(phases));
			_declaredKeys = phaseList.OfType<ExecutionPhase>().Select(x => x.Key).ToList();
			_layoutFingerprint = GetLayoutFingerprint(phaseList);
			_now = now ?? (() => DateTimeOffset.UtcNow);

			_nodePhases = repository.GetOrCreateNodePhases(jobInfoId, eventId, nodeId);
			_storedLayoutFingerprint = _nodePhases.PhaseLayoutFingerprint;
		}

		internal OrchestrationNodePhases NodePhases => _nodePhases;

		/// <summary>
		/// Gets the task of the resume that is still scheduled, if any.
		/// </summary>
		internal ScheduledTaskId PendingResumeTask => _nodePhases.ResumeSchedulerReference;

		/// <summary>
		/// Gets the wait phase to continue at, or <see langword="null"/> when there is none or the phases of the script changed since it was stored.
		/// </summary>
		internal ResumePoint GetResumePoint()
		{
			if (!String.Equals(_storedLayoutFingerprint, _layoutFingerprint, StringComparison.Ordinal)
				|| _nodePhases.ResumePhaseIndex == null
				|| _nodePhases.WaitStarted == null)
			{
				return null;
			}

			return new ResumePoint(_nodePhases.ResumePhaseIndex.Value, _nodePhases.WaitStarted.Value);
		}

		internal void SaveSuspension(ResumePoint suspendedAt, DateTimeOffset resumeTime, ScheduledTaskId resumeTask, Guid dispatchId)
		{
			Write(nodePhases =>
			{
				nodePhases.ResumePhaseIndex = suspendedAt.PhaseIndex;
				nodePhases.WaitStarted = suspendedAt.WaitStarted;
				nodePhases.ResumeTime = resumeTime;
				nodePhases.ResumeSchedulerReference = resumeTask;
				nodePhases.ResumeDispatchId = dispatchId;

				ApplyLayout(nodePhases);
			});
		}

		internal void ClearSuspension()
		{
			if (_nodePhases.ResumePhaseIndex == null
				&& _nodePhases.WaitStarted == null
				&& _nodePhases.ResumeTime == null
				&& _nodePhases.ResumeSchedulerReference == null)
			{
				return;
			}

			Write(nodePhases =>
			{
				nodePhases.ResumePhaseIndex = null;
				nodePhases.WaitStarted = null;
				nodePhases.ResumeTime = null;
				nodePhases.ResumeSchedulerReference = null;
			});
		}

		public IReadOnlyDictionary<string, PhaseStatus> Load()
		{
			// Stored statuses of phases that are no longer declared are ignored, and removed on the next write.
			return _nodePhases.Phases
				.Where(x => _declaredKeys.Contains(x.Key, StringComparer.Ordinal))
				.ToDictionary(x => x.Key, ToPhaseStatus, StringComparer.Ordinal);
		}

		public void Record(string key, PhaseStatus status, DateTimeOffset? executionStarted)
		{
			if (!IsChange(key, status, executionStarted))
			{
				return;
			}

			Write(nodePhases =>
			{
				Apply(nodePhases, key, status, executionStarted);
				ApplyLayout(nodePhases);
			});
		}

		internal static string GetLayoutFingerprint(IEnumerable<OrchestrationPhase> phases)
		{
			return String.Join(
				"|",
				phases.Select(x => x is WaitPhase wait
					? (wait.Node == null ? $"wait:{wait.PhaseKey}" : $"wait:{wait.Node}/{wait.PhaseKey}")
					: ((ExecutionPhase)x).Key));
		}

		private void Write(Action<OrchestrationNodePhases> change)
		{
			// An instance that was never saved, or that was removed in the meantime, is not found; the loaded one is then saved.
			OrchestrationNodePhases latest = _repository.GetNodePhases(_eventId, _nodeId) ?? _nodePhases;

			change(latest);
			_repository.CreateOrUpdate(latest);
			_nodePhases = latest;
		}

		private bool IsChange(string key, PhaseStatus status, DateTimeOffset? executionStarted)
		{
			OrchestrationPhaseStatus phase = _nodePhases.Phases.FirstOrDefault(x => String.Equals(x.Key, key, StringComparison.Ordinal));

			return phase == null
				|| executionStarted.HasValue
				|| phase.State != status.State
				|| !String.Equals(phase.Message, status.Message, StringComparison.Ordinal)
				|| !String.Equals(_nodePhases.PhaseLayoutFingerprint, _layoutFingerprint, StringComparison.Ordinal);
		}

		private void Apply(OrchestrationNodePhases nodePhases, string key, PhaseStatus status, DateTimeOffset? executionStarted)
		{
			OrchestrationPhaseStatus phase = nodePhases.Phases.FirstOrDefault(x => String.Equals(x.Key, key, StringComparison.Ordinal));

			if (phase == null)
			{
				phase = new OrchestrationPhaseStatus { Key = key };
				nodePhases.Phases.Add(phase);
			}

			PhaseState previousState = phase.State;

			phase.State = status.State;
			phase.Message = status.Message;

			DateTimeOffset now = _now();

			if (executionStarted.HasValue)
			{
				phase.Started = executionStarted;
			}

			if (IsFinal(phase.State))
			{
				if (executionStarted.HasValue || !IsFinal(previousState) || phase.Ended == null)
				{
					phase.Ended = now;
				}
			}
			else
			{
				phase.Ended = null;
			}

			phase.LastUpdated = now;
		}

		private void ApplyLayout(OrchestrationNodePhases nodePhases)
		{
			nodePhases.PhaseLayoutFingerprint = _layoutFingerprint;

			foreach (OrchestrationPhaseStatus removed in nodePhases.Phases.Where(x => !_declaredKeys.Contains(x.Key, StringComparer.Ordinal)).ToList())
			{
				nodePhases.Phases.Remove(removed);
			}

			foreach (OrchestrationPhaseStatus phase in nodePhases.Phases)
			{
				phase.Order = _declaredKeys.IndexOf(phase.Key);
			}
		}

		private static bool IsFinal(PhaseState state)
		{
			return state == PhaseState.Completed || state == PhaseState.Failed;
		}

		internal static PhaseStatus ToPhaseStatus(OrchestrationPhaseStatus phase)
		{
			switch (phase.State)
			{
				case PhaseState.InProgress:
					return PhaseStatus.InProgress(phase.Message);
				case PhaseState.Completed:
					return PhaseStatus.Completed(phase.Message);
				case PhaseState.Failed:
					return PhaseStatus.Failed(phase.Message);
				default:
					return PhaseStatus.NotStarted(phase.Message);
			}
		}
	}
}
