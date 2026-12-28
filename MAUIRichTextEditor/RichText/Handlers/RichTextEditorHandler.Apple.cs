#if IOS || MACCATALYST
using CoreGraphics;
using Foundation;
using ImageIO;
using MAUIRichTextEditor.RichText.Core;
using MAUIRichTextEditor.RichText.Images;
using Microsoft.Maui.Handlers;
using UIKit;

namespace MAUIRichTextEditor.RichText.Handlers;

/// <summary>
/// UITextView-based renderer/input source for iOS and Mac Catalyst.
/// Tables are drawn in place (one attachment per table); the cell holding the core's caret
/// gets a real UITextView laid over it, so cells are edited right inside the document.
/// </summary>
public partial class RichTextEditorHandler : ViewHandler<RichTextEditor, UITextView>
{
	const float CellPadding = 6;
	const float CellFontScale = 0.9f;

	bool _applying;
	string? _renderedText;
	string? _renderedVersion;
	nfloat _renderedWidth;

	// TextKit 1 stack (needed to locate table attachments for the cell overlay).
	NSTextStorage? _storage;
	NSLayoutManager? _layoutManager;

	readonly Dictionary<int, TableLayout> _tableLayouts = [];
	CellTextView? _cellView;
	(int Table, int Row, int Column)? _overlayCell;
	string? _overlayText;
	string? _overlayVersion;
	bool _tableTapPending;

	/// <summary>Cell rectangles of a drawn table, relative to the table's top-left corner.</summary>
	sealed record TableLayout(CGSize Size, Dictionary<(int Row, int Column), CGRect> Cells);

	protected override UITextView CreatePlatformView()
	{
		_storage = new NSTextStorage();
		_layoutManager = new NSLayoutManager();
		_storage.AddLayoutManager(_layoutManager);
		var container = new NSTextContainer(new CGSize(0, nfloat.MaxValue)) { WidthTracksTextView = true };
		_layoutManager.AddTextContainer(container);

		var view = new EditorTextView(CGRect.Empty, container, this)
		{
			BackgroundColor = UIColor.Clear,
			TextContainerInset = new UIEdgeInsets(12, 8, 12, 8),
			AlwaysBounceVertical = true,
			SmartQuotesType = UITextSmartQuotesType.No,
			SmartDashesType = UITextSmartDashesType.No,
		};
		ConfigureInputTraits(view);
		view.Delegate = new EditorDelegate(this);

		var tableTap = new UITapGestureRecognizer(OnTableTapped) { CancelsTouchesInView = false };
		tableTap.Delegate = new TableTapDelegate(this);
		view.AddGestureRecognizer(tableTap);
		return view;
	}

	static void ConfigureInputTraits(UITextView view)
	{
		if (OperatingSystem.IsIOSVersionAtLeast(17) || OperatingSystem.IsMacCatalystVersionAtLeast(17))
			view.InlinePredictionType = UITextInlinePredictionType.No;
	}

	protected override void ConnectHandler(UITextView platformView)
	{
		base.ConnectHandler(platformView);
		AttachSession();
	}

	protected override void DisconnectHandler(UITextView platformView)
	{
		DetachSession();
		platformView.Delegate = null!;
		if (_cellView is not null) _cellView.Delegate = null!;
		base.DisconnectHandler(platformView);
	}

	public override void PlatformArrange(Rect rect)
	{
		base.PlatformArrange(rect);
		// Rules, images and tables are sized to the view width.
		if (PlatformView is not null && PlatformView.Bounds.Width != _renderedWidth) ForceRender();
	}

	// ---- Input: everything is routed through the Rust core -------------------

	bool OnShouldChangeText(UITextView view, NSRange range, string replacement)
	{
		if (_applying || _session is null) return true;

		var start = (int)range.Location;
		var end = start + (int)range.Length;
		var sel = view.SelectedRange;

		if (replacement.Length == 0)
		{
			if (range.Length == 0) return false;
			// Backspace at a caret -> structural deleteBackward (joins blocks, lifts list items).
			if (sel.Length == 0 && (int)sel.Location == end)
				_session.DeleteBackward(end, end);
			else
				_session.DeleteBackward(start, end);
		}
		else
		{
			_session.ReplaceText(start, end, replacement);
		}
		return false;
	}

