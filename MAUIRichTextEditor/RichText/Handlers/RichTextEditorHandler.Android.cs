#if ANDROID
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using AndroidX.AppCompat.Widget;
using Java.Lang;
using MAUIRichTextEditor.RichText.Core;
using MAUIRichTextEditor.RichText.Images;
using Microsoft.Maui.Handlers;
using AColor = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;

namespace MAUIRichTextEditor.RichText.Handlers;

/// <summary>EditText-based renderer/input source for Android.</summary>
public partial class RichTextEditorHandler : ViewHandler<RichTextEditor, RichTextEditorHandler.RichEditText>
{
	bool _applying;
	string? _renderedText;
	string? _renderedVersion;

	protected override RichEditText CreatePlatformView()
	{
		var view = new RichEditText(Context)
		{
			// Visible-password variation disables IME composing/suggestions, so every
			// keystroke arrives as a committed edit we can route to the core.
			InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine
				| InputTypes.TextVariationVisiblePassword | InputTypes.TextFlagNoSuggestions,
			Gravity = GravityFlags.Top | GravityFlags.Start,
			Background = null,
		};
		view.SetTypeface(Typeface.Default, TypefaceStyle.Normal); // password variation forces monospace
		var pad = (int)(12 * Density);
		view.SetPadding(pad, pad, pad, pad);
		view.SetFilters([new CoreInputFilter(this)]);
		view.SelectionChangedCallback = OnSelectionChanged;
		view.WidthChangedCallback = ForceRender; // image/rule spans are sized to the width
		return view;
	}

	protected override void ConnectHandler(RichEditText platformView)
	{
		base.ConnectHandler(platformView);
		AttachSession();
	}

	protected override void DisconnectHandler(RichEditText platformView)
	{
		DetachSession();
		platformView.SelectionChangedCallback = null;
		platformView.WidthChangedCallback = null;
		base.DisconnectHandler(platformView);
	}

	float Density => Context.Resources?.DisplayMetrics?.Density ?? 1f;

	// ---- Input: everything is routed through the Rust core -------------------

	/// <summary>Called by the input filter for every pending edit. Returns true to let it through.</summary>
	bool OnFilter(string replacement, int start, int end)
	{
		if (_applying || _session is null) return true;
		var session = _session;
		var selStart = PlatformView.SelectionStart;
		var selEnd = PlatformView.SelectionEnd;

		// Apply after the filter returns: rendering re-enters the Editable.
		PlatformView.Post(() =>
		{
			if (replacement.Length == 0)
			{
				if (start == end) return;
				if (selStart == selEnd && selStart == end) session.DeleteBackward(end, end);
				else session.DeleteBackward(start, end);
			}
			else
			{
				session.ReplaceText(start, end, replacement);
			}
		});
		return false;
	}

	void OnSelectionChanged(int start, int end)
	{
		if (_applying || _session is null || start < 0) return;
		_session.SetSelection(System.Math.Min(start, end), System.Math.Max(start, end));
	}

	// ---- Rendering -----------------------------------------------------------

	void Render(RenderModel model, bool force)
	{
		var view = PlatformView;
		if (view?.EditableText is not { } editable) return;

		_applying = true;
		try
		{
			if (force || model.Text != _renderedText || model.DocumentVersion != _renderedVersion)
			{
				// Replace in place (instead of SetText) so the IME connection is not restarted.
				foreach (var span in editable.GetSpans(0, editable.Length(), Class.FromType(typeof(Java.Lang.Object))) ?? [])
					if (span is CharacterStyle or IParagraphStyle) editable.RemoveSpan(span);
				editable.Replace(0, editable.Length(), Build(model));
				_renderedText = model.Text;
				_renderedVersion = model.DocumentVersion;
			}

			var len = editable.Length();
			var s = System.Math.Clamp(model.SelectionStart, 0, len);
			var e = System.Math.Clamp(model.SelectionEnd, 0, len);
			if (view.SelectionStart != s || view.SelectionEnd != e) view.SetSelection(s, e);
		}
		finally
		{
			_applying = false;
		}
	}

