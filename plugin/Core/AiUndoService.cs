using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core;

/// <summary>
/// Enables a guarded native Revit Undo for the most recent AI operation only.
/// It offers native Undo/Redo only for the latest AI operation and only while
/// no later document change has made Revit's native history ambiguous.
/// </summary>
public sealed class AiUndoService : IExternalEventHandler
{
	public sealed class UndoState
	{
		public string ProposalId { get; set; }
		public string TransactionName { get; set; }
		public string DocumentKey { get; set; }
		public bool CanUndo { get; set; }
		public bool CanRedo { get; set; }
		public bool UsesElementJournal { get; set; }
		public IList<int> ElementIds { get; set; }
		public IList<int> OwnedElementIds { get; set; }
		public JObject ReplayParameters { get; set; }
		public string Message { get; set; }
	}

	private enum RequestedAction
	{
		None,
		Undo,
		Redo
	}

	private static readonly Lazy<AiUndoService> LazyInstance = new Lazy<AiUndoService>(() => new AiUndoService());
	private readonly object _sync = new object();
	private ExternalEvent _externalEvent;
	private string _activeProposalId;
	private readonly List<string> _transactionNames = new List<string>();
	private readonly HashSet<string> _documentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	private readonly HashSet<int> _operationAddedIds = new HashSet<int>();
	private readonly HashSet<int> _operationFloorIds = new HashSet<int>();
	private readonly HashSet<int> _journalElementIds = new HashSet<int>();
	private readonly HashSet<int> _journalOwnedElementIds = new HashSet<int>();
	private readonly HashSet<int> _journalCommitAddedIds = new HashSet<int>();
	private readonly HashSet<int> _journalCommitFloorIds = new HashSet<int>();
	private JObject _activeParameters;
	private string _activeMethod;
	private bool _handlingJournalTransaction;
	private UndoState _lastState = new UndoState { CanUndo = false, Message = "AI操作のUndo対象はありません。" };
	private UndoState _stateBeforeOperation;
	private RequestedAction _requestedAction;
	private int _undoStepsRemaining;
	private int _redoStepsRemaining;
	private int _undoStepsBeforeOperation;
	private int _redoStepsBeforeOperation;
	private Stopwatch _requestTimer;
	private bool _postCommandQueued;
	private const int RequestTimeoutMilliseconds = 15000;

	public static AiUndoService Instance => LazyInstance.Value;

