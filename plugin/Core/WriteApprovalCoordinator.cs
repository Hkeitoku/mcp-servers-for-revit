using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Models.JsonRPC;

namespace revit_mcp_plugin.Core;

public sealed class WriteApprovalCoordinator
{
	public event Action<WriteApprovalProposal> ProposalQueued;

	private sealed class ApprovalSettings
	{
		public string Mode { get; set; }

		public bool? RequireApprovalForAllWrites { get; set; }
	}

	private const long AuditRotationThresholdBytes = 8388608L;

	private static readonly Lazy<WriteApprovalCoordinator> LazyInstance = new Lazy<WriteApprovalCoordinator>(() => new WriteApprovalCoordinator());

	private static readonly SemaphoreSlim ExecutionGate = new SemaphoreSlim(1, 1);

	private readonly object _sync = new object();

	private readonly List<WriteApprovalProposal> _proposals = new List<WriteApprovalProposal>();

	private readonly string _settingsPath;

	private readonly string _auditPath;
	private readonly WriteOperationJournal _operationJournal;

	private readonly string _sessionId = Guid.NewGuid().ToString("N");

	private WriteApprovalMode _mode = WriteApprovalMode.HistoryOnly;

	public static WriteApprovalCoordinator Instance => LazyInstance.Value;

	public WriteApprovalMode Mode
	{
		get
		{
			lock (_sync)
			{
				return _mode;
			}
		}
	}

	public int PendingCount
	{
		get
		{
			lock (_sync)
			{
				return _proposals.Count((WriteApprovalProposal item) => item.Status == "承認待ち");
			}
		}
	}

	private WriteApprovalCoordinator()
	{
		string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitMCP");
		Directory.CreateDirectory(directory);
		_settingsPath = Path.Combine(directory, "approval-settings.json");
		_auditPath = Path.Combine(directory, "approval-audit.jsonl");
		_operationJournal = new WriteOperationJournal(Path.Combine(directory, "write-operation-idempotency.jsonl"));
		foreach (WriteOperationJournal.Entry entry in _operationJournal.RecoverInterruptedOperations().Where(item => item.Method == "create_family_from_template"))
		{
			_proposals.Add(new WriteApprovalProposal
			{
				ProposalId = entry.ProposalId,
				Method = entry.Method,
				Title = entry.Title,
				Summary = entry.Summary,
				Risk = "影響大",
				ParametersJson = "{}",
				CreatedAt = entry.TimestampUtc,
				Status = entry.Status,
				Error = entry.Error,
				ResultJson = entry.ResultJson,
				UndoStatus = entry.UndoStatus,
				Fingerprint = entry.Fingerprint
			});
		}
		try
		{
			if (File.Exists(_settingsPath))
			{
				ApprovalSettings settings = JsonConvert.DeserializeObject<ApprovalSettings>(File.ReadAllText(_settingsPath));
				if (settings != null && Enum.TryParse<WriteApprovalMode>(settings.Mode, out var savedMode) && Enum.IsDefined(typeof(WriteApprovalMode), savedMode))
				{
					_mode = WriteApprovalMode.HistoryOnly;
				}
			}
		}
		catch
		{
			_mode = WriteApprovalMode.HistoryOnly;
		}
	}

	public void SetMode(WriteApprovalMode mode)
	{
		if (!Enum.IsDefined(typeof(WriteApprovalMode), mode))
		{
			throw new ArgumentOutOfRangeException("mode");
		}
		lock (_sync)
		{
			WriteApprovalMode savedMode = WriteApprovalMode.HistoryOnly;
			File.WriteAllText(_settingsPath, JsonConvert.SerializeObject(new ApprovalSettings
			{
				Mode = savedMode.ToString()
			}, Formatting.Indented));
			_mode = WriteApprovalMode.HistoryOnly;
			AppendAudit("mode_changed", null, mode.ToString());
		}
	}

