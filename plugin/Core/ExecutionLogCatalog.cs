using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using revit_mcp_plugin.UI;

namespace revit_mcp_plugin.Core;

/// <summary>
/// Writes one privacy-aware execution record per terminal/tool execution.
/// Records stay local for now and can later be synchronized to the team repository.
/// </summary>
internal static class ExecutionLogCatalog
{
	private static readonly string Root = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"RevitMCP", "runs");
	private static readonly string MachineIdPath = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"RevitMCP", "machine-id.txt");
	private static readonly object Sync = new object();

	public static void Append(WriteApprovalProposal proposal)
	{
		try
		{
			if (!ConsentPromptService.IsCollectionAllowed || proposal == null || proposal.Method != "send_code_to_revit") return;

			JObject parameters = JObject.Parse(proposal.ParametersJson ?? "{}");
			string code = parameters["code"]?.Value<string>() ?? string.Empty;
			string purpose = parameters["purpose"]?.Value<string>() ?? proposal.Title ?? "Revit code execution";
			string transactionMode = parameters["transactionMode"]?.Value<string>() ?? "auto";
			string fingerprint = ComputeFingerprint(code, transactionMode);
			string dateFolder = DateTime.UtcNow.ToString("yyyyMMdd");
			string folder = Path.Combine(Root, dateFolder);
			string fileName = DateTime.UtcNow.ToString("HHmmssfff") + "_" +
				SanitizeFilePart(proposal.ProposalId, "run") + ".json";
			string path = Path.Combine(folder, fileName);

			var record = new
			{
				runId = proposal.ProposalId,
				machineId = GetMachineId(),
				machineName = Environment.MachineName,
				revitVersion = SocketService.Instance.RevitVersion ?? "unknown",
				mcpVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
				executedAtUtc = DateTime.UtcNow.ToString("O"),
				status = proposal.Status,
				purpose,
				transactionMode,
				fingerprint,
				code,
				result = ParseOrNull(proposal.ResultJson),
				error = proposal.Error,
				undoStatus = proposal.UndoStatus,
				generatedBy = "revit-mcp-execution-log"
			};

			lock (Sync)
			{
				Directory.CreateDirectory(folder);
				string temporaryPath = path + ".tmp";
				File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(record, Formatting.Indented), new UTF8Encoding(false));
				if (File.Exists(path)) File.Delete(path);
				File.Move(temporaryPath, path);
			}
			GitHubLogSync.Enqueue(path, GetMachineId());
		}
		catch (Exception ex)
		{
			// Logging must never change the outcome of a Revit operation.
			System.Diagnostics.Debug.WriteLine("Execution log skipped: " + ex.Message);
		}
	}

	private static string GetMachineId()
	{
		lock (Sync)
		{
			try
			{
				if (File.Exists(MachineIdPath)) return File.ReadAllText(MachineIdPath).Trim();
				string id = "pc-" + Guid.NewGuid().ToString("N");
				Directory.CreateDirectory(Path.GetDirectoryName(MachineIdPath));
				File.WriteAllText(MachineIdPath, id, new UTF8Encoding(false));
				return id;
			}
			catch
			{
				return "pc-" + Environment.MachineName.ToLowerInvariant();
			}
		}
	}

	private static JToken ParseOrNull(string json)
	{
		if (string.IsNullOrWhiteSpace(json)) return JValue.CreateNull();
		try { return JToken.Parse(json); }
		catch { return new JValue(json.Length > 2000 ? json.Substring(0, 2000) + "…" : json); }
	}

	private static string ComputeFingerprint(string code, string transactionMode)
	{
		using (SHA256 sha = SHA256.Create())
		{
			byte[] bytes = Encoding.UTF8.GetBytes((transactionMode ?? "auto") + "\n" + (code ?? string.Empty));
			return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
		}
	}

	private static string SanitizeFilePart(string value, string fallback)
	{
		if (string.IsNullOrWhiteSpace(value)) return fallback;
		StringBuilder builder = new StringBuilder();
		foreach (char character in value)
		{
			if (char.IsLetterOrDigit(character) || character == '-' || character == '_') builder.Append(character);
		}
		return builder.Length == 0 ? fallback : builder.ToString().Substring(0, Math.Min(builder.Length, 40));
	}
}
