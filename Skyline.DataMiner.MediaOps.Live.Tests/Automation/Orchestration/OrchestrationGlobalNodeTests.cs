namespace Skyline.DataMiner.Solutions.MediaOps.Live.Tests.Automation.Orchestration
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Moq;
	using Newtonsoft.Json;

	using Skyline.DataMiner.Automation;
	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Live.UnitTesting;

	using OrchestrationScriptInput = Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Objects.OrchestrationScriptInput;

	[TestClass]
	public sealed class OrchestrationGlobalNodeTests
	{
		private const string NodeId = "node-a";

		[TestMethod]
		public void OrchestrateNode_NodeFails_ContinuesTheGlobalScriptAndLogsTheFailure()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Fail");
			var script = new GlobalScript(useTry: false);
			var engine = CreateEngine(simulation);

			var output = script.OnRequestScriptInfoRequest(engine, CreateGlobalRequest(ev.ID));

			Assert.IsFalse(output.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string error), error);
			Assert.IsTrue(script.ContinuedAfterNode);
			Mock.Get(engine).Verify(e => e.GenerateInformation(It.Is<string>(message => message.StartsWith("The orchestration of node 'Transport' failed: "))), Times.Once);
		}

		[TestMethod]
		public void OrchestrateNode_NodeSucceeds_ContinuesTheGlobalScript()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			var script = new GlobalScript(useTry: false);

			var output = script.OnRequestScriptInfoRequest(CreateEngine(simulation), CreateGlobalRequest(ev.ID));

			Assert.IsFalse(output.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string error), error);
			Assert.IsTrue(script.ContinuedAfterNode);
		}

		[TestMethod]
		public void TryOrchestrateNode_NodeFails_ReportsTheFailureWithoutFailingTheGlobalScript()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Fail");
			var script = new GlobalScript(useTry: true);

			var output = script.OnRequestScriptInfoRequest(CreateEngine(simulation), CreateGlobalRequest(ev.ID));

			Assert.IsFalse(output.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string error), error);
			Assert.IsTrue(script.ContinuedAfterNode);
			Assert.AreEqual(NodeOrchestrationState.Failed, script.Result.State);
			Assert.IsTrue(script.Result.IsFailed);
			Assert.AreEqual(NodeId, script.Result.NodeId);
			Assert.IsFalse(String.IsNullOrEmpty(script.Result.Message));
		}

		[TestMethod]
		public void TryOrchestrateNode_NodeWaitsOnAPhase_ReportsSuspendedInsteadOfCompleted()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = metadata =>
				metadata[OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey] == nameof(OrchestrationLevel.Node)
					? new Dictionary<string, string> { [OrchestrationScriptConstants.ScriptOutputSuspended] = "Resumes later." }
					: null;
			var script = new GlobalScript(useTry: true);

			script.OnRequestScriptInfoRequest(CreateEngine(simulation), CreateGlobalRequest(ev.ID));

			Assert.AreEqual(NodeOrchestrationState.Suspended, script.Result.State);
			Assert.IsTrue(script.Result.IsSuspended);
			Assert.IsFalse(script.Result.IsCompleted);
			Assert.AreEqual("Resumes later.", script.Result.Message);
		}

		[TestMethod]
		public void TryOrchestrateNode_NodeOwnedByAnotherExecution_ReportsSkippedInsteadOfFailed()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			simulation.Dms.Scripts.Single(x => x.Name == "Script_Success").OnOrchestrate = metadata =>
				metadata[OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey] == nameof(OrchestrationLevel.Node)
					? new Dictionary<string, string> { [OrchestrationScriptConstants.ScriptOutputSkipped] = "Already being executed." }
					: null;
			var script = new GlobalScript(useTry: true);

			script.OnRequestScriptInfoRequest(CreateEngine(simulation), CreateGlobalRequest(ev.ID));

			Assert.AreEqual(NodeOrchestrationState.Skipped, script.Result.State);
			Assert.IsFalse(script.Result.IsFailed);
			Assert.IsFalse(script.Result.IsCompleted);
			Assert.AreEqual("Already being executed.", script.Result.Message);
		}

		[TestMethod]
		public void TryOrchestrateNode_AllowsTheNodeScriptToSuspend()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			var script = new GlobalScript(useTry: true);

			script.OnRequestScriptInfoRequest(CreateEngine(simulation), CreateGlobalRequest(ev.ID));

			Assert.IsTrue(script.Result.IsCompleted);
			var metadata = GetNodeScriptMetadata(simulation);
			Assert.IsFalse(metadata.ContainsKey(OrchestrationScriptInternalInput.HoldWaitsMetadataKey));
			Assert.AreEqual(NodeId, metadata[OrchestrationScriptInternalInput.NodeIdMetadataKey]);
			Assert.AreEqual(nameof(OrchestrationLevel.Node), metadata[OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey]);
		}

		[TestMethod]
		public void GlobalPhases_ArePersistedVisibleAndResumed()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			int polls = 0;
			var script = new GlobalPhasedScript(() => ++polls == 1 ? PhaseStatus.InProgress() : PhaseStatus.Completed());
			var engine = CreateEngine(simulation);

			var firstOutput = script.OnRequestScriptInfoRequest(engine, CreateGlobalRequest(ev.ID));

			Assert.IsFalse(firstOutput.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string firstError), firstError);
			StringAssert.Contains(firstOutput.Data[OrchestrationScriptConstants.ScriptOutputSuspended], "resumes at");
			Assert.HasCount(1, simulation.Api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
			var persisted = simulation.Api.Orchestration.GetEventPhases(new[] { ev.ID })[ev.ID].Single();
			Assert.AreEqual(OrchestrationNodePhases.GlobalNodeId, persisted.NodeId);
			Assert.AreEqual(PhaseState.InProgress, persisted.State);

			var resumeOutput = script.OnRequestScriptInfoRequest(engine, CreateGlobalRequest(ev.ID, resume: true));

			Assert.IsFalse(resumeOutput.Data.TryGetValue(OrchestrationScriptConstants.ScriptOutputError, out string resumeError), resumeError);
			Assert.IsFalse(resumeOutput.Data.ContainsKey(OrchestrationScriptConstants.ScriptOutputSuspended));
			Assert.IsEmpty(simulation.Api.Orchestration.NodePhases.GetPendingResumes(ev.ID));
			var completed = simulation.Api.Orchestration.GetEventPhases(new[] { ev.ID })[ev.ID].Single();
			Assert.AreEqual(PhaseState.Completed, completed.State);
			Assert.AreEqual(2, polls);
		}

		[TestMethod]
		public void TryOrchestrateNode_OutsideTheGlobalScriptOfAnEvent_DoesNotRunTheNode()
		{
			var simulation = new MediaOpsLiveSimulation();
			var ev = SaveEvent(simulation.Api, "Script_Success");
			var script = new GlobalScript(useTry: true) { Node = ev.Configuration.NodeConfigurations.Single() };
			int executedBefore = simulation.Dms.ExecutedScripts.Count;

			script.ExecuteOrchestration(CreateEngine(simulation), false);

			Assert.AreEqual(NodeOrchestrationState.NotExecuted, script.Result.State);
			Assert.IsFalse(script.Result.IsCompleted);
			Assert.HasCount(executedBefore, simulation.Dms.ExecutedScripts);
		}

		[TestMethod]
		public void NodePhasesExecution_HoldingWaits_WaitsInProcessInsteadOfSchedulingAResume()
		{
			var simulation = new MediaOpsLiveSimulation();
			var jobInfoId = Guid.NewGuid();
			var eventId = Guid.NewGuid();
			var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
			var sleeps = new List<TimeSpan>();
			int polls = 0;
			var phases = new OrchestrationPhase[]
			{
				Phase.Execute("spin-up", _ => PhaseStatus.InProgress()).WithStatus(_ => polls++ < 2 ? PhaseStatus.InProgress() : PhaseStatus.Completed()),
				Phase.WaitFor("spin-up").PollEvery(TimeSpan.FromMinutes(1)),
				Phase.Execute("configure", _ => PhaseStatus.Completed()),
			};
			var store = new NodePhasesStatusStore(simulation.Api.Orchestration.NodePhases, jobInfoId, eventId, NodeId, phases, () => now);
			var scheduler = new OrchestrationResumeScheduler(simulation.Api.Connection, 123);

			var result = NodePhasesExecution.Run(
				phases,
				new OrchestrationPhaseContext(null),
				store,
				scheduler,
				eventId,
				resume: false,
				eventNodes: null,
				sleep: d => { sleeps.Add(d); now += d; },
				now: () => now,
				canSuspend: false);

			Assert.IsTrue(result.IsSuccess);
			Assert.IsFalse(result.IsSuspended);
			Assert.IsNotEmpty(sleeps);
			Assert.IsEmpty(simulation.Dms.GetAllDmsSchedulerTasks());
			Assert.IsNull(simulation.Api.Orchestration.NodePhases.GetNodePhases(eventId, NodeId).ResumeSchedulerReference);
		}

		private static IEngine CreateEngine(MediaOpsLiveSimulation simulation)
		{
			var engine = new Mock<IEngine>();
			engine.Setup(e => e.GetUserConnection()).Returns(simulation.Dms.CreateConnection());

			return engine.Object;
		}

		private static RequestScriptInfoInput CreateGlobalRequest(Guid eventId, bool resume = false)
		{
			var input = new OrchestrationScriptInput();
			input.Metadata[OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey] = nameof(OrchestrationLevel.Global);
			input.Metadata[OrchestrationScriptInternalInput.EventIdMetadataKey] = eventId.ToString();
			if (resume)
			{
				input.Metadata[OrchestrationScriptInternalInput.ResumeMetadataKey] = Boolean.TrueString;
			}

			return new RequestScriptInfoInput
			{
				Data = new Dictionary<string, string>
				{
					[OrchestrationScriptConstants.OrchestrationScriptActionRequestScriptInfoKey] = nameof(OrchestrationScriptAction.PerformOrchestration),
					[OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey] = JsonConvert.SerializeObject(input),
				},
			};
		}

		private static Dictionary<string, string> GetNodeScriptMetadata(MediaOpsLiveSimulation simulation)
		{
			var data = simulation.Dms.ExecutedScripts
				.Where(x => x.ScriptName == "Script_Success")
				.Select(x => x.CustomEntryPoint?.Parameters?.OfType<RequestScriptInfoInput>().FirstOrDefault()?.Data)
				.Single(x => x != null && x[OrchestrationScriptConstants.OrchestrationScriptActionRequestScriptInfoKey] == nameof(OrchestrationScriptAction.PerformOrchestration));

			return JsonConvert.DeserializeObject<OrchestrationScriptInput>(data[OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey]).Metadata;
		}

		private static OrchestrationEventConfiguration SaveEvent(MediaOpsLiveApi api, string nodeScript)
		{
			var ev = new OrchestrationEventConfiguration
			{
				EventTime = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
				EventState = EventState.Confirmed,
				EventType = EventType.Other,
				Name = "Global Event",
				GlobalOrchestrationScript = "Script_Success",
				Configuration =
				{
					NodeConfigurations =
					{
						new NodeConfiguration { NodeId = NodeId, NodeLabel = "Transport", OrchestrationScriptName = nodeScript },
					},
				},
			};

			var job = api.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(Guid.NewGuid().ToString());
			job.OrchestrationEvents.Add(ev);
			api.Orchestration.SaveOrchestrationJobConfiguration(job);

			return ev;
		}

		private sealed class GlobalScript : OrchestrationScript
		{
			private readonly bool _useTry;

			public GlobalScript(bool useTry)
			{
				_useTry = useTry;
			}

			public NodeConfiguration Node { get; set; }

			public NodeOrchestrationResult Result { get; private set; }

			public bool ContinuedAfterNode { get; private set; }

			public override void Orchestrate(IEngine engine)
			{
				NodeConfiguration node = Node ?? EventConfiguration.Configuration.NodeConfigurations.Single();

				if (_useTry)
				{
					Result = TryOrchestrateNode(node);
				}
				else
				{
					OrchestrateNode(node);
				}

				ContinuedAfterNode = true;
			}

			public override IEnumerable<IOrchestrationParameters> GetParameters() => Array.Empty<IOrchestrationParameters>();
		}

		private sealed class GlobalPhasedScript : OrchestrationScript
		{
			private readonly Func<PhaseStatus> _status;

			public GlobalPhasedScript(Func<PhaseStatus> status)
			{
				_status = status;
			}

			public override IEnumerable<OrchestrationPhase> GetPhases()
			{
				yield return Phase.Execute("global-work", _ => PhaseStatus.Completed()).WithStatus(_ => _status());
			}

			public override IEnumerable<IOrchestrationParameters> GetParameters() => Array.Empty<IOrchestrationParameters>();
		}
	}
}
