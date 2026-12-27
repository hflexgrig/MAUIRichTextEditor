#if ANDROID
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.AppCompat.Widget;
using AndroidX.Core.View;
using Java.Lang;
using MAUIRichTextEditor.RichText.Core;
using MAUIRichTextEditor.RichText.Images;
using Microsoft.Maui.Handlers;
using AColor = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;
using PointF = Android.Graphics.PointF;
using RectF = Android.Graphics.RectF;

namespace MAUIRichTextEditor.RichText.Handlers;

/// <summary>
/// EditText-based renderer/input source for Android. Tables are drawn in place; the cell
/// holding the core's caret gets a real EditText laid over it (inside a FrameLayout that
/// hosts both), so cells are edited right inside the document.
/// </summary>
public partial class RichTextEditorHandler : ViewHandler<RichTextEditor, RichTextEditorHandler.EditorLayout>
{
	const float CellPaddingDp = 6;
	const float CellFontScale = 0.9f;

	bool _applying;
	string? _renderedText;
	string? _renderedVersion;

	readonly Dictionary<int, TableSpan> _tableSpans = [];
	(int Table, int Row, int Column)? _overlayCell;
	string? _overlayText;
	string? _overlayVersion;
	bool _tableTapPending;
	PointF? _tapDown;
	int _keyboardOverlap;
	int _basePadding;

	RichEditText Main => PlatformView.Main;
	RichEditText Cell => PlatformView.Cell;

	protected override EditorLayout CreatePlatformView()
	{
		var layout = new EditorLayout(Context);
		ConfigureEditText(layout.Main);
		var pad = _basePadding = (int)(12 * Density);
		layout.Main.SetPadding(pad, pad, pad, pad);
		layout.ViewTreeObserver!.GlobalLayout += OnGlobalLayout;
		layout.Main.SetTextSize(ComplexUnitType.Px, BaseFontSize * Density);
		layout.Main.SetFilters([new CoreInputFilter(OnFilter)]);
		layout.Main.SelectionChangedCallback = OnSelectionChanged;
		layout.Main.WidthChangedCallback = ForceRender; // rules, images and tables are sized to the width
		layout.Main.HeightChangedCallback = () => { PositionCellOverlay(); EnsureCellVisible(); }; // keyboard shown/hidden
		layout.Main.ScrollChangedCallback = PositionCellOverlay;
		layout.Main.TouchCallback = OnMainTouch;

		ConfigureEditText(layout.Cell);
		var cellPad = (int)(CellPaddingDp * Density);
		layout.Cell.SetPadding(cellPad, cellPad, cellPad, cellPad);
		layout.Cell.SetTextSize(ComplexUnitType.Px, BaseFontSize * CellFontScale * Density);
		layout.Cell.SetFilters([new CoreInputFilter(OnCellFilter)]);
		layout.Cell.SelectionChangedCallback = OnCellSelectionChanged;
		layout.Cell.TabCallback = forward => _session?.MoveToAdjacentCell(forward);
		layout.Cell.Visibility = ViewStates.Gone;
		return layout;
	}

	static void ConfigureEditText(RichEditText view)
	{
		// Visible-password variation disables IME composing/suggestions, so every
		// keystroke arrives as a committed edit we can route to the core.
		view.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine
			| InputTypes.TextVariationVisiblePassword | InputTypes.TextFlagNoSuggestions;
		view.Gravity = GravityFlags.Top | GravityFlags.Start;
		view.Background = null;
		view.SetTypeface(Typeface.Default, TypefaceStyle.Normal); // password variation forces monospace
	}

	protected override void ConnectHandler(EditorLayout platformView)
	{
		base.ConnectHandler(platformView);
		AttachSession();
	}

	protected override void DisconnectHandler(EditorLayout platformView)
	{
		if (platformView.ViewTreeObserver is { IsAlive: true } observer) observer.GlobalLayout -= OnGlobalLayout;
		DetachSession();
		foreach (var view in new[] { platformView.Main, platformView.Cell })
		{
			view.SelectionChangedCallback = null;
			view.WidthChangedCallback = null;
			view.HeightChangedCallback = null;
			view.ScrollChangedCallback = null;
			view.TouchCallback = null;
			view.TabCallback = null;
		}
		base.DisconnectHandler(platformView);
	}