	// The keyboard inserts and deletes through these (EditorTextView/CellTextView overrides).
	// Handling input here, and patching the text storage instead of replacing AttributedText,
	// keeps UIKit's view of the document intact, so the keyboard's auto-capitalization
	// (shift state) is computed from the real text after each keystroke.
	bool HandleInsertText(UITextView view, string text)
	{
		if (_applying || _session is null || view.MarkedTextRange is not null) return false;
		var sel = view.SelectedRange;
		if (ReferenceEquals(view, _cellView)) OnCellShouldChangeText(sel, text);
		else OnShouldChangeText(view, sel, text);
		return true;
	}

	bool HandleDeleteBackward(UITextView view)
	{
		if (_applying || _session is null || view.MarkedTextRange is not null) return false;
		var sel = view.SelectedRange;
		if (sel.Length == 0)
		{
			if (sel.Location == 0) return true; // nothing before the caret
			sel = new NSRange(sel.Location - 1, 1); // the core deletes the whole grapheme at a caret
		}
		if (ReferenceEquals(view, _cellView)) OnCellShouldChangeText(sel, "");
		else OnShouldChangeText(view, sel, "");
		return true;
	}

	void OnSelectionChanged(UITextView view)
	{
		// A tap on a table moves UITextView's caret next to it; the tap handler selects a cell instead.
		if (_applying || _session is null || _tableTapPending) return;
		var sel = view.SelectedRange;
		_session.SetSelection((int)sel.Location, (int)(sel.Location + sel.Length));
	}

	bool OnCellShouldChangeText(NSRange range, string replacement)
	{
		if (_applying || _session is null) return true;
		if (_session.Current.ActiveCell is not { } cell || _cellView is null) return false;

		if (replacement == "\t")
		{
			_session.MoveToAdjacentCell(forward: true);
			return false;
		}

		var start = (int)range.Location;
		var end = start + (int)range.Length;
		var sel = _cellView.SelectedRange;
		if (replacement.Length == 0)
		{
			if (range.Length == 0) return false;
			if (sel.Length == 0 && (int)sel.Location == end)
				_session.DeleteCellBackward(cell.TableIndex, cell.Row, cell.Column, end, end);
			else
				_session.DeleteCellBackward(cell.TableIndex, cell.Row, cell.Column, start, end);
		}
		else
		{
			_session.ReplaceCellText(cell.TableIndex, cell.Row, cell.Column, start, end, replacement);
		}
		return false;
	}

	void OnCellSelectionChanged()
	{
		if (_applying || _session is null || _cellView is null) return;
		if (_session.Current.ActiveCell is not { } cell) return;
		var sel = _cellView.SelectedRange;
		var (start, end) = ((int)sel.Location, (int)(sel.Location + sel.Length));
		if (start != cell.Start || end != cell.End)
			_session.SelectCell(cell.TableIndex, cell.Row, cell.Column, start, end);
	}

	// ---- Table taps --------------------------------------------------------

	/// <summary>The cell under a point in the text view's coordinates.</summary>
	(int Table, RichTableCell Cell, CGRect Frame)? CellAt(CGPoint point)
	{
		if (_session is null || PlatformView is not { } view) return null;
		var tables = _session.Current.Tables;
		for (var i = 0; i < tables.Count; i++)
		{
			if (TableOrigin(view, tables[i]) is not { } origin || !_tableLayouts.TryGetValue(tables[i].ViewIndex, out var layout)) continue;
			foreach (var ((row, column), rect) in layout.Cells)
			{
				var frame = new CGRect(origin.X + rect.X, origin.Y + rect.Y, rect.Width, rect.Height);
				if (frame.Contains(point) && tables[i].CellAt(row, column) is { } cell) return (i, cell, frame);
			}
		}
		return null;
	}

