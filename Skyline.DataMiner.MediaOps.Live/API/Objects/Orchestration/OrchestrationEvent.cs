namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration
{
	using System;
	using System.Collections.Generic;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Model.SlcOrchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;

	/// <summary>
	/// Information about an orchestration event.
	/// The event configuration is referenced but can not be viewed or edited from this object.
	/// To update the event configuration, convert to <see cref="OrchestrationEventConfiguration"/> object.
	/// </summary>
	public class OrchestrationEvent : ApiObject<OrchestrationEvent>
	{
		private readonly OrchestrationEventInstance _domInstance;
		private readonly object _lock = new object();
		private (EventState State, DateTimeOffset? Time, string Failure) _storedLifecycle;
		private string _storedOccurrence;
		private int? _storedAttempts;

		/// <summary>
		/// Initializes a new instance of the <see cref="OrchestrationEvent"/> class.
		/// </summary>
		public OrchestrationEvent() : this(new OrchestrationEventInstance())
		{
			_domInstance.OrchestrationEventInfo.EventState = SlcOrchestrationIds.Enums.EventState.Draft;
		}

		internal OrchestrationEvent(OrchestrationEventInstance domInstance) : base(domInstance)
		{
			_domInstance = domInstance ?? throw new ArgumentNullException(nameof(domInstance));
			CaptureSnapshot();
		}

		internal OrchestrationEvent(DomInstance eventInstance) : this(domInstance: new OrchestrationEventInstance(eventInstance))
		{
			WasPersisted = true;
		}

		internal bool WasPersisted { get; private set; }

		internal static DomDefinitionId DomDefinition => SlcOrchestrationIds.Definitions.OrchestrationEvent;

		internal HashSet<string> DeferredResumes
		{
			get => new HashSet<string>((_domInstance.OrchestrationEventInfo.DeferredResumes ?? String.Empty)
				.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
			set => _domInstance.OrchestrationEventInfo.DeferredResumes = value.Count == 0 ? null : String.Join(";", value);
		}

		/// <summary>
		/// Gets or sets the name of the event.
		/// </summary>
		public string Name
		{
			get
			{
				return _domInstance.OrchestrationEventInfo.EventName;
			}

			set
			{
				_domInstance.OrchestrationEventInfo.EventName = value;
			}
		}

		/// <summary>
		/// Gets or sets the type of the event.
		/// </summary>
		public EventType EventType
		{
			get
			{
				if (_domInstance.OrchestrationEventInfo.EventType.HasValue)
				{
					return (EventType)(int)_domInstance.OrchestrationEventInfo.EventType.Value;
				}

				return EventType.Other;
			}

			set
			{
				_domInstance.OrchestrationEventInfo.EventType = (SlcOrchestrationIds.Enums.EventType)(int)value;
			}
		}

		/// <summary>
		/// Gets the failure information, in case of a failed event.
		/// </summary>
		public string FailureInfo
		{
			get
			{
				return _domInstance.OrchestrationEventInfo.FailureInfo;
			}

			internal set
			{
				_domInstance.OrchestrationEventInfo.FailureInfo = value;
			}
		}

		/// <summary>
		/// Gets the reference to the DataMiner reservation corresponding to this event.
		/// </summary>
		public ScheduledTaskId SchedulerReference
		{
			get
			{
				string taskId = _domInstance.OrchestrationEventInfo.SchedulerReference;
				if (String.IsNullOrEmpty(taskId) || !taskId.Contains("/"))
				{
					return null;
				}

				string[] splitTaskId = taskId.Split('/');

				return new ScheduledTaskId(Convert.ToInt32(splitTaskId[0]), Convert.ToInt32(splitTaskId[1]));
			}

			internal set
			{
				_domInstance.OrchestrationEventInfo.SchedulerReference = value == null ? null : String.Join("/", value.DmaId, value.TaskId);
			}
		}

		/// <summary>
		/// Gets or sets the state of the event.
		/// </summary>
		public EventState EventState
		{
			get
			{
				if (_domInstance.OrchestrationEventInfo.EventState.HasValue)
				{
					return (EventState)(int)_domInstance.OrchestrationEventInfo.EventState.Value;
				}

				return EventState.Draft;
			}

			set
			{
				PublicSetState(value);
			}
		}

		/// <summary>
		/// Gets or sets the planned time at which the event will execute.
		/// </summary>
		public DateTimeOffset? EventTime
		{
			get
			{
				if (_domInstance.OrchestrationEventInfo.EventTime == null)
				{
					return null;
				}

				DateTimeOffset time = DateTime.SpecifyKind(_domInstance.OrchestrationEventInfo.EventTime.Value, DateTimeKind.Utc);
				return time;
			}

			set
			{
				if (value == null)
				{
					_domInstance.OrchestrationEventInfo.EventTime = null;
					return;
				}

				_domInstance.OrchestrationEventInfo.EventTime = value.Value.UtcDateTime.TruncateToSecond();
			}
		}

		/// <summary>
		/// Gets the actual time at which the event has started.
		/// </summary>
		public DateTimeOffset? ActualStartTime
		{
			get
			{
				if (_domInstance.OrchestrationEventInfo.ActualStartTime == null)
				{
					return null;
				}

				DateTimeOffset time = DateTime.SpecifyKind(_domInstance.OrchestrationEventInfo.ActualStartTime.Value, DateTimeKind.Utc);
				return time;
			}

			internal set
			{
				_domInstance.OrchestrationEventInfo.ActualStartTime = value?.UtcDateTime.TruncateToSecond();
			}
		}

		/// <summary>
		/// Gets the total duration of the orchestration.
		/// </summary>
		public TimeSpan? OrchestrationDuration
		{
			get
			{
				if (_domInstance.OrchestrationEventInfo.OrchestrationDuration == null)
				{
					return TimeSpan.FromTicks(0);
				}

				return _domInstance.OrchestrationEventInfo.OrchestrationDuration.Value;
			}

			internal set
			{
				_domInstance.OrchestrationEventInfo.OrchestrationDuration = value;
			}
		}

		internal ApiObjectReference<Configuration>? ConfigurationReference
		{
			get
			{
				return _domInstance.ConfigurationInfo.Configuration;
			}

			set
			{
				_domInstance.ConfigurationInfo.Configuration = value;
			}
		}

		internal ApiObjectReference<OrchestrationJobInfo>? JobInfoReference
		{
			get
			{
				return _domInstance.OrchestrationEventInfo.JobInformation;
			}

			set
			{
				_domInstance.OrchestrationEventInfo.JobInformation = value;
			}
		}

		internal string GlobalOrchestrationScript
		{
			get
			{
				return _domInstance.GlobalConfiguration.OrchestrationScriptName;
			}

			set
			{
				_domInstance.GlobalConfiguration.OrchestrationScriptName = value;
			}
		}

		internal IList<OrchestrationScriptArgument> GlobalOrchestrationScriptArguments
		{
			get
			{
				return _domInstance.GlobalConfiguration.OrchestrationScriptArgumentsList;
			}

			set
			{
				_domInstance.GlobalConfiguration.OrchestrationScriptArgumentsList.Clear();
				_domInstance.GlobalConfiguration.OrchestrationScriptArgumentsList.AddRange(value);
			}
		}

		internal OrchestrationProfile Profile
		{
			get
			{
				return _domInstance.GlobalConfiguration.Profile;
			}

			set
			{
				_domInstance.GlobalConfiguration.Profile = value;
			}
		}

		public OrchestrationJobInfo GetJobInfo(IMediaOpsLiveApi api)
		{
			return api.Orchestration.JobInfos.Read(JobInfoReference.Value);
		}

		internal OrchestrationEventConfiguration ToOrchestrationEventConfiguration(DomInstance configurationDomInstance)
		{
			return new OrchestrationEventConfiguration(_domInstance, new ConfigurationInstance(configurationDomInstance)) { WasPersisted = WasPersisted };
		}

		internal void InternalSetState(EventState state)
		{
			lock (_lock)
			{
				_domInstance.OrchestrationEventInfo.EventState = (SlcOrchestrationIds.Enums.EventState)(int)state;
			}
		}

		internal void AppendFailureInfo(string text)
		{
			if (String.IsNullOrEmpty(text))
			{
				return;
			}

			lock (_lock)
			{
				if (!String.IsNullOrEmpty(_domInstance.OrchestrationEventInfo.FailureInfo))
				{
					_domInstance.OrchestrationEventInfo.FailureInfo += Environment.NewLine;
				}

				_domInstance.OrchestrationEventInfo.FailureInfo += text;
			}
		}

		/// <summary>
		/// Gets the failure notification that still has to be delivered to MediaOps.PLAN, or <see langword="null"/> when none is pending.
		/// </summary>
		internal PendingPlanNotification PendingPlanNotification
		{
			get
			{
				OrchestrationEventInfoSection info = _domInstance.OrchestrationEventInfo;
				if (String.IsNullOrEmpty(info.PlanNotificationOccurrence))
				{
					return null;
				}

				return new PendingPlanNotification(
					ID,
					info.PlanNotificationOccurrence,
					ToUtc(info.PlanNotificationCreated),
					ToUtc(info.PlanNotificationDue),
					(int)(info.PlanNotificationAttempts ?? 0),
					info.PlanNotificationLastError);
			}
		}

		/// <summary>
		/// Gets a value indicating whether the pending notification was changed through this object since it was loaded or last saved.
		/// Saving an object that didn't change it keeps the stored notification, so a stale copy can't drop or resurrect one.
		/// </summary>
		private bool HasPlanNotificationChanges { get; set; }

		private (EventState State, DateTimeOffset? Time, string Failure) Lifecycle => (EventState, EventTime, FailureInfo);

		internal void MarkPlanNotificationPending(DateTimeOffset now)
		{
			OrchestrationEventInfoSection info = _domInstance.OrchestrationEventInfo;
			info.PlanNotificationOccurrence = Guid.NewGuid().ToString();
			info.PlanNotificationCreated = now.UtcDateTime;
			info.PlanNotificationDue = now.UtcDateTime;
			info.PlanNotificationAttempts = 0;
			info.PlanNotificationLastError = null;
			HasPlanNotificationChanges = true;
		}

		internal void RecordPlanNotificationAttempt(DateTimeOffset nextAttempt, string error)
		{
			OrchestrationEventInfoSection info = _domInstance.OrchestrationEventInfo;
			info.PlanNotificationAttempts = (info.PlanNotificationAttempts ?? 0) + 1;
			info.PlanNotificationDue = nextAttempt.UtcDateTime;
			info.PlanNotificationLastError = error;
			HasPlanNotificationChanges = true;
		}

		internal void ClearPlanNotification()
		{
			CopyPlanNotification(null);
			HasPlanNotificationChanges = true;
		}

		internal void PrepareForSave(OrchestrationEvent stored)
		{
			if (stored == null)
			{
				return;
			}

			if (stored.Lifecycle != _storedLifecycle && stored.Lifecycle != Lifecycle)
			{
				throw new InvalidOperationException($"Event '{ID}' changed after it was read. Reload it before saving.");
			}

			// Only UpdateIf, under the event write lease, registers or consumes a deferred dispatch.
			_domInstance.OrchestrationEventInfo.DeferredResumes = stored._domInstance.OrchestrationEventInfo.DeferredResumes;

			if (HasPlanNotificationChanges)
			{
				var pending = stored.PendingPlanNotification;
				if (pending?.Occurrence != _storedOccurrence || pending?.Attempts != _storedAttempts)
				{
					throw new InvalidOperationException($"The pending PLAN notification for event '{ID}' changed after it was read.");
				}

				return;
			}

			CopyPlanNotification(stored?._domInstance.OrchestrationEventInfo);
		}

		internal void AcceptChanges()
		{
			WasPersisted = true;
			CaptureSnapshot();
		}

		private void CaptureSnapshot()
		{
			_storedLifecycle = Lifecycle;
			var pending = PendingPlanNotification;
			_storedOccurrence = pending?.Occurrence;
			_storedAttempts = pending?.Attempts;
			HasPlanNotificationChanges = false;
		}

		internal void SendPlanJobStateUpdate(IMediaOpsPlanHelper planHelper)
		{
			if (planHelper is null)
			{
				throw new ArgumentNullException(nameof(planHelper));
			}

			if (EventType == EventType.Other)
			{
				return;
			}

			planHelper.UpdateJobState(this);
		}

		private static DateTimeOffset? ToUtc(DateTime? value)
		{
			return value.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)) : null;
		}

		private void CopyPlanNotification(OrchestrationEventInfoSection source)
		{
			OrchestrationEventInfoSection info = _domInstance.OrchestrationEventInfo;
			info.PlanNotificationOccurrence = source?.PlanNotificationOccurrence;
			info.PlanNotificationCreated = source?.PlanNotificationCreated;
			info.PlanNotificationDue = source?.PlanNotificationDue;
			info.PlanNotificationAttempts = source?.PlanNotificationAttempts;
			info.PlanNotificationLastError = source?.PlanNotificationLastError;
		}

		private void PublicSetState(EventState state)
		{
			switch (state)
			{
				case EventState.Cancelled:
					_domInstance.OrchestrationEventInfo.EventState = SlcOrchestrationIds.Enums.EventState.Cancelled;
					return;
				case EventState.Draft:
					_domInstance.OrchestrationEventInfo.EventState = SlcOrchestrationIds.Enums.EventState.Draft;
					return;
				case EventState.Confirmed:
					_domInstance.OrchestrationEventInfo.EventState = SlcOrchestrationIds.Enums.EventState.Confirmed;
					return;

				default:
					throw new ArgumentException($"Event state {state} can not be applied.");
			}
		}
	}

	public static class OrchestrationEventExposers
	{
		public static readonly Exposer<OrchestrationEvent, Guid> ID = new Exposer<OrchestrationEvent, Guid>(x => x.ID, nameof(OrchestrationEvent.ID));
		public static readonly Exposer<OrchestrationEvent, string> Name = new Exposer<OrchestrationEvent, string>(x => x.Name, nameof(OrchestrationEvent.Name));
		public static readonly Exposer<OrchestrationEvent, DateTimeOffset> EventTime = new Exposer<OrchestrationEvent, DateTimeOffset>(x => x.EventTime.Value, nameof(OrchestrationEvent.EventTime));
		public static readonly Exposer<OrchestrationEvent, DateTimeOffset> ActualStartTime = new Exposer<OrchestrationEvent, DateTimeOffset>(x => x.ActualStartTime.Value, nameof(OrchestrationEvent.ActualStartTime));
		public static readonly Exposer<OrchestrationEvent, Guid> JobInfoReference = new Exposer<OrchestrationEvent, Guid>(x => x.JobInfoReference.Value.ID, nameof(OrchestrationEvent.JobInfoReference));
	}
}
