namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

using Skyline.DataMiner.Solutions.MediaOps.Live.API;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Subscriptions;
using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Helpers;
using Skyline.DataMiner.Solutions.MediaOps.Live.DOM.Model.SlcOrchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
using Skyline.DataMiner.Net.Messages.SLDataGateway;
using Skyline.DataMiner.Utils.PerformanceAnalyzer;
using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
using Skyline.DataMiner.Solutions.MediaOps.Live.Tools;

/// <summary>
/// Exposes API methods to interact with and orchestrate MediaOps Live Orchestration events.
/// </summary>
public class OrchestrationHelper : MissedOrchestrationChecker
{
	private readonly MediaOpsLiveApi _api;
	private readonly Func<DateTimeOffset> _utcNow;
	private readonly ConfigurationRepository _configurationRepository;
	private readonly JobInfoRepository _jobInfoRepository;
	private readonly NodePhasesRepository _nodePhasesRepository;
	private readonly NodeContextValueRepository _nodeContextValueRepository;

	/// <summary>
	///     Initializes a new instance of the <see cref="OrchestrationHelper" /> class.
	/// </summary>
	/// <param name="helper">Orchestration helper.</param>
	/// <param name="api">Api that calls the repository.</param>
	/// <param name="utcNow">The clock used to anchor each sliding-window operation.</param>
	internal OrchestrationHelper(SlcOrchestrationHelper helper, MediaOpsLiveApi api, Func<DateTimeOffset> utcNow = null) : base(api)
	{
		_api = api;
		_utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

		_configurationRepository = new ConfigurationRepository(api);
		_jobInfoRepository = new JobInfoRepository(api);
		_nodePhasesRepository = new NodePhasesRepository(api);
		_nodeContextValueRepository = new NodeContextValueRepository(api);

		Scripts = new OrchestrationScriptInfoHelper(api);
	}

	public OrchestrationScriptInfoHelper Scripts { get; }

	internal JobInfoRepository JobInfos => _jobInfoRepository;

	internal NodePhasesRepository NodePhases => _nodePhasesRepository;

	internal NodeContextValueRepository NodeContextValues => _nodeContextValueRepository;

	/// <summary>
	///     Fails confirmed initial events that remain overdue beyond the scheduler startup grace period,
	///     and reports recorded failures that MediaOps.PLAN did not confirm yet.
	///     This does not rebuild the sliding window or execute orchestration.
	/// </summary>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper used to report failures.</param>
	/// <returns>The deliveries of this run and the failures that still need to be reported to MediaOps.PLAN.</returns>
	public new MissedOrchestrationCheckResult FailMissedScheduledEvents(IMediaOpsPlanHelper mediaOpsPlanHelper)
		=> RunMissedEventsCheck(mediaOpsPlanHelper);

	/// <summary>
	///     Executes a sync for the current timing window (default 1 hour in the past and 12 hours into the future).
	///     This consists of deleting past orchestration tasks and prepare tasks for upcoming events.
	/// </summary>
	[Obsolete("Pass an IMediaOpsPlanHelper to SyncCurrentSlidingWindow(IMediaOpsPlanHelper).")]
	public void SyncCurrentSlidingWindow()
	{
		CreateSlidingWindowScheduler().SyncSchedulerWithWindow();
	}

	/// <summary>
	///     Executes a sync for the current timing window (default 1 hour in the past and 12 hours into the future).
	///     Also fails confirmed events and waiting-node resumes overdue by more than five minutes and reports them to MediaOps.PLAN.
	/// </summary>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	public void SyncCurrentSlidingWindow(IMediaOpsPlanHelper mediaOpsPlanHelper)
	{
		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		CreateSlidingWindowScheduler().SyncSchedulerWithWindow(mediaOpsPlanHelper);
	}

	/// <summary>
	///     Executes a sync for a timing window anchored at the given base time (1 hour in the past and 12 hours into the future from that base time).
	///     This consists of deleting orchestration tasks before the window start and preparing tasks for upcoming events.
	/// </summary>
	/// <param name="baseTime">The base time to anchor the sliding window to.</param>
	[Obsolete("Pass an IMediaOpsPlanHelper to SyncCurrentSlidingWindow(DateTimeOffset, IMediaOpsPlanHelper).")]
	public void SyncCurrentSlidingWindow(DateTimeOffset baseTime)
	{
		CreateSlidingWindowScheduler(baseTime).SyncSchedulerWithWindow();
	}

	/// <summary>
	///     Executes a sync for a timing window anchored at the given base time (1 hour in the past and 12 hours into the future from that base time).
	///     Also fails confirmed events and waiting-node resumes overdue by more than five minutes before the base time and reports them to MediaOps.PLAN.
	/// </summary>
	/// <param name="baseTime">The base time to anchor the sliding window to.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	public void SyncCurrentSlidingWindow(DateTimeOffset baseTime, IMediaOpsPlanHelper mediaOpsPlanHelper)
	{
		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		CreateSlidingWindowScheduler(baseTime).SyncSchedulerWithWindow(mediaOpsPlanHelper);
	}

	private OrchestrationSlidingWindowScheduler CreateSlidingWindowScheduler(DateTimeOffset? baseTime = null) => new(
		_orchestrationEventRepository,
		TimeSpan.FromHours(Constants.SchedulerSlidingWindowRangeHours_Past),
		TimeSpan.FromHours(Constants.SchedulerSlidingWindowRangeHours_Future),
		baseTime ?? _utcNow());

	/// <summary>
	///     Creates a recurring scheduled task to prepare orchestration tasks in a sliding window manner.
	///     If the task already exists, no new task is created.
	/// </summary>
	public void SetupSlidingWindowSchedulerTasks()
	{
		CreateSlidingWindowScheduler().SetupSchedulerTasks();
	}

	/// <summary>
	///     Creates a <see cref="OrchestrationJob" /> object with all events for the given job reference.
	/// </summary>
	/// <param name="jobReference">The ID of the job to retrieve.</param>
	/// <returns>A <see cref="OrchestrationJob" /> object with all events found for the given job reference.</returns>
	public OrchestrationJob GetOrCreateNewOrchestrationJob(string jobReference)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-GetOrCreateJob")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			OrchestrationJobInfo jobInfo = _jobInfoRepository.GetJobInfoByJobReference(jobReference);
			IEnumerable<OrchestrationEvent> events = _orchestrationEventRepository.GetEventsByJobInfoReference(jobInfo, performanceTracker);

			if (jobInfo != null)
			{
				return new OrchestrationJob(jobInfo, events);
			}