	public static bool ShouldTrackOperation(string method, JObject parameters)
	{
		if (string.Equals(method, "operate_element", StringComparison.Ordinal))
		{
			string action = parameters?["data"]?["action"]?.Value<string>();
			if (string.Equals(action, "Select", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(action, "SelectionBox", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
		}
		// View navigation and read/selection calls do not change the model's
		// native transaction history. They must not replace the current undo target.
		if (method == "activate_view" || method == "select_elements_by_id" ||
			method == "manage_revit_templates" ||
			method == "select_stored_elements" || method == "get_current_view_info" ||
			method == "get_current_view_elements" || method == "get_active_view_info" ||
			method == "get_active_view_elements" || method == "get_active_selection" ||
			method == "get_selected_elements" || method == "get_available_family_types" ||
			method == "list_family_types" || method == "list_views" ||
			method == "get_revit_project_info" || method == "get_materials" ||
			method == "get_materials_by_element" || method == "get_materials_by_elements" ||
			method == "search_materials" || method == "get_material_quantities" ||
			method == "analyze_model_statistics" || method == "get_revit_diagnostics" ||
			method == "get_revit_status" || method == "resolve_revit_targets" ||
			method == "list_stored_elements" || method == "filter_elements" ||
			method == "filter_stored_elements_by_parameter")
		{
			return false;
		}
		return true;
	}

	private AiUndoService() { }

	public void Initialize(UIControlledApplication application)
	{
		lock (_sync)
		{
			if (_externalEvent == null)
			{
				_externalEvent = ExternalEvent.Create(this);
			}
		}
		application.ControlledApplication.DocumentChanged += OnDocumentChanged;
	}

	public void Shutdown(UIControlledApplication application)
	{
		application.ControlledApplication.DocumentChanged -= OnDocumentChanged;
		lock (_sync)
		{
			_externalEvent?.Dispose();
			_externalEvent = null;
		}
	}

	public void BeginOperation(string proposalId, string method = null, JObject parameters = null)
	{
		lock (_sync)
		{
			_stateBeforeOperation = CopyState(_lastState);
			_undoStepsBeforeOperation = _undoStepsRemaining;
			_redoStepsBeforeOperation = _redoStepsRemaining;
			_activeProposalId = proposalId;
			_activeMethod = method;
			_activeParameters = parameters == null ? null : (JObject)parameters.DeepClone();
			_transactionNames.Clear();
			_documentKeys.Clear();
			_operationAddedIds.Clear();
			_operationFloorIds.Clear();
			_requestedAction = RequestedAction.None;
			_requestTimer = null;
			_postCommandQueued = false;
			_undoStepsRemaining = 0;
			_redoStepsRemaining = 0;
			_lastState = new UndoState
			{
				ProposalId = proposalId,
				CanUndo = false,
				Message = "AI操作を実行中です。"
			};
		}
	}

	public UndoState CompleteOperation(string proposalId, bool succeeded)
	{
		lock (_sync)
		{
			if (_activeProposalId != proposalId)
			{
				return GetStateLocked();
			}

			_activeProposalId = null;
			if (_transactionNames.Count == 0 && _documentKeys.Count == 0)
			{
				// A navigation/utility request can pass through the write pipeline
				// without committing a Revit transaction. Preserve the previous
				// eligible AI undo instead of replacing it with an empty state.
				_lastState = _stateBeforeOperation ?? new UndoState { CanUndo = false, Message = "AI操作のUndo対象はありません。" };
				_undoStepsRemaining = _undoStepsBeforeOperation;
				_redoStepsRemaining = _redoStepsBeforeOperation;
				if (succeeded && (_lastState.CanUndo || _lastState.CanRedo))
				{
					_lastState.Message = "モデル変更を伴わない操作でした。直前のUndo/Redo対象を維持しています。";
				}
				_stateBeforeOperation = null;
				_transactionNames.Clear();
				_documentKeys.Clear();
				_activeParameters = null;
				_activeMethod = null;
				return GetStateLocked();
			}
			_stateBeforeOperation = null;
			if (!succeeded)
			{
				_lastState = new UndoState { ProposalId = proposalId, CanUndo = false, Message = "失敗した操作はUndo対象にできません。" };
			}
			else if (_transactionNames.Count == 0 || _documentKeys.Count != 1)
			{
				string reason = _transactionNames.Count == 0
					? "Revitの変更トランザクションを検出できませんでした。"
					: "複数のRevitドキュメントに変更があったため、安全のためUndoを無効にしました。";
				_lastState = new UndoState { ProposalId = proposalId, CanUndo = false, Message = reason };
			}
			else if (succeeded && IsFloorCreation(_activeMethod, _activeParameters) && _operationFloorIds.Count > 0 && _documentKeys.Count == 1)
			{
				_journalElementIds.Clear();
				_journalElementIds.UnionWith(_operationFloorIds);
				_undoStepsRemaining = 1;
				_redoStepsRemaining = 0;
				_lastState = new UndoState
				{
					ProposalId = proposalId,
					TransactionName = "面状要素を作成",
					DocumentKey = _documentKeys.Single(),
					UsesElementJournal = true,
					ElementIds = _journalElementIds.ToList(),
					OwnedElementIds = _operationAddedIds.ToList(),
					ReplayParameters = _activeParameters == null ? null : (JObject)_activeParameters.DeepClone(),
					CanUndo = true,
					Message = "面状要素をUndoできます。ビュー切替は影響しません。"
				};
				_journalOwnedElementIds.Clear();
				_journalOwnedElementIds.UnionWith(_operationAddedIds);
			}
			else
			{
				_undoStepsRemaining = _transactionNames.Count;
				_redoStepsRemaining = 0;
				_lastState = new UndoState
				{
					ProposalId = proposalId,
					TransactionName = _transactionNames[0],
					DocumentKey = _documentKeys.Single(),
					CanUndo = true,
				Message = _undoStepsRemaining > 1
					? $"直前のAI操作をUndoできます（{_undoStepsRemaining} 段階）。"
					: "直前のAI操作をRevitのUndoで戻せます。"
				};
			}
			_transactionNames.Clear();
			_documentKeys.Clear();
			_operationAddedIds.Clear();
			_operationFloorIds.Clear();
			_activeParameters = null;
			_activeMethod = null;
			_activeParameters = null;
			_activeMethod = null;
			return GetStateLocked();
		}
	}

	public UndoState GetState()
	{
		lock (_sync)
		{
			return GetStateLocked();
		}
	}

	public bool RequestUndo(string proposalId, out string message) => RequestRevitAction(proposalId, RequestedAction.Undo, out message);

	public bool RequestRedo(string proposalId, out string message) => RequestRevitAction(proposalId, RequestedAction.Redo, out message);

	private bool RequestRevitAction(string proposalId, RequestedAction action, out string message)
	{
		lock (_sync)
		{
			if (_externalEvent == null)
			{
				message = "Undo機能が初期化されていません。Revitを再起動してください。";
				return false;
			}
			bool available = action == RequestedAction.Undo ? _lastState.CanUndo : _lastState.CanRedo;
			if (!available || _lastState.ProposalId != proposalId)
			{
				message = _lastState.ProposalId == proposalId && !string.IsNullOrWhiteSpace(_lastState.Message)
					? _lastState.Message
					: action == RequestedAction.Undo
						? "この履歴は現在のUndo対象ではありません。最新のAI操作だけUndoできます。"
						: "この履歴は現在のRedo対象ではありません。直前にUndoしたAI操作だけRedoできます.";
				return false;
			}
			if (_requestedAction != RequestedAction.None)
			{
				message = "Undo/Redoを実行中です。完了をお待ちください。";
				return false;
			}

			_requestedAction = action;
			_requestTimer = Stopwatch.StartNew();
			_postCommandQueued = false;
			_lastState.CanUndo = false;
			_lastState.CanRedo = false;
			_lastState.Message = action == RequestedAction.Undo ? "RevitにUndoを要求しました。" : "RevitにRedoを要求しました。";
			try
			{
				ExternalEventRequest result = _externalEvent.Raise();
				if (result == ExternalEventRequest.Denied)
				{
					_requestedAction = RequestedAction.None;
					_requestTimer = null;
					SetAvailability(true);
					_lastState.Message = action == RequestedAction.Undo ? "RevitがUndo要求を受け付けませんでした。" : "RevitがRedo要求を受け付けませんでした。";
					message = _lastState.Message;
					return false;
				}
				message = _lastState.Message;
				return true;
			}
			catch (Exception ex)
			{
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				SetAvailability(true);
				_lastState.Message = "Undo要求を送信できませんでした: " + ex.Message;
				message = _lastState.Message;
				return false;
			}
		}
	}

	public void Execute(UIApplication application)
	{
		try
		{
			string activeDocumentKey = GetDocumentKey(application.ActiveUIDocument?.Document);
			lock (_sync)
			{
				if (_requestedAction == RequestedAction.None || string.IsNullOrEmpty(_lastState.ProposalId))
				{
					return;
				}
				if (_requestTimer != null && _requestTimer.ElapsedMilliseconds >= RequestTimeoutMilliseconds)
				{
					QuarantineTimedOutRequest();
					return;
				}
				if (!string.Equals(_lastState.DocumentKey, activeDocumentKey, StringComparison.OrdinalIgnoreCase))
				{
					RequestedAction action = _requestedAction;
					_requestedAction = RequestedAction.None;
					_requestTimer = null;
					SetAvailability(true);
					_lastState.Message = "操作を行ったRevitドキュメントをアクティブにしてから実行してください。";
					return;
				}
			}
			RequestedAction requestedAction;
			UndoState actionState;
			lock (_sync)
			{
				requestedAction = _requestedAction;
				actionState = CopyState(_lastState);
			}
			if (actionState.UsesElementJournal)
			{
				ExecuteElementJournalAction(application, requestedAction, actionState);
				return;
			}
			PostableCommand command = requestedAction == RequestedAction.Redo ? PostableCommand.Redo : PostableCommand.Undo;
			RevitCommandId commandId = RevitCommandId.LookupPostableCommandId(command);
			if (application.CanPostCommand(commandId))
			{
				application.PostCommand(commandId);
				lock (_sync) _postCommandQueued = true;
			}
			else
			{
				lock (_sync)
				{
					_requestedAction = RequestedAction.None;
					_requestTimer = null;
					SetAvailability(true);
					_lastState.Message = requestedAction == RequestedAction.Undo ? "現在のRevit状態ではUndoを実行できません。" : "現在のRevit状態ではRedoを実行できません。";
				}
			}
		}
		catch (Exception ex)
		{
			lock (_sync)
			{
				RequestedAction action = _requestedAction;
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				SetAvailability(true);
				_lastState.Message = "Undo/Redo要求に失敗しました: " + ex.Message;
			}
		}
	}

	private void ExecuteElementJournalAction(UIApplication application, RequestedAction action, UndoState state)
	{
		Autodesk.Revit.DB.Document document = application.ActiveUIDocument?.Document;
		string operationProposalId = state.ProposalId;
		try
		{
			if (!string.Equals(GetDocumentKey(document), state.DocumentKey, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("作成元のRevitドキュメントをアクティブにしてください。");
			}
			if (action == RequestedAction.Undo)
			{
				HashSet<int> ownedIds = new HashSet<int>(state.OwnedElementIds ?? Array.Empty<int>());
				List<Autodesk.Revit.DB.ElementId> targets = (state.ElementIds ?? Array.Empty<int>())
					.Select(id => new Autodesk.Revit.DB.ElementId(id))
					.ToList();
				if (targets.Count == 0 || targets.Any(id => !(document.GetElement(id) is Autodesk.Revit.DB.Floor)))
				{
					throw new InvalidOperationException("Undo対象の床が見つからないか、床以外に置き換わっています。");
				}
				lock (_sync) _handlingJournalTransaction = true;
				using (Autodesk.Revit.DB.Transaction transaction = new Autodesk.Revit.DB.Transaction(document, "AI操作のUndo（床作成）"))
				{
					transaction.Start();
					ICollection<Autodesk.Revit.DB.ElementId> deletedIds = document.Delete(targets);
					if (deletedIds.Any(id => !ownedIds.Contains(ToIntId(id))))
					{
						transaction.RollBack();
						throw new InvalidOperationException("Undo対象以外の要素も削除されるため、中止しました。");
					}
					transaction.Commit();
				}
				lock (_sync)
				{
					_handlingJournalTransaction = false;
					_requestedAction = RequestedAction.None;
					_requestTimer = null;
					_undoStepsRemaining = 0;
					_redoStepsRemaining = 1;
					_lastState.CanUndo = false;
					_lastState.CanRedo = true;
					_lastState.ElementIds = new List<int>();
					_lastState.Message = "AI作成床をUndoしました。ビューは維持されています。Redoできます。";
				}
				WriteApprovalCoordinator.Instance.RecordUndoCompleted(operationProposalId);
			}
			else
			{
				List<Autodesk.Revit.DB.ElementId> recreatedFloorIds;
				lock (_sync)
				{
					_handlingJournalTransaction = true;
					_journalCommitAddedIds.Clear();
					_journalCommitFloorIds.Clear();
				}
				using (Autodesk.Revit.DB.Transaction transaction = new Autodesk.Revit.DB.Transaction(document, "AI操作のRedo（床作成）"))
				{
					transaction.Start();
					recreatedFloorIds = RecreateFloors(document, state.ReplayParameters);
					if (recreatedFloorIds.Count != (state.ReplayParameters?["data"] as JArray)?.Count)
					{
						transaction.RollBack();
						throw new InvalidOperationException("Redoで再作成できた床の数が元の操作と一致しません。");
					}
					transaction.Commit();
				}
				lock (_sync)
				{
					_handlingJournalTransaction = false;
					_journalElementIds.Clear();
					_journalElementIds.UnionWith(recreatedFloorIds.Select(ToIntId));
					_journalOwnedElementIds.Clear();
					_journalOwnedElementIds.UnionWith(_journalCommitAddedIds);
					_lastState.ElementIds = _journalElementIds.ToList();
					_lastState.OwnedElementIds = _journalOwnedElementIds.ToList();
					_requestedAction = RequestedAction.None;
					_requestTimer = null;
					_undoStepsRemaining = 1;
					_redoStepsRemaining = 0;
					_lastState.CanUndo = true;
					_lastState.CanRedo = false;
					_lastState.Message = "AI作成床をRedoしました。ビューは維持されています。もう一度Undoできます。";
				}
				WriteApprovalCoordinator.Instance.RecordRedoCompleted(operationProposalId);
			}
		}
		catch (Exception ex)
		{
			lock (_sync)
			{
				_handlingJournalTransaction = false;
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				SetAvailability(true);
				_lastState.Message = "AI操作のUndo/Redoを完了できませんでした。モデルは確認してから再試行してください: " + ex.Message;
			}
		}
	}

	private static List<Autodesk.Revit.DB.ElementId> RecreateFloors(Autodesk.Revit.DB.Document document, JObject parameters)
	{
		JArray data = parameters?["data"] as JArray ?? throw new InvalidOperationException("床の再作成情報がありません。");
		List<Autodesk.Revit.DB.ElementId> createdIds = new List<Autodesk.Revit.DB.ElementId>();
		foreach (JObject item in data)
		{
			double baseLevelMm = item["baseLevel"]?.Value<double>() ?? 0;
			double baseOffsetMm = item["baseOffset"]?.Value<double>() ?? 0;
			double baseLevelFeet = baseLevelMm / 304.8;
			List<Autodesk.Revit.DB.Level> levels = new Autodesk.Revit.DB.FilteredElementCollector(document)
				.OfClass(typeof(Autodesk.Revit.DB.Level))
				.ToElements()
				.OfType<Autodesk.Revit.DB.Level>()
				.ToList();
			Autodesk.Revit.DB.Level level = levels
				.OrderBy(candidate => Math.Abs(candidate.Elevation - baseLevelFeet))
				.FirstOrDefault() ?? throw new InvalidOperationException("床の基準レベルが見つかりません。");
			int typeId = item["typeId"]?.Value<int>() ?? -1;
			Autodesk.Revit.DB.FloorType floorType = document.GetElement(new Autodesk.Revit.DB.ElementId(typeId)) as Autodesk.Revit.DB.FloorType;
			floorType ??= new Autodesk.Revit.DB.FilteredElementCollector(document)
				.OfClass(typeof(Autodesk.Revit.DB.FloorType))
				.ToElements()
				.OfType<Autodesk.Revit.DB.FloorType>()
				.FirstOrDefault() ?? throw new InvalidOperationException("床タイプが見つかりません。");
			JArray segments = item["boundary"]?["outerLoop"] as JArray ?? throw new InvalidOperationException("床の外周境界がありません。");
			List<Autodesk.Revit.DB.Curve> curves = new List<Autodesk.Revit.DB.Curve>();
			foreach (JObject segment in segments)
			{
				JObject p0 = segment["p0"] as JObject ?? throw new InvalidOperationException("境界線の始点がありません。");
				JObject p1 = segment["p1"] as JObject ?? throw new InvalidOperationException("境界線の終点がありません。");
				Autodesk.Revit.DB.XYZ start = new Autodesk.Revit.DB.XYZ((double)p0["x"] / 304.8, (double)p0["y"] / 304.8, (double)p0["z"] / 304.8);
				Autodesk.Revit.DB.XYZ end = new Autodesk.Revit.DB.XYZ((double)p1["x"] / 304.8, (double)p1["y"] / 304.8, (double)p1["z"] / 304.8);
				curves.Add(Autodesk.Revit.DB.Line.CreateBound(start, end));
			}
			Autodesk.Revit.DB.CurveLoop loop = Autodesk.Revit.DB.CurveLoop.Create(curves);
			Autodesk.Revit.DB.Floor floor = Autodesk.Revit.DB.Floor.Create(document, new List<Autodesk.Revit.DB.CurveLoop> { loop }, floorType.Id, level.Id);
			Autodesk.Revit.DB.Parameter offset = floor.get_Parameter(Autodesk.Revit.DB.BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
			if (offset != null && !offset.IsReadOnly)
			{
				offset.Set((baseOffsetMm + baseLevelMm) / 304.8 - level.Elevation);
			}
			createdIds.Add(floor.Id);
		}
		return createdIds;
	}

	public string GetName() => "Undo latest AI Revit transaction";

	private void OnDocumentChanged(object sender, DocumentChangedEventArgs args)
	{
		string completedProposalId = null;
		bool wasRedo = false;
		lock (_sync)
		{
			Autodesk.Revit.DB.Document changedDocument = args.GetDocument();
			string changedDocumentKey = GetDocumentKey(changedDocument);
			bool isUndo = args.Operation == UndoOperation.TransactionUndone;
			bool isRedo = args.Operation == UndoOperation.TransactionRedone;
			if (_handlingJournalTransaction)
			{
				if (args.Operation == UndoOperation.TransactionCommitted)
				{
					foreach (Autodesk.Revit.DB.ElementId id in args.GetAddedElementIds())
					{
						_journalCommitAddedIds.Add(ToIntId(id));
						if (changedDocument.GetElement(id) is Autodesk.Revit.DB.Floor)
						{
							_journalCommitFloorIds.Add(ToIntId(id));
						}
					}
				}
				return;
			}
			// Undo history is document-scoped. Activity in another open document
			// cannot change the native history for this tracked operation.
			if (_requestedAction != RequestedAction.None &&
				!string.Equals(changedDocumentKey, _lastState.DocumentKey, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			if ((_requestedAction == RequestedAction.Undo && isUndo) || (_requestedAction == RequestedAction.None && _lastState.CanUndo && isUndo))
			{
				completedProposalId = _lastState.ProposalId;
				int changedSteps = Math.Max(1, args.GetTransactionNames()?.Count ?? 0);
				changedSteps = Math.Min(changedSteps, _undoStepsRemaining);
				_undoStepsRemaining -= changedSteps;
				_redoStepsRemaining += changedSteps;
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				_lastState.CanUndo = _undoStepsRemaining > 0;
				_lastState.CanRedo = _redoStepsRemaining > 0;
				_lastState.Message = _undoStepsRemaining > 0
					? $"AI操作を一部Undoしました（残り {_undoStepsRemaining} 段階）。続けてUndoできます。"
					: "AI操作をUndoしました。Redoで元に戻せます。";
			}
			else if ((_requestedAction == RequestedAction.Redo && isRedo) || (_requestedAction == RequestedAction.None && _lastState.CanRedo && isRedo))
			{
				completedProposalId = _lastState.ProposalId;
				wasRedo = true;
				int changedSteps = Math.Max(1, args.GetTransactionNames()?.Count ?? 0);
				changedSteps = Math.Min(changedSteps, _redoStepsRemaining);
				_redoStepsRemaining -= changedSteps;
				_undoStepsRemaining += changedSteps;
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				_lastState.CanRedo = _redoStepsRemaining > 0;
				_lastState.CanUndo = _undoStepsRemaining > 0;
				_lastState.Message = _redoStepsRemaining > 0
					? $"AI操作を一部Redoしました（残り {_redoStepsRemaining} 段階）。続けてRedoできます。"
					: "AI操作をRedoしました。もう一度Undoできます。";
			}
			else if (_requestedAction != RequestedAction.None)
			{
				// A commit/redo/other document change raced with the queued Undo.
				// Cancel it so the posted command cannot undo somebody else's work.
				_requestedAction = RequestedAction.None;
				_requestTimer = null;
				_lastState.CanUndo = false;
				_lastState.CanRedo = false;
				_undoStepsRemaining = 0;
				_redoStepsRemaining = 0;
				_lastState.Message = "Undo/Redo要求中に別のRevit変更を検出したため、安全のため中止しました。";
			}
			else if (!string.IsNullOrEmpty(_activeProposalId) && args.Operation == UndoOperation.TransactionCommitted)
			{
				// create_family_from_template builds and saves the RFA in a separate
				// background family document, then loads it into the active project.
				// The RFA file is an external deliverable; only the project load belongs
				// to the active document's native Undo history.
				if (string.Equals(_activeMethod, "create_family_from_template", StringComparison.Ordinal) && changedDocument.IsFamilyDocument)
				{
					return;
				}
				_documentKeys.Add(GetDocumentKey(args.GetDocument()));
				_transactionNames.AddRange(args.GetTransactionNames() ?? Array.Empty<string>());
				foreach (Autodesk.Revit.DB.ElementId id in args.GetAddedElementIds())
				{
					_operationAddedIds.Add(ToIntId(id));
					if (changedDocument.GetElement(id) is Autodesk.Revit.DB.Floor)
					{
						_operationFloorIds.Add(ToIntId(id));
					}
				}
				return;
			}
			else if ((_lastState.CanUndo || _lastState.CanRedo) && _lastState.UsesElementJournal &&
				args.Operation == UndoOperation.TransactionCommitted &&
				string.Equals(changedDocumentKey, _lastState.DocumentKey, StringComparison.OrdinalIgnoreCase) &&
				AreJournalElementsUnaffected(_lastState, args))
			{
				_lastState.Message = _lastState.CanUndo
					? "AI作成床だけをUndoできます。別ビューや無関係な編集は変更しません。"
					: "AI作成床だけをRedoできます。別ビューや無関係な編集は変更しません。";
				return;
			}
			else if ((_lastState.CanUndo || _lastState.CanRedo) &&
				args.Operation == UndoOperation.TransactionCommitted &&
				string.Equals(changedDocumentKey, _lastState.DocumentKey, StringComparison.OrdinalIgnoreCase))
			{
				_lastState.CanUndo = false;
				_lastState.CanRedo = false;
				_undoStepsRemaining = 0;
				_redoStepsRemaining = 0;
				IList<string> laterTransactions = args.GetTransactionNames() ?? new List<string>();
				string transactionDetail = laterTransactions.Count == 0
					? string.Empty
					: "（後続操作: " + string.Join(" / ", laterTransactions.Take(3)) + "）";
				_lastState.Message = "AI操作後にこのドキュメントで別のRevit変更" + transactionDetail + "があったためUndo/Redoを無効にしました。誤った変更を取り消さないための保護です。";
			}
		}
		if (!string.IsNullOrEmpty(completedProposalId))
		{
			if (wasRedo) WriteApprovalCoordinator.Instance.RecordRedoCompleted(completedProposalId);
			else WriteApprovalCoordinator.Instance.RecordUndoCompleted(completedProposalId);
		}
	}

	private static bool AreJournalElementsUnaffected(UndoState state, DocumentChangedEventArgs args)
	{
		IEnumerable<int> trackedIds = (state.ElementIds ?? Array.Empty<int>())
			.Concat(state.OwnedElementIds ?? Array.Empty<int>());
		// Transaction names are localized and can describe a mixed operation.
		// Always inspect element IDs, even if Revit labels the commit as a view change.
		return UndoSafetyRules.AreTrackedElementsUnaffected(
			trackedIds,
			args.GetDeletedElementIds().Select(ToIntId),
			args.GetModifiedElementIds().Select(ToIntId),
			args.GetAddedElementIds().Select(ToIntId));
	}

	private static int ToIntId(Autodesk.Revit.DB.ElementId id) => checked((int)id.Value);

	private static bool IsFloorCreation(string method, JObject parameters)
	{
		if (!string.Equals(method, "create_surface_based_element", StringComparison.Ordinal) || parameters?["data"] is not JArray data || data.Count == 0)
		{
			return false;
		}
		return data.All(item => string.Equals(item?["category"]?.Value<string>()?.Replace(".", "").Replace("BuiltInCategory", ""), "OST_Floors", StringComparison.OrdinalIgnoreCase));
	}

	public static string GetDocumentKey(Autodesk.Revit.DB.Document document)
	{
		if (document == null) return string.Empty;
		return (document.PathName ?? string.Empty) + "|" + (document.Title ?? string.Empty);
	}

	private void SetAvailability(bool available)
	{
		_lastState.CanUndo = available && _undoStepsRemaining > 0;
		_lastState.CanRedo = available && _redoStepsRemaining > 0;
	}

	private static UndoState CopyState(UndoState state)
	{
		if (state == null) return null;
		return new UndoState
		{
			ProposalId = state.ProposalId,
			TransactionName = state.TransactionName,
			DocumentKey = state.DocumentKey,
			CanUndo = state.CanUndo,
			CanRedo = state.CanRedo,
			UsesElementJournal = state.UsesElementJournal,
			ElementIds = state.ElementIds?.ToList(),
			OwnedElementIds = state.OwnedElementIds?.ToList(),
			ReplayParameters = state.ReplayParameters == null ? null : (JObject)state.ReplayParameters.DeepClone(),
			Message = state.Message
		};
	}

	private UndoState GetStateLocked()
	{
		if (_requestedAction != RequestedAction.None && _requestTimer != null && _requestTimer.ElapsedMilliseconds >= RequestTimeoutMilliseconds)
		{
			QuarantineTimedOutRequest();
		}
		return new UndoState
		{
			ProposalId = _lastState.ProposalId,
			TransactionName = _lastState.TransactionName,
			DocumentKey = _lastState.DocumentKey,
			CanUndo = _lastState.CanUndo,
			CanRedo = _lastState.CanRedo,
			UsesElementJournal = _lastState.UsesElementJournal,
			ElementIds = _lastState.ElementIds?.ToList(),
			OwnedElementIds = _lastState.OwnedElementIds?.ToList(),
			ReplayParameters = _lastState.ReplayParameters == null ? null : (JObject)_lastState.ReplayParameters.DeepClone(),
			Message = _lastState.Message
		};
	}

	private void QuarantineTimedOutRequest()
	{
		// Do not unlock a command Revit already accepted: it could execute late.
		if (_postCommandQueued)
		{
			_requestTimer = null;
			_lastState.CanUndo = false;
			_lastState.CanRedo = false;
			_lastState.Message = "RevitはUndo/Redoを受け付けましたが、完了を確認できません。二重実行を防ぐため再試行を停止しています。モデルを確認し、解消しない場合はRevitを再起動してください。";
			return;
		}
		// ExternalEvent was not processed, so no native command has been posted.
		_requestedAction = RequestedAction.None;
		_requestTimer = null;
		_postCommandQueued = false;
		_undoStepsRemaining = 0;
		_redoStepsRemaining = 0;
		_lastState.CanUndo = false;
		_lastState.CanRedo = false;
		_lastState.Message = "Revitから15秒以内に応答がありませんでした。安全のためUndo/Redoを停止しました。モデルを確認してから次の操作を行ってください。";
	}
}
