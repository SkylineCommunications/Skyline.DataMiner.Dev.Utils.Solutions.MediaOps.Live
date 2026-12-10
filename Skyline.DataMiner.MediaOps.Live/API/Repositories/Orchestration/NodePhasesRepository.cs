namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Subscriptions;
	using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Model.SlcOrchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;

	internal class NodePhasesRepository : Repository<OrchestrationNodePhases>
	{
		internal NodePhasesRepository(MediaOpsLiveApi api) : base(api, api.SlcOrchestrationHelper)
		{
		}

		protected internal override DomDefinitionId DomDefinition => OrchestrationNodePhases.DomDefinition;

		internal OrchestrationNodePhases GetNodePhases(Guid eventId, string nodeId)
		{
			return SelectNewest(ReadDom(CreateEventNodeFilter(eventId, nodeId)));
		}

		internal IReadOnlyDictionary<string, OrchestrationNodePhases> GetNodePhasesForEvent(Guid eventId)
		{
			return ReadDom(CreateEventFilter(eventId))
				.GroupBy(x => x.NodeId)
				.ToDictionary(g => g.Key, SelectNewest);
		}

		/// <summary>
		/// Gets the stored phases of all nodes of several events at once.
		/// </summary>
		internal IReadOnlyCollection<OrchestrationNodePhases> GetNodePhasesForEvents(IEnumerable<Guid> eventIds)
		{
			if (eventIds == null)
			{
				throw new ArgumentNullException(nameof(eventIds));
			}

			return FilterQueryExecutor.RetrieveFilteredItems(eventIds.Where(x => x != Guid.Empty).Distinct().ToList(), CreateEventFilter, x => ReadDom(x))
				.GroupBy(x => new { EventId = x.EventReference.ID, x.NodeId })
				.Select(SelectNewest)
				.ToList();
		}

		/// <summary>
		/// Gets the nodes of the event that wait for a scheduled resume.
		/// </summary>
		internal IReadOnlyCollection<OrchestrationNodePhases> GetPendingResumes(Guid eventId)
		{
			return GetNodePhasesForEvent(eventId).Values
				.Where(x => x.ResumeSchedulerReference != null)
				.ToList();
		}

		internal OrchestrationNodePhases GetDispatchedResume(Guid dispatchId)
		{
			var filter = DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.NodePhasesInfo.ResumeDispatchId).Equal(dispatchId);
			var match = ReadDom(filter).SingleOrDefault();
			if (match == null)
			{
				return null;
			}

			var current = GetNodePhases(match.EventReference.ID, match.NodeId);
			return current?.ResumeSchedulerReference != null && current.ResumeDispatchId == dispatchId ? current : null;
		}

		internal IEnumerable<ScheduledTaskId> GetReferencedResumeTasks(IEnumerable<ScheduledTaskId> tasks)
		{
			var field = DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.NodePhasesInfo.ResumeSchedulerReference);
			return FilterQueryExecutor.RetrieveFilteredItems(tasks, id => field.Equal(id.ToString()), filter => ReadDom(filter))
				.Select(x => new { EventId = x.EventReference.ID, x.NodeId }).Distinct()
				.Select(x => GetNodePhases(x.EventId, x.NodeId)?.ResumeSchedulerReference);
		}

		/// <summary>
		/// Gets the nodes of all events that wait for a resume that was due before the given time.
		/// </summary>
		internal IReadOnlyCollection<OrchestrationNodePhases> GetOverdueResumes(DateTimeOffset before)
		{
			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationNodePhases.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.NodePhasesInfo.ResumeTime).LessThan(before.UtcDateTime));

			// Only the newest instance of a node counts; an older duplicate can still carry a stale resume.
			return ReadDom(filter)
				.Select(x => new { EventId = x.EventReference.ID, x.NodeId })
				.Distinct()
				.Select(x => GetNodePhases(x.EventId, x.NodeId))
				.Where(x => x?.ResumeSchedulerReference != null && x.ResumeTime < before)
				.ToList();
		}

		/// <summary>
		/// Clears the resume of the node, unless it is no longer the resume that was observed: another execution then took it over or cleared it.
		/// The node is read again, so what changed since it was observed is not overwritten.
		/// </summary>
		/// <returns><see langword="true"/> when the resume was cleared.</returns>
		internal bool TryClearResume(OrchestrationNodePhases observed)
		{
			if (observed == null)
			{
				throw new ArgumentNullException(nameof(observed));
			}

			OrchestrationNodePhases current = GetNodePhases(observed.EventReference.ID, observed.NodeId);

			if (current?.ResumeSchedulerReference == null
				|| current.ResumeDispatchId != observed.ResumeDispatchId
				|| current.ResumeSchedulerReference != observed.ResumeSchedulerReference
				|| current.ResumeTime != observed.ResumeTime)
			{
				return false;
			}

			current.ResumeSchedulerReference = null;
			current.ResumePhaseIndex = null;
			current.ResumeTime = null;
			current.WaitStarted = null;
			CreateOrUpdate(current);

			return true;
		}

		internal IReadOnlyList<OrchestrationEventPhase> GetEventPhases(Guid eventId)
		{
			return GetNodePhasesForEvent(eventId).Values
				.OrderBy(x => x.NodeId, StringComparer.Ordinal)
				.SelectMany(ToEventPhases)
				.ToList();
		}

		internal IReadOnlyDictionary<Guid, IReadOnlyList<OrchestrationEventPhase>> GetEventPhases(IEnumerable<Guid> eventIds)
		{
			if (eventIds == null)
			{
				throw new ArgumentNullException(nameof(eventIds));
			}

			List<Guid> ids = eventIds.Where(x => x != Guid.Empty).Distinct().ToList();

			Dictionary<Guid, IReadOnlyList<OrchestrationEventPhase>> phasesByEvent = FilterQueryExecutor.RetrieveFilteredItems(ids, CreateEventFilter, x => ReadDom(x))
				.GroupBy(x => x.EventReference.ID)
				.ToDictionary(
					byEvent => byEvent.Key,
					byEvent => (IReadOnlyList<OrchestrationEventPhase>)byEvent
						.GroupBy(x => x.NodeId)
						.Select(SelectNewest)
						.OrderBy(x => x.NodeId, StringComparer.Ordinal)
						.SelectMany(ToEventPhases)
						.ToList());

			foreach (Guid id in ids.Where(x => !phasesByEvent.ContainsKey(x)))
			{
				phasesByEvent[id] = Array.Empty<OrchestrationEventPhase>();
			}

			return phasesByEvent;
		}

		internal static IReadOnlyList<OrchestrationEventPhase> ToEventPhases(OrchestrationNodePhases nodePhases)
		{
			return nodePhases.Phases
				.OrderBy(x => x.Order)
				.Select(phase => new OrchestrationEventPhase(nodePhases.EventReference.ID, nodePhases.NodeId, phase))
				.ToList();
		}

		/// <summary>
		/// Subscribes to the phases of all events, or of one event.
		/// </summary>
		internal RepositorySubscription<OrchestrationNodePhases> SubscribeOnPhases(Guid? eventId)
		{
			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationNodePhases.Id);

			if (eventId.HasValue)
			{
				filter = filter.AND(CreateEventFilter(eventId.Value));
			}

			return new RepositorySubscription<OrchestrationNodePhases>(this, filter);
		}

		/// <summary>
		/// Returns the stored phases of the node for the event, or a new unsaved instance when none exist yet.
		/// Duplicates left behind by concurrent creates are removed.
		/// </summary>
		internal OrchestrationNodePhases GetOrCreateNodePhases(Guid jobInfoId, Guid eventId, string nodeId)
		{
			List<OrchestrationNodePhases> matches = ReadDom(CreateEventNodeFilter(eventId, nodeId)).ToList();
			OrchestrationNodePhases newest = SelectNewest(matches);

			if (newest == null)
			{
				return new OrchestrationNodePhases
				{
					JobInfoReference = jobInfoId,
					EventReference = eventId,
					NodeId = nodeId,
				};
			}

			Delete(matches.Where(x => x.ID != newest.ID).ToList());

			return newest;
		}

		internal IReadOnlyCollection<OrchestrationNodePhases> DeleteForEvents(IEnumerable<Guid> eventIds)
		{
			if (eventIds == null)
			{
				throw new ArgumentNullException(nameof(eventIds));
			}

			List<OrchestrationNodePhases> toDelete = FilterQueryExecutor.RetrieveFilteredItems(
					eventIds.Where(x => x != Guid.Empty),
					CreateEventFilter,
					x => ReadDom(x))
				.ToList();

			Delete(toDelete);

			return toDelete;
		}

		protected internal override OrchestrationNodePhases CreateInstance(DomInstance domInstance)
		{
			return new OrchestrationNodePhases(domInstance);
		}

		protected override void ValidateBeforeSave(ICollection<OrchestrationNodePhases> instances)
		{
			foreach (OrchestrationNodePhases instance in instances)
			{
				if (instance.JobInfoReference == ApiObjectReference<OrchestrationJobInfo>.Empty)
				{
					throw new ArgumentException("Node phases must reference a job.", nameof(instances));
				}

				if (instance.EventReference == ApiObjectReference<OrchestrationEvent>.Empty)
				{
					throw new ArgumentException("Node phases must reference an orchestration event.", nameof(instances));
				}

				if (String.IsNullOrEmpty(instance.NodeId))
				{
					throw new ArgumentException("Node phases must reference a node.", nameof(instances));
				}

				if (instance.Phases.Any(x => String.IsNullOrEmpty(x.Key)))
				{
					throw new ArgumentException($"A phase of node '{instance.NodeId}' has no key.", nameof(instances));
				}

				string duplicateKey = instance.Phases
					.GroupBy(x => x.Key, StringComparer.Ordinal)
					.FirstOrDefault(g => g.Count() > 1)?.Key;

				if (duplicateKey != null)
				{
					throw new ArgumentException($"Phase '{duplicateKey}' is defined more than once for node '{instance.NodeId}'.", nameof(instances));
				}
			}
		}

		protected override void ValidateBeforeDelete(ICollection<OrchestrationNodePhases> instances)
		{
		}

		private static FilterElement<DomInstance> CreateEventFilter(Guid eventId)
		{
			return DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.NodePhasesInfo.OrchestrationEvent).Equal(eventId);
		}

		private static FilterElement<DomInstance> CreateEventNodeFilter(Guid eventId, string nodeId)
		{
			if (String.IsNullOrEmpty(nodeId))
			{
				throw new ArgumentException($"'{nameof(nodeId)}' cannot be null or empty.", nameof(nodeId));
			}

			return CreateEventFilter(eventId)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.NodePhasesInfo.NodeID).Equal(nodeId));
		}

		internal static OrchestrationNodePhases SelectNewest(IEnumerable<OrchestrationNodePhases> instances)
		{
			return instances
				.OrderByDescending(x => x.LastModified)
				.ThenBy(x => x.ID)
				.FirstOrDefault();
		}
	}
}
