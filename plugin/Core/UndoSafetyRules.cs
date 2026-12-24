using System.Collections.Generic;
using System.Linq;

namespace revit_mcp_plugin.Core;

/// <summary>Pure safety rules for deciding whether unrelated commits preserve an element-scoped AI Undo.</summary>
public static class UndoSafetyRules
{
	public static bool AreTrackedElementsUnaffected(
		IEnumerable<int> trackedElementIds,
		IEnumerable<int> deletedElementIds,
		IEnumerable<int> modifiedElementIds,
		IEnumerable<int> addedElementIds)
	{
		HashSet<int> tracked = new HashSet<int>(trackedElementIds ?? Enumerable.Empty<int>());
		if (tracked.Count == 0) return false;
		return !(deletedElementIds ?? Enumerable.Empty<int>())
			.Concat(modifiedElementIds ?? Enumerable.Empty<int>())
			.Concat(addedElementIds ?? Enumerable.Empty<int>())
			.Any(tracked.Contains);
	}
}
