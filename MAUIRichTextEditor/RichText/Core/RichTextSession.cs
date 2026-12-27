using System.Text.Json.Nodes;

namespace MAUIRichTextEditor.RichText.Core;

/// <summary>
/// One editing session on the Rust core. Owns the editor handle and the
/// request envelope bookkeeping (request ids, base document revision).
/// All selection offsets are UTF-16 offsets into <see cref="RenderModel.Text"/> (the view
/// text); they are translated to core offsets via <see cref="RenderModel.ViewToCore"/>.
/// </summary>
public sealed class RichTextSession : IDisposable
{
	readonly string _editorId;
	ulong _requestId;
	string _baseRevision = "0";
	bool _disposed;

	public RenderModel Current { get; private set; }

	/// <summary>Raised after every change to the document or selection.</summary>
	public event EventHandler? Changed;

	/// <summary>Raised when the core rejects a request (useful for logging).</summary>
	public event EventHandler<EditorCoreException>? Error;

	public RichTextSession(string? initialHtml = null)
	{
		var init = initialHtml is null
			? new JsonObject { ["type"] = "localEmpty" }
			: new JsonObject { ["type"] = "localHtml", ["html"] = initialHtml };
		var config = new JsonObject
		{
			// Default ProseMirror schema + table nodes (table, table_row, table_cell, table_header).
			["schema"] = JsonNode.Parse(LoadSchema("prosemirror-with-tables.json")),
			["initialization"] = init,
			// Keep pasted/imported <img src="data:image/..."> as real image nodes.
			["policy"] = new JsonObject { ["allowBase64Images"] = true },
		};
		_editorId = (string)JsonNode.Parse(EditorCoreApi.Create(config.ToJsonString()))!["editorId"]!;
		_baseRevision = (string)JsonNode.Parse(EditorCoreApi.GetState(_editorId))!["documentRevision"]!;
		Current = Refresh();
	}

	public static string CoreVersion => EditorCoreApi.Version();

