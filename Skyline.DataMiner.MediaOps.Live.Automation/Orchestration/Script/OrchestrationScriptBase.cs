namespace Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using Newtonsoft.Json;
	using Skyline.DataMiner.Automation;
	using Skyline.DataMiner.Core.DataMinerSystem.Automation;
	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Automation;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Profiles;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Mvc.Dialogs;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Mvc.DisplayTypes;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Phases;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Tools;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Scheduling;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Inputs;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.ScriptHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Plan;
	using Skyline.DataMiner.Utils.InteractiveAutomationScript;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Loggers;
	using Connection = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration.Connection;
	using DropdownParameterDisplayInfo = Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Mvc.DisplayTypes.DropdownParameterDisplayInfo;
	using GroupPresetOption = Skyline.DataMiner.Utils.InteractiveAutomationScript.Option<Mvc.DisplayTypes.PresetGroupDisplayInfo.PresetInfo>;
	using NumericParameterDisplayInfo = Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Mvc.DisplayTypes.NumericParameterDisplayInfo;
	using Parameter = Skyline.DataMiner.Net.Profiles.Parameter;
	using PresetGroupDisplayInfo = Skyline.DataMiner.Solutions.MediaOps.Live.Automation.Orchestration.Script.Mvc.DisplayTypes.PresetGroupDisplayInfo;
	using ValueOption = Skyline.DataMiner.Utils.InteractiveAutomationScript.Option<object>;

	/// <summary>
	/// Shared logic of <see cref="OrchestrationScript"/> and <see cref="DynamicOrchestrationScript"/>. Derive from one of those instead.
	/// </summary>
	public abstract class OrchestrationScriptBase
	{
		private enum OrchestrationScriptContext
		{
			Standalone,
			Event,
		}

		private List<ParameterInfo> _parameterInfos;
		private Dictionary<string, string> _metadata = new Dictionary<string, string>();
		private OrchestrationScriptContext _context = OrchestrationScriptContext.Standalone;
		private OrchestrationLevel _orchestrationLevel = OrchestrationLevel.Unknown;

		private Lazy<OrchestrationEventConfiguration> _eventConfiguration;
		private RequestScriptInfoOutput _returnResult;

		private IEngine _engine;

		// Set when the phases ended on a long wait that continues in a scheduled resume.
		private DateTimeOffset? _suspendedUntil;

		internal OrchestrationScriptBase()
		{
		}

		public OrchestrationEventConfiguration EventConfiguration => _eventConfiguration?.Value;

		internal List<ParameterInfo> ParameterInfos => _parameterInfos;

		public virtual DmsServiceId SetupService(IEngine engine)
		{
			return default(DmsServiceId);
		}

		public virtual void TearDownService(IEngine engine)
		{
			// No base logic.
		}

		/// <summary>
		/// Gets the ordered phases of this script. When phases are defined, they are executed instead of <c>Orchestrate</c>.
		/// The set of phases must be fixed: it cannot depend on the input values.
		/// </summary>
		/// <returns>The phases, or none to execute <c>Orchestrate</c> instead.</returns>
		public virtual IEnumerable<OrchestrationPhase> GetPhases()
		{
			return Enumerable.Empty<OrchestrationPhase>();
		}

		public DmsServiceId GetEventMonitoringService()
		{
			var api = _engine.GetMediaOpsLiveApi();
			var eventJobInfo = EventConfiguration.GetJobInfo(api);

			if (eventJobInfo == null)
			{
				return default;
			}

			return eventJobInfo.MonitoringService;
		}

		[AutomationEntryPoint(AutomationEntryPointType.Types.OnRequestScriptInfo)]
		public RequestScriptInfoOutput OnRequestScriptInfoRequest(IEngine engine, RequestScriptInfoInput inputData)
		{
			try
			{
				_engine = engine ?? throw new ArgumentNullException(nameof(engine));
				_eventConfiguration = new Lazy<OrchestrationEventConfiguration>(() => LoadEventFromMetaData(engine));
				_context = OrchestrationScriptContext.Event;

				return new RequestScriptInfoOutput
				{
					Data = HandleRequestInfoEntryPoint(inputData.Data),
				};
			}
			catch (PhaseExecutionInProgressException e)
			{
				return new RequestScriptInfoOutput
				{
					Data = new Dictionary<string, string> { { OrchestrationScriptConstants.ScriptOutputSkipped, e.Message } },
				};
			}
			catch (Exception e)
			{
				return new RequestScriptInfoOutput
				{
					Data = new Dictionary<string, string> { { OrchestrationScriptConstants.ScriptOutputError, DescribeError(e) } },
				};
			}
		}

		/// <summary>
		/// The script entry point.
		/// </summary>
		/// <param name="engine">Link with SLAutomation process.</param>
		public void Run(IEngine engine)
		{
			try
			{
				RunSafe(engine);
			}
			catch (ScriptAbortException)
			{
				// Catch normal abort exceptions (engine.ExitFail or engine.ExitSuccess)
				throw; // Comment if it should be treated as a normal exit of the script.
			}
			catch (ScriptForceAbortException)
			{
				// Catch forced abort exceptions, caused via external maintenance messages.
				throw;
			}
			catch (ScriptTimeoutException)
			{
				// Catch timeout exceptions for when a script has been running for too long.
				throw;
			}
			catch (InteractiveUserDetachedException)
			{
				// Catch a user detaching from the interactive script by closing the window.
				// Only applicable for interactive scripts, can be removed for non-interactive scripts.
				throw;
			}
			catch (Exception e)
			{
				engine.ExitFail("Run|Something went wrong: " + DescribeError(e));
			}
		}

		// A failed phase is an expected outcome with a reason for the operator, not a defect to debug.
		private static string DescribeError(Exception e)
		{
			return e is OrchestrationPhaseFailedException || e is OrchestrationConnectionFailedException || e is ScriptTimeoutException
				? e.Message
				: e.ToString();
		}

		public bool TryGetMetadataValue(string metadataParam, out string metadataValue)
		{
			return _metadata.TryGetValue(metadataParam, out metadataValue);
		}

		public bool TryGetNodeConfiguration(string nodeLabel, out NodeConfiguration nodeConfiguration)
		{
			if (_context != OrchestrationScriptContext.Event)
			{
				nodeConfiguration = null;
				return false;
			}

			if (EventConfiguration?.Configuration == null)
			{
				throw new InvalidOperationException("No event configuration was found");
			}

			nodeConfiguration = EventConfiguration.Configuration.NodeConfigurations.FirstOrDefault(nc => nc.NodeLabel == nodeLabel);

			return nodeConfiguration != null;
		}

		/// <summary>
		/// Runs the orchestration script of a node. Only has effect in the global script of an event.
		/// The outcome of the node does not stop the global script: it continues when the node failed, was skipped or still waits on a phase.
		/// Use <see cref="TryOrchestrateNode"/> to act on the outcome.
		/// </summary>
		/// <param name="nodeConfig">The node to orchestrate.</param>
		public void OrchestrateNode(NodeConfiguration nodeConfig)
		{
			NodeOrchestrationResult result = TryOrchestrateNode(nodeConfig);
			if (result.IsFailed)
			{
				_engine?.GenerateInformation($"The orchestration of node {DescribeNode(nodeConfig)} failed: {result.Message}");
			}
		}

		/// <summary>
		/// Runs the orchestration script of a node and reports its outcome. Only has effect in the global script of an event.
		/// A long phase wait of the node is scheduled, so the global script can continue with other nodes;
		/// the node is then reported as <see cref="NodeOrchestrationState.Suspended"/>, not as done.
		/// </summary>
		/// <param name="nodeConfig">The node to orchestrate.</param>
		/// <returns>The outcome of the orchestration of the node.</returns>
		public NodeOrchestrationResult TryOrchestrateNode(NodeConfiguration nodeConfig)
		{
			if (!IsGlobalScriptOfEvent)
			{
				return NodeOrchestrationResult.NotExecuted(nodeConfig?.NodeId);
			}

			if (nodeConfig == null)
			{
				throw new ArgumentNullException(nameof(nodeConfig));
			}

			if (String.IsNullOrEmpty(nodeConfig.OrchestrationScriptName))
			{
				return NodeOrchestrationResult.NotExecuted(nodeConfig.NodeId);
			}

			IEnumerable<OrchestrationScriptArgument> addedInputParams = new OrchestrationScriptInternalInput(EventConfiguration.ID, OrchestrationLevel.Node, nodeConfig.NodeId).ToMetadataArguments();

			OrchestrationScriptResult result = OrchestrationEventExecutionHelper.ExecuteOrchestrationScript(
				_engine.GetUserConnection(),
				nodeConfig.OrchestrationScriptName,
				nodeConfig.OrchestrationScriptArguments.Union(addedInputParams).ToList(),
				nodeConfig.Profile);

			string message = String.Join("\n", result.ErrorMessages ?? Enumerable.Empty<string>());

			if (result.HadError)
			{
				return NodeOrchestrationResult.Failed(nodeConfig.NodeId, String.IsNullOrWhiteSpace(message) ? "The orchestration script of the node failed." : message);
			}

			if (result.IsSkipped)
			{
				return NodeOrchestrationResult.Skipped(nodeConfig.NodeId, message);
			}

			return result.IsSuspended
				? NodeOrchestrationResult.Suspended(nodeConfig.NodeId, result.SuspensionInfo)
				: NodeOrchestrationResult.Completed(nodeConfig.NodeId);
		}

		private static string DescribeNode(NodeConfiguration nodeConfig)
		{
			return !String.IsNullOrWhiteSpace(nodeConfig.NodeLabel) ? $"'{nodeConfig.NodeLabel}'" : $"'{nodeConfig.NodeId}'";
		}

		/// <summary>
		/// Orchestrates all connections for the event. Based on event type, this will be a connect or disconnect operation.
		/// </summary>
		/// <param name="timeoutSeconds">Optional argument to override timeout (default 60 seconds).</param>
		public void OrchestrateAllConnections(int timeoutSeconds = 60)
		{
			if (!IsGlobalScriptOfEvent)
			{
				return;
			}

			IPerformanceLogger performanceLogger = PerformanceLoggerFactory.Create("ORC-OrchestrateAllConnections");

			using (PerformanceCollector collector = new PerformanceCollector(performanceLogger))
			using (PerformanceTracker performanceTracker = new PerformanceTracker(collector))
			{
				if (!EventConfiguration.HasConnections)
				{
					return;
				}

				CreateExecutionHelper(timeoutSeconds).ExecuteConnections(EventConfiguration, performanceTracker);
			}
		}

		/// <summary>
		/// Orchestrates a single connection of the event and waits until it is done, so connections can be made in a chosen order,
		/// for example from the source to the destination of a chain. Based on the event type, this connects or disconnects.
		/// Only has effect in the global script of an event.
		/// </summary>
		/// <param name="connection">A connection of <see cref="EventConfiguration"/>.</param>
		/// <param name="timeoutSeconds">Optional argument to override timeout (default 60 seconds).</param>
		/// <exception cref="OrchestrationConnectionFailedException">The connection could not be made.</exception>
		public void OrchestrateConnection(Connection connection, int timeoutSeconds = 60)
		{
			if (connection == null)
			{
				throw new ArgumentNullException(nameof(connection));
			}

			if (!IsGlobalScriptOfEvent)
			{
				return;
			}

			IPerformanceLogger performanceLogger = PerformanceLoggerFactory.Create("ORC-OrchestrateConnection");

			using (PerformanceCollector collector = new PerformanceCollector(performanceLogger))
			using (PerformanceTracker performanceTracker = new PerformanceTracker(collector))
			{
				IReadOnlyList<string> failures = CreateExecutionHelper(timeoutSeconds).ExecuteConnections(EventConfiguration, new List<Connection> { connection }, performanceTracker);

				if (failures.Count > 0)
				{
					throw new OrchestrationConnectionFailedException(connection, String.Join("\n", failures));
				}
			}
		}

		private bool IsGlobalScriptOfEvent => _context == OrchestrationScriptContext.Event && _orchestrationLevel == OrchestrationLevel.Global;

		private OrchestrationEventExecutionHelper CreateExecutionHelper(int timeoutSeconds)
		{
			var api = new EngineMediaOpsLiveApi(_engine);
			var planHelper = api.GetMediaOpsPlanHelper();

			return new OrchestrationEventExecutionHelper(api, planHelper, new OrchestrationSettings { Timeout = TimeSpan.FromSeconds(timeoutSeconds) });
		}

		internal abstract IEnumerable<IOrchestrationParameters> GetProfileParameters();

		internal abstract OrchestrationInputDefinition EvaluateInputs(IEngine engine, OrchestrationInputValues providedValues);

		internal abstract void ExecuteOrchestration(IEngine engine, bool askMissingValues);

		/// <summary>
		/// Executes the phases of this script, if it defines any.
		/// </summary>
		/// <param name="engine">Link with SLAutomation process.</param>
		/// <returns><see langword="false"/> when the script defines no phases.</returns>
		internal bool TryExecutePhases(IEngine engine)
		{
			List<OrchestrationPhase> phases = GetPhases()?.ToList();
			if (phases == null || phases.Count == 0)
			{
				return false;
			}

			PhaseRunResult result = RunPhases(engine, phases);
			if (!result.IsSuccess)
			{
				throw new OrchestrationPhaseFailedException(result.FailureMessage);
			}

			_suspendedUntil = result.IsSuspended ? result.ResumeTime : null;

			return true;
		}

		internal InvalidOperationException CreateNothingToOrchestrateException()
		{
			return new InvalidOperationException($"Orchestration script '{GetType().Name}' must either override Orchestrate or define phases in {nameof(GetPhases)}.");
		}

		private PhaseRunResult RunPhases(IEngine engine, IReadOnlyCollection<OrchestrationPhase> phases)
		{
			if (TryGetNodeScope(out Guid jobInfoId, out Guid eventId, out string nodeId))
			{
				return RunNodePhases(engine, phases, jobInfoId, eventId, nodeId);
			}

			if (IsGlobalScriptOfEvent && EventConfiguration?.JobInfoReference != null)
			{
				return RunGlobalPhases(engine, phases);
			}

			var standaloneContext = new OrchestrationPhaseContext(
				engine,
				new OrchestrationJobContext(LoadJobInfo(engine)),
				new OrchestrationNodeContext(null, null, CreateValuesOutsideOfANode(engine)),
				orchestrationEvent: _context == OrchestrationScriptContext.Event ? OrchestrationEventContext.From(EventConfiguration) : null);
			return new PhaseRunner(phases, standaloneContext, new InMemoryPhaseStatusStore()).Run();
		}

		private PhaseRunResult RunNodePhases(IEngine engine, IReadOnlyCollection<OrchestrationPhase> phases, Guid jobInfoId, Guid eventId, string nodeId)
		{
			if (!PhaseExecutionGuard.TryAcquire(engine.GetUserConnection(), engine.Timeout, engine.GenerateInformation, jobInfoId, eventId, nodeId, out PhaseExecutionGuard guard))
			{
				throw new PhaseExecutionInProgressException($"The phases of node '{nodeId}' are already being executed for this event by another execution. This execution was stopped.");
			}

			using (guard)
			{
				var orchestration = engine.GetMediaOpsLiveApi().Orchestration;
				IList<NodeConfiguration> nodes = EventConfiguration.Configuration?.NodeConfigurations;

				// The statuses are loaded only after taking ownership, so they include what the previous owner recorded.
				var store = new NodePhasesStatusStore(orchestration.NodePhases, jobInfoId, eventId, nodeId, phases);
				var resumeScheduler = new OrchestrationResumeScheduler(engine.GetUserConnection());
				var eventNodes = new StoredEventNodes(orchestration.NodePhases, eventId, nodeId, nodes, () => LoadJobNodes(engine));
				NodeConfiguration node = nodes?.FirstOrDefault(x => x.NodeId == nodeId);

				var context = new OrchestrationPhaseContext(
					engine,
					new OrchestrationJobContext(LoadJobInfo(engine)),
					new OrchestrationNodeContext(nodeId, node?.NodeLabel, OrchestrationNodeValues.Create(orchestration.NodeContextValues, jobInfoId, nodeId, eventNodes), node?.OrchestrationScriptName),
					OrchestrationEventContext.From(EventConfiguration));

				return NodePhasesExecution.Run(phases, context, store, resumeScheduler, eventId, IsResume(), eventNodes, canSuspend: !IsFlagSet(OrchestrationScriptInternalInput.HoldWaitsMetadataKey));
			}
		}

		private PhaseRunResult RunGlobalPhases(IEngine engine, IReadOnlyCollection<OrchestrationPhase> phases)
		{
			Guid jobInfoId = EventConfiguration.JobInfoReference.Value.ID;
			Guid eventId = EventConfiguration.ID;
			var api = engine.GetMediaOpsLiveApi();
			IList<NodeConfiguration> nodes = EventConfiguration.Configuration?.NodeConfigurations;
			var eventNodes = new StoredEventNodes(api.Orchestration.NodePhases, eventId, currentNodeId: null, nodes, () => LoadJobNodes(engine));
			var store = new NodePhasesStatusStore(api.Orchestration.NodePhases, jobInfoId, eventId, OrchestrationNodePhases.GlobalNodeId, phases);
			var resumeScheduler = new OrchestrationResumeScheduler(engine.GetUserConnection());
			var context = new OrchestrationPhaseContext(
				engine,
				new OrchestrationJobContext(LoadJobInfo(engine)),
				new OrchestrationNodeContext(null, null, CreateValuesOutsideOfANode(engine)),
				OrchestrationEventContext.From(EventConfiguration));

			return NodePhasesExecution.Run(phases, context, store, resumeScheduler, eventId, IsResume(), eventNodes, canSuspend: true);
		}

		private Func<OrchestrationJobInfo> LoadJobInfo(IEngine engine)
		{
			if (_context != OrchestrationScriptContext.Event || EventConfiguration?.JobInfoReference == null)
			{
				return null;
			}

			return () => EventConfiguration.GetJobInfo(engine.GetMediaOpsLiveApi());
		}

		// The global script of an event has no node of its own, but it coordinates the nodes, so it can read what they stored.
		private OrchestrationNodeValues CreateValuesOutsideOfANode(IEngine engine)
		{
			if (!IsGlobalScriptOfEvent || EventConfiguration?.JobInfoReference == null)
			{
				return OrchestrationNodeValues.Unavailable(OrchestrationPhaseContext.NoNodeOfEvent);
			}

			var orchestration = engine.GetMediaOpsLiveApi().Orchestration;
			var eventNodes = new StoredEventNodes(orchestration.NodePhases, EventConfiguration.ID, currentNodeId: null, EventConfiguration.Configuration?.NodeConfigurations, () => LoadJobNodes(engine));

			return OrchestrationNodeValues.ReadOnlyForEvent(orchestration.NodeContextValues, EventConfiguration.JobInfoReference.Value.ID, eventNodes, OrchestrationPhaseContext.NoOwnValuesInGlobalScript);
		}

		private IEnumerable<NodeConfiguration> LoadJobNodes(IEngine engine)
		{
			var api = engine.GetMediaOpsLiveApi();
			OrchestrationJobInfo jobInfo = EventConfiguration.GetJobInfo(api);
			if (jobInfo == null)
			{
				return Enumerable.Empty<NodeConfiguration>();
			}

			OrchestrationJobConfiguration jobConfiguration = api.Orchestration.GetOrchestrationJobConfiguration(jobInfo.JobReference);
			if (jobConfiguration == null)
			{
				return Enumerable.Empty<NodeConfiguration>();
			}

			return jobConfiguration.OrchestrationEvents
				.SelectMany(x => x.Configuration?.NodeConfigurations ?? Enumerable.Empty<NodeConfiguration>());
		}

		private bool IsResume()
		{
			return IsFlagSet(OrchestrationScriptInternalInput.ResumeMetadataKey);
		}

		private bool IsFlagSet(string metadataKey)
		{
			return TryGetMetadataValue(metadataKey, out string value)
				&& Boolean.TryParse(value, out bool isSet)
				&& isSet;
		}

		private bool TryGetNodeScope(out Guid jobInfoId, out Guid eventId, out string nodeId)
		{
			jobInfoId = Guid.Empty;
			eventId = Guid.Empty;
			nodeId = null;

			if (_context != OrchestrationScriptContext.Event
				|| _orchestrationLevel != OrchestrationLevel.Node
				|| !TryGetMetadataValue(OrchestrationScriptInternalInput.NodeIdMetadataKey, out nodeId)
				|| String.IsNullOrEmpty(nodeId)
				|| EventConfiguration?.JobInfoReference == null)
			{
				return false;
			}

			jobInfoId = EventConfiguration.JobInfoReference.Value.ID;
			eventId = EventConfiguration.ID;
			return true;
		}

		private void RunSafe(IEngine engine)
		{
			_engine = engine ?? throw new ArgumentNullException(nameof(engine));

			OrchestrationScriptInfo scriptInfo = GetScriptInfo(OrchestrationInputValues.Empty);

			_parameterInfos = CreateParameterInfos(scriptInfo, new OrchestrationScriptInput());

			if (GetIncompleteInfos(_parameterInfos).Any())
			{
				GetValuesFromUser(_parameterInfos);
			}

			ExecuteOrchestration(engine, true);
		}

		private OrchestrationEventConfiguration LoadEventFromMetaData(IEngine engine)
		{
			if (!TryGetMetadataValue(OrchestrationScriptInternalInput.EventIdMetadataKey, out string eventId) || !Guid.TryParse(eventId, out Guid eventGuid) || eventGuid == Guid.Empty)
			{
				return null;
			}

			var api = engine.GetMediaOpsLiveApi();

			List<OrchestrationEventConfiguration> events = api.Orchestration.GetEventConfigurationsById(new List<Guid> { eventGuid }).ToList();

			if (!events.Any())
			{
				return null;
			}

			return events.First();
		}

		private Dictionary<string, string> HandleRequestInfoEntryPoint(IReadOnlyDictionary<string, string> metaData)
		{
			string unparsedOrchestrationScriptAction = null;
			if (metaData is null ||
				!metaData.TryGetValue(OrchestrationScriptConstants.OrchestrationScriptActionRequestScriptInfoKey, out unparsedOrchestrationScriptAction) ||
				!Enum.TryParse(unparsedOrchestrationScriptAction, out OrchestrationScriptAction orchestrationScriptAction))
			{
				throw new InvalidOperationException($"No orchestration script action was provided (got {unparsedOrchestrationScriptAction}");
			}

			switch (orchestrationScriptAction)
			{
				case OrchestrationScriptAction.OrchestrationScriptInfo:
					{
						// The caller can pass the values it already collected so the returned input definition reflects them.
						OrchestrationScriptInput scriptInput = ReadScriptInput(metaData);

						// Like during orchestration, the script can already use the metadata while it determines its inputs.
						_metadata = scriptInput.Metadata ?? new Dictionary<string, string>();

						OrchestrationScriptInfo scriptInfo = GetScriptInfo(new OrchestrationInputValues(scriptInput.InputValues, scriptInput.TriggeringInputPath));
						return new Dictionary<string, string> { { OrchestrationScriptConstants.OrchestrationScriptInfoRequestScriptInfoKey, JsonConvert.SerializeObject(scriptInfo) } };
					}

				case OrchestrationScriptAction.PerformOrchestration:
				case OrchestrationScriptAction.PerformOrchestrationAskMissingValues:
					{
						_suspendedUntil = null;
						PerformOrchestrationFromEntryPoint(metaData, orchestrationScriptAction == OrchestrationScriptAction.PerformOrchestrationAskMissingValues);

						// The caller must be able to tell a script that is done from one that continues in a scheduled resume.
						return _suspendedUntil.HasValue
							? new Dictionary<string, string> { { OrchestrationScriptConstants.ScriptOutputSuspended, $"The orchestration waits on a phase and resumes at {_suspendedUntil.Value.UtcDateTime:u}." } }
							: new Dictionary<string, string>();
					}

				default:
					throw new NotSupportedException($"No support for orchestration script action {orchestrationScriptAction}");
			}
		}

		private OrchestrationScriptInfo GetScriptInfo(OrchestrationInputValues providedValues)
		{
			OrchestrationScriptInfo info = new OrchestrationScriptInfo();
			foreach (IOrchestrationParameters orchestrationParameters in GetProfileParameters())
			{
				if (orchestrationParameters is OrchestrationProfileDefinition definition)
				{
					info.ProfileDefinitionReferences.Add(definition.GetDefinitionReference(_engine));
					info.ProfileDefinitions.Add(definition.GetDefinitionReference(_engine).ID);
				}

				foreach (KeyValuePair<string, Parameter> keyValuePair in orchestrationParameters.GetParameterReferences(_engine))
				{
					info.ProfileParameterReferences.Add(keyValuePair.Value.ID, keyValuePair.Value);
					info.ProfileParametersIdByName.Add(keyValuePair.Key, keyValuePair.Value.ID);
				}
			}

			if (info.ProfileDefinitions.Count > 1)
			{
				throw new NotSupportedException("Currently only a single profile definition can be supported by an orchestration script");
			}

			info.InputDefinition = EvaluateInputs(_engine, providedValues);

			return info;
		}

		private static OrchestrationScriptInput ReadScriptInput(IReadOnlyDictionary<string, string> metaData)
		{
			if (metaData != null
				&& metaData.TryGetValue(OrchestrationScriptConstants.ScriptInputRequestScriptInfoKey, out string serializedScriptInput)
				&& !String.IsNullOrWhiteSpace(serializedScriptInput))
			{
				return JsonConvert.DeserializeObject<OrchestrationScriptInput>(serializedScriptInput) ?? new OrchestrationScriptInput();
			}

			return new OrchestrationScriptInput();
		}

		private void GetValuesFromUser(List<ParameterInfo> infos)
		{
			InteractiveController controller = new InteractiveController(_engine);
			GetOrchestrationValuesDialog dialog = new GetOrchestrationValuesDialog(_engine, infos);

			dialog.Button.Pressed += (sender, args) =>
			{
				controller.Stop();
				dialog.UpdateValues();
			};

			controller.ShowDialog(dialog);
		}

		private List<ParameterInfo> CreateParameterInfos(OrchestrationScriptInfo scriptInfo, OrchestrationScriptInput input)
		{
			List<ParameterInfo> parameterInfos = new List<ParameterInfo>();

			// Create objects for all orchestration parameters.
			foreach (KeyValuePair<Guid, Parameter> profileParameter in scriptInfo.ProfileParameterReferences)
			{
				ProfileParameterID reference = new ProfileParameterID(profileParameter.Key);
				var overrideName = scriptInfo.ProfileParametersIdByName.FirstOrDefault(kv => kv.Value == profileParameter.Key).Key;
				ParameterInfo info = new ParameterInfo
				{
					Name = overrideName ?? profileParameter.Value.Name,
					Reference = reference,
				};

				switch (profileParameter.Value?.Type)
				{
					case Parameter.ParameterType.Text:
						info.Type = "TextParameter";
						break;
				}

				parameterInfos.Add(info);
			}

			// Add profile instance parameter values from provided instance in input.
			GetParamsFromInstance(input, parameterInfos);

			// Add single parameter values from the input.
			GetSeparateParams(input, parameterInfos);

			LinkParameters(scriptInfo, parameterInfos);

			return parameterInfos;
		}

		private void GetParamsFromInstance(OrchestrationScriptInput input, List<ParameterInfo> parameterInfos)
		{
			if (String.IsNullOrEmpty(input.ProfileInstance))
			{
				return;
			}

			ProfileHelper helper = new ProfileHelper(_engine.SendSLNetMessages);
			List<ProfileInstance> instances = helper.ProfileInstances.Read(ProfileInstanceExposers.Name.Equal(input.ProfileInstance));

			if (instances.Count == 0)
			{
				throw new InvalidOperationException($"No profile instance found with name {input.ProfileInstance}");
			}

			if (instances.Count > 1)
			{
				throw new InvalidOperationException($"Multiple profile instances found with name {input.ProfileInstance}");
			}

			ProfileInstance instance = instances.First();

			foreach (ProfileParameterEntry profileParameterEntry in instance.Values ?? Array.Empty<ProfileParameterEntry>())
			{
				ParameterInfo matchInfo = parameterInfos
					.FirstOrDefault(x => (x.Reference as ProfileParameterID).Id == profileParameterEntry.ParameterID);

				if (matchInfo == null)
				{
					continue;
				}

				if (profileParameterEntry.Value != null)
				{
					matchInfo.Value = profileParameterEntry.Value.Type == ParameterValue.ValueType.Double
						? profileParameterEntry.Value.DoubleValue
						: profileParameterEntry.Value.StringValue;
				}
				else if (TryGetUsageValue(profileParameterEntry, out object usageValue))
				{
					matchInfo.Value = usageValue;
				}
			}
		}

		private void GetSeparateParams(OrchestrationScriptInput input, List<ParameterInfo> parameterInfos)
		{
			foreach (KeyValuePair<string, object> parameterValue in input.ProfileParameterValues)
			{
				ParameterInfo matchInfo = null;
				if (Guid.TryParse(parameterValue.Key, out Guid profileParameterId))
				{
					matchInfo = parameterInfos.FirstOrDefault(x => x.Reference is ProfileParameterID id && id.Id == profileParameterId);
				}
				else
				{
					matchInfo = parameterInfos.FirstOrDefault(x => x.Name == parameterValue.Key);
				}

				if (matchInfo != null)
				{
					matchInfo.Value = parameterValue.Value;
				}
			}
		}

		private void LinkParameters(OrchestrationScriptInfo scriptInfo, List<ParameterInfo> infos)
		{
			Dictionary<Guid, ParameterInfo> profileParameterInfos = infos
				.Where(x => x.Reference is ProfileParameterID)
				.ToDictionary(x => (x.Reference as ProfileParameterID).Id);

			Dictionary<Guid, Parameter>.ValueCollection profileParameters = scriptInfo.ProfileParameterReferences.Values;

			foreach (Parameter parameter in profileParameters)
			{
				if (!profileParameterInfos.TryGetValue(parameter.ID, out ParameterInfo parameterInfo))
				{
					throw new InvalidOperationException($"Parameter {parameter} wasn't requested");
				}

				parameterInfo.Description = parameter.Name;
				parameterInfo.Type = "ProfileParameter";
				switch (parameter.InterpreteType.Type)
				{
					case InterpreteType.TypeEnum.Double:
						parameterInfo.ValueType = typeof(double);
						break;

					case InterpreteType.TypeEnum.String:
						parameterInfo.ValueType = typeof(string);
						break;

					// Tip: the use case for these types is unclear. Perhaps using them should fail.
					case InterpreteType.TypeEnum.HighNibble:
					case InterpreteType.TypeEnum.Undefined:
					default:
						parameterInfo.ValueType = typeof(object);
						break;
				}

				switch (parameter.Type)
				{
					case Parameter.ParameterType.Discrete:
						{
							Queue<string> queue = new Queue<string>(parameter.DiscreetDisplayValues);
							List<ValueOption> options = new List<ValueOption>();
							foreach (string discreet in parameter.Discretes)
							{
								string display = queue.Dequeue();
								options.Add(new ValueOption(display, discreet));
							}

							parameterInfo.DisplayInfo = new DropdownParameterDisplayInfo
							{
								Label = parameterInfo.Name,
								Options = options,
							};
						}

						break;

					case Parameter.ParameterType.Number:
						{
							parameterInfo.DisplayInfo = new NumericParameterDisplayInfo()
							{
								Label = parameterInfo.Name,
								Min = parameter.RangeMin,
								Max = parameter.RangeMax,
								Step = parameter.Stepsize,
								Decimals = parameter.Decimals,
								Unit = parameter.Units,
							};
						}

						break;

					case Parameter.ParameterType.Text:
						{
							parameterInfo.DisplayInfo = new TextParameterDisplayInfo()
							{
								Label = parameterInfo.Name,
							};
						}

						break;

					default:
						throw new NotSupportedException($"Unsupported parameter type {parameter.Type}");
				}
			}

			AssignProfileDefinitionGroups(scriptInfo.ProfileDefinitionReferences, profileParameterInfos);
		}

		private void AssignProfileDefinitionGroups(List<ProfileDefinition> profileDefinitions, Dictionary<Guid, ParameterInfo> parameters)
		{
			ProfileHelper profileHelper = new ProfileHelper(_engine.SendSLNetMessages);

			foreach (ProfileDefinition definition in profileDefinitions)
			{
				// Tip: If there are a lot of definitions, getting all instances in one call will be more efficient.
				List<ProfileInstance> instances = profileHelper.ProfileInstances.Read(ProfileInstanceExposers.AppliesToID.Equal(definition.ID));

				List<GroupPresetOption> presets = new List<GroupPresetOption>(instances.Count);
				foreach (ProfileInstance instance in instances)
				{
					PresetGroupDisplayInfo.PresetInfo presetInfo = new PresetGroupDisplayInfo.PresetInfo();

					// Tip: add a check if the option names are unique
					presets.Add(new GroupPresetOption(instance.Name, presetInfo));

					foreach (ProfileParameterEntry value in instance.Values ?? Array.Empty<ProfileParameterEntry>())
					{
						if (!parameters.TryGetValue(value.ParameterID, out ParameterInfo parameter))
						{
							continue;
						}

						if (value.Value is null)
						{
							if (TryGetUsageValue(value, out object usageValue))
							{
								presetInfo.ParameterValues.Add((parameter, usageValue));
							}

							continue;
						}

						switch (value.Value.Type)
						{
							case ParameterValue.ValueType.Double:
								presetInfo.ParameterValues.Add((parameter, value.Value.DoubleValue));
								break;

							case ParameterValue.ValueType.String:
								presetInfo.ParameterValues.Add((parameter, value.Value.StringValue));
								break;

							default:
								throw new NotSupportedException($"No support for type {value.Value.Type} (Parameter ID: {value.ParameterID}; Profile Instance ID: {instance.ID})");
						}
					}
				}

				ParameterGroup group = new ParameterGroup
				{
					Description = definition.Name,
					Reference = new ProfileDefinitionID(definition.ID),
					Type = "ProfileDefinition",
					DisplayInfo = new PresetGroupDisplayInfo
					{
						Label = definition.Name,
						Presets = presets,
					},
				};

				foreach (Guid parameterId in definition.ParameterIDs)
				{
					if (!parameters.TryGetValue(parameterId, out ParameterInfo parameter))
					{
						continue;
					}

					parameter.Group = group;
				}
			}
		}

		// Capability and capacity parameters store their value in a usage value instead of Value.
		private static bool TryGetUsageValue(ProfileParameterEntry entry, out object value)
		{
			value = entry.CapabilityUsageValue?.RequiredDiscreet ?? entry.CapabilityUsageValue?.RequiredString;
			if (value != null)
			{
				return true;
			}

			if (entry.CapacityUsageValue != null)
			{
				value = (double)entry.CapacityUsageValue.DecimalQuantity;
				return true;
			}

			return false;
		}

		private IEnumerable<ParameterInfo> GetIncompleteInfos(IEnumerable<ParameterInfo> infos) => infos.Where(x => x.Value is null);

		private void PerformOrchestrationFromEntryPoint(IReadOnlyDictionary<string, string> metaData, bool askMissingValues)
		{
			OrchestrationScriptInput orchestrationScriptInput = ReadScriptInput(metaData);

			// The metadata is assigned first so the script can already use it while it determines its inputs.
			_metadata = orchestrationScriptInput.Metadata ?? new Dictionary<string, string>();

			OrchestrationScriptInfo scriptInfo = GetScriptInfo(new OrchestrationInputValues(orchestrationScriptInput.InputValues));

			_parameterInfos = CreateParameterInfos(scriptInfo, orchestrationScriptInput);

			if (askMissingValues)
			{
				List<ParameterInfo> incompleteInfos = GetIncompleteInfos(_parameterInfos).ToList();
				if (incompleteInfos.Any())
				{
					GetValuesFromUser(incompleteInfos);
				}
			}

			TryGetMetadataValue(OrchestrationScriptInternalInput.OrchestrationLevelMetadataKey, out string orchestrationLevel);
			_orchestrationLevel = Enum.TryParse(orchestrationLevel, out OrchestrationLevel parsedLevel) ? parsedLevel : OrchestrationLevel.Unknown;

			ExecuteOrchestration(_engine, askMissingValues);

			if (_orchestrationLevel != OrchestrationLevel.Global)
			{
				return;
			}

			if (EventConfiguration.IsStartEvent)
			{
				var api = _engine.GetMediaOpsLiveApi();
				var eventJobInfo = EventConfiguration.GetJobInfo(api);

				if (eventJobInfo != null)
				{
					eventJobInfo.MonitoringService = SetupService(_engine);
					api.Orchestration.JobInfos.Update(eventJobInfo);
				}
			}

			if (EventConfiguration.IsStopEvent)
			{
				TearDownService(_engine);

				var api = _engine.GetMediaOpsLiveApi();
				var eventJobInfo = EventConfiguration.GetJobInfo(api);

				if (eventJobInfo == null || eventJobInfo.MonitoringService == default)
				{
					return;
				}

				IDms dms = _engine.GetDms();
				if (dms.ServiceExists(eventJobInfo.MonitoringService))
				{
					var service = dms.GetService(eventJobInfo.MonitoringService);
					service.Delete();
				}

				eventJobInfo.MonitoringService = default;
				api.Orchestration.JobInfos.Update(eventJobInfo);
			}
		}
	}
}