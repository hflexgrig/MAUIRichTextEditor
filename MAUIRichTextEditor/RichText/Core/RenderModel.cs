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

public enum RichBlockKind { Paragraph, Heading, CodeBlock, HorizontalRule, Image, Table }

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
	RichImage? Image = null,
	RichTable? Table = null);

/// <summary>
/// Platform-neutral projection of the Rust core's <c>render_update</c> output.
///
/// The core addresses positions in a flat "rendered text": text blocks are
/// separated by one '\n', list items are prefixed with their marker ("• " or
/// "3. "), void blocks (horizontal rule, image) are U+FFFC and hard breaks are one
/// scalar. Native text views render exactly this string so their UTF-16
/// offsets can be sent to the core as <c>kind: "utf16"</c> positions.
///
/// Tables are the exception: the core flattens every cell into its position space,
/// while the view shows the whole table as one U+FFFC. <see cref="ViewToCore"/> and the
/// selection mapping translate across that difference.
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
	public IReadOnlyList<RichTable> Tables { get; private init; } = [];

	/// <summary>Set when the core's caret/selection is inside a table cell.</summary>
	public RichCellSelection? ActiveCell { get; private init; }

	public bool IsConsistent =>
		CountScalars(Text) + Tables.Sum(t => t.CoreScalarLength - 1) == CoreScalarLength;

	/// <summary>Total length of the core's flat text in UTF-16 units.</summary>
	public int CoreLength => Text.Length + Tables.Sum(t => t.CoreLength - 1);

	/// <summary>The table whose placeholder is at <paramref name="viewIndex"/>, if any.</summary>
	public RichTable? TableAt(int viewIndex) => Tables.FirstOrDefault(t => t.ViewIndex == viewIndex);

	/// <summary>
	/// The table at a caret at <paramref name="viewIndex"/>: on it, right after it, or at the
	/// start of the block that follows it (where the core places a caret tapped onto a table).
	/// </summary>
	public RichTable? TableNear(int viewIndex) =>
		TableAt(viewIndex) ?? TableAt(viewIndex - 1) ??
		(viewIndex >= 2 && Text[viewIndex - 1] == '\n' ? TableAt(viewIndex - 2) : null);

	/// <summary>
	/// Maps a view (UTF-16) offset to a core UTF-16 offset. A caret just before a table maps
	/// to the end of the previous block and one just after it to the start of the next
	/// block, so typing next to a table never lands inside a cell.
	/// </summary>
	public int ViewToCore(int view)
	{
		var shift = 0;
		foreach (var t in Tables)
		{
			if (view < t.ViewIndex) break;
			if (view == t.ViewIndex) return t.ViewIndex == 0 ? 0 : t.CoreStart - 1;
			if (view == t.ViewIndex + 1) return Math.Min(t.CoreStart + t.CoreLength + 1, CoreLength);
			shift += t.CoreLength - 1;
		}
		return Math.Min(view + shift, CoreLength);
	}

	/// <summary>
	/// Maps a core scalar offset to a view offset. Offsets inside a table map to just after
	/// the table in the view and also report the cell and the cell-local UTF-16 offset.
	/// </summary>
	static (int View, (int Table, RichTableCell Cell, int Local)? Cell) CoreScalarToView(string text, IReadOnlyList<RichTable> tables, int scalar)
	{
		int view = 0, consumed = 0;
		for (var i = 0; i < tables.Count; i++)
		{
			var t = tables[i];
			var segment = text[view..t.ViewIndex];
			var segmentScalars = CountScalars(segment);
			if (scalar <= consumed + segmentScalars) return (view + ScalarToUtf16(segment, scalar - consumed), null);
			consumed += segmentScalars;
			if (scalar <= consumed + t.CoreScalarLength && t.Cells.Count > 0)
			{
				// Inside the table (the end of the last cell included).
				var local = ScalarToUtf16(t.CoreText, scalar - consumed);
				var cell = t.Cells.LastOrDefault(c => c.CoreOrigin - t.CoreStart <= local) ?? t.Cells[0];
				var cellLocal = Math.Clamp(local - (cell.CoreOrigin - t.CoreStart), 0, cell.Text.Length);
				return (t.ViewIndex + 1, (i, cell, cellLocal));
			}
			consumed += t.CoreScalarLength;
			view = t.ViewIndex + 1;
		}
		return (view + ScalarToUtf16(text[view..], scalar - consumed), null);
	}

	/// <param name="documentJson">Fetches the document JSON; only called when the render contains tables.</param>
	public static RenderModel Parse(string renderUpdateJson, Func<string>? documentJson = null)
	{
		var root = JsonNode.Parse(renderUpdateJson)!.AsObject();
		var sb = new StringBuilder();
		var runs = new List<RichRun>();
		var paragraphs = new List<RichParagraph>();

		// Context stack for nested containers (list items, blockquotes).
		var stack = new List<(string NodeType, JsonObject? ListContext, bool MarkerPending)>();
		var first = true;

		var tables = new List<RichTable>();
		List<JsonObject>? tableNodes = null;
		var coreShift = 0; // core offset minus view offset, from tables so far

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
						case "table":
						{
							BeginBlockSeparator();
							var start = sb.Length;
							Append(ObjectReplacement.ToString(), RichMarks.None, null);
							tableNodes ??= documentJson is null ? [] : RichTableLayout.FindTables(JsonNode.Parse(documentJson()));
							var table = tables.Count < tableNodes.Count
								? RichTableLayout.Build(tableNodes[tables.Count], start, start + coreShift)
								: new RichTable(start, start + coreShift, 1, 1, 0, 0, [], RichTableLayout.EmptyBlock.ToString());
							tables.Add(table);
							coreShift += table.CoreLength - 1;
							paragraphs.Add(new RichParagraph(start, 1, RichBlockKind.Table, 0, ListDepth(), 0, InQuote(), Table: table));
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
		var (anchor, anchorCell) = CoreScalarToView(text, tables, (int?)sel?["anchorScalar"] ?? (int?)sel?["posScalar"] ?? 0);
		var (head, headCell) = CoreScalarToView(text, tables, (int?)sel?["headScalar"] ?? (int?)sel?["posScalar"] ?? 0);
		RichCellSelection? activeCell = null;
		if (headCell is { } h)
		{
			// A selection spanning cells collapses to the head's cell for native editing.
			var a = anchorCell is { } ac && ac.Table == h.Table && ac.Cell == h.Cell ? ac.Local : h.Local;
			activeCell = new RichCellSelection(h.Table, h.Cell.Row, h.Cell.Column, Math.Min(a, h.Local), Math.Max(a, h.Local));
		}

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
			Tables = tables,
			ActiveCell = activeCell,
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

	/// <summary>True when <paramref name="index"/> is the placeholder of a block object (image, rule, table).</summary>
	public bool IsVoidBlockAt(int index) =>
		index >= 0 && index < Text.Length && Text[index] == ObjectReplacement &&
		Paragraphs.Any(p => p.Start == index && p.Kind is RichBlockKind.Image or RichBlockKind.HorizontalRule or RichBlockKind.Table);

	internal static (RichMarks, string?) ParseMarks(JsonArray? marks)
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
