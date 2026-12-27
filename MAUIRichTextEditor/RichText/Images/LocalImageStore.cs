namespace MAUIRichTextEditor.RichText.Images;

/// <summary>
/// Stores picked images in <c>AppDataDirectory/images/</c> and returns a relative
/// <c>src</c> such as <c>images/2f1c….jpg</c>, resolved by <see cref="RichImageLoader"/>.
/// </summary>
public sealed class LocalImageStore : IImageUploader
{
	public const string Folder = "images";

	public async Task<UploadedImage> UploadAsync(FileResult file, CancellationToken cancellationToken = default)
	{
		await using var input = await file.OpenReadAsync();
		using var buffer = new MemoryStream();
		await input.CopyToAsync(buffer, cancellationToken);
		var bytes = buffer.ToArray();

		var extension = Path.GetExtension(file.FileName);
		if (string.IsNullOrEmpty(extension)) extension = ".jpg";
		var src = $"{Folder}/{Guid.NewGuid():N}{extension.ToLowerInvariant()}";

		var path = RichImageLoader.ResolveLocalPath(src);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		await File.WriteAllBytesAsync(path, bytes, cancellationToken);

		RichImageLoader.Prime(src, bytes);
		var (width, height) = ImageSize.Read(bytes);
		return new UploadedImage(src, width, height);
	}
}
