using System;
using Newtonsoft.Json;

namespace revit_mcp_plugin.Core;

public sealed class WriteApprovalProposal
{
	public string ProposalId { get; set; }

	public string Method { get; set; }

	public string Title { get; set; }

	public string Summary { get; set; }

	public string Risk { get; set; }

	public string ParametersJson { get; set; }

	public DateTime CreatedAt { get; set; }

	public string Status { get; set; }

	public string Error { get; set; }

	public string ResultJson { get; set; }

	public string UndoStatus { get; set; }

	public string UndoTransactionName { get; set; }

	[JsonIgnore]
	public bool CanUndo { get; set; }

	[JsonIgnore]
	public bool CanRedo { get; set; }

	[JsonIgnore]
	public bool UndoActionEnabled { get; set; }

	[JsonIgnore]
	public bool RedoActionEnabled { get; set; }

	[JsonIgnore]
	public string UndoToolTip { get; set; }

	[JsonIgnore]
	public string RedoToolTip { get; set; }

	[JsonIgnore]
	public string Fingerprint { get; set; }

	[JsonIgnore]
	public string RawRequest { get; set; }

	public string ReferenceId { get; set; }

	public string ReferenceVersion { get; set; }

	public string CreatedLabel => CreatedAt.ToLocalTime().ToString("HH:mm:ss");
}