	public bool TryHandleRequest(JsonRPCRequest request, string rawRequest, CommandExecutor executor, out object response, out bool automaticallyApproved)
	{
		response = null;
		automaticallyApproved = false;
		if (request.Method == "get_write_approval_status")
		{
			string proposalId = request.GetParamsObject()?["proposalId"]?.Value<string>();
			response = GetStatus(proposalId);
			return true;
		}
		JObject args = request.GetParamsObject() ?? new JObject();
		if (IsReadOnly(request.Method, args))
		{
			return false;
		}
		if (string.Equals(request.Method, "create_family_from_template", StringComparison.Ordinal) && !_operationJournal.IsHealthy)
		{
			throw new InvalidOperationException("重複防止記録を確認できないため、ファミリー作成を停止しました。RevitMCPのローカル保存先を確認してください。");
		}
		string requestFingerprint = GetFingerprint(request.Method, args);
		lock (_sync)
		{
			WriteApprovalProposal inFlight = _proposals.FirstOrDefault(item => item.Fingerprint == requestFingerprint && IsInFlightStatus(item.Status));
			if (inFlight != null)
			{
				response = new
				{
					success = true,
					requiresApproval = inFlight.Status == "承認待ち",
					duplicateInFlight = WriteOperationJournal.IsInFlightStatus(inFlight.Status),
					proposalId = inFlight.ProposalId,
					status = inFlight.Status,
					message = inFlight.Status.StartsWith("結果不明", StringComparison.Ordinal)
						? "前回のRevitセッションで結果を確認できませんでした。モデルと保存済みRFAを確認してください。"
						: "同じ内容の要求は既に処理中です。二重実行を避けるため既存の提案IDを返しました。"
				};
				return true;
			}
		}
		if (request.Method == "create_family_from_template" && _operationJournal.TryGet(requestFingerprint, out WriteOperationJournal.Entry priorOperation))
		{
			response = new
			{
				success = true,
				previouslyHandled = true,
				duplicateInFlight = WriteOperationJournal.IsInFlightStatus(priorOperation.Status),
				proposalId = priorOperation.ProposalId,
				status = priorOperation.Status,
				result = priorOperation.ResultJson == null ? null : JToken.Parse(priorOperation.ResultJson),
				message = priorOperation.Status.StartsWith("結果不明", StringComparison.Ordinal)
					? "前回のRevitセッションで同じ要求の完了を確認できませんでした。モデルと保存済みRFAを確認してください。重複防止のため同じ要求は再実行しません。"
					: ((priorOperation.Status == "失敗" || priorOperation.Status == "自動失敗") && priorOperation.Error?.Contains("保存済みRFA:", StringComparison.Ordinal) == true)
						? "前回の処理ではRFA保存後に失敗しました。プロジェクトと保存済みRFAを確認するまで同じ要求は再実行しません。"
					: "同じ内容のファミリー作成は既に記録されています。重複防止のため再実行しません。"
			};
			return true;
		}
		if (CanAutoRun(args, request.Method))
		{
			lock (_sync)
			{
				WriteApprovalProposal racedRequest = _proposals.FirstOrDefault(item => item.Fingerprint == requestFingerprint && IsInFlightStatus(item.Status));
				if (racedRequest != null)
				{
					response = new
					{
						success = true,
						requiresApproval = racedRequest.Status == "承認待ち",
						duplicateInFlight = true,
						proposalId = racedRequest.ProposalId,
						status = racedRequest.Status,
						message = "同じ内容の要求は既に処理中です。二重実行を避けるため既存の提案IDを返しました。"
					};
					return true;
				}
				BeginAutomaticExecution(request.Method, args);
			}
			automaticallyApproved = true;
			return false;
		}
		WriteApprovalProposal proposal;
		bool newlyQueued = false;
		lock (_sync)
		{
			string fingerprint = requestFingerprint;
			proposal = _proposals.FirstOrDefault((WriteApprovalProposal item) => item.Fingerprint == fingerprint && IsInFlightStatus(item.Status));
			if (proposal == null)
			{
				newlyQueued = true;
				proposal = new WriteApprovalProposal
				{
					ProposalId = Guid.NewGuid().ToString(),
					Method = request.Method,
					Title = GetTitle(request.Method, args),
					Summary = GetSummary(request.Method, args),
					Risk = (IsHighRisk(request.Method, args) ? "影響大" : "モデル変更"),
					ParametersJson = args.ToString(Formatting.Indented),
					ReferenceId = args["registryGraphId"]?.Value<string>(),
					ReferenceVersion = args["registryGraphVersion"]?.Value<string>(),
					CreatedAt = DateTime.UtcNow,
					Status = "承認待ち",
					Fingerprint = fingerprint,
					RawRequest = rawRequest
				};
				AppendAudit("proposed", proposal, null);
				_proposals.Add(proposal);
				PersistIdempotency(proposal);
				TrimHistory();
			}
			response = new
			{
				success = true,
				requiresApproval = true,
				proposalId = proposal.ProposalId,
				status = proposal.Status,
				message = "Revitの承認ダイアログまたは承認パネルで内容を確認してください。承認後、get_write_approval_statusで結果を取得できます。"
			};
		}
		if (newlyQueued) NotifyProposalQueued(proposal);
		return true;
	}

	private void NotifyProposalQueued(WriteApprovalProposal proposal)
	{
		try
		{
			ProposalQueued?.Invoke(proposal);
		}
		catch
		{
			// A notification failure must never affect the approval gate or request handling.
		}
	}

	private static bool IsInFlightStatus(string status)
	{
		return WriteOperationJournal.IsInFlightStatus(status) || (status?.StartsWith("結果不明", StringComparison.Ordinal) ?? false);
	}

	public List<WriteApprovalProposal> GetProposals()
	{
		lock (_sync)
		{
			return _proposals.OrderByDescending((WriteApprovalProposal item) => item.CreatedAt).ToList();
		}
	}

	/// <summary>
	/// Adds a C# snippet from the in-Revit workbench to the approval queue.
	/// It is deliberately never auto-approved: arbitrary C# can access APIs outside
	/// Revit and cannot be safely sandboxed inside the Revit process.
	/// </summary>
	public WriteApprovalProposal QueueManualScriptProposal(string purpose, string code)
	{
		if (string.IsNullOrWhiteSpace(purpose)) throw new ArgumentException("コードの説明を入力してください。", nameof(purpose));
		if (purpose.Length > 2000) throw new ArgumentException("説明は2,000文字以内にしてください。", nameof(purpose));
		if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("実行するC#コードを入力してください。", nameof(code));
		if (code.Length > 64000) throw new ArgumentException("コードは64,000文字以内にしてください。", nameof(code));

		JObject args = new JObject
		{
			["code"] = code,
			["parameters"] = new JArray(),
			["transactionMode"] = "auto"
		};
		string fingerprint = GetFingerprint("send_code_to_revit", args);
		string rawRequest = new JObject
		{
			["jsonrpc"] = "2.0",
			["id"] = Guid.NewGuid().ToString("N"),
			["method"] = "send_code_to_revit",
			["params"] = args
		}.ToString(Formatting.None);

		WriteApprovalProposal queuedProposal;
		lock (_sync)
		{
			WriteApprovalProposal existing = _proposals.FirstOrDefault(item =>
				item.Fingerprint == fingerprint && IsInFlightStatus(item.Status));
			if (existing != null) return existing;

			queuedProposal = new WriteApprovalProposal
			{
				ProposalId = Guid.NewGuid().ToString(),
				Method = "send_code_to_revit",
				Title = "C#スクリプトを実行",
				Summary = purpose.Trim() + " · 任意C#コード · 実行前に内容確認",
				Risk = "影響大",
				ParametersJson = args.ToString(Formatting.Indented),
				CreatedAt = DateTime.UtcNow,
				Status = "承認待ち",
				Fingerprint = fingerprint,
				RawRequest = rawRequest
			};
			AppendAudit("proposed", queuedProposal, "Revit内スクリプトワークベンチから送信。常に個別承認が必要。");
			_proposals.Add(queuedProposal);
			TrimHistory();
		}
		NotifyProposalQueued(queuedProposal);
		return queuedProposal;
	}

