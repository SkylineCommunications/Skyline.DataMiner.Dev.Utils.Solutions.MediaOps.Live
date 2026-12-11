namespace Skyline.DataMiner.Solutions.MediaOps.Live.Plan
{
	using System;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;

	internal enum PlanReportOutcome
	{
		/// <summary>
		/// MediaOps.PLAN confirmed that it stored the failure.
		/// </summary>
		Delivered,

		/// <summary>
		/// The event positively does not belong to a MediaOps.PLAN job, so there is nothing to deliver.
		/// </summary>
		NotApplicable,

		/// <summary>
		/// Delivery did not succeed and must be attempted again.
		/// </summary>
		Retry,
	}

	/// <summary>
	/// Reports a failed orchestration event to MediaOps.PLAN and tells whether that succeeded,
	/// unlike <see cref="IMediaOpsPlanHelper.UpdateJobState"/>, which can suppress errors.
	/// </summary>
	internal interface IPlanFailureReporter
	{
		PlanReportResult ReportFailure(OrchestrationEvent orchestrationEvent);
	}

	internal sealed class PlanReportResult
	{
		private PlanReportResult(PlanReportOutcome outcome, string message)
		{
			Outcome = outcome;
			Message = message;
		}

		internal PlanReportOutcome Outcome { get; }

		internal string Message { get; }

		internal static PlanReportResult Delivered()
		{
			return new PlanReportResult(PlanReportOutcome.Delivered, null);
		}

		internal static PlanReportResult NotApplicable(string reason)
		{
			return new PlanReportResult(PlanReportOutcome.NotApplicable, reason);
		}

		internal static PlanReportResult Retry(string reason)
		{
			return new PlanReportResult(PlanReportOutcome.Retry, String.IsNullOrWhiteSpace(reason) ? "Unknown error." : reason);
		}
	}
}
