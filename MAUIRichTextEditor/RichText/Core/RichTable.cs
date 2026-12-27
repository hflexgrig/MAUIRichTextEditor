using System.Text;
using System.Text.Json.Nodes;

namespace MAUIRichTextEditor.RichText.Core;

/// <summary>
/// One table cell. <see cref="Text"/> is exactly the cell's slice of the core's flat text
/// (list markers included, U+200B for an empty block, '\n' between blocks), so an offset
/// <c>i</c> in a native cell text view is core offset <see cref="CoreOrigin"/> + i.
/// </summary>
public sealed record RichTableCell(
	int Row,
	int Column,
	bool IsHeader,
	string Text,
	int CoreOrigin,
	IReadOnlyList<RichRun> Runs,
	IReadOnlyList<RichParagraph> Paragraphs)
{
	/// <summary>First offset after the leading list marker (where a fresh caret goes).</summary>
	public int ContentStart => Paragraphs.Count > 0 ? Paragraphs[0].MarkerLength : 0;

	/// <summary>Caret offset at the end of the cell's content.</summary>
	public int ContentEnd => Text.Length;

	/// <summary>Visible text without markers/placeholders.</summary>
	public string PlainText => string.Join("\n", Paragraphs.Select(p =>
		Text.Substring(p.Start + p.MarkerLength, p.Length - p.MarkerLength).Replace(RichTableLayout.EmptyBlock.ToString(), "")));
}

/// <summary>
/// A table as shown in the native text view: a single U+FFFC at <see cref="ViewIndex"/> that
/// stands for <see cref="CoreLength"/> UTF-16 units of cell text in the core's position space.
/// </summary>
public sealed record RichTable(
	int ViewIndex,
	int CoreStart,
	int CoreLength,
	int CoreScalarLength,
	int Rows,
	int Columns,
	IReadOnlyList<RichTableCell> Cells,
	string CoreText)
{
	public RichTableCell? CellAt(int row, int column) => Cells.FirstOrDefault(c => c.Row == row && c.Column == column);
}

/// <summary>Where the core's caret is when it is inside a table cell (offsets local to the cell).</summary>
public sealed record RichCellSelection(int TableIndex, int Row, int Column, int Start, int End);

/// <summary>
/// Reconstructs a table's slice of the core's flat text from the ProseMirror document JSON:
/// every text block inside the table (cell by cell) contributes its visible text — U+200B
/// when empty, list markers included — and blocks are joined by '\n'. This mirrors the
/// core's position map; <see cref="RenderModel.IsConsistent"/> verifies it on every render.
/// </summary>
static class RichTableLayout
{
	public const char EmptyBlock = (char)0x200B; // ZERO WIDTH SPACE: the core's empty-block placeholder

	public static List<JsonObject> FindTables(JsonNode? document)
	{
		var result = new List<JsonObject>();
		void Walk(JsonNode? node)
		{
			if (node is not JsonObject obj) return;
			if ((string?)obj["type"] == "table") { result.Add(obj); return; }
			if (obj["content"] is JsonArray children) foreach (var child in children) Walk(child);
		}
		Walk(document);
		return result;
	}

	public static RichTable Build(JsonObject table, int viewIndex, int coreStart)
	{
		var cells = new List<RichTableCell>();
		var slice = new StringBuilder();
		var rows = 0;
		var columns = 0;

		foreach (var row in Children(table))
		{
			var column = 0;
			foreach (var cell in Children(row))
			{
				if (slice.Length > 0) slice.Append('\n');
				var content = new CellBuilder();
				var blocks = new List<(JsonObject Node, string? Marker, int Depth)>();
				CollectBlocks(cell, blocks, marker: null, depth: 0);
				if (blocks.Count == 0) content.EmptyBlock();
				foreach (var (node, marker, depth) in blocks) content.AddBlock(node, marker, depth);

				var origin = coreStart + slice.Length;
				slice.Append(content.Text);
				cells.Add(new RichTableCell(rows, column, (string?)cell["type"] is "table_header" or "tableHeader",
					content.Text.ToString(), origin, content.Runs, content.Paragraphs));
				column++;
			}
			columns = Math.Max(columns, column);
			rows++;
		}

		var text = slice.ToString();
		return new RichTable(viewIndex, coreStart, text.Length, RenderModel.CountScalars(text), rows, columns, cells, text);
	}