	public int ExportAuditCsv(string destinationPath)
	{
		string directory = Path.GetDirectoryName(_auditPath);
		string[] auditFiles = Directory.GetFiles(directory, "approval-audit*.jsonl");
		return ApprovalAuditCsvExporter.Export(auditFiles, destinationPath, _sessionId);
	}

	public void Decide(string proposalId, bool approve)
	{
		WriteApprovalProposal proposal;
		lock (_sync)
		{
			proposal = _proposals.FirstOrDefault((WriteApprovalProposal item) => item.ProposalId == proposalId);
			if (proposal == null || proposal.Status != "承認待ち")
			{
				return;
			}
			if (!approve)
			{
				AppendAudit("rejected", proposal, null);
				proposal.Status = "却下";
				PersistIdempotency(proposal);
				return;
			}
			AppendAudit("approved", proposal, null);
			proposal.Status = "実行待ち";
			PersistIdempotency(proposal);
		}
		_ = ExecuteApprovedAsync(proposal);
	}

	public void DecideMany(IEnumerable<string> proposalIds, bool approve)
	{
		List<string> ids = (proposalIds ?? Enumerable.Empty<string>()).Distinct().ToList();
		if (!approve || ids.Count == 1)
		{
			foreach (string id in ids)
			{
				Decide(id, approve);
			}
			return;
		}
		List<WriteApprovalProposal> selected;
		lock (_sync)
		{
			selected = ids.Select((string text) => _proposals.FirstOrDefault((WriteApprovalProposal item) => item.ProposalId == text)).ToList();
			if (selected.Any((WriteApprovalProposal item) => item == null || item.Status != "承認待ち") || selected.Select((WriteApprovalProposal item) => item.Method).Distinct(StringComparer.Ordinal).Count() != 1 || selected.Any((WriteApprovalProposal item) => item.Risk == "影響大"))
			{
				return;
			}
			foreach (WriteApprovalProposal proposal in selected)
			{
				AppendAudit("approved_in_batch", proposal, "同一コマンドの複数提案を一括承認");
				proposal.Status = "実行待ち";
				PersistIdempotency(proposal);
			}
		}
		_ = ExecuteApprovedBatchAsync(selected);
	}

	public bool CanApproveMany(IEnumerable<string> proposalIds)
	{
		List<string> ids = (proposalIds ?? Enumerable.Empty<string>()).Distinct().ToList();
		if (ids.Count < 2)
		{
			return false;
		}
		lock (_sync)
		{
			List<WriteApprovalProposal> selected = ids.Select((string id) => _proposals.FirstOrDefault((WriteApprovalProposal item) => item.ProposalId == id)).ToList();
			return selected.All((WriteApprovalProposal item) => item != null && item.Status == "承認待ち" && item.Risk != "影響大") && selected.Select((WriteApprovalProposal item) => item.Method).Distinct(StringComparer.Ordinal).Count() == 1;
		}
	}

	private WriteApprovalProposal BeginAutomaticExecution(string method, JObject parameters)
	{
		lock (_sync)
		{
			JObject args = parameters ?? new JObject();
			WriteApprovalProposal record = new WriteApprovalProposal
			{
				ProposalId = Guid.NewGuid().ToString(),
				Method = method,
				Title = GetTitle(method, args),
				Summary = GetSummary(method, args),
				Risk = (IsHighRisk(method, args) ? "影響大" : "モデル変更"),
				ParametersJson = args.ToString(Formatting.Indented),
				ReferenceId = args["registryGraphId"]?.Value<string>(),
				ReferenceVersion = args["registryGraphVersion"]?.Value<string>(),
				CreatedAt = DateTime.UtcNow,
				Fingerprint = GetFingerprint(method, args),
				Status = "自動実行中"
			};
			AppendAudit("auto_started", record, _mode.ToString());
			_proposals.Add(record);
			PersistIdempotency(record);
			TrimHistory();
			return record;
		}
	}

	private void FinishAutomaticExecution(WriteApprovalProposal record, string result, string error)
	{
		lock (_sync)
		{
			record.Status = ((error == null) ? "自動完了" : "自動失敗");
			record.ResultJson = result;
			record.Error = error;
			AppendAudit((error == null) ? "auto_completed" : "auto_failed", record, _mode.ToString() + ((error == null) ? "" : (" | " + error)));
			PersistIdempotency(record);
		}
		ExecutionLogCatalog.Append(record);
		if (error == null) GeneratedToolCatalog.TryRegisterSuccessfulProposal(record);
	}

