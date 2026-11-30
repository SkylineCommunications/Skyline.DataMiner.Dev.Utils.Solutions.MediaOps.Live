namespace Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script
{
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Enums;

	internal static class OrchestrationScriptConstants
	{
		internal static readonly string OrchestrationScriptActionRequestScriptInfoKey = nameof(OrchestrationScriptAction);
		internal static readonly string OrchestrationScriptInfoRequestScriptInfoKey = "OrchestrationScriptInfo";
		internal static readonly string ScriptInputRequestScriptInfoKey = "OrchestrationScriptInput";
		internal static readonly string ScriptOutputRequestScriptInfoKey = "OrchestrationScriptOutput";
		internal static readonly string ScriptOutputError = "OrchestrationScriptError";
		internal static readonly string ScriptOutputSkipped = "OrchestrationScriptSkipped";
		internal static readonly string ScriptOutputSuspended = "OrchestrationScriptSuspended";
	}
}
