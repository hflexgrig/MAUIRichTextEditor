namespace MAUIRichTextEditor.RichText.Images;

/// <summary>Result of storing/uploading a picked image: the <c>src</c> to put in the document.</summary>
/// <param name="Src">URL or app-relative path written into the image node.</param>
/// <param name="Width">Intrinsic pixel width, if known.</param>
/// <param name="Height">Intrinsic pixel height, if known.</param>
public sealed record UploadedImage(string Src, int? Width, int? Height);

/// <summary>
/// Turns a picked photo into an image <c>src</c>. The sample uses <see cref="LocalImageStore"/>;
/// implement this to upload to your own server/CDN and return its https URL instead.
/// </summary>
public interface IImageUploader
{
	Task<UploadedImage> UploadAsync(FileResult file, CancellationToken cancellationToken = default);
}
