#if IOS || MACCATALYST || ANDROID
using MAUIRichTextEditor.RichText.Core;

namespace MAUIRichTextEditor.RichText.Handlers;

/// <summary>Shared part of the platform handlers: session wiring.</summary>
public partial class RichTextEditorHandler
{
	public static readonly IPropertyMapper<RichTextEditor, RichTextEditorHandler> Mapper =
		new PropertyMapper<RichTextEditor, RichTextEditorHandler>(ViewMapper)
		{
			[nameof(RichTextEditor.Session)] = (h, _) => h.AttachSession(),
			[nameof(RichTextEditor.FontSize)] = (h, _) => h.ForceRender(),
		};

	RichTextSession? _session;

	public RichTextEditorHandler() : base(Mapper) { }

	void AttachSession()
	{
		if (_session is not null) _session.Changed -= OnSessionChanged;
		_session = VirtualView?.Session;
		if (_session is not null) _session.Changed += OnSessionChanged;
		ForceRender();
	}

	void OnSessionChanged(object? sender, EventArgs e)
	{
		if (_session is not null) Render(_session.Current, force: false);
	}

	void ForceRender()
	{
		if (_session is not null && PlatformView is not null) Render(_session.Current, force: true);
	}

	void DetachSession()
	{
		if (_session is not null) _session.Changed -= OnSessionChanged;
		_session = null;
	}

	float BaseFontSize => (float)(VirtualView?.FontSize ?? 17d);

	static float HeadingScale(int level) => level switch { 1 => 1.7f, 2 => 1.4f, 3 => 1.2f, _ => 1.1f };
}
#endif
