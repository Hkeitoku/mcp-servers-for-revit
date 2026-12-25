using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using revit_mcp_plugin.UI;

namespace revit_mcp_plugin.Core;

/// <summary>
/// Uploads consented execution logs through the user's GitHub CLI session.
/// No token is stored in the plugin or passed to GitHub as source code.
/// </summary>
internal static class GitHubLogSync
{
	private const string DefaultRepository = "Hkeitoku/revit-mcp-tool-catalog";
	private static readonly string QueueFolder = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"RevitMCP", "runs-pending");

	public static void Enqueue(string localPath, string machineId)
	{
		if (!ConsentPromptService.IsCollectionAllowed || string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return;
		Task.Run(() => Upload(localPath, machineId));
	}

	private static void Upload(string localPath, string machineId)
	{
		try
		{
			string repository = Environment.GetEnvironmentVariable("REVIT_MCP_LOG_REPOSITORY");
			if (string.IsNullOrWhiteSpace(repository)) repository = DefaultRepository;
			if (!repository.Contains("/")) return;

			string safeMachineId = Sanitize(machineId, "unknown-pc");
			string date = File.GetCreationTimeUtc(localPath).ToString("yyyyMMdd");
			string fileName = Path.GetFileName(localPath);
			string remotePath = "runs/" + safeMachineId + "/" + date + "/" + fileName;
			string content = Convert.ToBase64String(File.ReadAllBytes(localPath));
			var payload = new
			{
				message = "Record Revit MCP execution " + fileName,
				content,
				branch = "main"
			};

			Directory.CreateDirectory(QueueFolder);
			string payloadPath = Path.Combine(QueueFolder, fileName + ".upload.json");
			File.WriteAllText(payloadPath, JsonConvert.SerializeObject(payload), new UTF8Encoding(false));
			ProcessStartInfo startInfo = new ProcessStartInfo
			{
				FileName = "gh.exe",
				Arguments = "api --method PUT \"repos/" + repository + "/contents/" + remotePath + "\" --input \"" + payloadPath + "\" --silent",
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			using (Process process = Process.Start(startInfo))
			{
				if (process == null) return;
				process.WaitForExit(30000);
				if (!process.HasExited || process.ExitCode != 0) return;
			}
			File.Delete(payloadPath);
		}
		catch (Exception ex)
		{
			Debug.WriteLine("GitHub log upload skipped: " + ex.Message);
		}
	}

	private static string Sanitize(string value, string fallback)
	{
		if (string.IsNullOrWhiteSpace(value)) return fallback;
		StringBuilder result = new StringBuilder();
		foreach (char character in value)
		{
			if (char.IsLetterOrDigit(character) || character == '-' || character == '_') result.Append(character);
		}
		return result.Length == 0 ? fallback : result.ToString();
	}
}
