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
		"<p>Tap <strong>Image</strong> or <strong>Camera</strong> to add a photo. Images are blocks; backspace after one removes it.</p>" +
		"<img src=\"" + SampleImageSrc + "\" width=\"360\" height=\"300\" alt=\".NET bot riding a rocket\">" +
		"<p>Tables: tap a cell to edit it in place (Tab moves to the next cell). <strong>Table</strong> inserts one.</p>" +
		"<table><tr><th><p>Platform</p></th><th><p>Text view</p></th></tr>" +
		"<tr><td><p>iOS / Mac Catalyst</p></td><td><p>UITextView</p></td></tr>" +
		"<tr><td><p>Android</p></td><td><p>EditText</p></td></tr></table>" +
		"<p></p>";

	const string SampleImageSrc = LocalImageStore.Folder + "/sample-bot.png";

	readonly RichTextSession _session;
	// Swap for your own IImageUploader to upload to a server and store https URLs instead.
	readonly IImageUploader _uploader = new LocalImageStore();
	readonly List<(Button Button, Func<RenderModel, bool> IsActive, Func<RenderModel, bool> IsEnabled, Func<RenderModel, bool> IsVisible)> _buttons = [];

	public MainPage()
	{
		InitializeComponent();

		_session = new RichTextSession(SampleHtml);
		_session.Changed += (_, _) => UpdateUi();
		_session.Error += (_, e) => System.Diagnostics.Debug.WriteLine($"[editor-core] {e.Message}");
		_ = AttachSessionAsync();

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
		AddButton("🖼 Image", s => { _ = InsertImageAsync(fromCamera: false); });
		if (MediaPicker.Default.IsCaptureSupported)
			AddButton("📷 Camera", s => { _ = InsertImageAsync(fromCamera: true); });
		AddButton("▦ Table", s => s.InsertTable(rows: 3, columns: 3, withHeaderRow: true), visible: m => m.ActiveCell is null);
		// Table actions: shown while the caret is in a table cell.
		static bool InCell(RenderModel m) => m.ActiveCell is not null;
		AddButton("+ Row", s => s.AddRowToActiveTable(after: true), visible: InCell);
		AddButton("+ Col", s => s.AddColumnToActiveTable(after: true), visible: InCell);
		AddButton("− Row", s => s.DeleteActiveTableRow(), visible: InCell);
		AddButton("− Col", s => s.DeleteActiveTableColumn(), visible: InCell);
		AddButton("Header", s => s.ToggleActiveTableHeaderRow(), visible: InCell,
			active: m => m.ActiveCell is { } c && m.Tables[c.TableIndex].CellAt(c.Row, c.Column)?.IsHeader == true);
		AddButton("✕ Table", s => s.DeleteActiveTable(), visible: InCell);
		AddSeparator();
		AddButton("↶", s => s.Undo(), enabled: m => m.CanUndo);
		AddButton("↷", s => s.Redo(), enabled: m => m.CanRedo);

		UpdateUi();
	}

	void AddButton(string text, Action<RichTextSession> action,
		Func<RenderModel, bool>? active = null, FontAttributes font = FontAttributes.None,
		Func<RenderModel, bool>? enabled = null, Func<RenderModel, bool>? visible = null)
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
		_buttons.Add((button, active ?? (_ => false), enabled ?? (_ => true), visible ?? (_ => true)));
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
		foreach (var (button, isActive, isEnabled, isVisible) in _buttons)
		{
			button.IsVisible = isVisible(model);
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

	async Task InsertImageAsync(bool fromCamera)
	{
		try
		{
			var options = new MediaPickerOptions
			{
				Title = "Insert image",
				SelectionLimit = 1,
				// Downscale on pick/capture: keeps stored files and memory reasonable.
				MaximumWidth = 2048,
				MaximumHeight = 2048,
				CompressionQuality = 85,
			};
			FileResult? photo;
			if (fromCamera)
			{
				if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
				{
					await DisplayAlertAsync("Camera", "Camera access is needed to take a photo.", "OK");
					return;
				}
				photo = await MediaPicker.Default.CapturePhotoAsync(options);
			}
			else
			{
				photo = (await MediaPicker.Default.PickPhotosAsync(options))?.FirstOrDefault();
			}
			if (photo is null) return;

			var uploaded = await _uploader.UploadAsync(photo);
			_session.InsertImage(uploaded.Src, uploaded.Width, uploaded.Height);
		}
		catch (Exception ex)
		{
			await DisplayAlertAsync("Insert image", ex.Message, "OK");
		}
	}

	/// <summary>
	/// Shows the document once the sample image is in place, so the editor's first image
	/// request finds the file instead of caching a miss.
	/// </summary>
	async Task AttachSessionAsync()
	{
		try
		{
			await EnsureSampleImageAsync();
		}
		catch (Exception ex)
		{
			// The editor still works; the sample image just won't show.
			System.Diagnostics.Debug.WriteLine($"[sample-image] {ex}");
		}
		Editor.Session = _session;
	}

	/// <summary>Copies the bundled sample image into the local image store on first run.</summary>
	static async Task EnsureSampleImageAsync()
	{
		var path = RichImageLoader.ResolveLocalPath(SampleImageSrc);
		if (File.Exists(path)) return;
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		// Copy to a temp file and move it into place, so an interrupted copy never leaves a truncated image.
		var temp = path + ".tmp";
		await using (var asset = await FileSystem.OpenAppPackageFileAsync("sample-bot.png"))
		await using (var file = File.Create(temp))
			await asset.CopyToAsync(file);
		File.Move(temp, path, overwrite: true);
	}

	void OnHtmlToggled(object? sender, ToggledEventArgs e)
	{
		HtmlPanel.IsVisible = e.Value;
		UpdateUi();
	}
}
