using System.Text;
using System.Text.Json.Nodes;

namespace MAUIRichTextEditor.RichText.Core;

[Flags]
public enum RichMarks
{
	None = 0,
	Bold = 1 << 0,
	Italic = 1 << 1,
	Underline = 1 << 2,
	Strike = 1 << 3,
	Code = 1 << 4,
	Link = 1 << 5,
}

public enum RichBlockKind { Paragraph, Heading, CodeBlock, HorizontalRule, Image }

/// <summary>Attributes of an image block (<c>width</c>/<c>height</c> are the intrinsic pixel size when known).</summary>
public sealed record RichImage(string Src, int? Width, int? Height, string? Alt);

/// <summary>A styled range of the flat rendered text (UTF-16 offsets).</summary>
public sealed record RichRun(int Start, int Length, RichMarks Marks, string? Href, bool IsListMarker);

/// <summary>One rendered line-level block (paragraph, heading, list item paragraph, ...).</summary>
public sealed record RichParagraph(
	int Start,
	int Length,
	RichBlockKind Kind,
	int HeadingLevel,
	int ListDepth,
	int MarkerLength,
	bool InBlockquote,
	RichImage? Image = null);

/// <summary>
/// Platform-neutral projection of the Rust core's <c>render_update</c> output.
///
/// The core addresses positions in a flat "rendered text": text blocks are
/// separated by one '\n', list items are prefixed with their marker ("• " or
/// "3. "), void blocks (horizontal rule, image) are U+FFFC and hard breaks are one
/// scalar. Native text views render exactly this string so their UTF-16
/// offsets can be sent to the core as <c>kind: "utf16"</c> positions.
/// </summary>
public sealed class RenderModel
{
	public const char HardBreak = (char)0x2028; // LINE SEPARATOR
	public const char ObjectReplacement = (char)0xFFFC; // OBJECT REPLACEMENT CHARACTER
	const string Bullet = "• ";

	public string Text { get; private init; } = "";
	public IReadOnlyList<RichRun> Runs { get; private init; } = [];
	public IReadOnlyList<RichParagraph> Paragraphs { get; private init; } = [];
	public int SelectionStart { get; private init; }
	public int SelectionEnd { get; private init; }
	public RichMarks ActiveMarks { get; private init; }
	public IReadOnlySet<string> ActiveNodes { get; private init; } = new HashSet<string>();
	public IReadOnlyDictionary<string, bool> Commands { get; private init; } = new Dictionary<string, bool>();
	public bool CanUndo { get; private init; }
	public bool CanRedo { get; private init; }
	public string? DocumentVersion { get; private init; }
	/// <summary>Scalar length reported by the core; must equal our text's scalar count.</summary>
	public int CoreScalarLength { get; private init; }

	public bool IsConsistent => CountScalars(Text) == CoreScalarLength;