	void OnTableTapped(UITapGestureRecognizer tap)
	{
		_tableTapPending = false;
		if (_session is null || tap.State != UIGestureRecognizerState.Ended) return;
		if (CellAt(tap.LocationInView(PlatformView)) is not { } hit) return;
		var caret = hit.Cell.ContentEnd;
		_session.SelectCell(hit.Table, hit.Cell.Row, hit.Cell.Column, caret, caret);
		_cellView?.BecomeFirstResponder();
	}

	bool ShouldReceiveTableTouch(UITouch touch)
	{
		if (_cellView is not null && touch.View is { } v && v.IsDescendantOfView(_cellView)) return false;
		var inTable = CellAt(touch.LocationInView(PlatformView)) is not null;
		_tableTapPending = inTable;
		if (inTable)
		{
			// Clear the guard even if the tap turns into a scroll/long-press.
			MainThread.BeginInvokeOnMainThread(async () =>
			{
				await Task.Delay(600);
				_tableTapPending = false;
			});
		}
		return inTable;
	}

	// ---- Rendering -----------------------------------------------------------

	void Render(RenderModel model, bool force)
	{
		var view = PlatformView;
		if (view is null) return;

		_applying = true;
		try
		{
			var textChanged = force || model.Text != _renderedText || model.DocumentVersion != _renderedVersion;
			if (textChanged)
			{
				_tableLayouts.Clear();
				ApplyText(view.TextStorage, Build(model.Text, model.Paragraphs, model.Runs, BaseFontSize, bold: false, view), wholeDocument: force);
				_renderedText = model.Text;
				_renderedVersion = model.DocumentVersion;
				_renderedWidth = view.Bounds.Width;
			}

			var range = new NSRange(model.SelectionStart, model.SelectionEnd - model.SelectionStart);
			if (view.SelectedRange.Location != range.Location || view.SelectedRange.Length != range.Length)
				view.SelectedRange = range;

			view.TypingAttributes2 = TypingAttributes(model, BaseFontSize, bold: false);
			if (textChanged && view.IsFirstResponder && model.ActiveCell is null) view.ScrollRangeToVisible(range);

			UpdateCellOverlay(model, force || textChanged);
		}
		finally
		{
			_applying = false;
		}
	}

	/// <summary>Shows a live UITextView over the cell holding the core's caret, or hides it.</summary>
	void UpdateCellOverlay(RenderModel model, bool contentChanged)
	{
		var view = PlatformView;
		if (model.ActiveCell is not { } active || active.TableIndex >= model.Tables.Count ||
			model.Tables[active.TableIndex] is not { } table || table.CellAt(active.Row, active.Column) is not { } cell ||
			!_tableLayouts.TryGetValue(table.ViewIndex, out var layout) || !layout.Cells.TryGetValue((cell.Row, cell.Column), out var rect) ||
			TableOrigin(view, table) is not { } origin)
		{
			HideCellOverlay();
			return;
		}

		var cellView = _cellView ??= CreateCellView();
		var key = (active.TableIndex, cell.Row, cell.Column);
		var activated = _overlayCell != key || cellView.Superview is null;
		if (cellView.Superview is null) view.AddSubview(cellView);
		cellView.Frame = new CGRect(origin.X + rect.X, origin.Y + rect.Y, rect.Width, rect.Height).Inset(0.5f, 0.5f);
		cellView.BackgroundColor = cell.IsHeader ? HeaderBackground : UIColor.SystemBackground;

		if (activated || contentChanged || _overlayText != cell.Text || _overlayVersion != model.DocumentVersion)
		{
			ApplyText(cellView.TextStorage, Build(cell.Text, cell.Paragraphs, cell.Runs, BaseFontSize * CellFontScale, cell.IsHeader, null), wholeDocument: true);
			_overlayText = cell.Text;
			_overlayVersion = model.DocumentVersion;
		}
		var selection = new NSRange(Math.Min(active.Start, cell.Text.Length), Math.Max(0, Math.Min(active.End, cell.Text.Length) - Math.Min(active.Start, cell.Text.Length)));
		if (cellView.SelectedRange.Location != selection.Location || cellView.SelectedRange.Length != selection.Length)
			cellView.SelectedRange = selection;
		cellView.TypingAttributes2 = TypingAttributes(model, BaseFontSize * CellFontScale, cell.IsHeader);

		_overlayCell = key;
		if (activated && !cellView.IsFirstResponder) cellView.BecomeFirstResponder();
		if (activated) view.ScrollRectToVisible(cellView.Frame.Inset(0, -24), true);
	}