	static string LoadSchema(string name)
	{
		using var stream = typeof(RichTextSession).Assembly.GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"Embedded schema '{name}' not found.");
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}

	// ---- Queries ---------------------------------------------------------------

	public string GetHtml() => (string)JsonNode.Parse(EditorCoreApi.GetDocumentHtml(_editorId))!["html"]!;
	public string GetJson() => EditorCoreApi.GetDocumentJson(_editorId);

	// ---- Editing (UTF-16 offsets into Current.Text) --------------------------

	/// <summary>Replace the range [start, end) with <paramref name="text"/>; '\n' splits blocks.</summary>
	public void ReplaceText(int start, int end, string text) => Mutate(() =>
	{
		var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
		if (start != end && RangeTouchesVoid(start, end))
		{
			// Text selections cannot span void blocks (images, rules).
			DeleteRangeWithVoids(start, end);
			end = start;
		}
		SetSelectionCore(start, end);
		for (var i = 0; i < lines.Length; i++)
		{
			if (i > 0) Command(new JsonObject { ["type"] = "splitBlock" });
			if (i == 0 && start != end)
			{
				// apply_input only inserts at a caret; a range is replaced via a command.
				// (deleteBackward mis-handles ranges that end at a block start; this does not.)
				Command(new JsonObject { ["type"] = "replaceSelectionText", ["text"] = lines[0] });
			}
			else if (lines[i].Length > 0)
			{
				// apply_input runs the core's input rules (auto-link, markdown shortcuts).
				Input(lines[i]);
			}
		}
	});

	/// <summary>Backspace at a caret, or delete a selected range.</summary>
	public void DeleteBackward(int start, int end) => Mutate(() =>
	{
		if (start == end && Current.IsVoidBlockAt(start - 1))
		{
			// Caret right after an image/rule/table: remove the block itself.
			DeleteVoidAt(start - 1);
		}
		else if (start != end && RangeTouchesVoid(start, end))
		{
			DeleteRangeWithVoids(start, end);
		}
		else
		{
			SetSelectionCore(start, end);
			// Caret: structural backspace. Range: replaceSelectionText("") — the core's
			// deleteBackward only joins blocks when a range ends at a block start.
			Command(start == end
				? new JsonObject { ["type"] = "deleteBackward" }
				: new JsonObject { ["type"] = "replaceSelectionText", ["text"] = "" });
		}
	});

	/// <summary>
	/// Insert an image block after the current block. <paramref name="src"/> may be an
	/// https/file/data URL or a path relative to the app data directory.
	/// </summary>
	public void InsertImage(string src, int? width = null, int? height = null, string? alt = null)
	{
		var attrs = new JsonObject { ["src"] = src };
		if (width is > 0) attrs["width"] = width;
		if (height is > 0) attrs["height"] = height;
		if (!string.IsNullOrEmpty(alt)) attrs["alt"] = alt;
		Run(new JsonObject
		{
			["type"] = "insertContentJson",
			["json"] = new JsonObject
			{
				["type"] = "doc",
				["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["attrs"] = attrs }),
			},
		});
	}

	/// <summary>Change an image's display size; <paramref name="index"/> is its offset in <see cref="RenderModel.Text"/>.</summary>
	public void ResizeImage(int index, int width, int height) => Run(new JsonObject
	{
		["type"] = "resizeImage",
		["at"] = Position(index),
		["width"] = width,
		["height"] = height,
	});

	// ---- Tables ------------------------------------------------------------------

	/// <summary>Insert a table after the current block (the core puts the caret in its first cell).</summary>
	public void InsertTable(int rows = 3, int columns = 3, bool withHeaderRow = true) => Run(new JsonObject
	{
		["type"] = "insertTable",
		["rows"] = rows,
		["columns"] = columns,
		["withHeaderRow"] = withHeaderRow,
	});

	/// <summary>Index into <see cref="RenderModel.Tables"/> of the table at/next to a view caret, or -1.</summary>
	public int TableIndexNear(int viewIndex) =>
		Current.TableNear(viewIndex) is { } table ? IndexOfTable(table) : -1;

	int IndexOfTable(RichTable table)
	{
		for (var i = 0; i < Current.Tables.Count; i++)
			if (Current.Tables[i].ViewIndex == table.ViewIndex) return i;
		return -1;
	}

	/// <summary>
	/// Run a table command (addTableRow, deleteTableColumns, toggleTableHeader, ...) with
	/// the caret in the given cell, which is how the core targets table commands.
	/// </summary>
	public void TableCommand(int tableIndex, int row, int column, JsonObject command) => Mutate(() =>
	{
		var cell = CellOrThrow(tableIndex, row, column);
		var caret = cell.CoreOrigin + cell.ContentEnd;
		SetSelectionCoreRaw(caret, caret);
		Command(command);
	});

	public void AddTableRow(int tableIndex, int row, int column, bool after) =>
		TableCommand(tableIndex, row, column, new JsonObject { ["type"] = "addTableRow", ["side"] = after ? "after" : "before" });

	public void AddTableColumn(int tableIndex, int row, int column, bool after) =>
		TableCommand(tableIndex, row, column, new JsonObject { ["type"] = "addTableColumn", ["side"] = after ? "after" : "before" });

	public void DeleteTableRow(int tableIndex, int row, int column) =>
		TableCommand(tableIndex, row, column, new JsonObject { ["type"] = "deleteTableRows" });

	public void DeleteTableColumn(int tableIndex, int row, int column) =>
		TableCommand(tableIndex, row, column, new JsonObject { ["type"] = "deleteTableColumns" });

	/// <param name="target">"row", "column" or "cell".</param>
	public void ToggleTableHeader(int tableIndex, int row, int column, string target = "row") =>
		TableCommand(tableIndex, row, column, new JsonObject { ["type"] = "toggleTableHeader", ["target"] = target });

	public void DeleteTable(int tableIndex) => Mutate(() => DeleteTableCore(Current.Tables[tableIndex]));

	// ---- Editing inside a table cell (offsets local to RichTableCell.Text) ----------

	/// <summary>Place the core's caret/selection inside a cell (the native cell view follows it).</summary>
	public void SelectCell(int tableIndex, int row, int column, int start, int end) => Mutate(() =>
	{
		var cell = CellOrThrow(tableIndex, row, column);
		SetSelectionCoreRaw(cell.CoreOrigin + start, cell.CoreOrigin + end);
	});

	/// <summary>Typing in a cell: replace [start, end) with text; a newline starts a new paragraph in the cell.</summary>
	public void ReplaceCellText(int tableIndex, int row, int column, int start, int end, string text) => Mutate(() =>
	{
		var cell = CellOrThrow(tableIndex, row, column);
		SetSelectionCoreRaw(cell.CoreOrigin + start, cell.CoreOrigin + end);
		var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
		for (var i = 0; i < lines.Length; i++)
		{
			if (i > 0) Command(new JsonObject { ["type"] = "splitBlock" });
			if (i == 0 && start != end) Command(new JsonObject { ["type"] = "replaceSelectionText", ["text"] = lines[0] });
			else if (lines[i].Length > 0) Input(lines[i]);
		}
	});

	/// <summary>Backspace in a cell (caret) or delete a selected range in it.</summary>
	public void DeleteCellBackward(int tableIndex, int row, int column, int start, int end) => Mutate(() =>
	{
		var cell = CellOrThrow(tableIndex, row, column);
		SetSelectionCoreRaw(cell.CoreOrigin + start, cell.CoreOrigin + end);
		Command(start == end
			? new JsonObject { ["type"] = "deleteBackward" }
			: new JsonObject { ["type"] = "replaceSelectionText", ["text"] = "" });
	});

	/// <summary>Move to the next/previous cell (Tab / Shift-Tab); at the end, a new row is added.</summary>
	public void MoveToAdjacentCell(bool forward) => Mutate(() =>
	{
		Command(new JsonObject
		{
			["type"] = "moveToAdjacentCell",
			["step"] = forward ? "forward" : "backward",
			["appendRow"] = forward,
		});
		// Continue typing after the cell's existing content (the core puts the caret at its start).
		var after = Parse();
		if (after.ActiveCell is { } active && after.Tables[active.TableIndex].CellAt(active.Row, active.Column) is { } cell)
		{
			var caret = cell.CoreOrigin + cell.ContentEnd;
			SetSelectionCoreRaw(caret, caret);
		}
	});

	/// <summary>Run a table command on the cell that holds the caret (no-op outside tables).</summary>
	public void ActiveTableCommand(JsonObject command)
	{
		if (Current.ActiveCell is not { } active) return;
		Run(command);
	}

	public void AddRowToActiveTable(bool after) => ActiveTableCommand(new JsonObject { ["type"] = "addTableRow", ["side"] = after ? "after" : "before" });
	public void AddColumnToActiveTable(bool after) => ActiveTableCommand(new JsonObject { ["type"] = "addTableColumn", ["side"] = after ? "after" : "before" });
	public void DeleteActiveTableRow() => DeleteActiveTablePart(new JsonObject { ["type"] = "deleteTableRows" });
	public void DeleteActiveTableColumn() => DeleteActiveTablePart(new JsonObject { ["type"] = "deleteTableColumns" });

	/// <summary>
	/// Delete the active row/column and keep the caret in the table (the core moves it out),
	/// on the neighbouring cell. Deleting the last row/column removes the table.
	/// </summary>
	void DeleteActiveTablePart(JsonObject command)
	{
		if (Current.ActiveCell is not { } active) return;
		Mutate(() =>
		{
			Command(command);
			var after = Parse();
			if (after.ActiveCell is null && active.TableIndex < after.Tables.Count && after.Tables[active.TableIndex] is { Cells.Count: > 0 } table)
			{
				var row = Math.Min(active.Row, table.Rows - 1);
				var column = Math.Min(active.Column, table.Columns - 1);
				var cell = table.CellAt(row, column) ?? table.Cells[^1];
				var caret = cell.CoreOrigin + cell.ContentEnd;
				SetSelectionCoreRaw(caret, caret);
			}
		});
	}
	public void ToggleActiveTableHeaderRow() => ActiveTableCommand(new JsonObject { ["type"] = "toggleTableHeader", ["target"] = "row" });

	public void DeleteActiveTable()
	{
		if (Current.ActiveCell is { } active) DeleteTable(active.TableIndex);
	}

	RichTableCell CellOrThrow(int tableIndex, int row, int column) =>
		Current.Tables[tableIndex].CellAt(row, column)
		?? throw new EditorCoreException("client", "CELL_NOT_FOUND", $"no cell at {row},{column}");

	void DeleteTableCore(RichTable table)
	{
		var caret = table.Cells.FirstOrDefault() is { } cell ? cell.CoreOrigin + cell.ContentEnd : table.CoreStart;
		SetSelectionCoreRaw(caret, caret);
		Command(new JsonObject { ["type"] = "deleteTable" });
	}

	/// <summary>Remove the image/rule/table whose placeholder is at <paramref name="viewIndex"/>.</summary>
	void DeleteVoidAt(int viewIndex)
	{
		if (Current.TableAt(viewIndex) is { } table) DeleteTableCore(table);
		else DeleteRangeCore(viewIndex, viewIndex + 1);
	}

	public void SetSelection(int start, int end)
	{
		// Inside a table the view selection is a stand-in; always resync when leaving.
		if (Current.ActiveCell is null && start == Current.SelectionStart && end == Current.SelectionEnd) return;
		Mutate(() => SetSelectionCore(start, end));
	}

	public void ToggleMark(string markType) => Run(new JsonObject { ["type"] = "toggleMark", ["markType"] = markType });
	public void ToggleHeading(int level) => RunBlock(new JsonObject { ["type"] = "toggleHeading", ["level"] = level });
	public void SetParagraph() => RunBlock(new JsonObject { ["type"] = "setParagraph" });
	public void ToggleBlockquote() => RunBlock(new JsonObject { ["type"] = "toggleBlockquote" });
	public void ToggleCodeBlock() => RunBlock(new JsonObject { ["type"] = "toggleCodeBlock" });
	public void IndentListItem() => RunBlock(new JsonObject { ["type"] = "indentListItem" });
	public void OutdentListItem() => RunBlock(new JsonObject { ["type"] = "outdentListItem" });
	public void InsertHorizontalRule() => Run(new JsonObject { ["type"] = "insertNode", ["nodeType"] = "horizontal_rule" });

	/// <summary>Toggle a bullet ("bullet_list") or numbered ("ordered_list") list.</summary>
	public void ToggleList(string listType)
	{
		var active = Current.ActiveNodes;
		if (active.Contains(listType))
			RunBlock(new JsonObject { ["type"] = "unwrapFromList" });
		else if (active.Contains("bullet_list") || active.Contains("ordered_list"))
			RunBlock(new JsonObject { ["type"] = "applyListType", ["listType"] = listType });
		else
			RunBlock(new JsonObject { ["type"] = "wrapInList", ["listType"] = listType, ["itemType"] = "list_item" });
	}

	public void Undo() => Mutate(() => EditorCoreApi.Undo(_editorId, Envelope(null, withRevision: false)));
	public void Redo() => Mutate(() => EditorCoreApi.Redo(_editorId, Envelope(null, withRevision: false)));

	public void SetHtml(string html) => Mutate(() =>
		EditorCoreApi.ReplaceDocument(_editorId, Envelope(new JsonObject { ["setHtml"] = html, ["history"] = "undoableBoundary" }, withRevision: false)));

	// ---- Plumbing ------------------------------------------------------------

	void Run(JsonObject command) => Mutate(() => Command(command));

	/// <summary>
	/// Block-format commands (lists, headings, quotes) add or remove list markers.
	/// The core does not always map a range selection's head across that change
	/// (e.g. after wrapInList the head lands one marker too far), so map the
	/// previous selection through the text change and set it explicitly.
	/// </summary>
	void RunBlock(JsonObject command) => Mutate(() =>
	{
		var before = Current;
		Command(command);
		if (before.ActiveCell is not null) return; // inside a cell: the view text doesn't change
		var after = Parse();
		if (MapThroughEdit(before.Text, after.Text, before.SelectionStart) is { } start &&
			MapThroughEdit(before.Text, after.Text, before.SelectionEnd) is { } end &&
			(start != after.SelectionStart || end != after.SelectionEnd))
		{
			SetSelectionCore(start, end);
		}
	});

	/// <summary>Maps an offset through a single contiguous edit (common prefix/suffix diff).</summary>
	static int? MapThroughEdit(string oldText, string newText, int offset)
	{
		var max = Math.Min(oldText.Length, newText.Length);
		var prefix = 0;
		while (prefix < max && oldText[prefix] == newText[prefix]) prefix++;
		var suffix = 0;
		while (suffix < max - prefix && oldText[^(suffix + 1)] == newText[^(suffix + 1)]) suffix++;

		if (offset >= oldText.Length - suffix) return offset + (newText.Length - oldText.Length);
		if (offset <= prefix) return offset;
		return null; // inside the edited region: keep the core's selection
	}

	void Command(JsonObject command) =>
		Track(EditorCoreApi.ApplyCommand(_editorId, Envelope(new JsonObject { ["command"] = command })));

	bool RangeTouchesVoid(int start, int end)
	{
		for (var i = start; i < end; i++)
			if (Current.IsVoidBlockAt(i)) return true;
		return false;
	}

	JsonObject DeleteRangeCommand(int start, int end) => new()
	{
		["type"] = "deleteRange",
		["range"] = new JsonObject { ["from"] = Position(start), ["to"] = Position(end) },
	};

	void DeleteRangeCore(int start, int end) => Command(DeleteRangeCommand(start, end));

	/// <summary>
	/// Delete a range that contains block objects. The core's deleteRange is only reliable
	/// for exactly one void block (tables need deleteTable), so remove each object (last
	/// first, keeping earlier view offsets valid), then delete the remaining text through
	/// a normal selection.
	/// </summary>
	void DeleteRangeWithVoids(int start, int end)
	{
		var oldLength = Current.Text.Length;
		for (var i = end - 1; i >= start; i--)
		{
			if (!Current.IsVoidBlockAt(i)) continue;
			DeleteVoidAt(i);
			Current = Parse();
		}
		var length = Current.Text.Length;
		var newEnd = Math.Clamp(end - (oldLength - length), 0, length);
		start = Math.Min(start, newEnd);
		SetSelectionCore(start, newEnd);
		if (newEnd > start) Command(new JsonObject { ["type"] = "replaceSelectionText", ["text"] = "" });
	}

	void Input(string text) =>
		Track(EditorCoreApi.ApplyInput(_editorId, Envelope(new JsonObject { ["text"] = text })));

	/// <summary>Select a range given in view offsets.</summary>
	void SetSelectionCore(int start, int end) =>
		SetSelectionCoreRaw(Current.ViewToCore(start), Current.ViewToCore(end));

	/// <summary>Select a range given in core UTF-16 offsets (e.g. inside a table cell).</summary>
	void SetSelectionCoreRaw(int coreStart, int coreEnd) =>
		Track(EditorCoreApi.SetSelection(_editorId, Envelope(new JsonObject
		{
			["selection"] = new JsonObject
			{
				["type"] = "text",
				["anchor"] = CorePosition(coreStart),
				["head"] = CorePosition(coreEnd),
			},
		})));

	/// <summary>A core position for a view offset.</summary>
	JsonObject Position(int view) => CorePosition(Current.ViewToCore(view));

	// "before" affinity is accepted at every boundary (block ends included);
	// the core's default affinity rejects positions at the end of a block.
	static JsonObject CorePosition(int coreUtf16) => new() { ["offset"] = coreUtf16, ["kind"] = "utf16", ["affinity"] = "before" };

	RenderModel Parse() =>
		RenderModel.Parse(EditorCoreApi.RenderUpdate(_editorId), () => EditorCoreApi.GetDocumentJson(_editorId));

	string Envelope(JsonObject? payload, bool withRevision = true)
	{
		var env = new JsonObject { ["version"] = 1, ["requestId"] = (++_requestId).ToString() };
		if (withRevision) env["baseDocumentRevision"] = _baseRevision;
		if (payload is not null)
			foreach (var (key, value) in payload.ToList())
			{
				payload.Remove(key);
				env[key] = value;
			}
		return env.ToJsonString();
	}

	void Track(string transactionJson)
	{
		if (JsonNode.Parse(transactionJson)?["documentRevision"] is JsonValue rev)
			_baseRevision = rev.GetValue<string>();
	}

	void Mutate(Action action)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		try
		{
			action();
		}
		catch (EditorCoreException ex)
		{
			Error?.Invoke(this, ex);
			// Resynchronise revision in case the core moved on (e.g. REVISION_MISMATCH).
			_baseRevision = (string)JsonNode.Parse(EditorCoreApi.GetState(_editorId))!["documentRevision"]!;
		}
		Current = Refresh();
		Changed?.Invoke(this, EventArgs.Empty);
	}

	void Mutate(Func<string> call) => Mutate(() => Track(call()));

	RenderModel Refresh()
	{
		var model = Parse();
		_baseRevision = (string)JsonNode.Parse(EditorCoreApi.GetState(_editorId))!["documentRevision"]!;
		return model;
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		try { EditorCoreApi.Destroy(_editorId); } catch (EditorCoreException) { }
	}
}