	public object ExecuteAutomatic(string method, JObject parameters, Func<object> execute)
	{
		ExecutionGate.Wait();
		WriteApprovalProposal record = null;
		bool trackUndo = AiUndoService.ShouldTrackOperation(method, parameters);
		try
		{
			string fingerprint = GetFingerprint(method, parameters ?? new JObject());
			lock (_sync)
			{
				record = _proposals.FirstOrDefault(item => item.Fingerprint == fingerprint && item.Status == "自動実行中");
			}
			record ??= BeginAutomaticExecution(method, parameters);
			if (trackUndo) AiUndoService.Instance.BeginOperation(record.ProposalId, method, parameters);
			object result;
			try
			{
				result = execute();
			}
			catch (Exception ex)
			{
				if (trackUndo) SetUndoState(record, AiUndoService.Instance.CompleteOperation(record.ProposalId, succeeded: false));
				FinishAutomaticExecution(record, null, ex.Message);
				throw;
			}
			string resultJson;
			try
			{
				resultJson = JsonConvert.SerializeObject(result, Formatting.Indented);
			}
			catch (Exception ex2)
			{
				resultJson = JsonConvert.SerializeObject(new
				{
					resultUnavailable = true,
					reason = "The command completed, but its result could not be serialized: " + ex2.Message
				}, Formatting.Indented);
			}
			if (trackUndo) SetUndoState(record, AiUndoService.Instance.CompleteOperation(record.ProposalId, succeeded: true));
			FinishAutomaticExecution(record, resultJson, null);
			return result;
		}
		finally
		{
			if (trackUndo && record != null && AiUndoService.Instance.GetState().ProposalId == record.ProposalId && AiUndoService.Instance.GetState().Message == "AI操作を実行中です。")
			{
				SetUndoState(record, AiUndoService.Instance.CompleteOperation(record.ProposalId, succeeded: false));
			}
			ExecutionGate.Release();
		}
	}