			return new OrchestrationJob(jobReference, events);
		}
	}

	/// <summary>
	///     Creates a <see cref="OrchestrationJobConfiguration" /> object with all event configurations for the given job
	///     reference.
	/// </summary>
	/// <param name="jobReference">The ID of the job to retrieve.</param>
	/// <returns>
	///     A <see cref="OrchestrationJobConfiguration" /> object with all event configurations found for the given job
	///     reference.
	/// </returns>
	public OrchestrationJobConfiguration GetOrCreateNewOrchestrationJobConfiguration(string jobReference)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-GetOrCreateJobConfiguration")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			OrchestrationJobInfo jobInfo = _jobInfoRepository.GetJobInfoByJobReference(jobReference);
			IEnumerable<OrchestrationEventConfiguration> events = GetEventConfigurationsByJobInfoReference(jobInfo, performanceTracker);

			if (jobInfo != null)
			{
				return new OrchestrationJobConfiguration(jobInfo, events);
			}

			return new OrchestrationJobConfiguration(jobReference, events);
		}
	}

	/// <summary>
	///     Gets the <see cref="OrchestrationJob" /> object with all events for the given job reference,
	///     or <see langword="null" /> if no existing job is found.
	/// </summary>
	/// <param name="jobReference">The ID of the job to retrieve.</param>
	/// <returns>
	///     A <see cref="OrchestrationJob" /> object with all events found for the given job reference,
	///     or <see langword="null" /> if no job exists for the given reference.
	/// </returns>
	public OrchestrationJob GetOrchestrationJob(string jobReference)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-GetJob")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			OrchestrationJobInfo jobInfo = _jobInfoRepository.GetJobInfoByJobReference(jobReference);

			if (jobInfo == null)
			{
				return null;
			}

			IEnumerable<OrchestrationEvent> events = _orchestrationEventRepository.GetEventsByJobInfoReference(jobInfo, performanceTracker);
			return new OrchestrationJob(jobInfo, events);
		}
	}

	/// <summary>
	///     Gets the <see cref="OrchestrationJobConfiguration" /> object with all event configurations for the given job
	///     reference, or <see langword="null" /> if no existing job is found.
	/// </summary>
	/// <param name="jobReference">The ID of the job to retrieve.</param>
	/// <returns>
	///     A <see cref="OrchestrationJobConfiguration" /> object with all event configurations found for the given job
	///     reference, or <see langword="null" /> if no job exists for the given reference.
	/// </returns>
	public OrchestrationJobConfiguration GetOrchestrationJobConfiguration(string jobReference)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-GetJobConfiguration")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			OrchestrationJobInfo jobInfo = _jobInfoRepository.GetJobInfoByJobReference(jobReference);

			if (jobInfo == null)
			{
				return null;
			}

			IEnumerable<OrchestrationEventConfiguration> events = GetEventConfigurationsByJobInfoReference(jobInfo, performanceTracker);
			return new OrchestrationJobConfiguration(jobInfo, events);
		}
	}

	/// <summary>
	///     Creates a dictionary with <see cref="OrchestrationJob" /> objects with all events for the given jobs
	///     reference.
	/// </summary>
	/// <param name="jobReferences">The IDs of the jobs to retrieve.</param>
	/// <returns>
	///     A dictionary with <see cref="OrchestrationJob" /> objects with all event configurations found for the given jobs
	///     reference.
	/// </returns>
	public IEnumerable<OrchestrationJob> GetOrCreateNewOrchestrationJobs(IEnumerable<string> jobReferences)
	{
		Dictionary<string, OrchestrationJobInfo> jobInfos = _jobInfoRepository.GetJobInfosByJobReference(jobReferences);
		List<OrchestrationEvent> events = _orchestrationEventRepository.Read(
			new ORFilterElement<OrchestrationEvent>(jobInfos.Values.Select(reference => OrchestrationEventExposers.JobInfoReference.Equal(reference.ID)).ToArray())).ToList();

		List<OrchestrationJob> jobs = new List<OrchestrationJob>();

		foreach (OrchestrationJobInfo orchestrationJobInfo in jobInfos.Values)
		{
			var jobEvents = events.Where(ev => ev.JobInfoReference.Value.ID == orchestrationJobInfo.ID);

			var job = new OrchestrationJob(orchestrationJobInfo, jobEvents);

			jobs.Add(job);
		}

		return jobs;
	}

	/// <summary>
	///     Creates a collection <see cref="OrchestrationJobConfiguration" /> object with all event configurations for the given jobs
	///     reference.
	/// </summary>
	/// <param name="jobReferences">The ID of the job to retrieve.</param>
	/// <returns>
	///     A collection of <see cref="OrchestrationJobConfiguration" /> objects with all event configurations found for the given job
	///     reference.
	/// </returns>
	public IEnumerable<OrchestrationJobConfiguration> GetOrCreateNewOrchestrationJobConfigurations(IEnumerable<string> jobReferences)
	{
		Dictionary<string, OrchestrationJobInfo> jobInfos = _jobInfoRepository.GetJobInfosByJobReference(jobReferences);
		List<OrchestrationEvent> events = _orchestrationEventRepository.Read(
			new ORFilterElement<OrchestrationEvent>(jobInfos.Values.Select(reference => OrchestrationEventExposers.JobInfoReference.Equal(reference.ID)).ToArray())).ToList();

		List<OrchestrationEventConfiguration> allEventConfigurations = GetEventsAsEventConfigurations(events).Values.ToList();

		List<OrchestrationJobConfiguration> jobs = new List<OrchestrationJobConfiguration>();

		foreach (OrchestrationJobInfo orchestrationJobInfo in jobInfos.Values)
		{
			var jobEvents = allEventConfigurations.Where(ev => ev.JobInfoReference.Value.ID == orchestrationJobInfo.ID);

			var job = new OrchestrationJobConfiguration(orchestrationJobInfo, jobEvents);

			jobs.Add(job);
		}

		return jobs;
	}

	/// <summary>
	///     Gets the <see cref="OrchestrationJobInfo" /> of multiple events in a single bulk call.
	/// </summary>
	/// <param name="events">The events to retrieve the job info for.</param>
	/// <returns>A dictionary with the job info per event. Events without job info are not included.</returns>
	public IDictionary<OrchestrationEvent, OrchestrationJobInfo> GetJobInfos(IEnumerable<OrchestrationEvent> events)
	{
		if (events is null)
		{
			throw new ArgumentNullException(nameof(events));
		}

		var eventsWithJobInfo = events
			.Where(orchestrationEvent => orchestrationEvent?.JobInfoReference != null)
			.ToList();

		var jobInfoIds = eventsWithJobInfo
			.Select(orchestrationEvent => orchestrationEvent.JobInfoReference.Value)
			.Distinct();

		var jobInfos = _jobInfoRepository.Read(jobInfoIds);

		var jobInfosByEvent = new Dictionary<OrchestrationEvent, OrchestrationJobInfo>();

		foreach (OrchestrationEvent orchestrationEvent in eventsWithJobInfo)
		{
			if (jobInfos.TryGetValue(orchestrationEvent.JobInfoReference.Value, out OrchestrationJobInfo jobInfo))
			{
				jobInfosByEvent[orchestrationEvent] = jobInfo;
			}
		}

		return jobInfosByEvent;
	}

	/// <summary>
	/// Get all <see cref="OrchestrationJob" /> objects in the DataMiner system.
	/// </summary>
	/// <returns>All <see cref="OrchestrationJob" /> objects.</returns>
	public IEnumerable<OrchestrationJob> GetAllJobs()
	{
		List<OrchestrationEvent> allEvents = _orchestrationEventRepository.ReadAll().ToList();
		List<OrchestrationJobInfo> allJobInfos = _jobInfoRepository.ReadAll().ToList();
		List<Configuration> allConfigurations = _configurationRepository.ReadAll().ToList();

		List<OrchestrationJob> jobs = new List<OrchestrationJob>();

		foreach (OrchestrationJobInfo orchestrationJobInfo in allJobInfos)
		{
			var jobEvents = allEvents.Where(ev => ev.JobInfoReference.Value.ID == orchestrationJobInfo.ID);

			var job = new OrchestrationJob(orchestrationJobInfo, jobEvents);

			jobs.Add(job);
		}

		return jobs;
	}

	/// <summary>
	/// Get all <see cref="OrchestrationJobConfiguration" /> objects in the DataMiner system.
	/// </summary>
	/// <returns>All <see cref="OrchestrationJobConfiguration" /> objects.</returns>
	public IEnumerable<OrchestrationJobConfiguration> GetAllJobConfigurations()
	{
		List<OrchestrationEvent> allEvents = _orchestrationEventRepository.ReadAll().ToList();
		List<OrchestrationJobInfo> allJobInfos = _jobInfoRepository.ReadAll().ToList();

		List<OrchestrationEventConfiguration> allEventConfigurations = GetEventsAsEventConfigurations(allEvents).Values.ToList();

		List<OrchestrationJobConfiguration> jobs = new List<OrchestrationJobConfiguration>();

		foreach (OrchestrationJobInfo orchestrationJobInfo in allJobInfos)
		{
			var jobEvents = allEventConfigurations.Where(ev => ev.JobInfoReference.Value.ID == orchestrationJobInfo.ID);

			var job = new OrchestrationJobConfiguration(orchestrationJobInfo, jobEvents);

			jobs.Add(job);
		}

		return jobs;
	}

	/// <summary>
	///     Get all <see cref="OrchestrationEventConfiguration" /> objects that contains the given job reference value.
	/// </summary>
	/// <param name="jobInfo">Job reference object to filter.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	/// <returns>
	///     A collection of <see cref="OrchestrationEventConfiguration" /> objects that contains the given job reference
	///     value.
	/// </returns>
	/// <exception cref="ArgumentException">Job reference can not be null or whitespace.</exception>
	private IEnumerable<OrchestrationEventConfiguration> GetEventConfigurationsByJobInfoReference(OrchestrationJobInfo jobInfo, PerformanceTracker performanceTracker)
	{
		using (performanceTracker = new PerformanceTracker(performanceTracker))
		{
			IEnumerable<OrchestrationEvent> events = _orchestrationEventRepository.GetEventsByJobInfoReference(jobInfo, performanceTracker);
			return GetEventsAsEventConfigurations(events, performanceTracker).Values;
		}
	}

	/// <summary>
	///     Saves the job configuration to the DataMiner system.
	/// </summary>
	/// <param name="job">The <see cref="OrchestrationJobConfiguration" /> object to save.</param>
	public void SaveOrchestrationJobConfiguration(OrchestrationJobConfiguration job)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-SaveJobConfiguration")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			DeleteOrchestrationEvents(job.RemovedIds, performanceTracker);

			job.ValidateEventsBeforeSaving(_api);

			CreateSlidingWindowScheduler().ScheduleEvents(job.OrchestrationEvents);

			_jobInfoRepository.CreateOrUpdate(job.JobInfo);
			SaveEventConfigurations(job.OrchestrationEvents, performanceTracker);
		}
	}

	/// <summary>
	/// Saves a job configuration without modifying the specified existing events or their scheduled tasks.
	/// </summary>
	/// <remarks>
	/// Preserved events are re-read for event-order validation. Their configuration, state, and schedule are not saved;
	/// any edits to those events in <paramref name="job"/> are ignored. Other events are validated and saved normally.
	/// </remarks>
	/// <param name="job">The job configuration to save.</param>
	/// <param name="preservedEventIds">Existing event IDs belonging to the job and present in its configuration.</param>
	/// <exception cref="ArgumentException">An event to preserve is absent from the job or does not belong to it in storage.</exception>
	public void SaveOrchestrationJobConfigurationPreservingEvents(OrchestrationJobConfiguration job, IEnumerable<Guid> preservedEventIds)
	{
		if (job is null)
		{
			throw new ArgumentNullException(nameof(job));
		}

		if (preservedEventIds is null)
		{
			throw new ArgumentNullException(nameof(preservedEventIds));
		}

		var ids = new HashSet<Guid>(preservedEventIds);
		var jobEventIds = new HashSet<Guid>(job.OrchestrationEvents.Select(e => e.ID));
		if (ids.Contains(Guid.Empty) || !ids.IsSubsetOf(jobEventIds))
		{
			throw new ArgumentException("Every preserved event must be present in the job configuration.", nameof(preservedEventIds));
		}

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-SaveJobConfiguration")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			var storedEvents = ids.Count == 0
				? new Dictionary<Guid, OrchestrationEventConfiguration>()
				: GetEventsAsEventConfigurations(_orchestrationEventRepository.Read(ids).Values);
			if (storedEvents.Count != ids.Count || storedEvents.Values.Any(e => !e.JobInfoReference.HasValue || e.JobInfoReference.Value.ID != job.JobInfo.ID))
			{
				throw new ArgumentException("Every preserved event must already belong to this job in storage.", nameof(preservedEventIds));
			}

			job.ValidateEventsBeforeSaving(_api, storedEvents);
			List<OrchestrationEventConfiguration> eventsToSave = job.OrchestrationEvents.Where(e => !ids.Contains(e.ID)).ToList();

			DeleteOrchestrationEvents(job.RemovedIds, performanceTracker);
			CreateSlidingWindowScheduler().ScheduleEvents(eventsToSave);
			_jobInfoRepository.CreateOrUpdate(job.JobInfo);
			SaveEventConfigurations(eventsToSave, performanceTracker);
		}
	}

	/// <summary>
	///     Saves the job to the DataMiner system.
	/// </summary>
	/// <param name="job">The <see cref="OrchestrationJob" /> object to save.</param>
	public void SaveOrchestrationJob(OrchestrationJob job)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-SaveJob")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			DeleteOrchestrationEvents(job.RemovedIds, performanceTracker);

			job.ValidateEventsBeforeSaving(_api);
			CreateSlidingWindowScheduler().ScheduleEvents(job.OrchestrationEvents);

			_jobInfoRepository.CreateOrUpdate(job.JobInfo);
			CreateOrUpdateEvents(job.OrchestrationEvents, performanceTracker);
		}
	}

	/// <summary>
	///     Deletes all events and configurations for the given job from the DataMiner system.
	/// </summary>
	/// <param name="job">Job to remove.</param>
	public void DeleteJob(OrchestrationJob job)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-DeleteJob")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			DeleteOrchestrationEvents(job.OrchestrationEvents, performanceTracker);

			_nodeContextValueRepository.DeleteForJobs([job.JobInfo.ID]);
			_jobInfoRepository.Delete(job.JobInfo);
		}
	}

	/// <summary>
	///     Deletes all events and configurations for the given jobs from the DataMiner system.
	/// </summary>
	/// <param name="jobs">Jobs to remove.</param>
	public void DeleteJobs(IEnumerable<OrchestrationJob> jobs)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-DeleteJobs")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			IEnumerable<OrchestrationJob> orchestrationJobs = jobs.ToList();
			DeleteOrchestrationEvents(orchestrationJobs.SelectMany(job => job.OrchestrationEvents), performanceTracker);

			_nodeContextValueRepository.DeleteForJobs(orchestrationJobs.Select(job => job.JobInfo.ID));
			_jobInfoRepository.Delete(orchestrationJobs.Select(job => job.JobInfo));
		}
	}

	/// <summary>
	///     Deletes all events and configurations for the given job configuration from the DataMiner system.
	/// </summary>
	/// <param name="job">Job configuration to remove.</param>
	public void DeleteJobConfiguration(OrchestrationJobConfiguration job)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-DeleteJobConfiguration")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			DeleteOrchestrationEvents(job.OrchestrationEvents, performanceTracker);

			_nodeContextValueRepository.DeleteForJobs([job.JobInfo.ID]);
			_jobInfoRepository.Delete(job.JobInfo);
		}
	}

	/// <summary>
	///     Deletes all events and configurations for the given job configurations from the DataMiner system.
	/// </summary>
	/// <param name="jobs">Job configurations to remove.</param>
	public void DeleteJobConfigurations(IEnumerable<OrchestrationJobConfiguration> jobs)
	{
		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-DeleteJobConfigurations")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			IEnumerable<OrchestrationJobConfiguration> orchestrationJobs = jobs.ToList();
			DeleteOrchestrationEvents(orchestrationJobs.SelectMany(job => job.OrchestrationEvents), performanceTracker);

			_nodeContextValueRepository.DeleteForJobs(orchestrationJobs.Select(job => job.JobInfo.ID));
			_jobInfoRepository.Delete(orchestrationJobs.Select(job => job.JobInfo));
		}
	}

	/// <summary>
	///     Dispatches a scheduled occurrence. An initial task targets event IDs; a phase resume targets its one-shot dispatch ID.
	///     Only an initial occurrence is failed for starting beyond the scheduler startup grace period.
	/// </summary>
	/// <param name="orchestrationIds">The target IDs recorded in the scheduled task.</param>
	/// <param name="scheduledTime">The scheduled time recorded in that task.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional orchestration settings.</param>
	public void ExecuteScheduledEvents(IEnumerable<Guid> orchestrationIds, DateTimeOffset scheduledTime, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		ExecuteScheduledEvents(orchestrationIds, scheduledTime, DateTimeOffset.UtcNow, mediaOpsPlanHelper, settings);
	}

	internal void ExecuteScheduledEvents(IEnumerable<Guid> orchestrationIds, DateTimeOffset scheduledTime, DateTimeOffset now, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		if (scheduledTime > now.AddSeconds(5))
		{
			throw new InvalidOperationException("The scheduled orchestration task started before its scheduled time.");
		}

		List<Guid> eventIds = orchestrationIds.Distinct().ToList();
		if (eventIds.Count == 0)
		{
			return;
		}

		var targets = _orchestrationEventRepository.GetEventsById(eventIds).ToList();
		foreach (Guid dispatchId in eventIds.Except(targets.Select(e => e.ID)))
		{
			var resume = _nodePhasesRepository.GetDispatchedResume(dispatchId);
			if (resume?.ResumeTime?.ToUnixTimeSeconds() != scheduledTime.ToUnixTimeSeconds())
			{
				continue;
			}

			using var collector = new PerformanceCollector(PerformanceLoggerFactory.Create("ORC-ResumeScheduledPhase"));
			using var tracker = new PerformanceTracker(collector);
			new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings).ResumeDispatchedPhase(resume, tracker);
		}

		List<OrchestrationEvent> events = targets
			.Where(e => e.EventState == EventState.Confirmed && e.EventTime == scheduledTime)
			.ToList();
		if (events.Count == 0)
		{
			return;
		}

		DateTimeOffset cutoff = now - OrchestrationCleanup.MissedInitialEventGrace;
		if (scheduledTime >= cutoff)
		{
			ExecuteEventsNow(GetEventsAsEventConfigurations(events).Values, mediaOpsPlanHelper, settings);
			return;
		}

		new OrchestrationCleanup(_orchestrationEventRepository).FailMissedInitialEvents(events, cutoff, mediaOpsPlanHelper);
	}

	/// <summary>
	///     Start execution for an event, based on ID.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	public void ExecuteEventsNow(IEnumerable<Guid> orchestrationIds, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		List<OrchestrationEventConfiguration> orchestrationEvents = GetEventConfigurationsById(eventIds).ToList();
		ExecuteEventsNow(orchestrationEvents, mediaOpsPlanHelper, settings);
	}

	/// <summary>
	///     Start execution for a set of events.
	/// </summary>
	/// <param name="orchestrationEvents">The events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <exception cref="InvalidOperationException">An event failed after it was read. Other eligible events are still executed.</exception>
	public void ExecuteEventsNow(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-ExecuteEventsNow")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			var eventExecutionHelper = new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings);

			List<OrchestrationEventConfiguration> events = orchestrationEvents.ToList();
			if (events.Count == 0)
			{
				return;
			}

			List<Guid> failedSinceRead = RemoveEventsFailedSinceRead(events);

			// An event is only allowed to execute once, so any task that would run it again is removed.
			CreateSlidingWindowScheduler().DeleteEvents(events);

			eventExecutionHelper.ExecuteEventsNow(events, performanceTracker);
			ThrowIfEventsFailedSinceRead(failedSinceRead);
		}
	}

	/// <summary>
	///     Start execution for a set of events.
	/// </summary>
	/// <param name="orchestrationEvents">The events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	public void ExecuteEventsNow(IEnumerable<OrchestrationEvent> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		Dictionary<Guid, OrchestrationEventConfiguration> eventConfigs = GetEventsAsEventConfigurations(orchestrationEvents);
		ExecuteEventsNow(eventConfigs.Values, mediaOpsPlanHelper);
	}

	/// <summary>
	///     Runs events that already ran again, for example to retry a failed event or to apply an event again.
	///     The event runs as a whole, but node scripts with phases continue where they stopped: phases whose status reports them as completed are skipped.
	///     The failure info of the event is cleared and the event ends as <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events to run again.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <exception cref="InvalidOperationException">An event is not <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.</exception>
	public void RetryEvents(IEnumerable<Guid> orchestrationIds, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		RetryEvents(GetEventConfigurationsById(eventIds).ToList(), mediaOpsPlanHelper, settings);
	}

	/// <summary>
	///     Runs events that already ran again, for example to retry a failed event or to apply an event again.
	///     The event runs as a whole, but node scripts with phases continue where they stopped: phases whose status reports them as completed are skipped.
	///     The failure info of the event is cleared and the event ends as <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.
	/// </summary>
	/// <param name="orchestrationEvents">The events to run again.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <exception cref="InvalidOperationException">An event is not <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.</exception>
	public void RetryEvents(IEnumerable<OrchestrationEvent> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		List<OrchestrationEvent> events = orchestrationEvents.ToList();
		if (!events.Any())
		{
			return;
		}

		ThrowIfNotRetryable(events);

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-RetryEvents")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings).RetryEventsNow(GetRetryConfigurations(events), performanceTracker);
		}
	}

	/// <summary>
	///     Runs events that already ran again asynchronously, for example to retry a failed event or to apply an event again.
	///     The event runs as a whole, but node scripts with phases continue where they stopped: phases whose status reports them as completed are skipped.
	///     The failure info of the event is cleared and the event ends as <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events to run again.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
	/// <exception cref="InvalidOperationException">An event is not <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.</exception>
	public async Task RetryEventsAsync(IEnumerable<Guid> orchestrationIds, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		await RetryEventsAsync(GetEventConfigurationsById(eventIds).ToList(), mediaOpsPlanHelper, settings);
	}

	/// <summary>
	///     Runs events that already ran again asynchronously, for example to retry a failed event or to apply an event again.
	///     The event runs as a whole, but node scripts with phases continue where they stopped: phases whose status reports them as completed are skipped.
	///     The failure info of the event is cleared and the event ends as <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.
	/// </summary>
	/// <param name="orchestrationEvents">The events to run again.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
	/// <exception cref="InvalidOperationException">An event is not <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.</exception>
	public async Task RetryEventsAsync(IEnumerable<OrchestrationEvent> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		List<OrchestrationEvent> events = orchestrationEvents.ToList();
		if (!events.Any())
		{
			return;
		}

		ThrowIfNotRetryable(events);

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-RetryEventsAsync")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			await new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings).RetryEventsNowAsync(GetRetryConfigurations(events), performanceTracker);
		}
	}

	private static void ThrowIfNotRetryable(List<OrchestrationEvent> events)
	{
		OrchestrationEvent notRetryable = events.FirstOrDefault(x => x.EventState != EventState.Completed && x.EventState != EventState.Failed);
		if (notRetryable != null)
		{
			throw new InvalidOperationException($"Event '{notRetryable.Name}' ({notRetryable.ID}) is {notRetryable.EventState} and cannot be retried. Only events that already ran can be retried.");
		}

	}

	private List<Guid> RemoveEventsFailedSinceRead(List<OrchestrationEventConfiguration> events)
	{
		List<OrchestrationEventConfiguration> candidates = events
			.Where(x => x.EventState == EventState.Draft || x.EventState == EventState.Confirmed)
			.ToList();
		if (candidates.Count == 0)
		{
			return [];
		}

		IDictionary<Guid, OrchestrationEvent> stored = _orchestrationEventRepository.Read(candidates.Select(x => x.ID));
		List<Guid> failed = candidates
			.Where(x => stored.TryGetValue(x.ID, out OrchestrationEvent current)
				&& current.EventState == EventState.Failed)
			.Select(x => x.ID)
			.Distinct()
			.ToList();

		events.RemoveAll(x => failed.Contains(x.ID));
		return failed;
	}

	private static void ThrowIfEventsFailedSinceRead(List<Guid> failed)
	{
		if (failed.Count > 0)
		{
			throw new InvalidOperationException($"The following orchestration events failed after they were read and were not executed: {String.Join(", ", failed)}. Retry them explicitly if needed.");
		}
	}

	/// <summary>
	///     Runs events that already ran again in the background, without waiting for the orchestration. The events are saved as <see cref="EventState.Configuring"/>
	///     right away and the <see cref="Constants.OrchestrationRetryScriptName"/> script is launched as a deferred task to run them, like <see cref="RetryEvents(IEnumerable{Guid}, IMediaOpsPlanHelper, OrchestrationSettings)"/> does.
	///     Read the events to follow their state; they end as <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>.
	/// </summary>
	/// <remarks>
	///     Because the events are <see cref="EventState.Configuring"/> as soon as this method returns, retrying them again before they ended throws.
	///     A cluster-wide lease on the MediaOps Live Lock Manager protects the background retry handoff from overlapping handoffs for the same event.
	///     The lease expires after 11 minutes, so an operation that exceeds that period can overlap another handoff.
	///     If the launched script never runs, the missed-events check can fail the abandoned handoff after its grace period.
	/// </remarks>
	/// <param name="orchestrationIds">The IDs of the events to run again.</param>
	/// <exception cref="InvalidOperationException">An event is not <see cref="EventState.Completed"/> or <see cref="EventState.Failed"/>, or its retry handoff is already in progress.</exception>
	public void RetryEventsInBackground(IEnumerable<Guid> orchestrationIds)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		var guards = new List<PhaseExecutionGuard>();
		try
		{
			foreach (Guid eventId in eventIds.Distinct().OrderBy(x => x))
			{
				if (!PhaseExecutionGuard.TryAcquireEvent(_api.Connection, TimeSpan.FromMinutes(10), message => _api.Logger?.Warning(message), eventId, out PhaseExecutionGuard guard))
				{
					throw new InvalidOperationException($"Event '{eventId}' is already being changed. Retry the operation.");
				}

				guards.Add(guard);
			}

			RetryEventsInBackgroundLocked(eventIds);
		}
		finally
		{
			foreach (PhaseExecutionGuard guard in guards)
			{
				guard.Dispose();
			}
		}
	}

	private void RetryEventsInBackgroundLocked(List<Guid> eventIds)
	{
		// The stored state decides, not the state of an object the caller read earlier.
		var events = _orchestrationEventRepository.GetEventsById(eventIds).ToList();
		ThrowIfNotRetryable(events);

		var claimed = new List<(OrchestrationEvent Saved, EventState PreviousState, string PreviousFailure)>();
		try
		{
			foreach (var ev in events)
			{
				var saved = _orchestrationEventRepository.UpdateIf(ev.ID, current =>
				{
					if (current.EventState != ev.EventState || current.FailureInfo != ev.FailureInfo || current.EventTime != ev.EventTime)
					{
						return false;
					}

					current.InternalSetState(EventState.Configuring);
					current.FailureInfo = null;
					return true;
				}) ?? throw new InvalidOperationException($"Event '{ev.ID}' changed before the retry handoff.");
				claimed.Add((saved, ev.EventState, ev.FailureInfo));
			}

			OrchestrationAutomationHelper.RetryEventsInBackground(_api.Connection, events.Select(x => x.ID).ToList());
		}
		catch (Exception handoffError)
		{
			var errors = new List<Exception> { handoffError };
			foreach (var claim in claimed)
			{
				try
				{
					_orchestrationEventRepository.UpdateIf(claim.Saved.ID, current =>
					{
						if (current.EventState != EventState.Configuring || current.LastModified != claim.Saved.LastModified)
						{
							return false;
						}

						current.InternalSetState(claim.PreviousState);
						current.FailureInfo = claim.PreviousFailure;
						return true;
					});
				}
				catch (Exception rollbackError)
				{
					errors.Add(rollbackError);
				}
			}

			if (errors.Count > 1)
			{
				throw new AggregateException("Background retry handoff and rollback failed.", errors);
			}

			throw;
		}
	}

	/// <inheritdoc cref="RetryEventsInBackground(IEnumerable{Guid})"/>
	/// <param name="orchestrationEvents">The events to run again.</param>
	public void RetryEventsInBackground(IEnumerable<OrchestrationEvent> orchestrationEvents)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		RetryEventsInBackground(orchestrationEvents.Select(x => x.ID));
	}

	/// <summary>
	///     Runs the retries that <see cref="RetryEventsInBackground(IEnumerable{Guid})"/> handed off. Called by the <see cref="Constants.OrchestrationRetryScriptName"/> script.
	///     Only events that are still <see cref="EventState.Configuring"/> are run; any other event was already handled and is skipped.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events that were handed off.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void ExecuteBackgroundRetries(IEnumerable<Guid> orchestrationIds, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		List<OrchestrationEventConfiguration> handedOff = GetEventConfigurationsById(eventIds)
			.Where(x => x.EventState == EventState.Configuring)
			.ToList();

		if (!handedOff.Any())
		{
			return;
		}

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-ExecuteBackgroundRetries")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings).RetryEventsNow(handedOff, performanceTracker);
		}
	}

	private List<OrchestrationEventConfiguration> GetRetryConfigurations(List<OrchestrationEvent> events)
	{
		List<OrchestrationEventConfiguration> configurations = events.OfType<OrchestrationEventConfiguration>().ToList();
		List<OrchestrationEvent> withoutConfiguration = events.Where(x => !(x is OrchestrationEventConfiguration)).ToList();

		if (withoutConfiguration.Any())
		{
			configurations.AddRange(GetEventsAsEventConfigurations(withoutConfiguration).Values);
		}

		return configurations;
	}

	/// <summary>
	///     Executes the given orchestration events asynchronously by launching the <see cref="Constants.OrchestrationScriptName"/> script as a fire-and-forget deferred task, so the caller is not blocked while the events run.
	///     Per-event failures are reported on the associated job.
	/// </summary>
	/// <param name="orchestrationEvents">The events to execute. They must already be persisted, as the launched script retrieves them by ID.</param>
	public void ExecuteEventsNowInBackground(IEnumerable<OrchestrationEvent> orchestrationEvents)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		ExecuteEventsNowInBackground(orchestrationEvents.Select(orchestrationEvent => orchestrationEvent.ID));
	}

	/// <summary>
	///     Executes the orchestration events with the given IDs asynchronously by launching the <see cref="Constants.OrchestrationScriptName"/> script as a fire-and-forget deferred task, so the caller is not blocked while the events run.
	///     Per-event failures are reported on the associated job.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events to execute. They must already be persisted, as the launched script retrieves them by ID.</param>
	public void ExecuteEventsNowInBackground(IEnumerable<Guid> orchestrationIds)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		var eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		// Resolve the events (this also validates against empty Guids) so we can clean up their scheduler tasks.
		List<OrchestrationEventConfiguration> orchestrationEvents = GetEventConfigurationsById(eventIds).ToList();

		// An event is only allowed to execute once, so any task that would run it again is removed.
		CreateSlidingWindowScheduler().DeleteEvents(orchestrationEvents);

		// An event that its scheduler task or an earlier hand-off already started is not launched a second time, nor is an
		// event that still references a task: only a due task keeps its events, and it executes them itself.
		List<OrchestrationEventConfiguration> eventsToLaunch = orchestrationEvents.Where(e => e.SchedulerReference == null && !(e.ActualStartTime >= e.EventTime)).ToList();

		// The launched script is deferred, so the events only reach the Configuring state once it actually starts. Record
		// the hand-off, so a caller that synchronizes again in the meantime does not launch them a second time. The
		// scheduled time keeps the event order consistent with events that are started by their due task.
		var requestTime = DateTimeOffset.UtcNow;
		foreach (OrchestrationEventConfiguration orchestrationEvent in eventsToLaunch)
		{
			orchestrationEvent.ActualStartTime = orchestrationEvent.EventTime ?? requestTime;
		}

		_orchestrationEventRepository.CreateOrUpdate(orchestrationEvents);

		if (eventsToLaunch.Any())
		{
			OrchestrationAutomationHelper.ExecuteEventsInBackground(_api.Connection, eventsToLaunch.Select(e => e.ID).ToList());
		}
	}

	/// <summary>
	///     Start asynchronous execution for an event, based on ID.
	/// </summary>
	/// <param name="orchestrationIds">The IDs of the events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
	public async Task ExecuteEventsNowAsync(IEnumerable<Guid> orchestrationIds, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationIds is null)
		{
			throw new ArgumentNullException(nameof(orchestrationIds));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		List<Guid> eventIds = orchestrationIds.ToList();
		if (!eventIds.Any())
		{
			return;
		}

		List<OrchestrationEventConfiguration> orchestrationEvents = GetEventConfigurationsById(eventIds).ToList();
		await ExecuteEventsNowAsync(orchestrationEvents, mediaOpsPlanHelper, settings);
	}

	/// <summary>
	///     Start asynchronous execution for a set of events.
	/// </summary>
	/// <param name="orchestrationEvents">The events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <param name="settings">Additional settings can be passed to override default orchestration settings.</param>
	/// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
	/// <exception cref="InvalidOperationException">An event failed after it was read. Other eligible events are still executed.</exception>
	public async Task ExecuteEventsNowAsync(IEnumerable<OrchestrationEventConfiguration> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper, OrchestrationSettings settings = null)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		using (PerformanceCollector collector = new(PerformanceLoggerFactory.Create("ORC-ExecuteEventsNowAsync")))
		using (PerformanceTracker performanceTracker = new(collector))
		{
			var eventExecutionHelper = new OrchestrationEventExecutionHelper(_api, mediaOpsPlanHelper, settings);

			List<OrchestrationEventConfiguration> events = orchestrationEvents.ToList();
			if (events.Count == 0)
			{
				return;
			}

			List<Guid> failedSinceRead = RemoveEventsFailedSinceRead(events);

			// An event is only allowed to execute once, so any task that would run it again is removed.
			CreateSlidingWindowScheduler().DeleteEvents(events);

			await eventExecutionHelper.ExecuteEventsNowAsync(events, performanceTracker);
			ThrowIfEventsFailedSinceRead(failedSinceRead);
		}
	}

	/// <summary>
	///     Start asynchronous execution for a set of events.
	/// </summary>
	/// <param name="orchestrationEvents">The events to execute.</param>
	/// <param name="mediaOpsPlanHelper">The MediaOps.PLAN helper.</param>
	/// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
	public async Task ExecuteEventsNowAsync(IEnumerable<OrchestrationEvent> orchestrationEvents, IMediaOpsPlanHelper mediaOpsPlanHelper)
	{
		if (orchestrationEvents is null)
		{
			throw new ArgumentNullException(nameof(orchestrationEvents));
		}

		if (mediaOpsPlanHelper is null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		Dictionary<Guid, OrchestrationEventConfiguration> eventConfigs = GetEventsAsEventConfigurations(orchestrationEvents);
		await ExecuteEventsNowAsync(eventConfigs.Values, mediaOpsPlanHelper);
	}

	/// <summary>
	/// Provides a subscription to orchestration events.
	/// </summary>
	/// <returns>A subscription to the orchestration events repository.</returns>
	public RepositorySubscription<OrchestrationEvent> SubscribeOnEvents()
	{
		return _orchestrationEventRepository.Subscribe();
	}

	/// <summary>
	/// Gets the phases of several orchestration events at once, ordered by node ID and then by the order of the phases in the script.
	/// Reads the phases of the requested events from the repository in one call.
	/// </summary>
	/// <param name="eventIds">The IDs of the events.</param>
	/// <returns>The phases per event ID. An event without phases has an empty list.</returns>
	public IReadOnlyDictionary<Guid, IReadOnlyList<OrchestrationEventPhase>> GetEventPhases(IEnumerable<Guid> eventIds)
	{
		return _nodePhasesRepository.GetEventPhases(eventIds);
	}

	/// <summary>
	/// Provides a subscription to the phases of all orchestration events.
	/// </summary>
	/// <returns>A subscription that reports the current phases of every node whose phases changed. It must be disposed when no longer needed.</returns>
	public OrchestrationEventPhasesSubscription SubscribeOnEventPhases()
	{
		return new OrchestrationEventPhasesSubscription(_nodePhasesRepository, null);
	}

	/// <summary>
	/// Provides a subscription to the phases of one orchestration event.
	/// </summary>
	/// <param name="eventId">The ID of the event.</param>
	/// <returns>A subscription that reports the current phases of every node of the event whose phases changed. It must be disposed when no longer needed.</returns>
	public OrchestrationEventPhasesSubscription SubscribeOnEventPhases(Guid eventId)
	{
		if (eventId == Guid.Empty)
		{
			throw new ArgumentException("The event ID cannot be empty.", nameof(eventId));
		}

		return new OrchestrationEventPhasesSubscription(_nodePhasesRepository, eventId);
	}

	/// <summary>
	/// Retrieve all events in the given time range.
	/// </summary>
	/// <param name="start">The start time.</param>
	/// <param name="end">The end time.</param>
	/// <returns>The set of events that are found between the given start and end time.</returns>
	public IEnumerable<OrchestrationEvent> GetAllOrchestrationEventsInTimeRange(DateTime start, DateTime end)
	{
		return _orchestrationEventRepository.GetOrchestrationEventsInTimeRange(start, end);
	}

	/// <summary>
	/// Generic method to get a set of events, using a provided filter. The filter can be built using the OrchestrationEventExposers class.
	/// </summary>
	/// <param name="filter">A filter (or combination of filters) to get a set of events.</param>
	/// <returns>A set of events, matching the provided filter information.</returns>
	public IEnumerable<OrchestrationEvent> ReadEvents(FilterElement<OrchestrationEvent> filter)
	{
		return _orchestrationEventRepository.Read(filter);
	}

	/// <summary>
	/// Reads the events matching the provided filter page by page. The filter can be built using the OrchestrationEventExposers class.
	/// </summary>
	/// <param name="filter">A filter (or combination of filters) to get a set of events.</param>
	/// <param name="pageSize">The maximum number of events per page.</param>
	/// <returns>The pages of events matching the provided filter.</returns>
	public IEnumerable<RepositoryPage<OrchestrationEvent>> ReadEventsPaged(FilterElement<OrchestrationEvent> filter, int pageSize = 500)
	{
		if (filter is null)
		{
			throw new ArgumentNullException(nameof(filter));
		}

		if (pageSize <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be greater than zero.");
		}

		return _orchestrationEventRepository.ReadPaged(filter, pageSize);
	}

	/// <summary>
	/// Generic method to get a set of event configurations, using a provided filter. The filter can be built using the OrchestrationEventExposers class.
	/// </summary>
	/// <param name="filter">A filter (or combination of filters) to get a set of event configurations.</param>
	/// <returns>A set of event configurations, matching the provided filter information.</returns>
	public IEnumerable<OrchestrationEventConfiguration> ReadEventConfigurations(FilterElement<OrchestrationEvent> filter)
	{
		var events = _orchestrationEventRepository.Read(filter);
		return GetEventsAsEventConfigurations(events).Values;
	}

	/// <summary>
	///     Saves a list of new or updated <see cref="OrchestrationEventConfiguration" /> objects to the DataMiner System.
	/// </summary>
	/// <param name="events">A list of configured or updated event configurations.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	internal void SaveEventConfigurations(IEnumerable<OrchestrationEventConfiguration> events, PerformanceTracker performanceTracker)
	{
		using (new PerformanceTracker(performanceTracker))
		{
			SaveEventConfigurations(events);
		}
	}

	internal void SaveEventConfigurations(IEnumerable<OrchestrationEventConfiguration> events)
	{
		List<Configuration> configsToDelete = [];
		List<Configuration> configsToWrite = [];

		IEnumerable<OrchestrationEventConfiguration> orchestrationEventConfigurations = events.ToList();
		foreach (OrchestrationEventConfiguration orchestrationEventConfiguration in orchestrationEventConfigurations)
		{
			if (orchestrationEventConfiguration.Configuration.IsEmpty())
			{
				orchestrationEventConfiguration.ConfigurationReference = null;
				configsToDelete.Add(orchestrationEventConfiguration.Configuration);
				continue;
			}

			orchestrationEventConfiguration.ConfigurationReference = orchestrationEventConfiguration.Configuration.ID;
			configsToWrite.Add(orchestrationEventConfiguration.Configuration);
		}

		if (configsToDelete.Any())
		{
			_configurationRepository.Delete(configsToDelete);
		}

		_configurationRepository.CreateOrUpdate(configsToWrite);

		_orchestrationEventRepository.CreateOrUpdate(orchestrationEventConfigurations);
	}

	private void DeleteOrchestrationEvents(IEnumerable<OrchestrationEvent> events)
	{
		IEnumerable<OrchestrationEvent> orchestrationEvents = events.ToList();
		IEnumerable<Guid> configurationsToDelete = orchestrationEvents.Where(e => e.ConfigurationReference.HasValue).Select(e => e.ConfigurationReference.Value.ID);

		CreateSlidingWindowScheduler().DeleteEvents(orchestrationEvents);

		_configurationRepository.Delete(_configurationRepository.Read(configurationsToDelete).Values);

		var resumeScheduler = new OrchestrationResumeScheduler(_api.Connection);
		foreach (OrchestrationNodePhases deletedPhases in _nodePhasesRepository.DeleteForEvents(orchestrationEvents.Select(e => e.ID)))
		{
			resumeScheduler.DeleteResumeTask(deletedPhases.ResumeSchedulerReference);
		}

		_orchestrationEventRepository.Delete(orchestrationEvents);
	}

	/// <summary>
	///     Delete a collection of <see cref="OrchestrationEvent" /> objects from the DataMiner system.
	/// </summary>
	/// <param name="eventIds">The events to be deleted.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	private void DeleteOrchestrationEvents(IEnumerable<Guid> eventIds, PerformanceTracker performanceTracker)
	{
		using (performanceTracker = new PerformanceTracker(performanceTracker))
		{
			ICollection<OrchestrationEvent> orchestrationEvents = _orchestrationEventRepository.Read(eventIds).Values;

			DeleteOrchestrationEvents(orchestrationEvents, performanceTracker);
		}
	}

	/// <summary>
	///     Delete a collection of <see cref="OrchestrationEvent" /> objects from the DataMiner system.
	/// </summary>
	/// <param name="events">The events to be deleted.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	private void DeleteOrchestrationEvents(IEnumerable<OrchestrationEvent> events, PerformanceTracker performanceTracker)
	{
		using (new PerformanceTracker(performanceTracker))
		{
			DeleteOrchestrationEvents(events);
		}
	}

	/// <summary>
	///     Convert a collection of <see cref="OrchestrationEvent" /> objects to <see cref="OrchestrationEventConfiguration" />
	///     objects by retrieving configuration data from DataMiner.
	/// </summary>
	/// <param name="events">The <see cref="OrchestrationEvent" /> objects to convert.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	/// <returns>A mapping of each event ID to the converted <see cref="OrchestrationEventConfiguration" /> object.</returns>
	/// <exception cref="ArgumentNullException">Events can not be null.</exception>
	private Dictionary<Guid, OrchestrationEventConfiguration> GetEventsAsEventConfigurations(IEnumerable<OrchestrationEvent> events, PerformanceTracker performanceTracker)
	{
		using (new PerformanceTracker(performanceTracker))
		{
			return GetEventsAsEventConfigurations(events);
		}
	}

	/// <summary>
	///     Convert a collection of <see cref="OrchestrationEvent" /> objects to <see cref="OrchestrationEventConfiguration" />
	///     objects by retrieving configuration data from DataMiner.
	/// </summary>
	/// <param name="events">The <see cref="OrchestrationEvent" /> objects to convert.</param>
	/// <returns>A mapping of each event ID to the converted <see cref="OrchestrationEventConfiguration" /> object.</returns>
	/// <exception cref="ArgumentNullException">Events can not be null.</exception>
	public Dictionary<Guid, OrchestrationEventConfiguration> GetEventsAsEventConfigurations(IEnumerable<OrchestrationEvent> events)
	{
		if (events == null)
		{
			throw new ArgumentNullException(nameof(events));
		}

		IEnumerable<OrchestrationEvent> orchestrationEvents = events.ToList();
		List<Guid> instancesToRetrieve = orchestrationEvents.Where(e => e.ConfigurationReference.HasValue).Select(e => e.ConfigurationReference.Value.ID).ToList();

		IDictionary<Guid, Configuration> configurationMapping = _configurationRepository.Read(instancesToRetrieve);

		return orchestrationEvents
			.ToDictionary(
				x => x.ID,
				x => x.ToOrchestrationEventConfiguration(configurationMapping.TryGetValue(x.ConfigurationReference.GetValueOrDefault(), out Configuration configuration)
					? configuration.DomInstance
					: new ConfigurationInstance()));
	}

	/// <summary>
	///     Saves a list of new or updated <see cref="OrchestrationEvent" /> objects to the DataMiner System.
	/// </summary>
	/// <param name="events">A list of configured or updated event configurations.</param>
	/// <param name="performanceTracker">Performance tracking object.</param>
	private void CreateOrUpdateEvents(IEnumerable<OrchestrationEvent> events, PerformanceTracker performanceTracker)
	{
		using (new PerformanceTracker(performanceTracker))
		{
			_orchestrationEventRepository.CreateOrUpdate(events);
		}
	}

	internal IEnumerable<OrchestrationEventConfiguration> GetEventConfigurationsById(IEnumerable<Guid> eventIds)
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

		IEnumerable<OrchestrationEvent> orchestrationEvents = _orchestrationEventRepository.GetEventsById(instanceIds);

		return GetEventsAsEventConfigurations(orchestrationEvents).Values;
	}
}