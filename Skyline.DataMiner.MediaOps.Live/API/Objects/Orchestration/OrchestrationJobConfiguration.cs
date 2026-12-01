namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;

	/// <summary>
	///     This object groups the orchestration event configurations belonging to the same job.
	/// </summary>
	public class OrchestrationJobConfiguration
	{
		/// <summary>
		///     Holds the list of event IDs at the start of this objects creation.
		/// </summary>
		private readonly List<Guid> _initialEventIds;

		/// <summary>
		///     Initializes a new instance of the <see cref="OrchestrationJobConfiguration" /> class, with an empty list of events.
		/// </summary>
		/// <param name="jobId">The reference ID of the job.</param>
		internal OrchestrationJobConfiguration(string jobId) : this(jobId, new List<OrchestrationEventConfiguration>())
		{
		}

		/// <summary>
		///     Initializes a new instance of the <see cref="OrchestrationJobConfiguration" /> class, with a given list of events.
		/// </summary>
		/// <param name="jobId">The reference ID of the job.</param>
		/// <param name="orchestrationEventConfigurations">The list of events to assign to the job.</param>
		internal OrchestrationJobConfiguration(string jobId, IEnumerable<OrchestrationEventConfiguration> orchestrationEventConfigurations)
		{
			JobInfo = new OrchestrationJobInfo
			{
				JobReference = jobId,
			};

			List<OrchestrationEventConfiguration> events = orchestrationEventConfigurations.ToList();
			OrchestrationEvents = events;
			_initialEventIds = events.Select(e => e.ID).ToList();
		}

		/// <summary>
		///     Initializes a new instance of the <see cref="OrchestrationJobConfiguration" /> class, with a given list of events.
		/// </summary>
		/// <param name="jobInfo">The job info of the job.</param>
		/// <param name="orchestrationEventConfigurations">The list of events to assign to the job.</param>
		internal OrchestrationJobConfiguration(OrchestrationJobInfo jobInfo, IEnumerable<OrchestrationEventConfiguration> orchestrationEventConfigurations)
		{
			JobInfo = jobInfo;

			List<OrchestrationEventConfiguration> events = orchestrationEventConfigurations.ToList();
			OrchestrationEvents = events;
			_initialEventIds = events.Select(e => e.ID).ToList();
		}

		/// <summary>
		/// Gets the job reference ID.
		/// </summary>
		public string JobId => JobInfo.JobReference;

		/// <summary>
		/// Gets the job info object, which contains information about the job, such as the job ID and the shared properties for all job events.
		/// </summary>
		public OrchestrationJobInfo JobInfo { get; }

		internal IEnumerable<Guid> RemovedIds => _initialEventIds.Except(OrchestrationEvents.Select(e => e.ID));

		/// <summary>
		/// Gets the list of orchestration events relating to this job.
		/// </summary>
		public List<OrchestrationEventConfiguration> OrchestrationEvents { get; }

		private static void ValidateConfigurationsBeforeSaving(IEnumerable<OrchestrationEvent> orchestrationEventConfigurations)
		{
			// IEnumerable<OrchestrationEvent> configurations = orchestrationEventConfigurations.ToList();
			// To be implemented
		}

		internal void ValidateEventsBeforeSaving(MediaOpsLiveApi api, IReadOnlyDictionary<Guid, OrchestrationEventConfiguration> preservedEvents = null)
		{
			List<OrchestrationEventConfiguration> events = OrchestrationEvents
				.Select(e => preservedEvents != null && preservedEvents.TryGetValue(e.ID, out var stored) ? stored : e)
				.ToList();
			var preservedIds = preservedEvents == null ? null : new HashSet<Guid>(preservedEvents.Keys);
			AssignJobReferencesBeforeSaving(JobInfo.ID, events);
			OrchestrationJob.ValidateEventInfo(events.Cast<OrchestrationEvent>().ToList(), preservedIds);
			ValidateConfigurationsBeforeSaving(events);
			ValidateOrchestrationScriptInformation(api, events.Where(e => preservedIds == null || !preservedIds.Contains(e.ID)).ToList());
		}

		internal virtual void ValidateOrchestrationScriptInformation(MediaOpsLiveApi api, List<OrchestrationEventConfiguration> orchestrationEvents)
		{
			foreach (OrchestrationEventConfiguration orchestrationEvent in orchestrationEvents)
			{
				if (orchestrationEvent.EventState != EventState.Confirmed)
				{
					continue;
				}

				OrchestrationJob.ValidateOrchestrationScriptInput(
					api,
					orchestrationEvent.GlobalOrchestrationScript,
					orchestrationEvent.GlobalOrchestrationScriptArguments.ToList(),
					orchestrationEvent.Profile);

				foreach (NodeConfiguration configurationNodeConfiguration in orchestrationEvent.Configuration.NodeConfigurations)
				{
					OrchestrationJob.ValidateOrchestrationScriptInput(
						api,
						configurationNodeConfiguration.OrchestrationScriptName,
						configurationNodeConfiguration.OrchestrationScriptArguments.ToList(),
						configurationNodeConfiguration.Profile);
				}
			}
		}

		internal static void AssignJobReferencesBeforeSaving(Guid jobInfoReference, IList<OrchestrationEventConfiguration> orchestrationEvents)
		{
			foreach (OrchestrationEventConfiguration orchestrationEvent in orchestrationEvents)
			{
				if (!orchestrationEvent.JobInfoReference.HasValue || orchestrationEvent.JobInfoReference.Value.ID == Guid.Empty)
				{
					orchestrationEvent.JobInfoReference = new ApiObjectReference<OrchestrationJobInfo>(jobInfoReference);
					continue;
				}

				if (orchestrationEvent.JobInfoReference.Value.ID != jobInfoReference)
				{
					throw new InvalidOperationException($"One of the job events is already part of another job (reference: {orchestrationEvent.JobInfoReference.Value.ID}");
				}
			}
		}
	}
}