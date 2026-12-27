using static MAUIRichTextEditor.RichText.Core.EditorCoreNative;

namespace MAUIRichTextEditor.RichText.Core;

/// <summary>
/// Typed wrappers over the v2 FFI functions. Each returns the raw JSON value or
/// throws <see cref="EditorCoreException"/> with the structured Rust error.
/// </summary>
public static unsafe class EditorCoreApi
{
	delegate RustBuffer Call1(RustBuffer a, RustCallStatus* s);
	delegate RustBuffer Call2(RustBuffer a, RustBuffer b, RustCallStatus* s);

	static string Json(RustBuffer result)
	{
		var bytes = TakeBytes(result);
		var reader = new WireReader(bytes);
		var value = reader.ReadOptionString();
		var error = reader.ReadOptionError();
		if (error is not null) throw error;
		return value ?? throw new EditorCoreException("boundary", "FFI_RESULT_INVALID", "result carried neither value nor error");
	}

	static void Unit(RustBuffer result)
	{
		var bytes = TakeBytes(result);
		var reader = new WireReader(bytes);
		_ = reader.ReadOptionBool();
		var error = reader.ReadOptionError();
		if (error is not null) throw error;
	}

	static RustBuffer Invoke(Func<nint, RustBuffer> call)
	{
		RustCallStatus status = default;
		var result = call((nint)(&status));
		Check(ref status);
		return result;
	}

	public static string Version() =>
		LiftString(Invoke(s => uniffi_editor_core_fn_func_editor_core_version((RustCallStatus*)s)));

	public static string Create(string configJson, byte[]? snapshotState = null) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_create(LowerString(configJson), LowerOptionBytes(snapshotState), (RustCallStatus*)s)));

	public static void Destroy(string editorId) =>
		Unit(Invoke(s => uniffi_editor_core_fn_func_editor_v2_destroy(LowerString(editorId), (RustCallStatus*)s)));

	public static string GetState(string editorId) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_get_state(LowerString(editorId), (RustCallStatus*)s)));

	public static string GetDocumentHtml(string editorId) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_get_document_html(LowerString(editorId), (RustCallStatus*)s)));

	public static string GetDocumentJson(string editorId) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_get_document_json(LowerString(editorId), (RustCallStatus*)s)));

	public static string GetDocumentText(string editorId, string? blockSeparator = null) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_get_document_text(LowerString(editorId), LowerOptionString(blockSeparator), (RustCallStatus*)s)));

	public static string ApplyCommand(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_apply_command(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string ApplyInput(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_apply_input(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string SetSelection(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_set_selection(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string Undo(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_undo(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string Redo(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_redo(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string ReplaceDocument(string editorId, string requestJson) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_replace_document(LowerString(editorId), LowerString(requestJson), (RustCallStatus*)s)));

	public static string RenderState(string editorId, uint? anchor = null, uint? head = null) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_render_state(LowerString(editorId), LowerOptionUInt32(anchor), LowerOptionUInt32(head), (RustCallStatus*)s)));

	public static string RenderUpdate(string editorId, uint? anchor = null, uint? head = null) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_render_update(LowerString(editorId), LowerOptionUInt32(anchor), LowerOptionUInt32(head), (RustCallStatus*)s)));

	public static string ResolveScalarSelection(string editorId, uint anchor, uint head) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_resolve_scalar_selection(LowerString(editorId), anchor, head, (RustCallStatus*)s)));

	public static string DocToScalar(string editorId, uint docPos) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_doc_to_scalar(LowerString(editorId), docPos, (RustCallStatus*)s)));

	public static string ScalarToDoc(string editorId, uint scalar) =>
		Json(Invoke(s => uniffi_editor_core_fn_func_editor_v2_scalar_to_doc(LowerString(editorId), scalar, (RustCallStatus*)s)));
}
