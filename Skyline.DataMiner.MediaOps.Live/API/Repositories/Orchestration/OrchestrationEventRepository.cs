namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration
{
	using System;
	using System.Collections;
	using System.Collections.Generic;
	using System.Linq;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.Sections.SectionDefinitions;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Model.SlcOrchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Tools;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using SLDataGateway.API.Types.Querying;
	using Comparer = Skyline.DataMiner.Net.Messages.SLDataGateway.Comparer;

	internal class OrchestrationEventRepository : Repository<OrchestrationEvent>
	{
		private static readonly FieldDescriptorID[] PlanNotificationFields =
		{
			SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationOccurrence,
			SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationCreated,
			SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationDue,
			SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationAttempts,
			SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationLastError,
		};

		private readonly NodePhasesRepository _nodePhasesRepository;
		private readonly MediaOpsLiveApi _api;
		private bool _canStorePlanNotifications;
		private bool _canStoreDeferredResumes;

		/// <summary>
		/// Initializes a new instance of the <see cref="OrchestrationEventRepository"/> class.
		/// </summary>
		/// <param name="api">Api that calls the repository.</param>
		internal OrchestrationEventRepository(MediaOpsLiveApi api) : base(api, api.SlcOrchestrationHelper)
		{
			_nodePhasesRepository = new NodePhasesRepository(api);
			_api = api;
		}

		protected internal override DomDefinitionId DomDefinition => OrchestrationEvent.DomDefinition;

		internal NodePhasesRepository NodePhases => _nodePhasesRepository;

		internal bool TryOwnExecution(Guid id, TimeSpan timeout, out PhaseExecutionGuard guard, TimeSpan? wait = null)
			=> PhaseExecutionGuard.TryAcquireEvent(Connection, timeout, message => _api.Logger?.Warning(message), id, "OrchestrationExecution", out guard, wait);

		internal IEnumerable<OrchestrationEvent> GetInterruptedCandidates(DateTimeOffset cutoff)
		{
			var filter = DomInstanceExposers.DomDefinitionId.Equal(DomDefinition.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventState).Equal((int)EventState.Configuring))
				.AND(DomInstanceExposers.LastModified.LessThan(cutoff.UtcDateTime));
			return ReadDomPaged(filter, 100).SelectMany(page => page);
		}

		internal IEnumerable<Guid> GetEventsWithDeferredResumes()
		{
			if (!CanStoreDeferredResumes())
			{
				return Enumerable.Empty<Guid>();
			}

			var filter = DomInstanceExposers.DomDefinitionId.Equal(DomDefinition.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.DeferredResumes).NotEqual(String.Empty));
			return ReadDom(filter).Where(e => e.DeferredResumes.Count != 0).Select(e => e.ID);
		}

		internal IEnumerable<OrchestrationEvent> GetOrchestrationEventsInTimeRange(DateTime start, DateTime end)
		{
			DateTime localStart = start.ToUniversalTime();
			DateTime localEnd = end.ToUniversalTime();

			if (localStart > localEnd)
			{
				throw new ArgumentException("End time of range filter can not be lower than start time");
			}

			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationEvent.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime).GreaterThanOrEqual(localStart))
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime).LessThanOrEqual(localEnd));

			return ReadDom(filter);
		}

		internal IEnumerable<OrchestrationEvent> GetOrchestrationEventsAfterTime(DateTime time)
		{
			DateTime localStart = time.ToUniversalTime();

			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationEvent.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime).GreaterThanOrEqual(localStart));

			return ReadDom(filter);
		}

		internal IEnumerable<OrchestrationEvent> GetOrchestrationEventsBeforeTime(DateTime time)
		{
			DateTime localEnd = time.ToUniversalTime();

			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationEvent.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime).LessThanOrEqual(localEnd));

			return ReadDom(filter);
		}

		/// <summary>
		/// Reads Confirmed events before the cutoff in bounded pages across all jobs.
		/// These are candidates, not proof of a missed dispatch; their state and occurrence must be checked again.
		/// </summary>
		internal IEnumerable<RepositoryPage<OrchestrationEvent>> GetOverdueConfirmedCandidates(DateTimeOffset before, int pageSize)
		{
			if (pageSize <= 0)
			{
				throw new ArgumentOutOfRangeException(nameof(pageSize));
			}

			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationEvent.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventState).Equal((int)EventState.Confirmed))
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime).LessThan(before.UtcDateTime));

			return ReadDomPaged(filter, pageSize);
		}

		/// <summary>
		///     Get all <see cref="OrchestrationEvent" /> objects that contains the given job reference value.
		/// </summary>
		/// <param name="jobInfo">Job reference object to filter.</param>
		/// <param name="performanceTracker">Performance tracking object.</param>
		/// <returns>A collection of <see cref="OrchestrationEvent" /> objects that contains the given job reference value.</returns>
		/// <exception cref="ArgumentException">Job reference can not be null or whitespace.</exception>
		internal IEnumerable<OrchestrationEvent> GetEventsByJobInfoReference(OrchestrationJobInfo jobInfo, PerformanceTracker performanceTracker)
		{
			using (new PerformanceTracker(performanceTracker))
			{
				if (jobInfo == null)
				{
					return new List<OrchestrationEvent>();
				}

				ManagedFilter<DomInstance, IEnumerable> filter = DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.JobInformation).Equal(jobInfo.ID);

				return ReadDom(filter);
			}
		}

		/// <summary>
		///     Get the <see cref="OrchestrationEvent" /> object that matches the given event ID value.
		/// </summary>
		/// <param name="eventIds">The ID of the instance to lookup.</param>
		/// <param name="performanceTracker">Performance tracking object.</param>
		/// <returns>
		///     A <see cref="OrchestrationEvent" /> object that matches the given event ID value, or null if no match is
		///     found.
		/// </returns>
		/// <exception cref="ArgumentException">Event ID can not be an empty Guid.</exception>
		private IEnumerable<OrchestrationEvent> GetEventsById(IEnumerable<Guid> eventIds, PerformanceTracker performanceTracker)
		{
			using (new PerformanceTracker(performanceTracker))
			{
				return GetEventsById(eventIds);
			}
		}

		internal IEnumerable<OrchestrationEvent> GetEventsById(IEnumerable<Guid> eventIds)
		{
			if (eventIds is null)
			{
				throw new ArgumentNullException(nameof(eventIds));
			}

			List<Guid> instanceIds = eventIds.ToList();

			if (instanceIds.Any(guid => guid == Guid.Empty))
			{
				throw new ArgumentException($"'{nameof(eventIds)}' cannot contain empty Guids.", nameof(eventIds));
			}

			ORFilterElement<DomInstance> combinedFilter = new ORFilterElement<DomInstance>(instanceIds.Select(id => FilterElementFactory.Create(DomInstanceExposers.Id, Comparer.Equals, id)).ToArray());

			IEnumerable<OrchestrationEvent> result = ReadDom(combinedFilter);

			return result;
		}

		/// <summary>
		/// Reads the events with a failure notification for MediaOps.PLAN that is not yet delivered.
		/// </summary>
		internal IEnumerable<OrchestrationEvent> GetEventsWithPendingPlanNotification()
		{
			FilterElement<DomInstance> filter = DomInstanceExposers.DomDefinitionId.Equal(SlcOrchestrationIds.Definitions.OrchestrationEvent.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.PlanNotificationCreated).GreaterThanOrEqual(DateTime.MinValue));

			return ReadDom(filter).Where(x => x.PendingPlanNotification != null);
		}

		/// <summary>
		/// Gets a value indicating whether the installed DOM module can store failure notifications for MediaOps.PLAN.
		/// Saving an unknown field would make the failure itself fail to save, so this is checked before recording one.
		/// </summary>
		internal bool CanStorePlanNotifications()
		{
			if (_canStorePlanNotifications)
			{
				return true;
			}

			return _canStorePlanNotifications = HasEventFields(PlanNotificationFields);
		}

		internal bool CanStoreDeferredResumes() => _canStoreDeferredResumes ||
			(_canStoreDeferredResumes = HasEventFields(SlcOrchestrationIds.Sections.OrchestrationEventInfo.DeferredResumes));

		private bool HasEventFields(params FieldDescriptorID[] fields)
		{
			SectionDefinition section = Helper.SectionDefinitions
				.Read(SectionDefinitionExposers.ID.Equal(SlcOrchestrationIds.Sections.OrchestrationEventInfo.Id))
				.FirstOrDefault();

			return section != null && fields.All(field => section.GetAllFieldDescriptors().Any(x => x.ID.Equals(field)));
		}

		public override OrchestrationEvent Create(OrchestrationEvent instance)
		{
			if (instance == null)
			{
				throw new ArgumentNullException(nameof(instance));
			}

			using (AcquireWrite(instance.ID))
			{
				var saved = base.Create(instance);
				instance.AcceptChanges();
				return saved;
			}
		}

		public override OrchestrationEvent Update(OrchestrationEvent instance)
		{
			if (instance == null)
			{
				throw new ArgumentNullException(nameof(instance));
			}

			using (AcquireWrite(instance.ID))
			{
				var current = Read(instance.ID) ?? throw new InvalidOperationException($"Event '{instance.ID}' no longer exists.");
				instance.PrepareForSave(current);
				return PersistUpdate(instance);
			}
		}

		public override IReadOnlyCollection<OrchestrationEvent> CreateOrUpdate(IEnumerable<OrchestrationEvent> instances)
		{
			if (instances == null)
			{
				throw new ArgumentNullException(nameof(instances));
			}

			return instances.Select(SaveEvent).ToList();
		}

		protected internal override void UpdateWithoutValidation(OrchestrationEvent instance)
		{
			if (instance == null)
			{
				throw new ArgumentNullException(nameof(instance));
			}

			Update(instance);
		}

		protected internal override void CreateOrUpdateWithoutValidation(IEnumerable<OrchestrationEvent> instances)
		{
			if (instances == null)
			{
				throw new ArgumentNullException(nameof(instances));
			}

			CreateOrUpdate(instances);
		}

		protected internal override OrchestrationEvent CreateInstance(DomInstance domInstance)
		{
			return new OrchestrationEvent(domInstance);
		}

		internal OrchestrationEvent UpdateIf(Guid id, Func<OrchestrationEvent, bool> change)
		{
			using (AcquireWrite(id))
			{
				var current = Read(id);
				return current != null && change(current) ? PersistUpdate(current) : null;
			}
		}

		private OrchestrationEvent SaveEvent(OrchestrationEvent instance)
		{
			using (AcquireWrite(instance.ID))
			{
				instance.PrepareForSave(Read(instance.ID));
				var saved = base.CreateOrUpdate(new[] { instance }).Single();
				instance.AcceptChanges();
				return saved;
			}
		}

		private OrchestrationEvent PersistUpdate(OrchestrationEvent instance)
		{
			var saved = base.Update(instance);
			instance.AcceptChanges();
			return saved;
		}

		// DOM writes replace the whole event. Read, compare and persist under one short, cluster-wide lease.
		private PhaseExecutionGuard AcquireWrite(Guid id)
		{
			if (!PhaseExecutionGuard.TryAcquireEvent(Connection, TimeSpan.FromMinutes(1), message => _api.Logger?.Warning(message), id, "OrchestrationWrite", out var guard, TimeSpan.FromSeconds(10)))
			{
				throw new InvalidOperationException($"Event '{id}' is being saved by another writer. Reload and retry.");
			}

			return guard;
		}

		protected override void ValidateBeforeSave(ICollection<OrchestrationEvent> instances)
		{
		}

		protected override void ValidateBeforeDelete(ICollection<OrchestrationEvent> instances)
		{
		}

		protected internal override FilterElement<DomInstance> CreateFilter(string fieldName, Comparer comparer, object value)
		{
			switch (fieldName)
			{
				case nameof(OrchestrationEvent.Name):
					return FilterElementFactory.Create<string>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventName), comparer, value);

				case nameof(OrchestrationEvent.EventType):
					return FilterElementFactory.Create<int>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventType), comparer, value);

				case nameof(OrchestrationEvent.EventState):
					return FilterElementFactory.Create<int>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventState), comparer, value);

				case nameof(OrchestrationEvent.EventTime):
					return FilterElementFactory.Create<DateTimeOffset>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime), comparer, value);

				case nameof(OrchestrationEvent.ActualStartTime):
					return FilterElementFactory.Create<DateTimeOffset>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.ActualStartTime), comparer, value);

				case nameof(OrchestrationEvent.SchedulerReference):
					return FilterElementFactory.Create<string>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.SchedulerReference), comparer, value);

				case nameof(OrchestrationEvent.JobInfoReference):
					return FilterElementFactory.Create<Guid>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.JobInformation), comparer, value);

				case nameof(OrchestrationEvent.FailureInfo):
					return FilterElementFactory.Create<string>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.FailureInfo), comparer, value);

				case nameof(OrchestrationEvent.GlobalOrchestrationScript):
					return FilterElementFactory.Create<string>(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.GlobalConfiguration.OrchestrationScriptName), comparer, value);
			}

			return base.CreateFilter(fieldName, comparer, value);
		}

		protected internal override IOrderByElement CreateOrderBy(string fieldName, SortOrder sortOrder, bool naturalSort = false)
		{
			switch (fieldName)
			{
				case nameof(OrchestrationEvent.Name):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventName), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.EventType):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventType), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.EventState):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventState), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.EventTime):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.EventTime), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.ActualStartTime):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.ActualStartTime), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.SchedulerReference):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.SchedulerReference), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.JobInfoReference):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.JobInformation), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.FailureInfo):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.OrchestrationEventInfo.FailureInfo), sortOrder, naturalSort);

				case nameof(OrchestrationEvent.GlobalOrchestrationScript):
					return OrderByElementFactory.Create(DomInstanceExposers.FieldValues.DomInstanceField(SlcOrchestrationIds.Sections.GlobalConfiguration.OrchestrationScriptName), sortOrder, naturalSort);
			}

			return base.CreateOrderBy(fieldName, sortOrder, naturalSort);
		}
	}
}