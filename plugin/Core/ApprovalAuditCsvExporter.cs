using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core;

public static class ApprovalAuditCsvExporter
{
	private static readonly string[] Columns =
	{
		"timestampUtc", "action", "proposalId", "command", "title", "summary",
		"risk", "referenceId", "referenceVersion", "status", "error", "resultSummary", "detail"
	};

	public static int Export(IEnumerable<string> auditFiles, string destinationPath, string sessionId)
	{
		if (string.IsNullOrWhiteSpace(destinationPath))
		{
			throw new ArgumentException("保存先が指定されていません。", nameof(destinationPath));
		}
		if (string.IsNullOrWhiteSpace(sessionId))
		{
			throw new ArgumentException("現在のRevitセッションIDが指定されていません。", nameof(sessionId));
		}

		var records = new List<(DateTime Timestamp, JObject Entry)>();
		foreach (string file in auditFiles.Where(File.Exists))
		{
			foreach (string line in File.ReadLines(file, Encoding.UTF8))
			{
				if (string.IsNullOrWhiteSpace(line))
				{
					continue;
				}

				try
				{
					using var textReader = new StringReader(line);
					using var jsonReader = new JsonTextReader(textReader) { DateParseHandling = DateParseHandling.None };
					JObject entry = JObject.Load(jsonReader);
					DateTime timestamp = DateTime.MinValue;
					bool hasTimestamp = DateTime.TryParse(entry["timestampUtc"]?.ToString(), CultureInfo.InvariantCulture,
						DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);
					if (!hasTimestamp || !string.Equals(entry["sessionId"]?.Value<string>(), sessionId, StringComparison.Ordinal))
					{
						continue;
					}
					records.Add((timestamp, entry));
				}
				catch (JsonException)
				{
					// Skip a malformed line but keep exporting the remaining audit records.
				}
			}
		}

		var csv = new StringBuilder();
		csv.AppendLine(string.Join(",", Columns.Select(EscapeCsv)));
		foreach (var record in records.OrderBy(item => item.Timestamp))
		{
			csv.AppendLine(string.Join(",", Columns.Select(column => EscapeCsv(FormatValue(record.Entry[column] ?? JValue.CreateNull())))));
		}

		File.WriteAllText(destinationPath, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
		return records.Count;
	}

	private static string FormatValue(JToken token)
	{
		if (token == null || token.Type == JTokenType.Null)
		{
			return string.Empty;
		}

		return token.Type == JTokenType.Object || token.Type == JTokenType.Array
			? token.ToString(Formatting.None)
			: token.ToString();
	}

	private static string EscapeCsv(string value)
	{
		value ??= string.Empty;
		string significant = value.TrimStart(' ', '\t', '\r', '\n');
		if (significant.Length > 0 && "=+-@".Contains(significant[0]))
		{
			value = "'" + value;
		}

		return "\"" + value.Replace("\"", "\"\"") + "\"";
	}
}
