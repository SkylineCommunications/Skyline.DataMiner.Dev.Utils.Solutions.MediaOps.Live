namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration;

using System;

using Skyline.DataMiner.Solutions.MediaOps.Live.API;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;

/// <summary>Provides the original missed-events check for scripts compiled against its void signature.</summary>
public abstract class MissedOrchestrationChecker
{
	private protected readonly OrchestrationEventRepository _orchestrationEventRepository;

	internal MissedOrchestrationChecker(MediaOpsLiveApi api)
	{
		_orchestrationEventRepository = new OrchestrationEventRepository(api);
	}

	// CLR member lookup includes the return type and searches base types. Existing binaries resolve
	// this method; source compiled against OrchestrationHelper binds to its result-returning method.
	/// <summary>Fails missed orchestration events and delivers due PLAN notifications.</summary>
	public void FailMissedScheduledEvents(IMediaOpsPlanHelper mediaOpsPlanHelper)
		=> RunMissedEventsCheck(mediaOpsPlanHelper);

	internal MissedOrchestrationCheckResult RunMissedEventsCheck(IMediaOpsPlanHelper mediaOpsPlanHelper)
	{
		if (mediaOpsPlanHelper == null)
		{
			throw new ArgumentNullException(nameof(mediaOpsPlanHelper));
		}

		var now = DateTimeOffset.UtcNow;
		var cleanup = new OrchestrationCleanup(_orchestrationEventRepository);
		cleanup.FailMissedInitialEvents(now, mediaOpsPlanHelper, deferDelivery: true);
		var rearmError = cleanup.FailMissedResumes(now, mediaOpsPlanHelper, deferDelivery: true);
		cleanup.FailInterruptedExecutions(now);
		var result = new PlanFailureNotifier(_orchestrationEventRepository, mediaOpsPlanHelper).DeliverDue(now);
		return rearmError == null ? result : throw rearmError;
	}
}
