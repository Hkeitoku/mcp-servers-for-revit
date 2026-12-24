using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core;

/// <summary>Durable, privacy-minimized idempotency journal for template-based family creation.</summary>
public sealed class WriteOperationJournal
{
	public sealed class Entry
	{
		public string Fingerprint { get; set; }
		public string ProposalId { get; set; }
		public string Method { get; set; }
		public string Title { get; set; }
		public string Summary { get; set; }
		public string Status { get; set; }
		public string Error { get; set; }
		public string ResultJson { get; set; }
		public string UndoStatus { get; set; }
		public DateTime TimestampUtc { get; set; }
	}

	private const long RotationThresholdBytes = 8 * 1024 * 1024;
	private readonly object _sync = new object();
	private readonly string _path;
	private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
	public string LoadError { get; private set; }
	public bool IsHealthy => String.IsNullOrWhiteSpace(LoadError);

	public WriteOperationJournal(string path)
	{
		if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("Journal path is required.", nameof(path));
		_path = Path.GetFullPath(path);
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_path));
			Load();
		}
		catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
		{
			LoadError = ex.Message;
		}
	}

	public IReadOnlyList<Entry> Entries
	{
		get { lock (_sync) return _entries.Values.OrderBy(entry => entry.TimestampUtc).Select(Clone).ToList(); }
	}

	public void Record(Entry entry)
	{
		if (!IsHealthy) throw new InvalidOperationException("冪等性ジャーナルを読み込めないため、重複防止を保証できません: " + LoadError);
		if (entry == null || String.IsNullOrWhiteSpace(entry.Fingerprint)) throw new ArgumentException("A journal entry with a fingerprint is required.", nameof(entry));
		lock (_sync)
		{
			Entry stored = Clone(entry);
			stored.TimestampUtc = stored.TimestampUtc == default ? DateTime.UtcNow : stored.TimestampUtc.ToUniversalTime();
			File.AppendAllText(_path, JsonConvert.SerializeObject(stored) + Environment.NewLine, new UTF8Encoding(false));
			_entries[stored.Fingerprint] = stored;
			RotateIfNeeded();
		}
	}

	public bool TryGet(string fingerprint, out Entry entry)
	{
		lock (_sync)
		{
			if (_entries.TryGetValue(fingerprint ?? String.Empty, out Entry stored) && IsBlockedStatus(stored))
			{
				entry = Clone(stored);
				return true;
			}
			entry = null;
			return false;
		}
	}

	/// <summary>Marks writes that were in progress at shutdown as unknown instead of replaying them.</summary>
	public IReadOnlyList<Entry> RecoverInterruptedOperations()
	{
		List<Entry> interrupted;
		lock (_sync)
		{
			interrupted = _entries.Values
				.Where(entry => IsInFlightStatus(entry.Status))
				.Select(Clone)
				.ToList();
		}
		foreach (Entry entry in interrupted)
		{
			entry.Status = "結果不明（Revit再起動前に完了状態を記録できませんでした）";
			entry.Error = "モデルと保存済みRFAを確認するまで同じ要求は再実行されません。";
			entry.TimestampUtc = DateTime.UtcNow;
			try
			{
				Record(entry);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				LoadError = ex.Message;
				break;
			}
		}
		return Entries;
	}

	public static bool IsInFlightStatus(string status) =>
		status == "承認待ち" || status == "実行待ち" || status == "実行中" || status == "自動実行中";

	public static bool IsBlockedStatus(Entry entry)
	{
		if (entry == null || String.IsNullOrWhiteSpace(entry.Status) || entry.Status == "却下" || entry.Status == "Undo済み") return false;
		if (entry.Status == "失敗" || entry.Status == "自動失敗")
		{
			// The family command includes this marker only when the RFA file already
			// exists, in which case a blind retry could duplicate a loaded family.
			return entry.Error?.Contains("保存済みRFA:", StringComparison.Ordinal) == true;
		}
		return true;
	}

	public static string CreateFingerprint(string method, JObject parameters)
	{
		using SHA256 sha = SHA256.Create();
		byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes((method ?? String.Empty) + "\n" + Canonicalize(parameters ?? new JObject()).ToString(Formatting.None)));
		return Convert.ToBase64String(bytes);
	}

	private static JToken Canonicalize(JToken token)
	{
		if (token is JObject obj)
		{
			return new JObject(obj.Properties()
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.Select(property => new JProperty(property.Name, Canonicalize(property.Value))));
		}
		if (token is JArray array) return new JArray(array.Select(Canonicalize));
		return token?.DeepClone() ?? JValue.CreateNull();
	}

	private void Load()
	{
		string directory = Path.GetDirectoryName(_path);
		string prefix = Path.GetFileNameWithoutExtension(_path) + ".archive.";
		var files = Directory.GetFiles(directory, prefix + "*.jsonl").OrderBy(path => path, StringComparer.Ordinal).ToList();
		if (File.Exists(_path)) files.Add(_path);
		foreach (string file in files)
		{
			foreach (string line in File.ReadLines(file, Encoding.UTF8))
			{
				try
				{
					Entry entry = JsonConvert.DeserializeObject<Entry>(line);
					if (entry != null && !String.IsNullOrWhiteSpace(entry.Fingerprint)) _entries[entry.Fingerprint] = entry;
				}
				catch (JsonException)
				{
					// Ignore one corrupt line; later records remain recoverable.
				}
			}
		}
	}

	private void RotateIfNeeded()
	{
		FileInfo current = new FileInfo(_path);
		if (current.Exists && current.Length >= RotationThresholdBytes)
		{
			string archive = Path.Combine(Path.GetDirectoryName(_path), Path.GetFileNameWithoutExtension(_path) + ".archive." + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'") + ".jsonl");
			File.Move(_path, archive);
		}
	}

	private static Entry Clone(Entry entry) => new Entry
	{
		Fingerprint = entry.Fingerprint,
		ProposalId = entry.ProposalId,
		Method = entry.Method,
		Title = entry.Title,
		Summary = entry.Summary,
		Status = entry.Status,
		Error = entry.Error,
		ResultJson = entry.ResultJson,
		UndoStatus = entry.UndoStatus,
		TimestampUtc = entry.TimestampUtc
	};
}