	void HideCellOverlay()
	{
		_overlayCell = null;
		if (_cellView?.Superview is null) return;
		var hadFocus = _cellView.IsFirstResponder;
		_cellView.RemoveFromSuperview();
		if (hadFocus) PlatformView?.BecomeFirstResponder();
	}

	/// <summary>
	/// Replaces the text storage's contents with <paramref name="next"/>. Unless
	/// <paramref name="wholeDocument"/> is set, only the paragraphs that differ are replaced, so
	/// TextKit re-lays out just those lines and the keyboard keeps its context.
	static void ApplyText(NSTextStorage storage, NSAttributedString next, bool wholeDocument)
	{
		var oldText = storage.Value;
		var newText = next.Value;
		var range = new NSRange(0, oldText.Length);
		var replacement = next;

		if (!wholeDocument && oldText != newText)
		{
			// Common prefix and suffix, then widen to whole paragraphs so block styling is rebuilt.
			var limit = Math.Min(oldText.Length, newText.Length);
			var prefix = 0;
			while (prefix < limit && oldText[prefix] == newText[prefix]) prefix++;
			var suffix = 0;
			while (suffix < limit - prefix && oldText[^(suffix + 1)] == newText[^(suffix + 1)]) suffix++;

			var start = prefix == 0 ? 0 : newText.LastIndexOf('\n', prefix - 1) + 1;
			var oldEnd = oldText.Length - suffix;
			var lineEnd = oldText.IndexOf('\n', oldEnd);
			// Through the paragraph's own '\n' (its font counts toward the line height); the suffix is
			// shared, so the distance is the same in both strings.
			var tail = (lineEnd < 0 ? oldText.Length : lineEnd + 1) - oldEnd;
			var newEnd = newText.Length - suffix + tail;

			range = new NSRange(start, oldEnd + tail - start);
			replacement = next.Substring(start, newEnd - start);
		}

		storage.BeginEditing();
		storage.Replace(range, replacement);
		storage.EndEditing();
	}

	CellTextView CreateCellView()
	{
		var cellView = new CellTextView(this)
		{
			ScrollEnabled = false,
			TextContainerInset = new UIEdgeInsets(CellPadding, CellPadding, CellPadding, CellPadding),
			SmartQuotesType = UITextSmartQuotesType.No,
			SmartDashesType = UITextSmartDashesType.No,
		};
		cellView.TextContainer.LineFragmentPadding = 0;
		cellView.Layer.BorderColor = UIColor.SystemIndigo.CGColor;
		cellView.Layer.BorderWidth = 2;
		ConfigureInputTraits(cellView);
		cellView.Delegate = new CellDelegate(this);
		cellView.TabPressed = forward => _session?.MoveToAdjacentCell(forward);
		return cellView;
	}

	static UIColor HeaderBackground => UIColor.FromDynamicProvider(t =>
		t.UserInterfaceStyle == UIUserInterfaceStyle.Dark ? UIColor.FromWhiteAlpha(0.18f, 1) : UIColor.FromWhiteAlpha(0.94f, 1));

	/// <summary>Top-left of a table attachment in the text view's content coordinates.</summary>
	CGPoint? TableOrigin(UITextView view, RichTable table)
	{
		if (_layoutManager is null || !_tableLayouts.TryGetValue(table.ViewIndex, out var layout)) return null;
		if (table.ViewIndex >= (_storage?.Length ?? 0)) return null;
		var glyph = _layoutManager.GetGlyphIndex((nuint)table.ViewIndex);
		_layoutManager.EnsureLayoutForGlyphRange(new NSRange((nint)glyph, 1));
		var line = _layoutManager.GetLineFragmentRect(glyph, out _);
		var location = _layoutManager.GetLocationForGlyph(glyph);
		return new CGPoint(
			view.TextContainerInset.Left + line.X + location.X,
			view.TextContainerInset.Top + line.Y + location.Y - layout.Size.Height);
	}

