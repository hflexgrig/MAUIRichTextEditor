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
		var config = new JsonObject { ["initialization"] = init };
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
		SetSelectionCore(start, end);
		var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
		for (var i = 0; i < lines.Length; i++)
		{
			if (i > 0) Command(new JsonObject { ["type"] = "splitBlock" });
			if (i == 0 && start != end)
			{
				// apply_input only inserts at a caret; a range is replaced via a command.
				Command(lines[0].Length > 0
					? new JsonObject { ["type"] = "replaceSelectionText", ["text"] = lines[0] }
					: new JsonObject { ["type"] = "deleteBackward" });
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
		SetSelectionCore(start, end);
		Command(new JsonObject { ["type"] = "deleteBackward" });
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