	SpannableStringBuilder Build(RenderModel model)
	{
		// Android layouts only break lines on '\n'; a hard break keeps its 1-char slot.
		var display = model.Text.Replace(RenderModel.HardBreak, '\n');
		var sb = new SpannableStringBuilder(display);
		var size = BaseFontSize;
		const SpanTypes Flags = SpanTypes.ExclusiveExclusive;
		var secondary = new AColor(0x88, 0x88, 0x88);
		var codeBg = new AColor(0x80, 0x80, 0x80, 0x30);

		void Set(Java.Lang.Object span, int start, int length)
		{
			if (length > 0) sb.SetSpan(span, start, start + length, Flags);
		}

		foreach (var p in model.Paragraphs)
		{
			var paraLen = p.Length + (p.Start + p.Length < display.Length ? 1 : 0);

			switch (p.Kind)
			{
				case RichBlockKind.Heading:
					Set(new RelativeSizeSpan(HeadingScale(p.HeadingLevel)), p.Start, p.Length);
					Set(new StyleSpan(TypefaceStyle.Bold), p.Start, p.Length);
					break;
				case RichBlockKind.CodeBlock:
					Set(new TypefaceSpan("monospace"), p.Start, p.Length);
					Set(new BackgroundColorSpan(codeBg), p.Start, p.Length);
					break;
				case RichBlockKind.HorizontalRule:
					Set(new RuleSpan(secondary, Density, () => PlatformView.Width - PlatformView.TotalPaddingLeft - PlatformView.TotalPaddingRight), p.Start, 1);
					break;
				case RichBlockKind.Image when p.Image is { } image:
					Set(ImageSpanFor(image), p.Start, 1);
					break;
			}

			var indent = (int)((System.Math.Max(0, p.ListDepth - 1) * 24 + (p.InBlockquote ? 6 : 0)) * Density);
			if (p.MarkerLength > 0)
			{
				using var paint = new TextPaint { TextSize = size * Density };
				var markerWidth = (int)paint.MeasureText(model.Text, p.Start, p.Start + p.MarkerLength);
				Set(new LeadingMarginSpanStandard(indent, indent + markerWidth), p.Start, paraLen);
			}
			else if (indent > 0)
			{
				Set(new LeadingMarginSpanStandard(indent), p.Start, paraLen);
			}
			if (p.InBlockquote)
			{
				Set(new QuoteSpan(secondary), p.Start, paraLen);
				Set(new ForegroundColorSpan(secondary), p.Start, p.Length);
			}
		}

		foreach (var run in model.Runs)
		{
			if (run.IsListMarker)
			{
				Set(new ForegroundColorSpan(secondary), run.Start, run.Length);
				continue;
			}
			var m = run.Marks;
			if (m.HasFlag(RichMarks.Bold) && m.HasFlag(RichMarks.Italic)) Set(new StyleSpan(TypefaceStyle.BoldItalic), run.Start, run.Length);
			else if (m.HasFlag(RichMarks.Bold)) Set(new StyleSpan(TypefaceStyle.Bold), run.Start, run.Length);
			else if (m.HasFlag(RichMarks.Italic)) Set(new StyleSpan(TypefaceStyle.Italic), run.Start, run.Length);
			if (m.HasFlag(RichMarks.Underline) || m.HasFlag(RichMarks.Link)) Set(new UnderlineSpan(), run.Start, run.Length);
			if (m.HasFlag(RichMarks.Strike)) Set(new StrikethroughSpan(), run.Start, run.Length);
			if (m.HasFlag(RichMarks.Code))
			{
				Set(new TypefaceSpan("monospace"), run.Start, run.Length);
				Set(new BackgroundColorSpan(codeBg), run.Start, run.Length);
			}
			if (m.HasFlag(RichMarks.Link)) Set(new ForegroundColorSpan(new AColor(0x1E, 0x6F, 0xE8)), run.Start, run.Length);
		}

		return sb;
	}

	/// <summary>EditText that reports selection changes.</summary>
	// ---- Images ------------------------------------------------------------

	static readonly Dictionary<string, Bitmap> DecodedImages = new();

	int ContentWidthPx
	{
		get
		{
			var view = PlatformView;
			var width = view.Width > 0 ? view.Width : Context.Resources?.DisplayMetrics?.WidthPixels ?? 1000;
			return width - view.TotalPaddingLeft - view.TotalPaddingRight;
		}
	}

	ImageBlockSpan ImageSpanFor(RichImage image)
	{
		Bitmap? bitmap = null;
		var failed = false;
		if (RichImageLoader.TryGet(image.Src, out var bytes))
		{
			bitmap = bytes is null ? null : Decode(image.Src, bytes);
			failed = bitmap is null;
		}
		else
		{
			RichImageLoader.Request(image.Src, OnImageLoaded);
		}

		var density = Density;
		var (w, h) = FitImage(image,
			bitmap is null ? null : bitmap.Width / density,
			bitmap is null ? null : bitmap.Height / density,
			ContentWidthPx / density);
		var label = failed ? (image.Alt is { Length: > 0 } alt ? alt : "Image unavailable") : "Loading…";
		return new ImageBlockSpan(bitmap, (int)(w * density), (int)(h * density), label, density);
	}