	// ---- Attributed text -----------------------------------------------------

	/// <summary>
	/// Builds attributed text for the main document or a cell. Attachments (images, rules,
	/// tables) are only created when <paramref name="view"/> is given.
	/// </summary>
	NSAttributedString Build(string source, IReadOnlyList<RichParagraph> paragraphs, IReadOnlyList<RichRun> runs,
		float size, bool bold, UITextView? view)
	{
		var text = new NSMutableAttributedString(source);
		var all = new NSRange(0, source.Length);
		text.AddAttributes(new UIStringAttributes
		{
			Font = bold ? UIFont.BoldSystemFontOfSize(size) : UIFont.SystemFontOfSize(size),
			ForegroundColor = UIColor.Label,
		}, all);

		foreach (var p in paragraphs)
		{
			var length = p.Length + (p.Start + p.Length < source.Length ? 1 : 0); // include the '\n'
			var paraRange = new NSRange(p.Start, length);
			var baseFont = ParagraphFont(p, size, bold);

			var indent = (nfloat)(Math.Max(0, p.ListDepth - 1) * 24 + (p.InBlockquote ? 18 : 0));
			nfloat markerWidth = 0;
			if (p.MarkerLength > 0)
			{
				var marker = new NSString(source.Substring(p.Start, p.MarkerLength));
				markerWidth = marker.GetSizeUsingAttributes(new UIStringAttributes { Font = baseFont }).Width;
			}

			var style = new NSMutableParagraphStyle
			{
				FirstLineHeadIndent = indent,
				HeadIndent = indent + markerWidth,
				ParagraphSpacing = view is null ? 0 : p.Kind == RichBlockKind.Heading ? 8 : 4,
				ParagraphSpacingBefore = view is not null && p.Kind == RichBlockKind.Heading ? 6 : 0,
			};

			var attrs = new UIStringAttributes { Font = baseFont, ParagraphStyle = style };
			if (p.InBlockquote) attrs.ForegroundColor = UIColor.SecondaryLabel;
			if (p.Kind == RichBlockKind.CodeBlock) attrs.BackgroundColor = UIColor.SecondarySystemBackground;
			text.AddAttributes(attrs, paraRange);

			foreach (var run in runs)
			{
				if (run.Start < p.Start || run.Start >= p.Start + Math.Max(p.Length, 1)) continue;
				ApplyRun(text, run, baseFont);
			}

			if (view is null) continue;
			if (p.Kind == RichBlockKind.HorizontalRule)
				text.AddAttribute(UIStringAttributeKey.Attachment, RuleAttachment(view), new NSRange(p.Start, 1));
			else if (p.Kind == RichBlockKind.Image && p.Image is { } image)
				text.AddAttribute(UIStringAttributeKey.Attachment, ImageAttachment(image, view), new NSRange(p.Start, 1));
			else if (p.Kind == RichBlockKind.Table && p.Table is { } table)
				text.AddAttribute(UIStringAttributeKey.Attachment, TableAttachment(table, view), new NSRange(p.Start, 1));
		}

		return text;
	}

	static UIFont ParagraphFont(RichParagraph p, float size, bool bold) => p.Kind switch
	{
		RichBlockKind.Heading => UIFont.BoldSystemFontOfSize(size * HeadingScale(p.HeadingLevel)),
		RichBlockKind.CodeBlock => UIFont.GetMonospacedSystemFont(size * 0.9f, UIFontWeight.Regular),
		_ => bold ? UIFont.BoldSystemFontOfSize(size) : UIFont.SystemFontOfSize(size),
	};

