using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MVL.Utils;

namespace MVL.Utils.Launch;

public static class PathMasking {
	private static readonly (string Path, string Replacement)[] Mappings = CreateMappings();

	public static string Mask(string? text) {
		if (string.IsNullOrEmpty(text)) {
			return text ?? string.Empty;
		}

		foreach (var (path, replacement) in Mappings) {
			text = ReplaceWithBoundary(text, path, replacement);
		}

		return text;
	}

	static private string ReplaceWithBoundary(string text, string path, string replacement) {
		var searchIndex = 0;
		var copyIndex = 0;
		StringBuilder? builder = null;
		while ((searchIndex = text.IndexOf(path, searchIndex, StringComparison.OrdinalIgnoreCase)) >= 0) {
			var end = searchIndex + path.Length;
			if (end < text.Length && !IsBoundary(text[end])) {
				searchIndex = end;
				continue;
			}

			builder ??= new StringBuilder(text.Length + 16);
			builder.Append(text, copyIndex, searchIndex - copyIndex);
			builder.Append(replacement);
			copyIndex = end;
			searchIndex = end;
		}

		if (builder is null) {
			return text;
		}

		builder.Append(text, copyIndex, text.Length - copyIndex);
		return builder.ToString();
	}

	static private bool IsBoundary(char value) {
		if (value is '\\' or '/' or '\'' or '"' or ',' or ';' or ':' or ')' or ']' or '}') {
			return true;
		}

		return char.IsWhiteSpace(value);
	}

	static private (string, string)[] CreateMappings() {
		var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		AddMapping(mappings, Path.GetTempPath(), "<Temp>");
		AddMapping(mappings, Paths.HomeFolder, "~");
		AddMapping(mappings, Environment.GetEnvironmentVariable("USERPROFILE"), "~");
		AddMapping(mappings, Environment.GetEnvironmentVariable("HOME"), "~");
		return mappings
			.OrderByDescending(pair => pair.Key.Length)
			.Select(pair => (pair.Key, pair.Value))
			.ToArray();
	}

	static private IEnumerable<string> GetPathVariants(string? path) {
		if (string.IsNullOrWhiteSpace(path)) {
			yield break;
		}

		path = path.TrimEnd('\\', '/');
		if (path.Length <= 1) {
			yield break;
		}

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var variant in new[] { path, path.Replace('\\', '/'), path.Replace('/', '\\') }) {
			if (seen.Add(variant)) {
				yield return variant;
			}
		}
	}

	static private void AddMapping(Dictionary<string, string> mappings, string? path, string replacement) {
		foreach (var variant in GetPathVariants(path)) {
			mappings.TryAdd(variant, replacement);
		}
	}
}
