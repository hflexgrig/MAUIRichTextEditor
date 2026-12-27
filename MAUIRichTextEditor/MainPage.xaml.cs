using MAUIRichTextEditor.RichText.Core;
using MAUIRichTextEditor.RichText.Images;

namespace MAUIRichTextEditor;

public partial class MainPage : ContentPage
{
	const string SampleHtml =
		"<h1>Rust-powered editor</h1>" +
		"<p>This text lives in the <strong>Rust editor core</strong>. The native view only " +
		"<em>renders</em> it and forwards <u>keystrokes</u>.</p>" +
		"<ul><li><p>Select text and tap <strong>B</strong>, <em>I</em>, <u>U</u> or <s>S</s></p></li>" +
		"<li><p>Toggle headings, lists, quotes and <code>code</code></p></li></ul>" +
		"<ol><li><p>Undo and redo are handled by the core</p></li></ol>" +
		"<blockquote><p>Flip the switch below to see the HTML the core produces.</p></blockquote>" +
		"<p>Tap <strong>Image</strong> to add a photo. Images are blocks; backspace after one removes it.</p>" +
		"<img src=\"" + SampleImageSrc + "\" width=\"480\" height=\"200\" alt=\"Sample gradient\">" +
		"<p></p>";

	const string SampleImageSrc = LocalImageStore.Folder + "/sample.png";

	readonly RichTextSession _session;
	// Swap for your own IImageUploader to upload to a server and store https URLs instead.
	readonly IImageUploader _uploader = new LocalImageStore();
	readonly List<(Button Button, Func<RenderModel, bool> IsActive, Func<RenderModel, bool> IsEnabled)> _buttons = [];

	public MainPage()
	{
		InitializeComponent();
		EnsureSampleImage();

		_session = new RichTextSession(SampleHtml);
		_session.Changed += (_, _) => UpdateUi();
		_session.Error += (_, e) => System.Diagnostics.Debug.WriteLine($"[editor-core] {e.Message}");
		Editor.Session = _session;

		AddButton("B", s => s.ToggleMark("bold"), m => m.ActiveMarks.HasFlag(RichMarks.Bold), FontAttributes.Bold);
		AddButton("I", s => s.ToggleMark("italic"), m => m.ActiveMarks.HasFlag(RichMarks.Italic), FontAttributes.Italic);
		AddButton("U", s => s.ToggleMark("underline"), m => m.ActiveMarks.HasFlag(RichMarks.Underline));
		AddButton("S", s => s.ToggleMark("strike"), m => m.ActiveMarks.HasFlag(RichMarks.Strike));
		AddButton("</>", s => s.ToggleMark("code"), m => m.ActiveMarks.HasFlag(RichMarks.Code));
		AddSeparator();
		AddButton("H1", s => s.ToggleHeading(1), m => m.ActiveNodes.Contains("h1"));
		AddButton("H2", s => s.ToggleHeading(2), m => m.ActiveNodes.Contains("h2"));
		AddButton("H3", s => s.ToggleHeading(3), m => m.ActiveNodes.Contains("h3"));
		AddSeparator();
		AddButton("• List", s => s.ToggleList("bullet_list"), m => m.ActiveNodes.Contains("bullet_list"));
		AddButton("1. List", s => s.ToggleList("ordered_list"), m => m.ActiveNodes.Contains("ordered_list"));
		AddButton("⇥", s => s.IndentListItem(), enabled: m => m.Commands.GetValueOrDefault("indentList"));
		AddButton("⇤", s => s.OutdentListItem(), enabled: m => m.Commands.GetValueOrDefault("outdentList"));
		AddButton("❝", s => s.ToggleBlockquote(), m => m.ActiveNodes.Contains("blockquote"));
		AddButton("{ }", s => s.ToggleCodeBlock(), m => m.ActiveNodes.Contains("codeBlock") || m.ActiveNodes.Contains("code_block"));
		AddButton("―", s => s.InsertHorizontalRule());
		AddButton("🖼 Image", s => { _ = InsertImageAsync(); });
		AddSeparator();
		AddButton("↶", s => s.Undo(), enabled: m => m.CanUndo);
		AddButton("↷", s => s.Redo(), enabled: m => m.CanRedo);

		UpdateUi();
	}

	void AddButton(string text, Action<RichTextSession> action,
		Func<RenderModel, bool>? active = null, FontAttributes font = FontAttributes.None,
		Func<RenderModel, bool>? enabled = null)
	{
		var button = new Button
		{
			Text = text,
			FontAttributes = font,
			FontSize = 15,
			Padding = new Thickness(10, 4),
			MinimumWidthRequest = 40,
			HeightRequest = 36,
			CornerRadius = 8,
			BorderWidth = 0,
		};
		button.Clicked += (_, _) => action(_session);
		_buttons.Add((button, active ?? (_ => false), enabled ?? (_ => true)));
		Toolbar.Add(button);
	}

	void AddSeparator() => Toolbar.Add(new BoxView
	{
		WidthRequest = 1,
		Margin = new Thickness(4, 6),
		Color = Application.Current?.RequestedTheme == AppTheme.Dark ? Color.FromArgb("#38383A") : Color.FromArgb("#D1D1D6"),
	});

	void UpdateUi()
	{
		var model = _session.Current;
		var dark = Application.Current?.RequestedTheme == AppTheme.Dark;
		foreach (var (button, isActive, isEnabled) in _buttons)
		{
			var on = isActive(model);
			button.IsEnabled = isEnabled(model);
			button.BackgroundColor = on ? Color.FromArgb("#512BD4") : Colors.Transparent;
			button.TextColor = on ? Colors.White : (dark ? Colors.White : Colors.Black);
			button.Opacity = button.IsEnabled ? 1 : 0.35;
		}

		StatusLabel.Text = $"editor-core {RichTextSession.CoreVersion} · {model.Text.Length} chars · " +
			$"sel {model.SelectionStart}–{model.SelectionEnd} · show HTML";
		if (HtmlPanel.IsVisible) HtmlLabel.Text = _session.GetHtml();
	}

	async Task InsertImageAsync()
	{
		try
		{
			var photos = await MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions
			{
				Title = "Insert image",
				SelectionLimit = 1,
				// Downscale on pick: keeps stored files and memory reasonable.
				MaximumWidth = 2048,
				MaximumHeight = 2048,
				CompressionQuality = 85,
			});
			if (photos?.FirstOrDefault() is not { } photo) return;

			var uploaded = await _uploader.UploadAsync(photo);
			_session.InsertImage(uploaded.Src, uploaded.Width, uploaded.Height);
		}
		catch (Exception ex)
		{
			await DisplayAlertAsync("Insert image", ex.Message, "OK");
		}
	}

	/// <summary>Copies the bundled sample image into the local image store on first run.</summary>
	static void EnsureSampleImage()
	{
		var path = RichImageLoader.ResolveLocalPath(SampleImageSrc);
		if (File.Exists(path)) return;
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using var asset = FileSystem.OpenAppPackageFileAsync("sample-image.png").GetAwaiter().GetResult();
		using var file = File.Create(path);
		asset.CopyTo(file);
	}

	void OnHtmlToggled(object? sender, ToggledEventArgs e)
	{
		HtmlPanel.IsVisible = e.Value;
		UpdateUi();
	}
}