	static void ApplyRun(NSMutableAttributedString text, RichRun run, UIFont baseFont)
	{
		var range = new NSRange(run.Start, run.Length);
		if (run.IsListMarker)
		{
			text.AddAttribute(UIStringAttributeKey.ForegroundColor, UIColor.SecondaryLabel, range);
			return;
		}

		var font = baseFont;
		if (run.Marks.HasFlag(RichMarks.Code))
			font = UIFont.GetMonospacedSystemFont(font.PointSize * 0.9f, run.Marks.HasFlag(RichMarks.Bold) ? UIFontWeight.Bold : UIFontWeight.Regular);

		var traits = font.FontDescriptor.SymbolicTraits;
		if (run.Marks.HasFlag(RichMarks.Bold)) traits |= UIFontDescriptorSymbolicTraits.Bold;
		if (run.Marks.HasFlag(RichMarks.Italic)) traits |= UIFontDescriptorSymbolicTraits.Italic;
		if (traits != font.FontDescriptor.SymbolicTraits && font.FontDescriptor.CreateWithTraits(traits) is { } d)
			font = UIFont.FromDescriptor(d, 0);

		var attrs = new UIStringAttributes { Font = font };
		if (run.Marks.HasFlag(RichMarks.Underline) || run.Marks.HasFlag(RichMarks.Link))
			attrs.UnderlineStyle = NSUnderlineStyle.Single;
		if (run.Marks.HasFlag(RichMarks.Strike))
			attrs.StrikethroughStyle = NSUnderlineStyle.Single;
		if (run.Marks.HasFlag(RichMarks.Code))
			attrs.BackgroundColor = UIColor.TertiarySystemFill;
		if (run.Marks.HasFlag(RichMarks.Link))
			attrs.ForegroundColor = UIColor.Link;
		text.AddAttributes(attrs, range);
	}

	static NSDictionary<NSString, NSObject> TypingAttributes(RenderModel model, float size, bool bold)
	{
		var font = UIFont.SystemFontOfSize(size);
		var traits = (UIFontDescriptorSymbolicTraits)0;
		if (bold || model.ActiveMarks.HasFlag(RichMarks.Bold)) traits |= UIFontDescriptorSymbolicTraits.Bold;
		if (model.ActiveMarks.HasFlag(RichMarks.Italic)) traits |= UIFontDescriptorSymbolicTraits.Italic;
		if (traits != 0 && font.FontDescriptor.CreateWithTraits(traits) is { } d) font = UIFont.FromDescriptor(d, 0);
		return new NSDictionary<NSString, NSObject>(
			[UIStringAttributeKey.Font!, UIStringAttributeKey.ForegroundColor!],
			[font!, UIColor.Label!]);
	}

	// ---- Images ------------------------------------------------------------

	static readonly Dictionary<string, UIImage> DecodedImages = new();

	static nfloat ContentWidth(UITextView view) =>
		view.Bounds.Width - view.TextContainerInset.Left - view.TextContainerInset.Right
		- view.TextContainer.LineFragmentPadding * 2;

	NSTextAttachment ImageAttachment(RichImage image, UITextView view)
	{
		UIImage? decoded = null;
		var failed = false;
		if (RichImageLoader.TryGet(image.Src, out var bytes))
		{
			decoded = bytes is null ? null : Decode(image.Src, bytes);
			failed = decoded is null;
		}
		else
		{
			RichImageLoader.Request(image.Src, OnImageLoaded);
		}

		var available = ContentWidth(view) > 0 ? ContentWidth(view) : 300;
		var (w, h) = FitImage(image, decoded?.Size.Width, decoded?.Size.Height, available);
		var size = new CGSize(w, h);
		return new NSTextAttachment
		{
			Image = decoded ?? Placeholder(size, failed ? (image.Alt is { Length: > 0 } alt ? alt : "Image unavailable") : "Loading…"),
			Bounds = new CGRect(CGPoint.Empty, size),
		};
	}

