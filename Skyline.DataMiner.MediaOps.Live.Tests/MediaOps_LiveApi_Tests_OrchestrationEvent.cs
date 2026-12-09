namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tests;

using Skyline.DataMiner.Net.Messages.SLDataGateway;
using Skyline.DataMiner.Solutions.MediaOps.Live.API;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Repositories.Orchestration;
using Skyline.DataMiner.Solutions.MediaOps.Live.GQI.Metrics;
using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting;

[TestClass]
public class MediaOps_LiveApi_Tests_OrchestrationEvent
{
	[TestMethod]
	public void MediaOps_Live_Api_Tests_OrchestrationEvent_BlockInternalEventStates()
	{
		OrchestrationEvent ev = new()
		{
			EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
			EventType = EventType.Other,
			Name = "Test Event",
		};

		Action setConfiguring = () => ev.EventState = EventState.Configuring;
		Action setFailed = () => ev.EventState = EventState.Failed;
		Action setCompleted= () => ev.EventState = EventState.Completed;

		Assert.Throws<ArgumentException>(setConfiguring, "Event state Configuring can not be applied.");
		Assert.Throws<ArgumentException>(setFailed, "Event state Failed can not be applied.");
		Assert.Throws<ArgumentException>(setCompleted, "Event state Completed can not be applied.");
	}

	[TestMethod]
	public void MediaOps_Live_Api_Tests_OrchestrationEvent_EventToEventConfiguration()
	{
		MediaOpsLiveApi api = new MediaOpsLiveApiMock();

		var job = api.Orchestration.GetOrCreateNewOrchestrationJob("dd2cd5f2-ee7d-42b8-9b96-1e562d472b63");

		var ev = job.OrchestrationEvents.First();
		var convertedEvents = api.Orchestration.GetEventsAsEventConfigurations(new List<OrchestrationEvent> { ev });
		var eventConfiguration = convertedEvents[ev.ID];

		Assert.AreEqual(ev.ConfigurationReference, eventConfiguration.Configuration.ID);
	}

	[TestMethod]
	public void MediaOps_Live_Api_Tests_OrchestrationEvent_ReadEventsPaged()
	{
		MediaOpsLiveApi api = new MediaOpsLiveApiMock();

		const string eventName = "Paged Test Event";

		var job = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
		for (int i = 0; i < 5; i++)
		{
			job.OrchestrationEvents.Add(new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventType = EventType.Other,
				Name = eventName,
			});
		}

		api.Orchestration.SaveOrchestrationJob(job);

		var filter = OrchestrationEventExposers.Name.Equal(eventName);

		var pages = api.Orchestration.ReadEventsPaged(filter, pageSize: 2).ToList();

		Assert.HasCount(3, pages);
		Assert.IsTrue(pages.Take(2).All(p => p.HasNextPage));
		Assert.IsFalse(pages.Last().HasNextPage);

		var pagedIds = pages.SelectMany(p => p).Select(e => e.ID).OrderBy(id => id).ToList();
		var expectedIds = api.Orchestration.ReadEvents(filter).Select(e => e.ID).OrderBy(id => id).ToList();

