using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MVL.Utils.Downloader;

public sealed class LightDownloader : IDisposable {
	private readonly HttpClient _httpClient;
	private readonly LightDownloaderConfig _config;
	private bool _disposed;
	private long _completedBytes;

	private long _latestBytesDelta;
	private long _latestElapsedTicks;

	public event Action<DownloadProgress>? ProgressChanged;

	public LightDownloader(LightDownloaderConfig? config = null) {
		_config = config ?? new();

		var handler = new SocketsHttpHandler {
			AutomaticDecompression = DecompressionMethods.All,
			ConnectTimeout = _config.ConnectTimeout,
			PooledConnectionLifetime = _config.PooledConnectionLifetime,
			EnableMultipleHttp2Connections = true,
			EnableMultipleHttp3Connections = true,
			MaxConnectionsPerServer = Math.Max(1, _config.ParallelCount) * 2,
			Proxy = _config.Proxy,
			UseProxy = _config.Proxy != null,
		};

		_httpClient = new(handler) {
			Timeout = Timeout.InfiniteTimeSpan,
		};

		_httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(_config.UserAgent);
		_httpClient.DefaultRequestHeaders.Accept.ParseAdd("*/*");
	}

	public Task DownloadAsync(
		string url,
		string destinationPath,
		CancellationToken cancellationToken = default
	) {
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(url);
		ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

		return Task.Run(() => DownloadCoreAsync(url, destinationPath, cancellationToken), cancellationToken);
	}

	private async Task DownloadCoreAsync(
		string url,
		string destinationPath,
		CancellationToken cancellationToken
	) {
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
			throw new ArgumentException("无效的URL格式", nameof(url));
		}

		destinationPath = Path.GetFullPath(destinationPath);
		Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

		ResetProgress();

		var (length, supportsRange) = await ProbeAsync(uri, cancellationToken);

		var chunkable = supportsRange && length > _config.MinimumSizeOfChunking;