	private async Task ExecuteApprovedAsync(WriteApprovalProposal proposal)
	{
		await ExecutionGate.WaitAsync().ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			lock (_sync)
			{
				proposal.Status = "実行中";
				AppendAudit("execution_started", proposal, null);
				PersistIdempotency(proposal);
			}
			JsonRPCRequest request = JsonConvert.DeserializeObject<JsonRPCRequest>(proposal.RawRequest);
			bool trackUndo = AiUndoService.ShouldTrackOperation(request.Method, request.GetParamsObject());
			if (trackUndo) AiUndoService.Instance.BeginOperation(proposal.ProposalId, request.Method, request.GetParamsObject());
			JObject response = JObject.Parse(await Task.Run(() => SocketService.Instance.ExecuteApprovedRequest(request)).ConfigureAwait(continueOnCapturedContext: false));
			lock (_sync)
			{
				if (response["error"] != null)
				{
					if (trackUndo) SetUndoState(proposal, AiUndoService.Instance.CompleteOperation(proposal.ProposalId, succeeded: false));
					proposal.Status = "失敗";
					proposal.Error = response["error"]?["message"]?.Value<string>() ?? "Revitコマンドに失敗しました";
					AppendAudit("execution_failed", proposal, proposal.Error);
					PersistIdempotency(proposal);
				}
				else
				{
					if (trackUndo) SetUndoState(proposal, AiUndoService.Instance.CompleteOperation(proposal.ProposalId, succeeded: true));
					proposal.Status = "完了";
					proposal.ResultJson = response["result"]?.ToString(Formatting.Indented) ?? "{}";
					AppendAudit("execution_completed", proposal, null);
					PersistIdempotency(proposal);
				}
			}
			ExecutionLogCatalog.Append(proposal);
			if (proposal.Status == "完了") GeneratedToolCatalog.TryRegisterSuccessfulProposal(proposal);
		}
		catch (Exception ex)
		{
			Exception ex2 = ex;
			lock (_sync)
			{
				if (AiUndoService.Instance.GetState().ProposalId == proposal.ProposalId && AiUndoService.Instance.GetState().Message == "AI操作を実行中です。")
				{
					SetUndoState(proposal, AiUndoService.Instance.CompleteOperation(proposal.ProposalId, succeeded: false));
				}
				proposal.Status = "失敗";
				proposal.Error = ex2.Message;
				AppendAudit("execution_failed", proposal, ex2.Message);
				PersistIdempotency(proposal);
			}
			ExecutionLogCatalog.Append(proposal);
		}
		finally
		{
			ExecutionGate.Release();
		}
	}

	private void SetUndoState(WriteApprovalProposal proposal, AiUndoService.UndoState undoState)
	{
		if (proposal == null || undoState == null || undoState.ProposalId != proposal.ProposalId)
		{
			// A no-op request may preserve a prior AI operation's undo target.
			// Do not attach that state/audit entry to the unrelated request.
			return;
		}
		lock (_sync)
		{
			proposal.UndoStatus = undoState.Message;
			proposal.UndoTransactionName = undoState.TransactionName;
			AppendAudit(undoState.CanUndo ? "undo_available" : "undo_unavailable", proposal, undoState.Message);
		}
	}

	public void RecordUndoCompleted(string proposalId)
	{
		lock (_sync)
		{
			WriteApprovalProposal proposal = _proposals.FirstOrDefault(item => item.ProposalId == proposalId);
			if (proposal == null) return;
			proposal.UndoStatus = "Revitで元に戻しました。";
			AppendAudit("undo_completed", proposal, proposal.UndoStatus);
			proposal.Status = "Undo済み";
			PersistIdempotency(proposal);
		}
	}

	public void RecordRedoCompleted(string proposalId)
	{
		lock (_sync)
		{
			WriteApprovalProposal proposal = _proposals.FirstOrDefault(item => item.ProposalId == proposalId);
			if (proposal == null) return;
			proposal.UndoStatus = "Revitでやり直しました。もう一度Undoできます。";
			AppendAudit("redo_completed", proposal, proposal.UndoStatus);
			proposal.Status = "完了";
			PersistIdempotency(proposal);
		}
	}

	private async Task ExecuteApprovedBatchAsync(IList<WriteApprovalProposal> proposals)
	{
		foreach (WriteApprovalProposal proposal in proposals)
		{
			await ExecuteApprovedAsync(proposal).ConfigureAwait(continueOnCapturedContext: false);
		}
	}

	private object GetStatus(string proposalId)
	{
		lock (_sync)
		{
			WriteApprovalProposal proposal = _proposals.FirstOrDefault((WriteApprovalProposal item) => item.ProposalId == proposalId);
			if (proposal == null)
			{
				return new
				{
					success = false,
					error = "Approval proposal not found",
					proposalId = proposalId
				};
			}
			return new
			{
				success = true,
				proposalId = proposal.ProposalId,
				command = proposal.Method,
				status = proposal.Status,
				referenceId = proposal.ReferenceId,
				referenceVersion = proposal.ReferenceVersion,
				result = ((proposal.Status == "完了" || proposal.Status == "自動完了") ? JToken.Parse(proposal.ResultJson ?? "null") : null),
				error = proposal.Error
			};
		}
	}

	private bool CanAutoRun(JObject parameters, string method)
	{
		return Mode switch
		{
			WriteApprovalMode.ReviewHighRisk => !IsHighRisk(method, parameters), 
			WriteApprovalMode.FullAccess => true,
			WriteApprovalMode.HistoryOnly => true,
			_ => false, 
		};
	}

	private static bool IsReadOnly(string method, JObject parameters)
	{
		if (method == "manage_revit_templates")
		{
			string action = parameters["action"]?.Value<string>();
			return string.Equals(action, "list", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(action, "validate", StringComparison.OrdinalIgnoreCase);
		}
		if (method == "dynamo_op")
		{
			string op = parameters["op"]?.Value<string>()?.ToLowerInvariant();
			int result;
			switch (op)
			{
			default:
				result = ((op == "predict_ports") ? 1 : 0);
				break;
			case "get_graph":
			case "get_node_value":
			case "search":
			case "node_info":
				result = 1;
				break;
			}
			return (byte)result != 0;
		}
		switch (method)
		{
		case "activate_view":
		case "get_active_view_info":
		case "get_active_view_elements":
		case "get_active_selection":
		case "list_views":
		case "list_family_types":
		case "get_revit_project_info":
		case "get_revit_diagnostics":
		case "get_materials":
		case "get_materials_by_element":
		case "get_materials_by_elements":
		case "search_materials":
		case "resolve_revit_targets":
		case "list_stored_elements":
		case "filter_elements":
		case "filter_stored_elements_by_parameter":
		case "select_elements_by_id":
		case "select_stored_elements":
		case "get_current_view_info":
		case "get_current_view_elements":
		case "get_available_family_types":
		case "get_available_view_types":
		case "get_schedule_fields":
		case "get_document_warnings":
		case "get_revit_status":
		case "get_linked_model_status":
		case "query_linked_model_elements":
		case "capture_view_image":
		case "get_selected_elements":
		case "get_material_quantities":
		case "ai_element_filter":
		case "query_elements":
		case "get_element_data":
		case "analyze_elements":
		case "analyze_model_statistics":
		case "get_write_approval_status":
		case "say_hello":
		case "get_job_status":
		case "get_job_result":
		case "query_stored_data":
			return true;
		default:
			return false;
		}
	}

	private static bool IsHighRisk(string method, JObject parameters)
	{
		switch (method)
		{
		default:
			if (!(method == "tag_all_rooms"))
			{
				if (method == "operate_element")
				{
					string action = parameters["data"]?["action"]?.Value<string>();
					if (string.Equals(action, "Delete", StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
					if (parameters["data"]?["elementIds"] is JArray { Count: >50 })
					{
						return true;
					}
					return !new string[10] { "Select", "SelectionBox", "SetColor", "SetTransparency", "Hide", "TempHide", "Isolate", "Unhide", "ResetIsolate", "Highlight" }.Contains(action, StringComparer.OrdinalIgnoreCase);
				}
				if (parameters["data"] is JArray { Count: >50 })
				{
					return true;
				}
				switch (method)
				{
				case "create_point_based_element":
				case "create_line_based_element":
				case "create_surface_based_element":
				case "create_grid":
				case "create_level":
				case "create_room":
				case "create_dimensions":
				case "export_room_data":
				case "store_project_data":
				case "store_room_data":
				case "start_batch_job":
				case "cancel_job":
					return false;
				default:
					return true;
				}
			}
			goto case "dynamo_op";
		case "dynamo_op":
		case "delete_element":
		case "send_code_to_revit":
		case "dynamo_run_code":
		case "dynamo_graph_control":
		case "dynamo_build_graph":
		case "create_structural_framing_system":
		case "create_stairs":
		case "create_adaptive_component":
		case "color_elements":
		case "create_wall_type":
		case "create_material":
		case "duplicate_family_type":
		case "tag_all_walls":
			return true;
		}
	}

	private static string GetTitle(string method, JObject parameters)
	{
		if (method == "manage_revit_templates")
		{
			string action = parameters["action"]?.Value<string>();
			if (string.Equals(action, "import_schedule", StringComparison.OrdinalIgnoreCase)) return "既存集計表をテンプレート化";
			if (string.Equals(action, "register", StringComparison.OrdinalIgnoreCase)) return "テンプレートを登録";
			if (string.Equals(action, "duplicate", StringComparison.OrdinalIgnoreCase)) return "テンプレートを複製";
			return "テンプレートを管理";
		}
		if (method == "dynamo_op")
		{
			if (parameters["registryGraphId"] != null)
			{
				return "登録済みDynamoグラフを実行";
			}
			return "Dynamoグラフを操作";
		}
		Dictionary<string, string> labels = new Dictionary<string, string>
		{
			["manage_revit_templates"] = "Revitテンプレートを管理",
			["delete_element"] = "要素を削除",
			["operate_element"] = "要素を操作",
			["modify_element"] = "要素パラメータを変更",
			["load_family"] = "RFAファミリをプロジェクトにロード",
			["create_sheets"] = "シートにビュー・集計表を配置",
			["create_plan_views"] = "平面ビューを作成",
			["create_3d_views"] = "3Dビューを作成",
			["create_elevations"] = "立面マーカーと立面ビューを作成",
			["create_area_plans"] = "エリアプランを作成",
			["create_section_views"] = "断面ビューを作成",
			["create_stairs"] = "階段を作成",
			["create_adaptive_component"] = "適応コンポーネントを作成",
			["create_wall_type"] = "複層壁タイプを作成",
			["create_material"] = "材料を作成",
			["duplicate_family_type"] = "ファミリタイプを複製",
			["create_schedule"] = "集計表を作成",
			["create_schedule_from_template"] = "テンプレートから集計表を作成",
			["create_family_from_template"] = "RFTからファミリーを作成",
			["create_point_based_element"] = "点配置要素を作成",
			["create_line_based_element"] = "線状要素を作成",
			["create_surface_based_element"] = "面状要素を作成",
			["create_grid"] = "通り芯を作成",
			["create_level"] = "レベルを作成",
			["create_room"] = "部屋を作成",
			["create_dimensions"] = "寸法を作成",
			["create_structural_framing_system"] = "構造フレームを作成",
			["color_elements"] = "要素の色を変更",
			["tag_all_walls"] = "壁にタグを配置",
			["tag_all_rooms"] = "部屋にタグを配置",
			["send_code_to_revit"] = "C#コードを実行",
			["dynamo_build_graph"] = "Dynamoグラフを作成",
			["dynamo_run_code"] = "Dynamoを実行",
			["dynamo_graph_control"] = "Dynamoグラフを操作",
			["export_room_data"] = "部屋データを出力"
		};
		string title;
		return labels.TryGetValue(method, out title) ? title : "Revitの変更を実行";
	}

	private static string GetSummary(string method, JObject parameters)
	{
		if (method == "send_code_to_revit")
		{
			string purpose = parameters["purpose"]?.Value<string>();
			return (string.IsNullOrWhiteSpace(purpose) ? "説明未入力" : purpose.Trim()) + " · 任意C#コード · 実行前に内容確認";
		}
		switch (method)
		{
		case "manage_revit_templates":
		{
			string action = parameters["action"]?.Value<string>() ?? "(操作不明)";
			action = action switch { "register" => "登録", "duplicate" => "複製", "validate" => "検証", "list" => "一覧", "import_schedule" => "既存集計表をテンプレート化", _ => action };
			string name = parameters["name"]?.Value<string>() ?? parameters["templateId"]?.Value<string>() ?? "(名称未指定)";
			string kind = parameters["kind"]?.Value<string>() ?? (string.Equals(parameters["action"]?.Value<string>(), "import_schedule", StringComparison.OrdinalIgnoreCase) ? "schedule" : "");
			string source = parameters["templatePath"]?.Value<string>();
			string scheduleName = parameters["sourceScheduleName"]?.Value<string>();
			string detail = string.IsNullOrWhiteSpace(scheduleName) ? name : $"集計表「{scheduleName}」→ {name}";
			return string.IsNullOrWhiteSpace(source) ? $"{action} · {kind} · {detail}" : $"{action} · {kind} · {detail} · {source}";
		}
		case "create_schedule_from_template":
			return $"登録済みテンプレートID {parameters["templateId"]?.Value<string>() ?? "(未指定)"} から集計表を作成 · 同名の集計表がある場合は中止";
		case "create_family_from_template":
			return $"RFTテンプレート {parameters["templateId"]?.Value<string>() ?? "(未指定)"} · ファミリー「{parameters["familyName"]?.Value<string>() ?? "(名称未指定)"}」 · タイプ {(parameters["familyTypes"] as JArray)?.Count ?? 0} 件 · パラメーター {(parameters["parameters"] as JArray)?.Count ?? 0} 件 · 直方体形状 {(parameters["boxes"] as JArray)?.Count ?? 0} 個 · 既存ファミリーは上書きしない · Undo後もRFAファイルは残る";
		case "duplicate_family_type":
		{
			string typeName = parameters["newTypeName"]?.Value<string>() ?? "(名称未指定)";
			int valueCount = (parameters["values"] as JObject)?.Count ?? 0;
			return $"新タイプ「{typeName}」 · 元タイプID {parameters["sourceTypeId"]?.Value<long>()} · 型パラメータ {valueCount} 件";
		}
		case "create_material":
		{
			string materialName = parameters["name"]?.Value<string>() ?? "(名称未指定)";
			return $"材料「{materialName}」 · RGB {parameters["red"]?.Value<int>()},{parameters["green"]?.Value<int>()},{parameters["blue"]?.Value<int>()} · 透明度 {parameters["transparency"]?.Value<int>() ?? 0}%";
		}
		case "create_wall_type":
		{
			string name = parameters["wallTypeName"]?.Value<string>() ?? "(名称未指定)";
			int layerCount = (parameters["layers"] as JArray)?.Count ?? 0;
			return $"壁タイプ「{name}」 · レイヤー {layerCount} 層 · 元タイプID {parameters["sourceWallTypeId"]?.Value<long>()}";
		}
		case "create_surface_based_element":
		{
			if (!(parameters["data"] is JArray surfaces))
			{
				break;
			}
			int roofs = surfaces.OfType<JObject>().Count((JObject item) => string.Equals(item["category"]?.Value<string>(), "OST_Roofs", StringComparison.OrdinalIgnoreCase) || item["roofEdgeSlopes"] is JArray);
			int pitchedEdges = surfaces.OfType<JObject>().Sum((JObject item) => (item["roofEdgeSlopes"] as JArray)?.Count((JToken edge) => edge.Type != JTokenType.Null) ?? 0);
			int openings = surfaces.OfType<JObject>().Sum((JObject item) => (item["boundary"]?["innerLoops"] as JArray)?.Count ?? 0);
			List<string> names = (from item in surfaces.OfType<JObject>()
				select item["name"]?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Take(3).ToList();
			string sample = string.Join(", ", names);
			if (surfaces.Count > names.Count)
			{
				sample += " …";
			}
			return $"面状要素 {surfaces.Count} 件 · 勾配屋根 {roofs} 件 · 勾配辺 {pitchedEdges} 本 · 内側輪郭 {openings} 件" + ((sample.Length == 0) ? "" : (" · " + sample));
		}
		}
		if (method == "create_sheets" && parameters["data"] is JArray sheets)
		{
			List<string> numbers = (from item in sheets.OfType<JObject>()
				select item["sheetNumber"]?.Value<string>() into number
				where !string.IsNullOrWhiteSpace(number)
				select number).Take(4).ToList();
			string sample2 = string.Join(", ", numbers);
			if (sheets.Count > numbers.Count)
			{
				sample2 += " …";
			}
			int viewportCount = sheets.OfType<JObject>().Sum((JObject item) => (item["viewports"] as JArray)?.Count ?? 0);
			int scheduleCount = sheets.OfType<JObject>().Sum((JObject item) => (item["schedules"] as JArray)?.Count ?? 0);
			return $"シート {sheets.Count} 枚 · ビュー {viewportCount} 件 · 集計表 {scheduleCount} 件" + ((sample2.Length == 0) ? "" : (" · " + sample2));
		}
		if (method == "create_plan_views" && parameters["data"] is JArray views)
		{
			List<string> names2 = (from item in views.OfType<JObject>()
				select item["viewName"]?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Take(3).ToList();
			string sample3 = string.Join(", ", names2);
			if (views.Count > names2.Count)
			{
				sample3 += " …";
			}
			return $"平面ビュー {views.Count} 件" + ((sample3.Length == 0) ? "" : (" · " + sample3));
		}
		if (method == "create_3d_views" && parameters["data"] is JArray views3d)
		{
			List<string> names3 = (from item in views3d.OfType<JObject>()
				select item["viewName"]?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Take(3).ToList();
			string sample4 = string.Join(", ", names3);
			if (views3d.Count > names3.Count)
			{
				sample4 += " …";
			}
			int boxed = views3d.OfType<JObject>().Count((JObject item) => item["sectionBox"] != null);
			return $"3Dビュー {views3d.Count} 件 · 範囲ボックス {boxed} 件" + ((sample4.Length == 0) ? "" : (" · " + sample4));
		}
		if (method == "create_elevations" && parameters["data"] is JArray markers)
		{
			int elevationCount = markers.OfType<JObject>().Sum((JObject item) => (item["elevations"] as JArray)?.Count ?? 0);
			return $"立面マーカー {markers.Count} 個 · ビュー {elevationCount} 件";
		}
		if (method == "create_area_plans" && parameters["data"] is JArray areaPlans)
		{
			List<string> names4 = (from item in areaPlans.OfType<JObject>()
				select item["viewName"]?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Take(3).ToList();
			string sample5 = string.Join(", ", names4);
			if (areaPlans.Count > names4.Count)
			{
				sample5 += " …";
			}
			return $"エリアプラン {areaPlans.Count} 件" + ((sample5.Length == 0) ? "" : (" · " + sample5));
		}
		if (method == "create_section_views" && parameters["data"] is JArray sections)
		{
			List<string> names5 = (from item in sections.OfType<JObject>()
				select item["viewName"]?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Take(3).ToList();
			string sample6 = string.Join(", ", names5);
			if (sections.Count > names5.Count)
			{
				sample6 += " …";
			}
			return $"断面ビュー {sections.Count} 件" + ((sample6.Length == 0) ? "" : (" · " + sample6));
		}
		switch (method)
		{
		case "create_stairs":
		{
			string type = ((parameters["stairsTypeId"] == null) ? "既定タイプ" : $"タイプID {parameters["stairsTypeId"].Value<long>()}");
			return $"階段 1 基 · {type} · レベル {parameters["baseLevelId"]?.Value<long>()} → {parameters["topLevelId"]?.Value<long>()}";
		}
		case "create_adaptive_component":
			if (parameters["placements"] is JArray adaptivePlacements)
			{
				int pointCount = adaptivePlacements.OfType<JObject>().Sum((JObject item) => (item["points"] as JArray)?.Count ?? 0);
				return $"適応コンポーネント {adaptivePlacements.Count} 個 · 配置点 合計 {pointCount} 個";
			}
			return $"適応コンポーネント 1 個 · タイプID {parameters["typeId"]?.Value<long>()} · 配置点 {(parameters["points"] as JArray)?.Count ?? 0} 個";
		case "create_schedule":
			if (parameters["data"] is JArray schedules)
			{
				List<string> names6 = (from item in schedules.OfType<JObject>()
					select item["name"]?.Value<string>() into value
					where !string.IsNullOrWhiteSpace(value)
					select value).Take(3).ToList();
				string sample7 = string.Join(", ", names6);
				if (schedules.Count > names6.Count)
				{
					sample7 += " …";
				}
				int fields = schedules.OfType<JObject>().Sum((JObject item) => (item["fields"] as JArray)?.Count ?? 0);
				return $"集計表 {schedules.Count} 件 · フィールド {fields} 件" + ((sample7.Length == 0) ? "" : (" · " + sample7));
			}
			break;
		}
		if (method == "load_family")
		{
			string fileName = Path.GetFileName(parameters["filePath"]?.Value<string>() ?? "RFA");
			string symbolName = parameters["symbolName"]?.Value<string>();
			return (symbolName == null) ? (fileName + " · ファミリ内の全タイプ") : (fileName + " · タイプ " + symbolName);
		}
		JArray ids = parameters["elementIds"] as JArray;
		JArray data = parameters["data"] as JArray;
		if (method == "delete_element" && ids != null)
		{
			IEnumerable<string> sampleIds = from item in ids.Take(5)
				select item?.Value<string>() into value
				where !string.IsNullOrWhiteSpace(value)
				select value;
			string sample8 = string.Join(", ", sampleIds);
			if (ids.Count > 5)
			{
				sample8 += " …";
			}
			return $"削除対象 {ids.Count} 要素 · 関連要素も削除される場合があります" + ((sample8.Length == 0) ? "" : (" · ID " + sample8));
		}
		if (method == "operate_element")
		{
			return string.Format("{0} · 対象 {1} 件", parameters["data"]?["action"]?.Value<string>() ?? "操作", ids?.Count ?? (parameters["data"]?["elementIds"] as JArray)?.Count ?? 0);
		}
		if (ids != null)
		{
			return "対象要素 " + ids.Count + " 件";
		}
		if (data != null)
		{
			return "処理対象 " + data.Count + " 件";
		}
		if (parameters["nodes"] is JArray nodes)
		{
			return "ノード " + nodes.Count + " 件";
		}
		return parameters.Properties().Any() ? "変更内容を確認してください" : method;
	}

	private static string GetFingerprint(string method, JObject parameters)
	{
		return WriteOperationJournal.CreateFingerprint(method, parameters);
	}

	private void TrimHistory()
	{
		foreach (WriteApprovalProposal old in (from item in _proposals
			where !IsInFlightStatus(item.Status)
			orderby item.CreatedAt descending
			select item).Skip(100).ToList())
		{
			_proposals.Remove(old);
		}
	}

	private void PersistIdempotency(WriteApprovalProposal proposal)
	{
		if (proposal == null || !string.Equals(proposal.Method, "create_family_from_template", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(proposal.Fingerprint)) return;
		_operationJournal.Record(new WriteOperationJournal.Entry
		{
			Fingerprint = proposal.Fingerprint,
			ProposalId = proposal.ProposalId,
			Method = proposal.Method,
			Title = proposal.Title,
			Summary = proposal.Summary,
			Status = proposal.Status,
			Error = proposal.Error,
			ResultJson = proposal.ResultJson,
			UndoStatus = proposal.UndoStatus,
			TimestampUtc = DateTime.UtcNow
		});
	}

	private void AppendAudit(string action, WriteApprovalProposal proposal, string detail)
	{
		DateTime utcNow = DateTime.UtcNow;
		string proposalId = proposal?.ProposalId;
		string command = proposal?.Method;
		string title = proposal?.Title;
		string summary = proposal?.Summary;
		string risk = proposal?.Risk;
		string referenceId = proposal?.ReferenceId;
		string referenceVersion = proposal?.ReferenceVersion;
		string status;
		switch (action)
		{
		default:
			status = proposal?.Status;
			break;
		case "rejected":
			status = "却下";
			break;
		case "approved":
		case "approved_in_batch":
			status = "実行待ち";
			break;
		}
		var entry = new
		{
			sessionId = _sessionId,
			timestampUtc = utcNow,
			action = action,
			proposalId = proposalId,
			command = command,
			title = title,
			summary = summary,
			risk = risk,
			referenceId = referenceId,
			referenceVersion = referenceVersion,
			status = status,
			error = LimitAuditText(proposal?.Error),
			resultSummary = GetAuditResultSummary(proposal?.ResultJson),
			detail = LimitAuditText(detail)
		};
		RotateAuditIfNeeded();
		File.AppendAllText(_auditPath, JsonConvert.SerializeObject(entry) + Environment.NewLine, Encoding.UTF8);
	}

	private void RotateAuditIfNeeded()
	{
		FileInfo current = new FileInfo(_auditPath);
		if (current.Exists && current.Length >= 8388608)
		{
			string directory = Path.GetDirectoryName(_auditPath);
			string archivePath = Path.Combine(directory, "approval-audit.archive." + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'") + ".jsonl");
			File.Move(_auditPath, archivePath);
		}
	}

	private static JToken GetAuditResultSummary(string resultJson)
	{
		if (string.IsNullOrWhiteSpace(resultJson))
		{
			return JValue.CreateNull();
		}
		try
		{
			JToken parsed = JToken.Parse(resultJson);
			if (!(parsed is JObject result))
			{
				return JValue.CreateNull();
			}
			JObject summary = new JObject();
			string[] scalarFields = new string[17]
			{
				"success", "elementId", "uniqueId", "typeId", "createdCount", "processedCount", "failedCount", "updatedCount", "deletedCount", "requestedCount",
				"deletedRequestedCount", "deletedDependentCount", "deletedElementIdsTruncated", "placementPointCount", "count", "total", "hasMore"
			};
			string[] array = scalarFields;
			foreach (string field in array)
			{
				JToken value = result[field];
				if (value is JValue)
				{
					summary[field] = value.DeepClone();
				}
			}
			string[] collectionFields = new string[6] { "deletedElementIds", "instances", "elements", "created", "results", "items" };
			string[] array2 = collectionFields;
			foreach (string field2 in array2)
			{
				if (result[field2] is JArray collection)
				{
					summary[field2 + "Count"] = collection.Count;
					break;
				}
			}
			return summary.HasValues ? ((JToken)summary) : ((JToken)JValue.CreateNull());
		}
		catch
		{
			return JValue.CreateNull();
		}
	}

	private static string LimitAuditText(string value)
	{
		if (string.IsNullOrEmpty(value) || value.Length <= 2000)
		{
			return value;
		}
		return value.Substring(0, 2000) + "…";
	}
}