	/// <summary>Downsampled, orientation-corrected decode (full-size photos would use ~50 MB each).</summary>
	static UIImage? Decode(string src, byte[] bytes)
	{
		if (DecodedImages.TryGetValue(src, out var cached)) return cached;
		using var data = NSData.FromArray(bytes);
		using var source = CGImageSource.FromData(data);
		using var cg = source?.CreateThumbnail(0, new CGImageThumbnailOptions
		{
			MaxPixelSize = MaxDecodedPixelSize,
			CreateThumbnailFromImageAlways = true,
			CreateThumbnailWithTransform = true,
		});
		if (cg is null) return null;
		var image = new UIImage(cg, UIScreen.MainScreen.Scale, UIImageOrientation.Up);
		DecodedImages[src] = image;
		return image;
	}

	static UIImage Placeholder(CGSize size, string label) =>
		new UIGraphicsImageRenderer(size).CreateImage(ctx =>
		{
			UIColor.SecondarySystemFill.SetFill();
			UIBezierPath.FromRoundedRect(new CGRect(CGPoint.Empty, size), 8).Fill();
			var attrs = new UIStringAttributes { Font = UIFont.SystemFontOfSize(13), ForegroundColor = UIColor.SecondaryLabel };
			var text = new NSString(label);
			var textSize = text.GetSizeUsingAttributes(attrs);
			text.DrawString(new CGPoint((size.Width - textSize.Width) / 2, (size.Height - textSize.Height) / 2), attrs);
		});

	// ---- Tables ------------------------------------------------------------

	/// <summary>
	/// Lays out and draws a table with each cell's rich content. Cell geometry is kept so
	/// taps can be hit-tested and the live cell editor placed exactly over its cell.
	/// </summary>
	NSTextAttachment TableAttachment(RichTable table, UITextView view)
	{
		var width = (double)(ContentWidth(view) > 0 ? ContentWidth(view) : 300);
		var columns = Math.Max(1, table.Columns);
		var columnWidth = Math.Floor(width / columns);
		var size = BaseFontSize * CellFontScale;
		var minRow = (double)UIFont.SystemFontOfSize(size).LineHeight + CellPadding * 2;

		var contents = table.Cells.ToDictionary(c => (c.Row, c.Column), c => Build(c.Text, c.Paragraphs, c.Runs, size, c.IsHeader, null));
		var rowHeights = new double[Math.Max(1, table.Rows)];
		Array.Fill(rowHeights, minRow);
		foreach (var ((row, _), text) in contents)
		{
			var bounds = text.GetBoundingRect(new CGSize(columnWidth - CellPadding * 2, nfloat.MaxValue),
				NSStringDrawingOptions.UsesLineFragmentOrigin | NSStringDrawingOptions.UsesFontLeading, null);
			rowHeights[row] = Math.Max(rowHeights[row], Math.Ceiling(bounds.Height) + CellPadding * 2 + 2);
		}

		var rects = new Dictionary<(int, int), CGRect>();
		double y = 0;
		for (var r = 0; r < rowHeights.Length; r++)
		{
			for (var c = 0; c < columns; c++) rects[(r, c)] = new CGRect(c * columnWidth, y, columnWidth, rowHeights[r]);
			y += rowHeights[r];
		}
		var tableSize = new CGSize(columnWidth * columns + 1, y + 1);
		_tableLayouts[table.ViewIndex] = new TableLayout(tableSize, rects);

		var image = new UIGraphicsImageRenderer(tableSize).CreateImage(ctx =>
		{
			foreach (var ((row, column), rect) in rects)
			{
				var cellRect = rect.Inset(0.5f, 0.5f);
				if (table.CellAt(row, column) is { IsHeader: true })
				{
					HeaderBackground.SetFill();
					UIBezierPath.FromRect(cellRect).Fill();
				}
				if (contents.TryGetValue((row, column), out var text))
					text.DrawString(rect.Inset(CellPadding, CellPadding), NSStringDrawingOptions.UsesLineFragmentOrigin | NSStringDrawingOptions.UsesFontLeading, null);
				UIColor.Separator.SetStroke();
				UIBezierPath.FromRect(cellRect).Stroke();
			}
		});
		return new NSTextAttachment { Image = image, Bounds = new CGRect(CGPoint.Empty, tableSize) };
	}

