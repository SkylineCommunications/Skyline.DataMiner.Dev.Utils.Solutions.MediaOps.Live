namespace Skyline.DataMiner.Solutions.MediaOps.Live.Plan
{
	using System;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	using OrchestrationEvent = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration.OrchestrationEvent;

	public class MediaOpsPlanHelper : IMediaOpsPlanHelper, IPlanFailureReporter
	{
		public MediaOpsPlanHelper(IMediaOpsLiveApi liveApi)
		{
			LiveApi = liveApi ?? throw new ArgumentNullException(nameof(liveApi));

			PlanApi = liveApi.Connection.GetMediaOpsPlanApi();
		}

		internal IMediaOpsLiveApi LiveApi { get; }

		internal IMediaOpsPlanApi PlanApi { get; }

		public void UpdateJobState(OrchestrationEvent orchestrationEvent)
		{
			if (orchestrationEvent is null)
			{
				throw new ArgumentNullException(nameof(orchestrationEvent));
			}

			if (!PlanApi.IsInstalled())
			{
				return;
			}

			try
			{
				var jobInfo = orchestrationEvent.GetJobInfo(LiveApi)
					?? throw new InvalidOperationException("Orchestration event does not have associated job info.");

				PlanApi.Jobs.SetOrchestrationState(Guid.Parse(jobInfo.JobReference), CreateUpdateDetails(orchestrationEvent));
			}
			catch (Exception)
			{
				// No logic needed. Just needs to catch errors in case the events are not related to a PLAN job, which we do not know.
			}
		}

		PlanReportResult IPlanFailureReporter.ReportFailure(OrchestrationEvent orchestrationEvent)
		{
			if (orchestrationEvent is null)
			{
				throw new ArgumentNullException(nameof(orchestrationEvent));
			}

			if (orchestrationEvent.EventType == EventType.Other)
			{
				return PlanReportResult.NotApplicable("Events of type Other are not reported to MediaOps.PLAN.");
			}

			try
			{
				if (!PlanApi.IsInstalled())
				{
					return PlanReportResult.NotApplicable("MediaOps.PLAN is not installed.");
				}

				ApiObjectReference<OrchestrationJobInfo>? jobInfoReference = orchestrationEvent.JobInfoReference;
				if (!jobInfoReference.HasValue || jobInfoReference.Value == ApiObjectReference<OrchestrationJobInfo>.Empty)
				{
					return PlanReportResult.NotApplicable("The event is not part of a job.");
				}

				OrchestrationJobInfo jobInfo = orchestrationEvent.GetJobInfo(LiveApi);
				if (jobInfo == null)
				{
					return PlanReportResult.Retry($"The job information '{jobInfoReference?.ID}' of the event was not found.");
				}

				if (!Guid.TryParse(jobInfo.JobReference, out Guid jobId) || jobId == Guid.Empty)
				{
					return PlanReportResult.NotApplicable($"The job reference '{jobInfo.JobReference}' does not refer to a MediaOps.PLAN job.");
				}

				PlanApi.Jobs.SetOrchestrationState(jobId, CreateUpdateDetails(orchestrationEvent));
				return PlanReportResult.Delivered();
			}
			catch (Exception exception)
			{
				return PlanReportResult.Retry(exception.Message);
			}
		}

		private OrchestrationUpdateDetails CreateUpdateDetails(OrchestrationEvent orchestrationEvent)
		{
			OrchestrationEventState eventState = orchestrationEvent.EventState == EventState.Failed || !String.IsNullOrEmpty(orchestrationEvent.FailureInfo)
				? OrchestrationEventState.Failed
				: OrchestrationEventState.Succeeded;

			return new OrchestrationUpdateDetails()
			{
				Event = ConvertEventType(orchestrationEvent.EventType),
				EventState = eventState,
				Message = orchestrationEvent.FailureInfo,
			};
		}

		private OrchestrationEventType ConvertEventType(EventType eventType)
		{
			switch (eventType)
			{
				case EventType.PostrollStart:
				case EventType.Stop:
					return OrchestrationEventType.PostrollStart;

				case EventType.PrerollStart:
				case EventType.Start:
					return OrchestrationEventType.PrerollStart;

				case EventType.PostrollStop:
					return OrchestrationEventType.PostrollStop;

				case EventType.PrerollStop:
					return OrchestrationEventType.PrerollStop;

				default:
					throw new NotSupportedException("Event type cannot be translated to PLAN job event");
			}
		}
	}
}