	float Density => Context.Resources?.DisplayMetrics?.Density ?? 1f;

	// ---- Input: everything is routed through the Rust core -------------------

	/// <summary>Called by the input filter for every pending edit. Returns true to let it through.</summary>
	bool OnFilter(string replacement, int start, int end)
	{
		if (_applying || _session is null) return true;
		var session = _session;
		var selStart = Main.SelectionStart;
		var selEnd = Main.SelectionEnd;

		// Apply after the filter returns: rendering re-enters the Editable.
		Main.Post(() =>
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
		// A tap on a table moves the caret next to it; the tap handler selects a cell instead.
		if (_applying || _session is null || start < 0 || _tableTapPending) return;
		_session.SetSelection(System.Math.Min(start, end), System.Math.Max(start, end));
	}

	bool OnCellFilter(string replacement, int start, int end)
	{
		if (_applying || _session is null) return true;
		if (_session.Current.ActiveCell is not { } cell) return false;
		var session = _session;
		var selStart = Cell.SelectionStart;
		var selEnd = Cell.SelectionEnd;

		Cell.Post(() =>
		{
			if (replacement == "\t")
				session.MoveToAdjacentCell(forward: true);
			else if (replacement.Length == 0)
			{
				if (start == end) return;
				if (selStart == selEnd && selStart == end) session.DeleteCellBackward(cell.TableIndex, cell.Row, cell.Column, end, end);
				else session.DeleteCellBackward(cell.TableIndex, cell.Row, cell.Column, start, end);
			}
			else
			{
				session.ReplaceCellText(cell.TableIndex, cell.Row, cell.Column, start, end, replacement);
			}
		});
		return false;
	}

	void OnCellSelectionChanged(int start, int end)
	{
		if (_applying || _session is null || start < 0) return;
		if (_session.Current.ActiveCell is not { } cell) return;
		var (s, e) = (System.Math.Min(start, end), System.Math.Max(start, end));
		if (s != cell.Start || e != cell.End)
			_session.SelectCell(cell.TableIndex, cell.Row, cell.Column, s, e);
	}

	// ---- Table taps --------------------------------------------------------

	/// <summary>Top-left of a table span in the main EditText's view coordinates.</summary>
	PointF? TableOrigin(RichTable table)
	{
		if (Main.Layout is not { } layout || !_tableSpans.TryGetValue(table.ViewIndex, out var span)) return null;
		if (table.ViewIndex >= (Main.EditableText?.Length() ?? 0)) return null;
		var line = layout.GetLineForOffset(table.ViewIndex);
		var x = layout.GetPrimaryHorizontal(table.ViewIndex);
		var top = layout.GetLineBaseline(line) - span.Height;
		return new PointF(x + Main.TotalPaddingLeft - Main.ScrollX, top + Main.TotalPaddingTop - Main.ScrollY);
	}

	(int Table, RichTableCell Cell)? CellAt(float x, float y)
	{
		if (_session is null) return null;
		var tables = _session.Current.Tables;
		for (var i = 0; i < tables.Count; i++)
		{
			if (TableOrigin(tables[i]) is not { } origin || !_tableSpans.TryGetValue(tables[i].ViewIndex, out var span)) continue;
			foreach (var ((row, column), rect) in span.CellRects)
				if (rect.Contains(x - origin.X, y - origin.Y) && tables[i].CellAt(row, column) is { } cell)
					return (i, cell);
		}
		return null;
	}

	/// <summary>Runs after EditText handled the event, so scrolling and focus still work normally.</summary>
	void OnMainTouch(MotionEvent e)
	{
		switch (e.ActionMasked)
		{
			case MotionEventActions.Down:
				_tableTapPending = CellAt(e.GetX(), e.GetY()) is not null;
				_tapDown = _tableTapPending ? new PointF(e.GetX(), e.GetY()) : null;
				break;
			case MotionEventActions.Move when _tapDown is { } down:
				var slop = ViewConfiguration.Get(Context)?.ScaledTouchSlop ?? 16;
				if (System.Math.Abs(e.GetX() - down.X) > slop || System.Math.Abs(e.GetY() - down.Y) > slop)
				{
					_tableTapPending = false;
					_tapDown = null;
				}
				break;
			case MotionEventActions.Up when _tableTapPending:
				_tableTapPending = false;
				_tapDown = null;
				if (_session is not null && CellAt(e.GetX(), e.GetY()) is { } hit)
				{
					var caret = hit.Cell.ContentEnd;
					_session.SelectCell(hit.Table, hit.Cell.Row, hit.Cell.Column, caret, caret);
				}
				break;
			case MotionEventActions.Cancel:
				_tableTapPending = false;
				_tapDown = null;
				break;
		}
	}

	// ---- Rendering -----------------------------------------------------------

	void Render(RenderModel model, bool force)
	{
		if (PlatformView is null || Main.EditableText is not { } editable) return;

		_applying = true;
		try
		{
			var textChanged = force || model.Text != _renderedText || model.DocumentVersion != _renderedVersion;
			if (textChanged)
			{
				_tableSpans.Clear();
				ReplaceContent(editable, Build(model.Text, model.Paragraphs, model.Runs, BaseFontSize, bold: false, withObjects: true));
				_renderedText = model.Text;
				_renderedVersion = model.DocumentVersion;
			}

			var len = editable.Length();
			var s = System.Math.Clamp(model.SelectionStart, 0, len);
			var e = System.Math.Clamp(model.SelectionEnd, 0, len);
			if (Main.SelectionStart != s || Main.SelectionEnd != e) Main.SetSelection(s, e);

			UpdateCellOverlay(model, textChanged);
		}
		finally
		{
			_applying = false;
		}
	}

	/// <summary>Replace in place (instead of SetText) so the IME connection is not restarted.</summary>
	static void ReplaceContent(IEditable editable, ISpanned content)
	{
		foreach (var span in editable.GetSpans(0, editable.Length(), Class.FromType(typeof(Java.Lang.Object))) ?? [])
			if (span is CharacterStyle or IParagraphStyle) editable.RemoveSpan(span);
		editable.Replace(0, editable.Length(), content);
	}

	/// <summary>Shows a live EditText over the cell holding the core's caret, or hides it.</summary>
	void UpdateCellOverlay(RenderModel model, bool contentChanged)
	{
		if (model.ActiveCell is not { } active || active.TableIndex >= model.Tables.Count ||
			model.Tables[active.TableIndex].CellAt(active.Row, active.Column) is not { } cell)
		{
			HideCellOverlay();
			return;
		}

		var key = (active.TableIndex, cell.Row, cell.Column);
		var activated = _overlayCell != key || Cell.Visibility != ViewStates.Visible;
		_overlayCell = key;
		Cell.Visibility = ViewStates.Visible;
		var background = new GradientDrawable();
		background.SetColor(cell.IsHeader ? HeaderFill : SurfaceColor);
		background.SetStroke((int)(2 * Density), new AColor(0x51, 0x2B, 0xD4));
		Cell.Background = background;

		if (activated || contentChanged || _overlayText != cell.Text || _overlayVersion != model.DocumentVersion)
		{
			if (Cell.EditableText is { } editable)
				ReplaceContent(editable, Build(cell.Text, cell.Paragraphs, cell.Runs, BaseFontSize * CellFontScale, cell.IsHeader, withObjects: false));
			_overlayText = cell.Text;
			_overlayVersion = model.DocumentVersion;
		}
		var length = Cell.EditableText?.Length() ?? 0;
		var s = System.Math.Clamp(active.Start, 0, length);
		var e = System.Math.Clamp(active.End, 0, length);
		if (Cell.SelectionStart != s || Cell.SelectionEnd != e) Cell.SetSelection(s, e);

		// Layout of the main text is updated asynchronously; position after it settles.
		Main.Post(PositionCellOverlay);
		if (activated)
		{
			// Posted: when activated by a tap, the main EditText takes focus at the end of its
			// own touch handling, after this runs.
			Cell.Post(() =>
			{
				Cell.RequestFocus();
				var imm = (InputMethodManager?)Context.GetSystemService(Context.InputMethodService);
				imm?.ShowSoftInput(Cell, ShowFlags.Implicit);
				EnsureCellVisible();
			});
		}
	}

	void PositionCellOverlay()
	{
		if (_session is null || _overlayCell is not { } key || Cell.Visibility != ViewStates.Visible) return;
		var tables = _session.Current.Tables;
		if (key.Table >= tables.Count || !_tableSpans.TryGetValue(tables[key.Table].ViewIndex, out var span) ||
			!span.CellRects.TryGetValue((key.Row, key.Column), out var rect) || TableOrigin(tables[key.Table]) is not { } origin)
			return;

		var lp = Cell.LayoutParameters as FrameLayout.LayoutParams ?? new FrameLayout.LayoutParams(0, 0);
		var (w, h) = ((int)rect.Width(), (int)rect.Height());
		if (lp.Width != w || lp.Height != h)
		{
			lp.Width = w;
			lp.Height = h;
			Cell.LayoutParameters = lp;
		}
		Cell.SetX(Main.Left + origin.X + rect.Left);
		Cell.SetY(Main.Top + origin.Y + rect.Top);
	}

	/// <summary>
	/// Edge-to-edge windows (Android 15+) no longer resize for the soft keyboard. Pad the
	/// bottom of the main text by however much the keyboard overlaps the editor, so the
	/// caret / active cell can be scrolled above it.
	/// </summary>
	void OnGlobalLayout(object? sender, EventArgs e)
	{
		if (PlatformView is not { } layout || !layout.IsAttachedToWindow) return;
		var ime = ViewCompat.GetRootWindowInsets(layout)?.GetInsets(WindowInsetsCompat.Type.Ime())?.Bottom ?? 0;
		var overlap = 0;
		if (ime > 0 && layout.RootView is { } root)
		{
			var location = new int[2];
			layout.GetLocationInWindow(location);
			overlap = System.Math.Max(0, location[1] + layout.Height - (root.Height - ime));
		}
		if (overlap == _keyboardOverlap) return;
		_keyboardOverlap = overlap;
		Main.SetPadding(_basePadding, _basePadding, _basePadding, _basePadding + overlap);
		Main.Post(() =>
		{
			if (Cell.Visibility == ViewStates.Visible) EnsureCellVisible();
			else if (overlap > 0 && Main.HasFocus) Main.BringPointIntoView(Main.SelectionEnd);
		});
	}

	/// <summary>Scrolls the main text so the active cell is fully visible (e.g. above the keyboard).</summary>
	void EnsureCellVisible()
	{
		if (Cell.Visibility != ViewStates.Visible || Cell.Height == 0) return;
		var margin = (int)(12 * Density);
		var top = (int)Cell.GetY() - Main.Top;
		var bottom = top + Cell.Height;
		var visibleTop = Main.TotalPaddingTop;
		var visibleBottom = Main.Height - Main.TotalPaddingBottom;
		if (bottom > visibleBottom) Main.ScrollBy(0, bottom - visibleBottom + margin);
		else if (top < visibleTop) Main.ScrollBy(0, top - visibleTop - margin);
		PositionCellOverlay();
	}

	void HideCellOverlay()
	{
		_overlayCell = null;
		if (Cell.Visibility == ViewStates.Gone) return;
		var hadFocus = Cell.HasFocus;
		Cell.Visibility = ViewStates.Gone;
		if (hadFocus) Main.RequestFocus();
	}

	AColor SurfaceColor => IsDark ? new AColor(0x1C, 0x1C, 0x1E) : AColor.White;
	AColor HeaderFill => IsDark ? new AColor(0x2E, 0x2E, 0x30) : new AColor(0xEF, 0xEF, 0xEF);
	bool IsDark => (Context.Resources?.Configuration?.UiMode & Android.Content.Res.UiMode.NightMask) == Android.Content.Res.UiMode.NightYes;

	// ---- Spans -------------------------------------------------------------

	/// <summary>
	/// Builds styled text for the main document or a cell. Object spans (images, rules,
	/// tables) are only created for the main document.
	/// </summary>
	SpannableStringBuilder Build(string source, IReadOnlyList<RichParagraph> paragraphs, IReadOnlyList<RichRun> runs,
		float size, bool bold, bool withObjects)
	{
		// Android layouts only break lines on '\n'; a hard break keeps its 1-char slot.
		var display = source.Replace(RenderModel.HardBreak, '\n');
		var sb = new SpannableStringBuilder(display);
		const SpanTypes Flags = SpanTypes.ExclusiveExclusive;
		var secondary = new AColor(0x88, 0x88, 0x88);
		var codeBg = new AColor(0x80, 0x80, 0x80, 0x30);

		void Set(Java.Lang.Object span, int start, int length)
		{
			if (length > 0) sb.SetSpan(span, start, start + length, Flags);
		}

		if (bold) Set(new StyleSpan(TypefaceStyle.Bold), 0, display.Length);

		foreach (var p in paragraphs)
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
				case RichBlockKind.HorizontalRule when withObjects:
					Set(new RuleSpan(secondary, Density, () => ContentWidthPx), p.Start, 1);
					break;
				case RichBlockKind.Image when withObjects && p.Image is { } image:
					Set(ImageSpanFor(image), p.Start, 1);
					break;
				case RichBlockKind.Table when withObjects && p.Table is { } table:
					var tableSpan = new TableSpan(table, ContentWidthPx, Density,
						(text, paras, cellRuns, header) => Build(text, paras, cellRuns, size * CellFontScale, header, withObjects: false),
						CellTextPaint(size * CellFontScale), HeaderFill);
					_tableSpans[table.ViewIndex] = tableSpan;
					Set(tableSpan, p.Start, 1);
					break;
			}

			var indent = (int)((System.Math.Max(0, p.ListDepth - 1) * 24 + (p.InBlockquote ? 6 : 0)) * Density);
			if (p.MarkerLength > 0)
			{
				using var paint = new TextPaint { TextSize = size * Density };
				var markerWidth = (int)paint.MeasureText(display, p.Start, p.Start + p.MarkerLength);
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

		foreach (var run in runs)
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

	/// <summary>Paint matching the cell overlay EditText, so drawn and live cells lay out identically.</summary>
	TextPaint CellTextPaint(float size)
	{
		var paint = new TextPaint(PaintFlags.AntiAlias) { TextSize = size * Density, Color = new AColor(Main.CurrentTextColor) };
		paint.SetTypeface(Typeface.Default);
		return paint;
	}

	// ---- Images ------------------------------------------------------------

	static readonly Dictionary<string, Bitmap> DecodedImages = new();

	int ContentWidthPx
	{
		get
		{
			var width = Main.Width > 0 ? Main.Width : Context.Resources?.DisplayMetrics?.WidthPixels ?? 1000;
			return width - Main.TotalPaddingLeft - Main.TotalPaddingRight;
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

	// ---- Native types ------------------------------------------------------

	/// <summary>Hosts the document EditText and the live cell EditText laid over it.</summary>
	public sealed class EditorLayout : FrameLayout
	{
		public RichEditText Main { get; }
		public RichEditText Cell { get; }

		public EditorLayout(Context context) : base(context)
		{
			Main = new RichEditText(context);
			Cell = new RichEditText(context);
			AddView(Main, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
			AddView(Cell, new LayoutParams(0, 0));
		}
	}

	/// <summary>
	/// Draws a table in place with each cell's rich content and keeps the cell geometry
	/// (relative to the table's top-left) for hit-testing and placing the live cell editor.
	/// </summary>
	sealed class TableSpan : ReplacementSpan
	{
		readonly int _width;
		readonly float _pad, _density;
		readonly AColor _headerFill;
		readonly (RichTableCell Cell, StaticLayout Layout)[] _cells;

		public Dictionary<(int Row, int Column), RectF> CellRects { get; } = [];
		public int Height { get; }

		public TableSpan(RichTable table, int width, float density,
			Func<string, IReadOnlyList<RichParagraph>, IReadOnlyList<RichRun>, bool, ISpanned> build,
			TextPaint paint, AColor headerFill)
		{
			_density = density;
			_pad = CellPaddingDp * density;
			_headerFill = headerFill;
			var columns = System.Math.Max(1, table.Columns);
			var columnWidth = (float)System.Math.Floor((double)System.Math.Max(1, width) / columns);
			_width = (int)(columnWidth * columns) + 1;
			var rowHeights = new float[System.Math.Max(1, table.Rows)];
			var minRow = paint.FontSpacing + _pad * 2;
			System.Array.Fill(rowHeights, minRow);

			_cells = table.Cells.Select(cell =>
			{
				var text = build(cell.Text, cell.Paragraphs, cell.Runs, cell.IsHeader);
				var layout = StaticLayout.Builder
					.Obtain(text, 0, text.Length(), paint, System.Math.Max(1, (int)(columnWidth - _pad * 2)))
					.Build();
				rowHeights[cell.Row] = System.Math.Max(rowHeights[cell.Row], layout.Height + _pad * 2 + 2 * density);
				return (cell, layout);
			}).ToArray();

			var y = 0f;
			for (var r = 0; r < rowHeights.Length; r++)
			{
				for (var c = 0; c < columns; c++)
					CellRects[(r, c)] = new RectF(c * columnWidth, y, (c + 1) * columnWidth, y + rowHeights[r]);
				y += rowHeights[r];
			}
			Height = (int)System.Math.Ceiling(y) + 1;
		}

		public override int GetSize(Paint paint, ICharSequence? text, int start, int end, Paint.FontMetricsInt? fm)
		{
			if (fm is not null)
			{
				fm.Ascent = fm.Top = -Height;
				fm.Descent = fm.Bottom = 0;
			}
			return _width;
		}

		public override void Draw(Canvas canvas, ICharSequence? text, int start, int end, float x, int top, int y, int bottom, Paint paint)
		{
			var top0 = y - Height;
			using var border = new Paint(PaintFlags.AntiAlias) { Color = new AColor(0x88, 0x88, 0x88, 0x99), StrokeWidth = _density };
			border.SetStyle(Paint.Style.Stroke);
			using var headerFill = new Paint { Color = _headerFill };

			foreach (var (cell, layout) in _cells)
			{
				if (!CellRects.TryGetValue((cell.Row, cell.Column), out var r)) continue;
				var rect = new RectF(x + r.Left, top0 + r.Top, x + r.Right, top0 + r.Bottom);
				if (cell.IsHeader) canvas.DrawRect(rect, headerFill);
				canvas.Save();
				canvas.Translate(rect.Left + _pad, rect.Top + _pad);
				layout.Draw(canvas);
				canvas.Restore();
			}
			foreach (var r in CellRects.Values)
				canvas.DrawRect(new RectF(x + r.Left, top0 + r.Top, x + r.Right, top0 + r.Bottom), border);
		}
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
			var rect = new RectF(x, y - height, x + width, y);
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

	/// <summary>EditText reporting selection, size, scroll, touch and Tab events.</summary>
	public sealed class RichEditText(Context context) : AppCompatEditText(context)
	{
		public Action<int, int>? SelectionChangedCallback { get; set; }
		public Action? WidthChangedCallback { get; set; }
		public Action? HeightChangedCallback { get; set; }
		public Action? ScrollChangedCallback { get; set; }
		public Action<MotionEvent>? TouchCallback { get; set; }
		public Action<bool>? TabCallback { get; set; }

		protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
		{
			base.OnSizeChanged(w, h, oldw, oldh);
			if (w != oldw) Post(() => WidthChangedCallback?.Invoke());
			else if (h != oldh) Post(() => HeightChangedCallback?.Invoke());
		}

		protected override void OnSelectionChanged(int selStart, int selEnd)
		{
			base.OnSelectionChanged(selStart, selEnd);
			SelectionChangedCallback?.Invoke(selStart, selEnd);
		}

		protected override void OnScrollChanged(int l, int t, int oldl, int oldt)
		{
			base.OnScrollChanged(l, t, oldl, oldt);
			ScrollChangedCallback?.Invoke();
		}

		public override bool OnTouchEvent(MotionEvent? e)
		{
			var handled = base.OnTouchEvent(e);
			if (e is not null) TouchCallback?.Invoke(e);
			return handled;
		}

		public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
		{
			if (keyCode == Keycode.Tab && TabCallback is { } tab)
			{
				tab(!(e?.IsShiftPressed ?? false));
				return true;
			}
			return base.OnKeyDown(keyCode, e);
		}
	}

	/// <summary>Rejects every native edit and forwards it to the core instead.</summary>
	sealed class CoreInputFilter(Func<string, int, int, bool> onEdit) : Java.Lang.Object, IInputFilter
	{
		public ICharSequence? FilterFormatted(ICharSequence? source, int start, int end, ISpanned? dest, int dstart, int dend)
		{
			var replacement = source?.SubSequence(start, end) ?? "";
			return onEdit(replacement, dstart, dend)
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
