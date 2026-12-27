using System.Text.Json;
using System.Text.Json.Nodes;

namespace MAUIRichTextEditor.RichText.Core;

/// <summary>
/// One editing session on the Rust core. Owns the editor handle and the
/// request envelope bookkeeping (request ids, base document revision).
/// All selection offsets are UTF-16 offsets into <see cref="RenderModel.Text"/>.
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
			["initialization"] = init,
			// Keep pasted/imported <img src="data:image/..."> as real image nodes.
			["policy"] = new JsonObject { ["allowBase64Images"] = true },
		};
		_editorId = (string)JsonNode.Parse(EditorCoreApi.Create(config.ToJsonString()))!["editorId"]!;
		_baseRevision = (string)JsonNode.Parse(EditorCoreApi.GetState(_editorId))!["documentRevision"]!;
		Current = Refresh();
	}

	public static string CoreVersion => EditorCoreApi.Version();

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
			// Caret right after an image/rule: remove the block itself.
			DeleteRangeCore(start - 1, start);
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

	public void SetSelection(int start, int end)
	{
		if (start == Current.SelectionStart && end == Current.SelectionEnd) return;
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
		var after = RenderModel.Parse(EditorCoreApi.RenderUpdate(_editorId));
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

	static JsonObject DeleteRangeCommand(int start, int end) => new()
	{
		["type"] = "deleteRange",
		["range"] = new JsonObject { ["from"] = Position(start), ["to"] = Position(end) },
	};

	void DeleteRangeCore(int start, int end) => Command(DeleteRangeCommand(start, end));

	/// <summary>
	/// Delete a range that contains void blocks. The core's deleteRange is only reliable
	/// for exactly one void block, so remove each block (last first, keeping earlier
	/// offsets valid), then delete the remaining text through a normal selection.
	/// </summary>
	void DeleteRangeWithVoids(int start, int end)
	{
		var oldLength = Current.Text.Length;
		var commands = new JsonArray();
		for (var i = end - 1; i >= start; i--)
			if (Current.IsVoidBlockAt(i)) commands.Add(DeleteRangeCommand(i, i + 1));
		Command(commands.Count == 1 ? (JsonObject)commands[0]!.DeepClone() : new JsonObject { ["type"] = "batch", ["commands"] = commands });

		Current = RenderModel.Parse(EditorCoreApi.RenderUpdate(_editorId));
		var length = Current.Text.Length;
		var newEnd = Math.Clamp(end - (oldLength - length), 0, length);
		start = Math.Min(start, newEnd);
		SetSelectionCore(start, newEnd);
		if (newEnd > start) Command(new JsonObject { ["type"] = "replaceSelectionText", ["text"] = "" });
	}

	void Input(string text) =>
		Track(EditorCoreApi.ApplyInput(_editorId, Envelope(new JsonObject { ["text"] = text })));

	void SetSelectionCore(int start, int end) =>
		Track(EditorCoreApi.SetSelection(_editorId, Envelope(new JsonObject
		{
			["selection"] = new JsonObject
			{
				["type"] = "text",
				["anchor"] = Position(start),
				["head"] = Position(end),
			},
		})));

	// "before" affinity is accepted at every boundary (block ends included);
	// the core's default affinity rejects positions at the end of a block.
	static JsonObject Position(int utf16) => new() { ["offset"] = utf16, ["kind"] = "utf16", ["affinity"] = "before" };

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
		var model = RenderModel.Parse(EditorCoreApi.RenderUpdate(_editorId));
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
