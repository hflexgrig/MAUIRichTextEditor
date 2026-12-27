using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace MAUIRichTextEditor.RichText.Core;

/// <summary>
/// Raw P/Invoke surface of the Rust <c>editor_core</c> library (UniFFI 0.29 scaffolding).
/// Every v2 entry point takes and returns JSON strings, so only a handful of
/// UniFFI wire types are needed: String, Option&lt;String&gt;, Option&lt;u32&gt;,
/// Option&lt;bytes&gt;, and the FfiJsonResult / FfiUnitResult records.
/// </summary>
internal static unsafe partial class EditorCoreNative
{
#if IOS || MACCATALYST
	// Statically linked from EditorCore.xcframework.
	const string Lib = "__Internal";
#else
	const string Lib = "editor_core";
#endif

	[StructLayout(LayoutKind.Sequential)]
	internal struct RustBuffer
	{
		public ulong Capacity;
		public ulong Len;
		public byte* Data;
	}

	[StructLayout(LayoutKind.Sequential)]
	struct ForeignBytes
	{
		public int Len;
		public byte* Data;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct RustCallStatus
	{
		public sbyte Code;
		public RustBuffer ErrorBuf;
	}

	[LibraryImport(Lib)] private static partial RustBuffer ffi_editor_core_rustbuffer_from_bytes(ForeignBytes bytes, RustCallStatus* status);
	[LibraryImport(Lib)] private static partial void ffi_editor_core_rustbuffer_free(RustBuffer buf, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial uint ffi_editor_core_uniffi_contract_version();

	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_core_version(RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_create(RustBuffer configJson, RustBuffer snapshotState, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_destroy(RustBuffer editorId, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_get_state(RustBuffer editorId, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_get_document_html(RustBuffer editorId, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_get_document_json(RustBuffer editorId, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_render_update(RustBuffer editorId, RustBuffer mirrorScalarAnchor, RustBuffer mirrorScalarHead, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_get_document_text(RustBuffer editorId, RustBuffer blockSeparator, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_apply_command(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_apply_input(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_set_selection(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_undo(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_redo(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_replace_document(RustBuffer editorId, RustBuffer requestJson, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_render_state(RustBuffer editorId, RustBuffer mirrorScalarAnchor, RustBuffer mirrorScalarHead, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_resolve_scalar_selection(RustBuffer editorId, uint scalarAnchor, uint scalarHead, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_doc_to_scalar(RustBuffer editorId, uint docPos, RustCallStatus* status);
	[LibraryImport(Lib)] internal static partial RustBuffer uniffi_editor_core_fn_func_editor_v2_scalar_to_doc(RustBuffer editorId, uint scalar, RustCallStatus* status);

	// ---- Lowering (C# -> Rust) ------------------------------------------------

	internal static RustBuffer FromBytes(ReadOnlySpan<byte> bytes)
	{
		fixed (byte* p = bytes)
		{
			RustCallStatus status = default;
			var buf = ffi_editor_core_rustbuffer_from_bytes(new ForeignBytes { Len = bytes.Length, Data = p }, &status);
			Check(ref status);
			return buf;
		}
	}

	/// <summary>Top-level String argument: raw UTF-8, no length prefix.</summary>
	internal static RustBuffer LowerString(string value) => FromBytes(Encoding.UTF8.GetBytes(value));

	/// <summary>Option&lt;String&gt; argument: tag byte, then i32 BE length + UTF-8.</summary>
	internal static RustBuffer LowerOptionString(string? value)
	{
		if (value is null) return FromBytes([0]);
		var utf8 = Encoding.UTF8.GetBytes(value);
		var bytes = new byte[1 + 4 + utf8.Length];
		bytes[0] = 1;
		BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), utf8.Length);
		utf8.CopyTo(bytes, 5);
		return FromBytes(bytes);
	}

	/// <summary>Option&lt;u32&gt; argument.</summary>
	internal static RustBuffer LowerOptionUInt32(uint? value)
	{
		if (value is null) return FromBytes([0]);
		Span<byte> bytes = stackalloc byte[5];
		bytes[0] = 1;
		BinaryPrimitives.WriteUInt32BigEndian(bytes[1..], value.Value);
		return FromBytes(bytes);
	}

	/// <summary>Option&lt;Vec&lt;u8&gt;&gt; argument.</summary>
	internal static RustBuffer LowerOptionBytes(byte[]? value)
	{
		if (value is null) return FromBytes([0]);
		var bytes = new byte[1 + 4 + value.Length];
		bytes[0] = 1;
		BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), value.Length);
		value.CopyTo(bytes, 5);
		return FromBytes(bytes);
	}

	// ---- Lifting (Rust -> C#) -------------------------------------------------

	internal static byte[] TakeBytes(RustBuffer buf)
	{
		try
		{
			return buf.Data == null ? [] : new ReadOnlySpan<byte>(buf.Data, checked((int)buf.Len)).ToArray();
		}
		finally
		{
			RustCallStatus status = default;
			ffi_editor_core_rustbuffer_free(buf, &status);
		}
	}

	internal static string LiftString(RustBuffer buf) => Encoding.UTF8.GetString(TakeBytes(buf));

	internal static void Check(ref RustCallStatus status)
	{
		if (status.Code == 0) return;
		var message = status.ErrorBuf.Data != null ? LiftString(status.ErrorBuf) : "unknown Rust panic";
		throw new EditorCoreException("rust", status.Code == 2 ? "PANIC" : "CALL_ERROR", message);
	}

	/// <summary>Reader for UniFFI's big-endian record serialization.</summary>
	internal ref struct WireReader(ReadOnlySpan<byte> data)
	{
		ReadOnlySpan<byte> _data = data;

		public sbyte ReadI8() { var v = (sbyte)_data[0]; _data = _data[1..]; return v; }

		public string ReadString()
		{
			var len = BinaryPrimitives.ReadInt32BigEndian(_data);
			var s = Encoding.UTF8.GetString(_data.Slice(4, len));
			_data = _data[(4 + len)..];
			return s;
		}

		public string? ReadOptionString() => ReadI8() == 0 ? null : ReadString();
		public bool? ReadOptionBool() => ReadI8() == 0 ? null : ReadI8() != 0;

		public EditorCoreException? ReadOptionError()
		{
			if (ReadI8() == 0) return null;
			var domain = ReadString();
			var code = ReadString();
			var message = ReadString();
			var requestId = ReadOptionString();
			_ = ReadOptionString(); // operationIndex
			_ = ReadOptionString(); // limit
			_ = ReadOptionString(); // actual
			var details = ReadOptionString();
			return new EditorCoreException(domain, code, message) { RequestId = requestId, DetailsJson = details };
		}
	}
}

public sealed class EditorCoreException(string domain, string code, string message)
	: Exception($"{domain}/{code}: {message}")
{
	public string Domain { get; } = domain;
	public string Code { get; } = code;
	public string? RequestId { get; init; }
	public string? DetailsJson { get; init; }
}