	sealed class CellBuilder
	{
		public readonly StringBuilder Text = new();
		public readonly List<RichRun> Runs = [];
		public readonly List<RichParagraph> Paragraphs = [];

		void Separator()
		{
			if (Text.Length > 0) Text.Append('\n');
		}

		public void EmptyBlock()
		{
			Separator();
			Paragraphs.Add(new RichParagraph(Text.Length, 1, RichBlockKind.Paragraph, 0, 0, 0, false));
			Text.Append(RichTableLayout.EmptyBlock);
		}

		public void AddBlock(JsonObject node, string? marker, int depth)
		{
			Separator();
			var start = Text.Length;
			var type = (string?)node["type"] ?? "";
			if (type is "image" or "horizontal_rule" or "horizontalRule")
			{
				Text.Append(RenderModel.ObjectReplacement);
				Paragraphs.Add(new RichParagraph(start, 1, RichBlockKind.HorizontalRule, 0, depth, 0, false));
				return;
			}

			if (marker is not null)
			{
				Runs.Add(new RichRun(Text.Length, marker.Length, RichMarks.None, null, IsListMarker: true));
				Text.Append(marker);
			}
			var contentStart = Text.Length;
			if (node["content"] is JsonArray inline)
			{
				foreach (var item in inline.OfType<JsonObject>())
				{
					var piece = (string?)item["type"] switch
					{
						"text" => (string?)item["text"] ?? "",
						"hard_break" or "hardBreak" => RenderModel.HardBreak.ToString(),
						_ => (string?)item["attrs"]?["label"] is { Length: > 0 } label ? $"[{label}]" : RenderModel.ObjectReplacement.ToString(),
					};
					if (piece.Length == 0) continue;
					var (marks, href) = RenderModel.ParseMarks(item["marks"] as JsonArray);
					Runs.Add(new RichRun(Text.Length, piece.Length, marks, href, false));
					Text.Append(piece);
				}
			}
			if (Text.Length == contentStart) Text.Append(RichTableLayout.EmptyBlock);

			var (kind, level) = type switch
			{
				"codeBlock" or "code_block" => (RichBlockKind.CodeBlock, 0),
				"heading" => (RichBlockKind.Heading, (int?)node["attrs"]?["level"] ?? 1),
				{ Length: 2 } when type[0] == 'h' && char.IsDigit(type[1]) => (RichBlockKind.Heading, type[1] - '0'),
				_ => (RichBlockKind.Paragraph, 0),
			};
			Paragraphs.Add(new RichParagraph(start, Text.Length - start, kind, level, depth, marker?.Length ?? 0, false));
		}
	}

	static IEnumerable<JsonObject> Children(JsonNode node) =>
		node["content"] is JsonArray children ? children.OfType<JsonObject>() : [];

	/// <summary>Flattens a cell into its text blocks (with list markers and nesting depth).</summary>
	static void CollectBlocks(JsonObject node, List<(JsonObject, string?, int)> blocks, string? marker, int depth)
	{
		var type = (string?)node["type"] ?? "";
		switch (type)
		{
			case "bullet_list" or "bulletList" or "ordered_list" or "orderedList":
			{
				var ordered = type.StartsWith("ordered", StringComparison.Ordinal);
				var start = (int?)node["attrs"]?["order"] ?? (int?)node["attrs"]?["start"] ?? 1;
				var index = 0;
				foreach (var item in Children(node))
				{
					var itemMarker = ordered ? $"{start + index}. " : "• ";
					var first = true;
					foreach (var child in Children(item))
					{
						CollectBlocks(child, blocks, first ? itemMarker : null, depth + 1);
						first = false;
					}
					index++;
				}
				break;
			}
			case "image" or "horizontal_rule" or "horizontalRule":
				blocks.Add((node, null, depth));
				break;
			default:
				if (IsTextBlock(type)) blocks.Add((node, marker, depth));
				else
				{
					var first = true;
					foreach (var child in Children(node))
					{
						CollectBlocks(child, blocks, first ? marker : null, depth);
						first = false;
					}
				}
				break;
		}
	}

	static bool IsTextBlock(string type) =>
		type is "paragraph" or "codeBlock" or "code_block" or "heading" ||
		(type.Length == 2 && type[0] == 'h' && char.IsDigit(type[1]));
}
