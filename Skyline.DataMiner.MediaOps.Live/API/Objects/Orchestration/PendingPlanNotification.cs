namespace Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration
{
	using System;

	/// <summary>
	/// A recorded orchestration failure that has not yet been confirmed as delivered to MediaOps.PLAN.
	/// </summary>
	public sealed class PendingPlanNotification
	{
		internal PendingPlanNotification(Guid eventId, string occurrence, DateTimeOffset? created, DateTimeOffset? nextAttempt, int attempts, string lastError)
		{
			EventId = eventId;
			Occurrence = occurrence;
			Created = created;
			NextAttempt = nextAttempt;
			Attempts = attempts;
			LastError = lastError;
		}

		/// <summary>
		/// Gets the ID of the failed orchestration event.
		/// </summary>
		public Guid EventId { get; }

		/// <summary>
		/// Gets the identity of the recorded failure. A new failure of the same event gets a new identity.
		/// </summary>
		public string Occurrence { get; }

		/// <summary>
		/// Gets the moment the failure was recorded.
		/// </summary>
		public DateTimeOffset? Created { get; }

		/// <summary>
		/// Gets the moment delivery is attempted again.
		/// </summary>
		public DateTimeOffset? NextAttempt { get; }

		/// <summary>
		/// Gets the number of delivery attempts that did not succeed.
		/// </summary>
		public int Attempts { get; }

		/// <summary>
		/// Gets the reason the last delivery attempt did not succeed.
		/// </summary>
		public string LastError { get; }
	}
}
