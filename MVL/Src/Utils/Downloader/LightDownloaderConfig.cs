using System;
using System.Net;

namespace MVL.Utils.Downloader;

public sealed class LightDownloaderConfig {
	public int ChunkCount { get; init; } = Environment.ProcessorCount * 2;
	public int ParallelCount { get; init; } = Environment.ProcessorCount;
	public long MinimumSizeOfChunking { get; init; } = 1024 * 1024;
	public long MaxChunkSize { get; init; } = 4 * 1024 * 1024;
	public int MaxChunkCount { get; init; } = 128;
	public int BufferSize { get; init; } = 65536;
	public int MaxRetries { get; init; } = 20;
	public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(10);
	public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
	public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
	public TimeSpan PooledConnectionLifetime { get; init; } = TimeSpan.FromMinutes(10);
	public string UserAgent { get; init; } = "LightDownloader/1.0";
	public IWebProxy? Proxy { get; init; }
}