	static NSTextAttachment RuleAttachment(UITextView view)
	{
		var width = Math.Max(40, view.Bounds.Width - view.TextContainerInset.Left - view.TextContainerInset.Right - 12);
		var image = new UIGraphicsImageRenderer(new CGSize(width, 13)).CreateImage(ctx =>
		{
			UIColor.Separator.SetFill();
			ctx.FillRect(new CGRect(0, 6, width, 1));
		});
		return new NSTextAttachment { Image = image, Bounds = new CGRect(0, -2, width, 13) };
	}

	// ---- Native helpers ------------------------------------------------------

	/// <summary>The document view: keyboard input goes to the core instead of the text storage.</summary>
	sealed class EditorTextView(CGRect frame, NSTextContainer container, RichTextEditorHandler handler) : UITextView(frame, container)
	{
		readonly WeakReference<RichTextEditorHandler> _handler = new(handler);

		public override void InsertText(string text)
		{
			if (!_handler.TryGetTarget(out var h) || !h.HandleInsertText(this, text)) base.InsertText(text);
		}

		public override void DeleteBackward()
		{
			if (!_handler.TryGetTarget(out var h) || !h.HandleDeleteBackward(this)) base.DeleteBackward();
		}
	}

	/// <summary>The live editor laid over the active table cell; reports Tab / Shift-Tab.</summary>
	sealed class CellTextView(RichTextEditorHandler handler) : UITextView
	{
		readonly WeakReference<RichTextEditorHandler> _handler = new(handler);

		public Action<bool>? TabPressed { get; set; }

		public override void InsertText(string text)
		{
			if (!_handler.TryGetTarget(out var h) || !h.HandleInsertText(this, text)) base.InsertText(text);
		}

		public override void DeleteBackward()
		{
			if (!_handler.TryGetTarget(out var h) || !h.HandleDeleteBackward(this)) base.DeleteBackward();
		}

		public override UIKeyCommand[] KeyCommands =>
		[
			UIKeyCommand.Create((NSString)"\t", 0, new ObjCRuntime.Selector("tabForward")),
			UIKeyCommand.Create((NSString)"\t", UIKeyModifierFlags.Shift, new ObjCRuntime.Selector("tabBackward")),
		];

		[Export("tabForward")] void TabForward() => TabPressed?.Invoke(true);
		[Export("tabBackward")] void TabBackward() => TabPressed?.Invoke(false);
	}

	sealed class EditorDelegate(RichTextEditorHandler handler) : UITextViewDelegate
	{
		readonly WeakReference<RichTextEditorHandler> _handler = new(handler);

		public override bool ShouldChangeText(UITextView textView, NSRange range, string text) =>
			!_handler.TryGetTarget(out var h) || h.OnShouldChangeText(textView, range, text);

		public override void SelectionChanged(UITextView textView)
		{
			if (_handler.TryGetTarget(out var h)) h.OnSelectionChanged(textView);
		}
	}

	sealed class CellDelegate(RichTextEditorHandler handler) : UITextViewDelegate
	{
		readonly WeakReference<RichTextEditorHandler> _handler = new(handler);

		public override bool ShouldChangeText(UITextView textView, NSRange range, string text) =>
			!_handler.TryGetTarget(out var h) || h.OnCellShouldChangeText(range, text);

		public override void SelectionChanged(UITextView textView)
		{
			if (_handler.TryGetTarget(out var h)) h.OnCellSelectionChanged();
		}
	}

	sealed class TableTapDelegate(RichTextEditorHandler handler) : UIGestureRecognizerDelegate
	{
		readonly WeakReference<RichTextEditorHandler> _handler = new(handler);

		public override bool ShouldReceiveTouch(UIGestureRecognizer recognizer, UITouch touch) =>
			_handler.TryGetTarget(out var h) && h.ShouldReceiveTableTouch(touch);

		public override bool ShouldRecognizeSimultaneously(UIGestureRecognizer gestureRecognizer, UIGestureRecognizer otherGestureRecognizer) => true;
	}
}
#endif