	/// <summary>Decode with power-of-two subsampling so large photos stay ≤ MaxDecodedPixelSize.</summary>
	static Bitmap? Decode(string src, byte[] bytes)
	{
		if (DecodedImages.TryGetValue(src, out var cached)) return cached;
		var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
		BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
		var sample = 1;
		while (System.Math.Max(bounds.OutWidth, bounds.OutHeight) / sample > MaxDecodedPixelSize) sample *= 2;
		var bitmap = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, new BitmapFactory.Options { InSampleSize = sample });
		if (bitmap is not null) DecodedImages[src] = bitmap;
		return bitmap;
	}

	/// <summary>Draws an image block (or a placeholder) as a single replacement character.</summary>
	sealed class ImageBlockSpan(Bitmap? bitmap, int width, int height, string label, float density) : ReplacementSpan
	{
		public override int GetSize(Paint paint, ICharSequence? text, int start, int end, Paint.FontMetricsInt? fm)
		{
			if (fm is not null)
			{
				fm.Ascent = fm.Top = -height;
				fm.Descent = fm.Bottom = 0;
			}
			return width;
		}

		public override void Draw(Canvas canvas, ICharSequence? text, int start, int end, float x, int top, int y, int bottom, Paint paint)
		{
			var rect = new Android.Graphics.RectF(x, y - height, x + width, y);
			if (bitmap is not null)
			{
				using var p = new Paint(PaintFlags.FilterBitmap | PaintFlags.AntiAlias);
				canvas.DrawBitmap(bitmap, null, rect, p);
				return;
			}
			using var fill = new Paint(PaintFlags.AntiAlias) { Color = new AColor(0x80, 0x80, 0x80, 0x30) };
			canvas.DrawRoundRect(rect, 8 * density, 8 * density, fill);
			using var textPaint = new Paint(PaintFlags.AntiAlias) { Color = new AColor(0x88, 0x88, 0x88), TextSize = 13 * density, TextAlign = Paint.Align.Center };
			canvas.DrawText(label, rect.CenterX(), rect.CenterY() + 5 * density, textPaint);
		}
	}

	public sealed class RichEditText(Context context) : AppCompatEditText(context)
	{
		public Action<int, int>? SelectionChangedCallback { get; set; }
		public Action? WidthChangedCallback { get; set; }

		protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
		{
			base.OnSizeChanged(w, h, oldw, oldh);
			if (w != oldw) Post(() => WidthChangedCallback?.Invoke());
		}

		protected override void OnSelectionChanged(int selStart, int selEnd)
		{
			base.OnSelectionChanged(selStart, selEnd);
			SelectionChangedCallback?.Invoke(selStart, selEnd);
		}
	}

	/// <summary>Rejects every native edit and forwards it to the core instead.</summary>
	sealed class CoreInputFilter(RichTextEditorHandler handler) : Java.Lang.Object, IInputFilter
	{
		public ICharSequence? FilterFormatted(ICharSequence? source, int start, int end, ISpanned? dest, int dstart, int dend)
		{
			var replacement = source?.SubSequence(start, end) ?? "";
			return handler.OnFilter(replacement, dstart, dend)
				? null                                   // accept as-is
				: dest?.SubSequenceFormatted(dstart, dend); // keep the original text
		}
	}

	/// <summary>Draws the horizontal-rule placeholder as a full-width line.</summary>
	sealed class RuleSpan(AColor color, float density, Func<int> availableWidth) : ReplacementSpan
	{
		public override int GetSize(Paint paint, ICharSequence? text, int start, int end, Paint.FontMetricsInt? fm) =>
			System.Math.Max((int)(40 * density), availableWidth() - (int)(4 * density));

		public override void Draw(Canvas canvas, ICharSequence? text, int start, int end, float x, int top, int y, int bottom, Paint paint)
		{
			using var p = new Paint { Color = color, StrokeWidth = density };
			var mid = (top + bottom) / 2f;
			canvas.DrawLine(x, mid, x + GetSize(paint, text, start, end, null), mid, p);
		}
	}
}
#endif