		if (!chunkable || !await DownloadMultiAsync(uri, destinationPath, length, cancellationToken)) {
			ResetProgress();
			await DownloadSingleAsync(uri, destinationPath, length, cancellationToken);
		}
	}

	private async Task<(long Length, bool SupportsRange)> ProbeAsync(Uri uri, CancellationToken cancellationToken) {
		try {
			using var request = new HttpRequestMessage(HttpMethod.Get, uri);
			request.Headers.Range = new RangeHeaderValue(0, 0);
			using var response = await SendWithTimeoutAsync(request, cancellationToken);

			if (response.IsSuccessStatusCode && !HasContentEncoding(response)) {
				if (response.StatusCode == HttpStatusCode.PartialContent) {
					var contentRange = response.Content.Headers.ContentRange;
					if (contentRange is { From: 0, Length: > 0 }) {
						await DrainAsync(response, cancellationToken);
						return (contentRange.Length.Value, true);
					}
				} else {
					var contentLength = response.Content.Headers.ContentLength ?? -1;
					if (contentLength > 0) {
						return (contentLength, false);
					}
				}
			}
		} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		} catch {
			// ignored
		}

		try {
			using var request = new HttpRequestMessage(HttpMethod.Head, uri);
			using var response = await SendWithTimeoutAsync(request, cancellationToken);

			var contentLength = response.Content.Headers.ContentLength ?? -1;
			if (response.IsSuccessStatusCode && contentLength > 0 && !HasContentEncoding(response)) {
				var acceptRanges = response.Headers.AcceptRanges.ToString();
				return (contentLength, acceptRanges.Contains("bytes", StringComparison.OrdinalIgnoreCase));
			}
		} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		} catch {
			// ignored
		}

		return (-1, false);
	}

	private async Task DownloadSingleAsync(
		Uri uri,
		string destinationPath,
		long knownLength,
		CancellationToken cancellationToken
	) {
		using var request = new HttpRequestMessage(HttpMethod.Get, uri);
		using var response = await SendWithTimeoutAsync(request, cancellationToken);
		response.EnsureSuccessStatusCode();

		var declaredLength = HasContentEncoding(response)
			? -1
			: response.Content.Headers.ContentLength ?? knownLength;

		await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);

		using var fileStream = OpenWriteStream(destinationPath, declaredLength, FileOptions.SequentialScan);
		var handle = fileStream.SafeFileHandle;

		var bufferSize = Math.Max(4096, _config.BufferSize);
		var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
		var stopwatch = Stopwatch.StartNew();
		using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var speedLoopTask = StartSpeedMonitorLoopAsync(stopwatch, declaredLength, progressCts.Token);

		try {
			var fileOffset = 0L;

			while (true) {
				var filled = 0;
				var eof = false;

				while (filled < bufferSize) {
					var read = await ReadWithStallAsync(
						contentStream,
						buffer.AsMemory(filled, bufferSize - filled),
						stallCts,
						cancellationToken
					);

					if (read <= 0) {
						eof = true;
						break;
					}

					filled += read;
				}

				if (filled > 0) {
					await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, filled), fileOffset, cancellationToken);
					fileOffset += filled;
					Interlocked.Add(ref _completedBytes, filled);
				}

				if (eof) {
					break;
				}
			}

			if (declaredLength > 0 && fileOffset != declaredLength) {
				throw new IncompleteDownloadException(
					$"响应体提前结束：已接收 {fileOffset} 字节，期望 {declaredLength} 字节。");
			}

			fileStream.Flush(true);
			ReportProgress(declaredLength > 0 ? declaredLength : fileOffset, isFinal: true);
		} finally {
			await progressCts.CancelAsync();
			try {
				await speedLoopTask;
			} catch {
				// ignored
			}

			ArrayPool<byte>.Shared.Return(buffer);
			stopwatch.Stop();
		}
	}

	private async Task<bool> DownloadMultiAsync(
		Uri uri,
		string destinationPath,
		long fileLength,
		CancellationToken cancellationToken
	) {
		var chunks = CreateChunks(fileLength);
		var queue = new ConcurrentQueue<(int Index, long Start, long End)>(chunks);
		var stopwatch = Stopwatch.StartNew();

		using var fileStream = OpenWriteStream(destinationPath, fileLength);
		var handle = fileStream.SafeFileHandle;
		RandomAccess.SetLength(handle, fileLength);

		using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var speedLoopTask = StartSpeedMonitorLoopAsync(stopwatch, fileLength, progressCts.Token);
		using var workCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		Exception? failure = null;
		var rangeUnsupported = 0;

		try {
			async Task WorkerAsync() {
				try {
					while (queue.TryDequeue(out var chunk)) {
						workCts.Token.ThrowIfCancellationRequested();
						await DownloadChunkWithRetryAsync(uri, handle, chunk, fileLength, workCts.Token);
					}
				} catch (RangeResponseException ex) {
					Interlocked.Exchange(ref rangeUnsupported, 1);
					Interlocked.CompareExchange(ref failure, ex, null);
					await workCts.CancelAsync();
				} catch (Exception ex) {
					if (cancellationToken.IsCancellationRequested) {
						throw;
					}

					Interlocked.CompareExchange(ref failure, ex, null);
					await workCts.CancelAsync();
				}
			}

			var workerCount = Math.Clamp(_config.ParallelCount, 1, chunks.Length);
			var workers = new Task[workerCount];
			for (var i = 0; i < workerCount; i++) {
				workers[i] = Task.Run(WorkerAsync, CancellationToken.None);
			}

			await Task.WhenAll(workers);

			if (Volatile.Read(ref rangeUnsupported) == 1) {
				return false;
			}

			if (failure is not null) {
				if (cancellationToken.IsCancellationRequested) {
					cancellationToken.ThrowIfCancellationRequested();
				}

				ExceptionDispatchInfo.Capture(failure).Throw();
				throw new UnreachableException();
			}

			fileStream.Flush(true);
			ReportProgress(fileLength, isFinal: true);
			return true;
		} finally {
			await workCts.CancelAsync();
			await progressCts.CancelAsync();
			try {
				await speedLoopTask;
			} catch {
				// ignored
			}

			stopwatch.Stop();
		}
	}

	private async Task DownloadChunkWithRetryAsync(
		Uri uri,
		SafeFileHandle handle,
		(int Index, long Start, long End) chunk,
		long totalBytes,
		CancellationToken cancellationToken
	) {
		var chunkLength = chunk.End - chunk.Start + 1;
		var currentStart = chunk.Start;

		for (var attempt = 0;; attempt++) {
			cancellationToken.ThrowIfCancellationRequested();

			if (currentStart > chunk.End) {
				return;
			}

			try {
				var written = await DownloadChunkAsync(
					uri,
					handle,
					chunk.Index,
					currentStart,
					chunk.End,
					totalBytes,
					cancellationToken
				);

				currentStart += written;
				return;
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw;
			} catch (RangeResponseException) {
				throw;
			} catch (Exception ex) when (IsRetryableError(ex)) {
				if (ex is ChunkIncompleteException incomplete) {
					currentStart += incomplete.WrittenBytes;
				}

				if (attempt >= _config.MaxRetries) {
					throw new IncompleteDownloadException(
						$"分块 #{chunk.Index} 重试 {_config.MaxRetries} 次后仍失败（已写 {currentStart - chunk.Start}/{chunkLength} 字节）：{ex.Message}",
						ex);
				}

				await Task.Delay(GetRetryDelay(attempt), cancellationToken);
			}
		}
	}

	private async Task<long> DownloadChunkAsync(
		Uri uri,
		SafeFileHandle handle,
		int index,
		long start,
		long end,
		long totalBytes,
		CancellationToken cancellationToken
	) {
		using var request = new HttpRequestMessage(HttpMethod.Get, uri);
		request.Headers.Range = new(start, end);

		using var response = await SendWithTimeoutAsync(request, cancellationToken);

		EnsureRangeResponse(response, index, start, end, totalBytes);

		var expected = end - start + 1;
		await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);

		var bufferSize = Math.Max(4096, _config.BufferSize);
		var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
		using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var written = 0L;

		try {
			while (written < expected) {
				var batch = (int)Math.Min(bufferSize, expected - written);
				var filled = 0;

				while (filled < batch) {
					var read = await ReadWithStallAsync(
						contentStream,
						buffer.AsMemory(filled, batch - filled),
						stallCts,
						cancellationToken
					);

					if (read <= 0) {
						throw new ChunkIncompleteException(
							$"分块 #{index} 提前结束：已收到 {written}/{expected} 字节。",
							written);
					}

					filled += read;
				}

				await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, batch), start + written, cancellationToken);
				written += batch;
				Interlocked.Add(ref _completedBytes, batch);
			}
		} catch (ChunkIncompleteException) {
			throw;
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			throw new ChunkIncompleteException(
				$"分块 #{index} 中断（已写 {written}/{expected} 字节）：{ex.Message}",
				written,
				ex);
		} finally {
			ArrayPool<byte>.Shared.Return(buffer);
		}

		return written;
	}

	static private void EnsureRangeResponse(
		HttpResponseMessage response,
		int index,
		long start,
		long end,
		long totalLength
	) {
		response.EnsureSuccessStatusCode();

		if (response.StatusCode != HttpStatusCode.PartialContent) {
			throw new RangeResponseException(
				$"分块 #{index} 未得到 Range 响应（状态码 {(int)response.StatusCode}）：服务器忽略了 Range。");
		}

		if (HasContentEncoding(response)) {
			throw new RangeResponseException(
				$"分块 #{index} 的响应带有内容编码：Range 偏移与解压后的字节不再对应。");
		}

		var contentRange = response.Content.Headers.ContentRange;
		if (contentRange?.From is not { } from || from != start) {
			throw new RangeResponseException(
				$"分块 #{index} 的 Content-Range 起点不符（请求 {start}，实际 {contentRange?.From?.ToString() ?? "无"}）。");
		}

		if (contentRange.To is { } to && (to < start || to > end)) {
			throw new RangeResponseException(
				$"分块 #{index} 的 Content-Range 越界（请求 {start}-{end}，实际 {from}-{to}）。");
		}

		if (contentRange.Length is { } length && totalLength > 0 && length != totalLength) {
			throw new RangeResponseException(
				$"分块 #{index} 报告的总长度与探测结果不符（{length} != {totalLength}）：文件可能已更新。");
		}
	}

	private ValueTask<int> ReadWithStallAsync(
		Stream stream,
		Memory<byte> buffer,
		CancellationTokenSource stallCts,
		CancellationToken cancellationToken
	) {
		if (_config.Timeout <= TimeSpan.Zero) {
			return stream.ReadAsync(buffer, cancellationToken);
		}

		var readTask = stream.ReadAsync(buffer, stallCts.Token);
		if (readTask.IsCompletedSuccessfully) {
			return readTask;
		}

		return ReadSlowAsync(readTask, stallCts, cancellationToken);
	}

	private async ValueTask<int> ReadSlowAsync(
		ValueTask<int> readTask,
		CancellationTokenSource stallCts,
		CancellationToken cancellationToken
	) {
		stallCts.CancelAfter(_config.Timeout);

		try {
			return await readTask;
		} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
			throw new IncompleteDownloadException($"读取响应停顿超过 {_config.Timeout.TotalSeconds:F0} 秒。");
		} finally {
			DisarmStall(stallCts);
		}
	}

	static private void DisarmStall(CancellationTokenSource stallCts) {
		if (!stallCts.IsCancellationRequested) {
			stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
		}
	}

	private async ValueTask<HttpResponseMessage> SendWithTimeoutAsync(
		HttpRequestMessage request,
		CancellationToken cancellationToken
	) {
		if (_config.Timeout <= TimeSpan.Zero) {
			return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
		}

		using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeoutCts.CancelAfter(_config.Timeout);

		try {
			return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
		} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
			throw new IncompleteDownloadException($"等待响应超过 {_config.Timeout.TotalSeconds:F0} 秒。");
		}
	}

	static private async Task DrainAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
		var one = new byte[1];
		_ = await stream.ReadAsync(one, cancellationToken);
	}

	private async Task StartSpeedMonitorLoopAsync(Stopwatch stopwatch, long totalBytes, CancellationToken token) {
		long lastBytes = 0;
		long lastTicks = 0;

		while (!token.IsCancellationRequested) {
			try {
				await Task.Delay(200, token).ConfigureAwait(false);
			} catch (OperationCanceledException) {
				break;
			}

			var currentBytes = Interlocked.Read(ref _completedBytes);
			var currentTicks = stopwatch.Elapsed.Ticks;

			var deltaBytes = currentBytes - lastBytes;
			var deltaTicks = currentTicks - lastTicks;

			Interlocked.Exchange(ref _latestBytesDelta, deltaBytes);
			Interlocked.Exchange(ref _latestElapsedTicks, deltaTicks);

			ReportProgress(totalBytes);

			lastBytes = currentBytes;
			lastTicks = currentTicks;
		}
	}

	private void ReportProgress(long totalBytes, bool isFinal = false) {
		if (ProgressChanged is not { } handler) {
			return;
		}

		var currentBytes = Interlocked.Read(ref _completedBytes);

		if (isFinal && totalBytes <= 0) {
			totalBytes = currentBytes;
		}

		if (totalBytes > 0 && currentBytes > totalBytes) {
			currentBytes = totalBytes;
		}

		var bytesDelta = Interlocked.Read(ref _latestBytesDelta);
		var ticks = Interlocked.Read(ref _latestElapsedTicks);

		handler.Invoke(new(
			currentBytes,
			totalBytes,
			bytesDelta,
			TimeSpan.FromTicks(ticks)
		));
	}

	private void ResetProgress() {
		Interlocked.Exchange(ref _completedBytes, 0);
		Interlocked.Exchange(ref _latestBytesDelta, 0);
		Interlocked.Exchange(ref _latestElapsedTicks, 0);
	}

	private (int Index, long Start, long End)[] CreateChunks(long totalLength) {
		var chunkCount = Math.Max(1, _config.ChunkCount);

		if (_config.MaxChunkSize > 0) {
			var bySize = (totalLength + _config.MaxChunkSize - 1) / _config.MaxChunkSize;
			var maxChunkCount = Math.Max(chunkCount, _config.MaxChunkCount);
			chunkCount = (int)Math.Clamp(Math.Max(chunkCount, bySize), 1, maxChunkCount);
		}

		chunkCount = (int)Math.Min(chunkCount, totalLength);

		var chunks = new (int Index, long Start, long End)[chunkCount];
		var baseSize = totalLength / chunkCount;
		var remainder = totalLength % chunkCount;

		var start = 0L;
		for (var i = 0; i < chunkCount; i++) {
			var size = baseSize + (i >= chunkCount - remainder ? 1 : 0);
			chunks[i] = (i, start, start + size - 1);
			start += size;
		}

		return chunks;
	}

	static private FileStream OpenWriteStream(
		string path,
		long expectedLength,
		FileOptions options = FileOptions.RandomAccess
	) {
		var handle = File.OpenHandle(
			path,
			FileMode.Create,
			FileAccess.ReadWrite,
			FileShare.None,
			FileOptions.Asynchronous | options,
			preallocationSize: expectedLength > 0 ? expectedLength : 0
		);

		return new(handle, FileAccess.ReadWrite, 0);
	}

	static private bool HasContentEncoding(HttpResponseMessage response) {
		foreach (var encoding in response.Content.Headers.ContentEncoding) {
			if (!string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}

		return false;
	}

	private TimeSpan GetRetryDelay(int attempt) {
		var windowMs = Math.Min(_config.MaxRetryDelay.TotalMilliseconds, 200 << Math.Min(attempt, 16));

		return TimeSpan.FromMilliseconds(100 + Random.Shared.NextDouble() * windowMs);
	}

	static private bool IsRetryableError(Exception ex) {
		return ex is IncompleteDownloadException or ChunkIncompleteException or TimeoutException or
			OperationCanceledException ||
			IsTransientError(ex);
	}

	static private bool IsTransientError(Exception ex) {
		if (ex is HttpRequestException httpEx) {
			if (httpEx.StatusCode.HasValue) {
				return httpEx.StatusCode switch {
					HttpStatusCode.PreconditionRequired => true,
					HttpStatusCode.TooManyRequests => true,
					HttpStatusCode.RequestTimeout => true,
					HttpStatusCode.BadGateway => true,
					HttpStatusCode.ServiceUnavailable => true,
					HttpStatusCode.GatewayTimeout => true,
					_ => false
				};
			}

			return httpEx.HttpRequestError switch {
				HttpRequestError.ConnectionError => true,
				HttpRequestError.ResponseEnded => true,
				HttpRequestError.HttpProtocolError => true,
				HttpRequestError.SecureConnectionError => true,
				HttpRequestError.NameResolutionError => true,
				HttpRequestError.Unknown => true,
				_ => false
			};
		}

		return ex is IOException or SocketException;
	}

	public void Dispose() {
		if (_disposed) {
			return;
		}

		_httpClient.Dispose();
		_disposed = true;
	}
}

internal sealed class RangeResponseException(string message) : Exception(message);

internal sealed class IncompleteDownloadException : Exception {
	public IncompleteDownloadException(string message) : base(message) { }
	public IncompleteDownloadException(string message, Exception innerException) : base(message, innerException) { }
}

internal sealed class ChunkIncompleteException : Exception {
	public ChunkIncompleteException(string message, long writtenBytes) : base(message) {
		WrittenBytes = writtenBytes;
	}

	public ChunkIncompleteException(string message, long writtenBytes, Exception innerException) : base(message, innerException) {
		WrittenBytes = writtenBytes;
	}

	public long WrittenBytes { get; }
}
