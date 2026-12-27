#if IOS || MACCATALYST
using CoreGraphics;
using Foundation;
using MAUIRichTextEditor.RichText.Core;
using Microsoft.Maui.Handlers;
using UIKit;

namespace MAUIRichTextEditor.RichText.Handlers;

/// <summary>UITextView-based renderer/input source for iOS and Mac Catalyst.</summary>
public partial class RichTextEditorHandler : ViewHandler<RichTextEditor, UITextView>
{
	bool _applying;
	string? _renderedText;
	string? _renderedVersion;
	nfloat _renderedWidth;

	protected override UITextView CreatePlatformView()
	{
		var view = new UITextView
		{
			BackgroundColor = UIColor.Clear,
			TextContainerInset = new UIEdgeInsets(12, 8, 12, 8),
			AlwaysBounceVertical = true,
			SmartQuotesType = UITextSmartQuotesType.No,
			SmartDashesType = UITextSmartDashesType.No,
		};
		if (OperatingSystem.IsIOSVersionAtLeast(17) || OperatingSystem.IsMacCatalystVersionAtLeast(17))
			view.InlinePredictionType = UITextInlinePredictionType.No;
		view.Delegate = new EditorDelegate(this);
		return view;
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
		base.DisconnectHandler(platformView);
	}

	public override void PlatformArrange(Rect rect)
	{
		base.PlatformArrange(rect);
		// Horizontal-rule attachments are sized to the view width.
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

	void OnSelectionChanged(UITextView view)
	{
		if (_applying || _session is null) return;
		var sel = view.SelectedRange;
		_session.SetSelection((int)sel.Location, (int)(sel.Location + sel.Length));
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
				view.AttributedText = Build(model, view);
				_renderedText = model.Text;
				_renderedVersion = model.DocumentVersion;
				_renderedWidth = view.Bounds.Width;
			}

			var range = new NSRange(model.SelectionStart, model.SelectionEnd - model.SelectionStart);
			if (view.SelectedRange.Location != range.Location || view.SelectedRange.Length != range.Length)
				view.SelectedRange = range;

			view.TypingAttributes2 = TypingAttributes(model);
			if (textChanged && view.IsFirstResponder) view.ScrollRangeToVisible(range);
		}
		finally
		{
			_applying = false;
		}
	}

	NSAttributedString Build(RenderModel model, UITextView view)
	{
		var size = BaseFontSize;
		var text = new NSMutableAttributedString(model.Text);
		var all = new NSRange(0, model.Text.Length);
		text.AddAttributes(new UIStringAttributes
		{
			Font = UIFont.SystemFontOfSize(size),
			ForegroundColor = UIColor.Label,
		}, all);

		foreach (var p in model.Paragraphs)
		{
			var length = p.Length + (p.Start + p.Length < model.Text.Length ? 1 : 0); // include the '\n'
			var paraRange = new NSRange(p.Start, length);
			var baseFont = ParagraphFont(p, size);

			var indent = (nfloat)(Math.Max(0, p.ListDepth - 1) * 24 + (p.InBlockquote ? 18 : 0));
			nfloat markerWidth = 0;
			if (p.MarkerLength > 0)
			{
				var marker = new NSString(model.Text.Substring(p.Start, p.MarkerLength));
				markerWidth = marker.GetSizeUsingAttributes(new UIStringAttributes { Font = baseFont }).Width;
			}

			var style = new NSMutableParagraphStyle
			{
				FirstLineHeadIndent = indent,
				HeadIndent = indent + markerWidth,
				ParagraphSpacing = p.Kind == RichBlockKind.Heading ? 8 : 4,
				ParagraphSpacingBefore = p.Kind == RichBlockKind.Heading ? 6 : 0,
			};

			var attrs = new UIStringAttributes { Font = baseFont, ParagraphStyle = style };
			if (p.InBlockquote) attrs.ForegroundColor = UIColor.SecondaryLabel;
			if (p.Kind == RichBlockKind.CodeBlock) attrs.BackgroundColor = UIColor.SecondarySystemBackground;
			text.AddAttributes(attrs, paraRange);

			foreach (var run in model.Runs)
			{
				if (run.Start < p.Start || run.Start >= p.Start + Math.Max(p.Length, 1)) continue;
				ApplyRun(text, run, baseFont, size);
			}

			if (p.Kind == RichBlockKind.HorizontalRule)
				text.AddAttribute(UIStringAttributeKey.Attachment, RuleAttachment(view), new NSRange(p.Start, 1));
		}

		return text;
	}

	static UIFont ParagraphFont(RichParagraph p, float size) => p.Kind switch
	{
		RichBlockKind.Heading => UIFont.BoldSystemFontOfSize(size * HeadingScale(p.HeadingLevel)),
		RichBlockKind.CodeBlock => UIFont.GetMonospacedSystemFont(size * 0.9f, UIFontWeight.Regular),
		_ => UIFont.SystemFontOfSize(size),
	};

	static void ApplyRun(NSMutableAttributedString text, RichRun run, UIFont baseFont, float size)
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

	NSDictionary<NSString, NSObject> TypingAttributes(RenderModel model)
	{
		var font = UIFont.SystemFontOfSize(BaseFontSize);
		var traits = (UIFontDescriptorSymbolicTraits)0;
		if (model.ActiveMarks.HasFlag(RichMarks.Bold)) traits |= UIFontDescriptorSymbolicTraits.Bold;
		if (model.ActiveMarks.HasFlag(RichMarks.Italic)) traits |= UIFontDescriptorSymbolicTraits.Italic;
		if (traits != 0 && font.FontDescriptor.CreateWithTraits(traits) is { } d) font = UIFont.FromDescriptor(d, 0);
		return new NSDictionary<NSString, NSObject>(
			[UIStringAttributeKey.Font!, UIStringAttributeKey.ForegroundColor!],
			[font!, UIColor.Label!]);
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
}
#endif
