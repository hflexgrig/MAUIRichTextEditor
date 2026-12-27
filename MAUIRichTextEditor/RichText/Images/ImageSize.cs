namespace MAUIRichTextEditor.RichText.Images;

/// <summary>Reads an encoded image's pixel size without keeping it decoded.</summary>
public static class ImageSize
{
	public static (int? Width, int? Height) Read(byte[] bytes)
	{
		try
		{
#if IOS || MACCATALYST
			using var data = Foundation.NSData.FromArray(bytes);
			using var image = UIKit.UIImage.LoadFromData(data);
			if (image is null) return (null, null);
			return ((int)(image.Size.Width * image.CurrentScale), (int)(image.Size.Height * image.CurrentScale));
#elif ANDROID
			var options = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
			Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
			return options.OutWidth > 0 ? (options.OutWidth, options.OutHeight) : (null, null);
#else
			return (null, null);
#endif
		}
		catch
		{
			return (null, null);
		}
	}
}
