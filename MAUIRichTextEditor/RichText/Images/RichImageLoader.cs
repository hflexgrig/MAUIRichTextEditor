using System.Collections.Concurrent;

namespace MAUIRichTextEditor.RichText.Images;

/// <summary>
/// Loads image bytes for an <c>image</c> node's <c>src</c>, with an in-memory cache.
/// Supported sources:
/// <list type="bullet">
/// <item><c>https://</c> / <c>http://</c> — downloaded once per app run</item>
/// <item><c>data:image/...;base64,</c> — decoded inline</item>
/// <item><c>file://</c> — absolute file path</item>
/// <item>anything else — a path relative to <see cref="FileSystem.AppDataDirectory"/>
/// (what <see cref="LocalImageStore"/> produces; survives app updates on iOS, where the
/// absolute container path changes)</item>
/// </list>
/// </summary>
public static class RichImageLoader
{
	static readonly ConcurrentDictionary<string, byte[]?> Cache = new();
	static readonly ConcurrentDictionary<string, Task<byte[]?>> Pending = new();
	static readonly Lazy<HttpClient> Http = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

	/// <summary>Returns true when the source finished loading; <paramref name="bytes"/> is null if it failed.</summary>
	public static bool TryGet(string src, out byte[]? bytes) => Cache.TryGetValue(src, out bytes);

	/// <summary>Starts loading (once per source) and calls <paramref name="loaded"/> on the main thread when done.</summary>
	public static void Request(string src, Action loaded)
	{
		if (Cache.ContainsKey(src)) return;
		var task = Pending.GetOrAdd(src, s => Task.Run(() => LoadAsync(s)));
		task.ContinueWith(t =>
		{
			Cache[src] = t.IsCompletedSuccessfully ? t.Result : null;
			Pending.TryRemove(src, out _);
			MainThread.BeginInvokeOnMainThread(loaded);
		}, TaskScheduler.Default);
	}

	/// <summary>Seed the cache, e.g. right after a local upload, so the image shows without a reload.</summary>
	public static void Prime(string src, byte[] bytes) => Cache[src] = bytes;

	public static string ResolveLocalPath(string relativeSrc) =>
		Path.Combine(FileSystem.AppDataDirectory, relativeSrc.Replace('/', Path.DirectorySeparatorChar));

	static async Task<byte[]?> LoadAsync(string src)
	{
		try
		{
			if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
			{
				var comma = src.IndexOf(',');
				return comma > 0 && src[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase)
					? Convert.FromBase64String(src[(comma + 1)..])
					: null;
			}
			if (Uri.TryCreate(src, UriKind.Absolute, out var uri))
			{
				if (uri.Scheme is "http" or "https") return await Http.Value.GetByteArrayAsync(uri);
				if (uri.IsFile) return await File.ReadAllBytesAsync(uri.LocalPath);
				return null;
			}
			var path = ResolveLocalPath(src);
			return File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"[RichImageLoader] {src}: {ex.Message}");
			return null;
		}
	}
}