	public static RenderModel Parse(string renderUpdateJson)
	{
		var root = JsonNode.Parse(renderUpdateJson)!.AsObject();
		var sb = new StringBuilder();
		var runs = new List<RichRun>();
		var paragraphs = new List<RichParagraph>();

		// Context stack for nested containers (list items, blockquotes).
		var stack = new List<(string NodeType, JsonObject? ListContext, bool MarkerPending)>();
		var first = true;

		// Current text block being built.
		int paraStart = 0, markerLen = 0, headingLevel = 0;
		RichBlockKind kind = RichBlockKind.Paragraph;
		bool inTextBlock = false;

		void BeginBlockSeparator()
		{
			if (!first) sb.Append('\n');
			first = false;
		}

		int ListDepth() => stack.Count(s => s.ListContext is not null);
		bool InQuote() => stack.Any(s => s.NodeType == "blockquote");

		void Append(string text, RichMarks marks, string? href, bool marker = false)
		{
			if (text.Length == 0) return;
			runs.Add(new RichRun(sb.Length, text.Length, marks, href, marker));
			sb.Append(text);
		}

		if (root["renderBlocks"] is JsonArray blocks)
		{
			foreach (var block in blocks.OfType<JsonArray>())
			{
				foreach (var el in block.OfType<JsonObject>())
				{
					switch ((string?)el["type"])
					{
						case "blockStart":
						{
							var nodeType = (string?)el["nodeType"] ?? "paragraph";
							var listContext = el["listContext"] as JsonObject;
							var isContainer = (bool?)el["isContainer"] == true || listContext is not null || nodeType == "blockquote";
							if (isContainer)
							{
								stack.Add((nodeType, listContext, listContext is not null));
								break;
							}

							BeginBlockSeparator();
							inTextBlock = true;
							paraStart = sb.Length;
							markerLen = 0;
							(kind, headingLevel) = nodeType switch
							{
								"codeBlock" or "code_block" => (RichBlockKind.CodeBlock, 0),
								_ when nodeType.Length == 2 && nodeType[0] == 'h' && char.IsDigit(nodeType[1]) => (RichBlockKind.Heading, nodeType[1] - '0'),
								"heading" => (RichBlockKind.Heading, (int?)el["attrs"]?["level"] ?? 1),
								_ => (RichBlockKind.Paragraph, 0),
							};

							// The first text block of a list item carries the marker.
							var idx = stack.FindLastIndex(s => s.ListContext is not null);
							if (idx >= 0 && stack[idx].MarkerPending)
							{
								var ctx = stack[idx].ListContext!;
								var marker = (bool?)ctx["ordered"] == true ? $"{(int?)ctx["index"] ?? 1}. " : Bullet;
								Append(marker, RichMarks.None, null, marker: true);
								markerLen = marker.Length;
								stack[idx] = stack[idx] with { MarkerPending = false };
							}
							break;
						}
						case "blockEnd":
						{
							if (inTextBlock)
							{
								paragraphs.Add(new RichParagraph(paraStart, sb.Length - paraStart, kind, headingLevel, ListDepth(), markerLen, InQuote()));
								inTextBlock = false;
							}
							else if (stack.Count > 0)
							{
								stack.RemoveAt(stack.Count - 1);
							}
							break;
						}
						case "textRun":
						{
							var (marks, href) = ParseMarks(el["marks"] as JsonArray);
							Append((string?)el["text"] ?? "", marks, href);
							break;
						}
						case "voidInline":
							Append(HardBreak.ToString(), RichMarks.None, null);
							break;
						case "opaqueInlineAtom":
							// Content the schema doesn't model (e.g. an inline <img>) is kept by the
							// core as an opaque atom shown as "[label]" (mentions show the bare label).
							Append(OpaqueText(el), RichMarks.Code, null);
							break;
						case "opaqueBlockAtom":
						{
							BeginBlockSeparator();
							var start = sb.Length;
							Append(OpaqueText(el), RichMarks.Code, null);
							paragraphs.Add(new RichParagraph(start, sb.Length - start, RichBlockKind.Paragraph, 0, ListDepth(), 0, InQuote()));
							break;
						}
						case "voidBlock":
						{
							BeginBlockSeparator();
							var start = sb.Length;
							Append(ObjectReplacement.ToString(), RichMarks.None, null);
							var image = (string?)el["nodeType"] == "image" && el["attrs"] is JsonObject attrs && (string?)attrs["src"] is { } src
								? new RichImage(src, IntAttr(attrs["width"]), IntAttr(attrs["height"]), (string?)attrs["alt"])
								: null;
							paragraphs.Add(new RichParagraph(start, 1, image is null ? RichBlockKind.HorizontalRule : RichBlockKind.Image,
								0, ListDepth(), 0, InQuote(), image));
							break;
						}
					}
				}
			}
		}

		var text = sb.ToString();
		var active = root["activeState"] as JsonObject;
		var activeMarks = RichMarks.None;
		if (active?["marks"] is JsonObject marksObj)
			foreach (var (name, value) in marksObj)
				if (value?.GetValue<bool>() == true) activeMarks |= MarkFromName(name);

		var nodes = new HashSet<string>();
		if (active?["nodes"] is JsonObject nodesObj)
			foreach (var (name, value) in nodesObj)
				if (value?.GetValue<bool>() == true) nodes.Add(name);

		var commands = new Dictionary<string, bool>();
		if (active?["commands"] is JsonObject cmdObj)
			foreach (var (name, value) in cmdObj)
				commands[name] = value?.GetValue<bool>() == true;

		var sel = root["selection"] as JsonObject;
		var anchor = ScalarToUtf16(text, (int?)sel?["anchorScalar"] ?? 0);
		var head = ScalarToUtf16(text, (int?)sel?["headScalar"] ?? 0);

		return new RenderModel
		{
			Text = text,
			Runs = runs,
			Paragraphs = paragraphs,
			SelectionStart = Math.Min(anchor, head),
			SelectionEnd = Math.Max(anchor, head),
			ActiveMarks = activeMarks,
			ActiveNodes = nodes,
			Commands = commands,
			CanUndo = (bool?)root["historyState"]?["canUndo"] == true,
			CanRedo = (bool?)root["historyState"]?["canRedo"] == true,
			DocumentVersion = (string?)root["documentVersion"],
			CoreScalarLength = (int?)root["scalarLength"] ?? 0,
		};
	}

	static string OpaqueText(JsonObject el)
	{
		var label = (string?)el["label"] is { Length: > 0 } l ? l : (string?)el["nodeType"] ?? "";
		return (string?)el["nodeType"] == "mention" ? label : $"[{label}]";
	}

	static int? IntAttr(JsonNode? node) => node switch
	{
		JsonValue v when v.TryGetValue<int>(out var i) => i,
		JsonValue v when v.TryGetValue<double>(out var d) => (int)d,
		JsonValue v when v.TryGetValue<string>(out var str) && int.TryParse(str, out var p) => p,
		_ => null,
	};

	/// <summary>True when <paramref name="index"/> is the placeholder of a void block (image, rule).</summary>
	public bool IsVoidBlockAt(int index) =>
		index >= 0 && index < Text.Length && Text[index] == ObjectReplacement &&
		Paragraphs.Any(p => p.Start == index && p.Kind is RichBlockKind.Image or RichBlockKind.HorizontalRule);

	static (RichMarks, string?) ParseMarks(JsonArray? marks)
	{
		var result = RichMarks.None;
		string? href = null;
		if (marks is null) return (result, href);
		foreach (var mark in marks)
		{
			if (mark is JsonValue v && v.TryGetValue<string>(out var name))
			{
				result |= MarkFromName(name);
			}
			else if (mark is JsonObject o)
			{
				var type = (string?)o["type"] ?? "";
				result |= MarkFromName(type);
				if (type == "link") href = (string?)o["href"];
			}
		}
		return (result, href);
	}

	static RichMarks MarkFromName(string name) => name switch
	{
		"bold" or "strong" => RichMarks.Bold,
		"italic" or "em" => RichMarks.Italic,
		"underline" => RichMarks.Underline,
		"strike" => RichMarks.Strike,
		"code" => RichMarks.Code,
		"link" => RichMarks.Link,
		_ => RichMarks.None,
	};

	public static int CountScalars(string s)
	{
		var n = 0;
		for (var i = 0; i < s.Length; i++)
		{
			if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
			n++;
		}
		return n;
	}

	static int ScalarToUtf16(string s, int scalar)
	{
		var i = 0;
		for (var n = 0; n < scalar && i < s.Length; n++)
			i += char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
		return i;
	}
}