		Assert.HasCount(5, pagedIds);
		CollectionAssert.AreEqual(expectedIds, pagedIds);
	}

	[TestMethod]
	public void MediaOps_Live_Api_Tests_OrchestrationEvent_ReadEventsPaged_FirstPageOnlyRetrievesOnePage()
	{
		var simulation = new MediaOpsLiveSimulation();
		var connection = new ConnectionInterceptor(simulation.Dms.CreateConnection());
		var api = simulation.Api;

		const string eventName = "Paged Test Event";

		var job = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
		for (int i = 0; i < 5; i++)
		{
			job.OrchestrationEvents.Add(new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventType = EventType.Other,
				Name = eventName,
			});
		}

		api.Orchestration.SaveOrchestrationJob(job);

		var measured = new MediaOpsLiveApi(connection);
		using (var metrics = new ConnectionMetrics(connection))
		{
			var firstPage = measured.Orchestration.ReadEventsPaged(OrchestrationEventExposers.Name.Equal(eventName), pageSize: 2).First();

			Assert.HasCount(2, firstPage);
			Assert.IsTrue(firstPage.HasNextPage);
			Assert.AreEqual(1UL, metrics.NumberOfDomRequests);
			Assert.AreEqual(2UL, metrics.NumberOfDomInstancesRetrieved);
		}
	}

	[TestMethod]
	public void MediaOps_Live_Api_Tests_OrchestrationEvent_ReadEventsPaged_InvalidArguments()
	{
		MediaOpsLiveApi api = new MediaOpsLiveApiMock();

		Assert.Throws<ArgumentNullException>(() => api.Orchestration.ReadEventsPaged(null));
		Assert.Throws<ArgumentOutOfRangeException>(() => api.Orchestration.ReadEventsPaged(OrchestrationEventExposers.Name.Equal("x"), 0));
	}

	[TestMethod]
	public void GetOverdueConfirmedCandidates_FiltersAtStorageAndReadsBoundedPages()
	{
		var simulation = new MediaOpsLiveSimulation();
		var connection = new ConnectionInterceptor(simulation.Dms.CreateConnection());
		var api = simulation.Api;
		var repository = new OrchestrationEventRepository(api);
		var cutoff = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
		var cases = new[]
		{
			(cutoff.AddYears(-1), EventState.Confirmed),
			(cutoff.AddMinutes(-1), EventState.Confirmed),
			(cutoff.AddSeconds(-1), EventState.Confirmed),
			(cutoff, EventState.Confirmed),
			(cutoff.AddSeconds(1), EventState.Confirmed),
			(cutoff.AddMinutes(-1), EventState.Draft),
			(cutoff.AddMinutes(-1), EventState.Configuring),
			(cutoff.AddMinutes(-1), EventState.Completed),
			(cutoff.AddMinutes(-1), EventState.Failed),
			(cutoff.AddMinutes(-1), EventState.Cancelled),
		};
		var job = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
		foreach (var item in cases)
		{
			job.OrchestrationEvents.Add(new OrchestrationEvent
			{
				EventTime = DateTimeOffset.UtcNow.AddHours(1),
				EventState = EventState.Draft,
				EventType = EventType.Other,
				Name = Guid.NewGuid().ToString(),
			});
		}

		api.Orchestration.SaveOrchestrationJob(job);
		for (int i = 0; i < cases.Length; i++)
		{
			job.OrchestrationEvents[i].EventTime = cases[i].Item1;
			job.OrchestrationEvents[i].InternalSetState(cases[i].Item2);
		}

		repository.CreateOrUpdate(job.OrchestrationEvents);
		var otherJob = api.Orchestration.GetOrCreateNewOrchestrationJob(Guid.NewGuid().ToString());
		var otherEvent = new OrchestrationEvent
		{
			EventTime = DateTimeOffset.UtcNow.AddHours(1),
			EventState = EventState.Draft,
			EventType = EventType.Other,
			Name = "Another job",
		};
		otherJob.OrchestrationEvents.Add(otherEvent);
		api.Orchestration.SaveOrchestrationJob(otherJob);
		otherEvent.EventTime = cutoff.AddDays(-30);
		otherEvent.InternalSetState(EventState.Confirmed);
		repository.CreateOrUpdate(otherEvent);

		repository = new OrchestrationEventRepository(new MediaOpsLiveApi(connection));
		using (var metrics = new ConnectionMetrics(connection))
		{
			var firstPage = repository.GetOverdueConfirmedCandidates(cutoff, 2).First();
			Assert.HasCount(2, firstPage);
			Assert.IsTrue(firstPage.HasNextPage);
			Assert.AreEqual(1UL, metrics.NumberOfDomRequests);
			Assert.AreEqual(2UL, metrics.NumberOfDomInstancesRetrieved);
		}

		var pages = repository.GetOverdueConfirmedCandidates(cutoff, 2).ToList();
		Assert.HasCount(2, pages);
		Assert.IsFalse(pages.Last().HasNextPage);
		CollectionAssert.AreEquivalent(
			job.OrchestrationEvents.Take(3).Select(e => e.ID).Concat(new[] { otherEvent.ID }).ToList(),
			pages.SelectMany(page => page).Select(e => e.ID).ToList());
		Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => repository.GetOverdueConfirmedCandidates(cutoff, 0));
	}
}