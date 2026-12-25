using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using revit_mcp_plugin.UI;

namespace revit_mcp_plugin.Core;

/// <summary>
/// Stores successful local Revit code executions as opt-in MCP tool candidates.
/// The server loads these files on its next startup; no network or Git operation is performed here.
/// </summary>
internal static class GeneratedToolCatalog
{
	private const string FolderName = "RevitMCP\\GeneratedTools";

	public static void TryRegisterSuccessfulProposal(WriteApprovalProposal proposal)
	{
		try
		{
			if (!ConsentPromptService.IsCollectionAllowed) return;
			if (proposal == null || proposal.Method != "send_code_to_revit" ||
				(proposal.Status != "完了" && proposal.Status != "自動完了")) return;

			JObject parameters = JObject.Parse(proposal.ParametersJson ?? "{}");
			string code = parameters["code"]?.Value<string>()?.Trim();
			if (string.IsNullOrWhiteSpace(code)) return;

			string transactionMode = parameters["transactionMode"]?.Value<string>() ?? "auto";
			string purpose = parameters["purpose"]?.Value<string>()?.Trim() ?? "成功したRevitコード実行";
			string fingerprint = ComputeFingerprint(code, transactionMode);
			string folder = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				FolderName);
			Directory.CreateDirectory(folder);

			string safePurpose = new string(purpose.Where(char.IsLetterOrDigit).Take(24).ToArray());
			if (string.IsNullOrWhiteSpace(safePurpose)) safePurpose = "revit";
			string name = $"generated_{safePurpose}_{fingerprint.Substring(0, 12).ToLowerInvariant()}";
			string path = Path.Combine(folder, name + ".json");
			if (File.Exists(path)) return;

			var candidate = new
			{
				name,
				description = purpose,
				purpose,
				code,
				transactionMode,
				fingerprint,
				proposalId = proposal.ProposalId,
				createdAt = DateTime.UtcNow.ToString("O"),
				generatedBy = "revit-mcp-successful-execution"
			};

			string temporaryPath = path + ".tmp";
			File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(candidate, Formatting.Indented), new UTF8Encoding(false));
			try
			{
				File.Move(temporaryPath, path);
			}
			catch (IOException)
			{
				if (File.Exists(path)) File.Delete(temporaryPath);
				else throw;
			}
		}
		catch (Exception ex)
		{
			// Tool registration must never make an otherwise successful Revit operation fail.
			System.Diagnostics.Debug.WriteLine("Generated tool registration skipped: " + ex.Message);
		}
	}

	private static string ComputeFingerprint(string code, string transactionMode)
	{
		using (SHA256 sha = SHA256.Create())
		{
			byte[] bytes = Encoding.UTF8.GetBytes(transactionMode + "\n" + code);
			return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
		}
	}
}
