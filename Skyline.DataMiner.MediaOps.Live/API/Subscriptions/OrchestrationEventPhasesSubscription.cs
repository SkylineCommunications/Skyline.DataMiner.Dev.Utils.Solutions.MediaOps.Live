namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Subscriptions
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;

	/// <summary>
	/// Reports changes to the phases of orchestration events as they are recorded.
	/// </summary>
	/// <remarks>
	/// <b>Warning:</b> The subscription must be disposed when no longer needed to avoid resource leaks.
	/// </remarks>
	public sealed class OrchestrationEventPhasesSubscription : IDisposable
	{
		private readonly NodePhasesRepository _repository;
		private readonly RepositorySubscription<OrchestrationNodePhases> _subscription;

		internal OrchestrationEventPhasesSubscription(NodePhasesRepository repository, Guid? eventId)
		{
			_repository = repository ?? throw new ArgumentNullException(nameof(repository));
			_subscription = repository.SubscribeOnPhases(eventId);
			_subscription.Changed += Subscription_Changed;
		}

		/// <summary>
		/// Raised when the phases of one or more nodes changed, with the current phases of each of those nodes.
		/// </summary>
		public event EventHandler<IReadOnlyList<OrchestrationNodePhasesChange>> Changed;

		/// <inheritdoc/>
		public void Dispose()
		{
			_subscription.Changed -= Subscription_Changed;
			_subscription.Dispose();
			Changed = null;
		}

		private void Subscription_Changed(object sender, ApiObjectsChangedEvent<OrchestrationNodePhases> e)
		{
			EventHandler<IReadOnlyList<OrchestrationNodePhasesChange>> handler = Changed;
			if (handler == null)
			{
				return;
			}

			// A created or updated instance holds the current phases of its node, so the node is not read again.
			List<OrchestrationNodePhasesChange> changes = e.Created.Concat(e.Updated)
				.GroupBy(x => new { EventId = x.EventReference.ID, x.NodeId })
				.Select(x => new OrchestrationNodePhasesChange(x.Key.EventId, x.Key.NodeId, NodePhasesRepository.ToEventPhases(NodePhasesRepository.SelectNewest(x)), isRemoved: false))
				.ToList();

			var deletedNodes = e.Deleted
				.Select(x => new { EventId = x.EventReference.ID, x.NodeId })
				.Distinct()
				.Where(x => !changes.Any(change => change.EventId == x.EventId && change.NodeId == x.NodeId))
				.ToList();

			if (deletedNodes.Count > 0)
			{
				// A deleted instance is the last one of its node, or a duplicate that a concurrent create left behind. One query tells them apart.
				IReadOnlyCollection<OrchestrationNodePhases> remaining = _repository.GetNodePhasesForEvents(deletedNodes.Select(x => x.EventId));

				foreach (var node in deletedNodes)
				{
					OrchestrationNodePhases current = remaining.FirstOrDefault(x => x.EventReference.ID == node.EventId && x.NodeId == node.NodeId);

					changes.Add(new OrchestrationNodePhasesChange(
						node.EventId,
						node.NodeId,
						current != null ? NodePhasesRepository.ToEventPhases(current) : null,
						isRemoved: current == null));
				}
			}

			if (changes.Count > 0)
			{
				handler(this, changes);
			}
		}
	}
}
