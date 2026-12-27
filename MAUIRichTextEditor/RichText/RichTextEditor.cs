using MAUIRichTextEditor.RichText.Core;

namespace MAUIRichTextEditor.RichText;

/// <summary>
/// Native rich text editing surface driven by the Rust editor core.
/// The platform text view is only a renderer and an input source: every
/// keystroke is applied to <see cref="Session"/>, and the view re-renders
/// from the core's render output.
/// </summary>
public class RichTextEditor : View
{
	public static readonly BindableProperty SessionProperty = BindableProperty.Create(
		nameof(Session), typeof(RichTextSession), typeof(RichTextEditor));

	public static readonly BindableProperty FontSizeProperty = BindableProperty.Create(
		nameof(FontSize), typeof(double), typeof(RichTextEditor), 17d);

	public RichTextSession? Session
	{
		get => (RichTextSession?)GetValue(SessionProperty);
		set => SetValue(SessionProperty, value);
	}

	public double FontSize
	{
		get => (double)GetValue(FontSizeProperty);
		set => SetValue(FontSizeProperty, value);
	}
}
