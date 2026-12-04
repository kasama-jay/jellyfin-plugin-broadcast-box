using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Jellyfin.Plugin.BroadcastBox.Configuration;
using Jellyfin.Plugin.BroadcastBox.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BroadcastBox.Services;

/// <summary>Owns the sole FFmpeg process that publishes media to Broadcast Box.</summary>
public sealed class BroadcastSessionManager : IDisposable
{
    private const int DiagnosticLimit = 100;
    private static readonly Action<ILogger, int, Exception?> LogStoppingPublisher = LoggerMessage.Define<int>(
        LogLevel.Information,
        new EventId(1, "StoppingPublisher"),
        "Stopping Broadcast Box FFmpeg publisher {ProcessId}");
    private static readonly Action<ILogger, Guid, BroadcastQualityPreset, Exception?> LogPublisherStarting = LoggerMessage.Define<Guid, BroadcastQualityPreset>(
        LogLevel.Information,
        new EventId(2, "PublisherStarting"),
        "Starting Broadcast Box publisher for item {ItemId} with preset {Preset}");
    private static readonly Action<ILogger, int, int, Exception?> LogPublisherExited = LoggerMessage.Define<int, int>(
        LogLevel.Information,
        new EventId(3, "PublisherExited"),
        "Broadcast Box FFmpeg publisher {ProcessId} exited with code {ExitCode}");

    private readonly FfmpegCapabilityProbe _capabilityProbe;
    private readonly ILogger<BroadcastSessionManager> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ConcurrentQueue<string> _diagnostics = new();
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private Process? _process;
    private int _publisherPid;
    private BroadcastMediaFeed? _feed;
    private CancellationTokenSource? _feedCancellation;
    private Task? _completion;
    private BroadcastSessionStatus _status = BroadcastSessionStatus.Stopped;
    private DateTimeOffset? _startedAt;
    private Guid? _itemId;
    private string? _itemName;
    private string? _failure;
    private bool _stopRequested;

    /// <summary>Initializes a new instance of the <see cref="BroadcastSessionManager"/> class.</summary>
    public BroadcastSessionManager(
        FfmpegCapabilityProbe capabilityProbe,
        ILogger<BroadcastSessionManager> logger,
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        IMediaSourceManager mediaSourceManager)
    {
        _capabilityProbe = capabilityProbe;
        _logger = logger;
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _mediaSourceManager = mediaSourceManager;
    }

    /// <summary>Gets a safe snapshot of the current session.</summary>
    public BroadcastSessionSnapshot GetSnapshot()
    {
        var configuration = Plugin.Instance?.Configuration;
        var pid = Volatile.Read(ref _publisherPid);
        return new BroadcastSessionSnapshot(
            _status,
            pid == 0 ? null : pid,
            _startedAt,
            _itemId,
            _itemName,
            ViewerUrl(configuration),
            _failure,
            _diagnostics.ToArray());
    }

    /// <summary>Starts publishing a local Jellyfin video.</summary>
    public async Task<BroadcastSessionSnapshot> StartAsync(
        StartBroadcastRequest request,
        CancellationToken cancellationToken)
    {
        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is not null)
            {
                throw new InvalidOperationException("A Broadcast Box session is already active.");
            }

            var configuration = GetConfiguration();
            ValidateConfiguration(configuration);
            var capabilities = await _capabilityProbe.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            if (!capabilities.IsReady)
            {
                throw new InvalidOperationException(CapabilityFailure(capabilities));
            }

            var video = _libraryManager.GetItemById<Video>(request.ItemId)
                ?? throw new ArgumentException("The selected video was not found.", nameof(request));
            var source = request.MediaSourceId is Guid sourceId
                ? _mediaSourceManager.GetStaticMediaSources(video, enablePathSubstitution: false)
                    .FirstOrDefault(candidate => Guid.TryParse(candidate.Id, out var candidateId) && candidateId == sourceId)
                    ?? throw new ArgumentException("The selected media version does not belong to this item.", nameof(request))
                : null;
            var inputPath = source is null ? video.Path : source.Path;
            if (string.IsNullOrWhiteSpace(inputPath) || !Path.IsPathFullyQualified(inputPath) || !File.Exists(inputPath))
            {
                throw new ArgumentException("Only readable, filesystem-backed videos are supported.", nameof(request));
            }

            var streams = source?.MediaStreams ?? _mediaSourceManager.GetMediaStreams(video.Id);
            var subtitle = await ResolveSubtitleAsync(request.SubtitleStreamIndex, streams, inputPath, cancellationToken).ConfigureAwait(false);
            var (width, height, videoBitrate) = request.Preset switch
            {
                BroadcastQualityPreset.Hd720 => (1280, 720, "2500k"),
                _ => (1920, 1080, "5000k"),
            };
            var token = video.Id.ToString("N", CultureInfo.InvariantCulture);
            var hasAudio = streams.Any(stream => stream.Type == MediaStreamType.Audio);
            var feed = new BroadcastMediaFeed(_mediaEncoder.EncoderPath, inputPath, width, height, hasAudio,
                line => AddDiagnostic(Redact(line, token, configuration.WhipUrl)), subtitle);
            ResetSession(video);
            _status = BroadcastSessionStatus.Starting;
            LogPublisherStarting(_logger, video.Id, request.Preset, null);
            var process = new Process
            {
                StartInfo = CreateStartInfo(_mediaEncoder.EncoderPath, token, videoBitrate, configuration),
            };

            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("FFmpeg failed to start.");
                }
            }
            catch
            {
                process.Dispose();
                _status = BroadcastSessionStatus.Failed;
                _failure = "FFmpeg failed to start.";
                throw;
            }

            _process = process;
            Volatile.Write(ref _publisherPid, process.Id);
            _startedAt = DateTimeOffset.UtcNow;
            _status = BroadcastSessionStatus.Running;
            _feed = feed;
            _feedCancellation = new CancellationTokenSource();
            var diagnostics = CollectDiagnosticsAsync(process, token, configuration.WhipUrl);
            var feedTask = feed.RunAsync(process.StandardInput.BaseStream, _feedCancellation.Token);
            _completion = ObserveExitAsync(process, feedTask, diagnostics, _feedCancellation);
            return GetSnapshot();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<TextSubtitleBurnIn?> ResolveSubtitleAsync(int? streamIndex, IEnumerable<MediaStream> streams,
        string inputPath, CancellationToken cancellationToken)
    {
        if (streamIndex is null or -1)
        {
            return null;
        }

        var subtitles = streams.Where(stream => stream.Type == MediaStreamType.Subtitle).ToArray();
        var subtitle = subtitles.FirstOrDefault(stream => stream.Index == streamIndex)
            ?? throw new ArgumentException("The selected subtitle does not belong to the selected media version.", nameof(streamIndex));
        if (!subtitle.IsTextSubtitleStream)
        {
            throw new ArgumentException("Broadcasts currently support text subtitles only. Choose a text track or turn subtitles off.", nameof(streamIndex));
        }

        if (subtitle.IsExternal)
        {
            if (subtitle.IsExternalUrl == true || string.IsNullOrEmpty(subtitle.Path)
                || !Path.IsPathFullyQualified(subtitle.Path) || !File.Exists(subtitle.Path))
            {
                throw new ArgumentException("The selected external subtitle is not a readable local file.", nameof(streamIndex));
            }

            return new TextSubtitleBurnIn(subtitle.Path);
        }

        // FFmpeg subtitles=si counts only embedded subtitle streams, not Jellyfin's absolute
        // stream indices, which also count video, audio, attachments, and external tracks.
        var ordinal = subtitles.Count(stream => !stream.IsExternal && stream.Index < subtitle.Index);
        var start = await TextSubtitleBurnIn.ProbeSourceStartAsync(_mediaEncoder.ProbePath, inputPath, cancellationToken).ConfigureAwait(false);
        return new TextSubtitleBurnIn(inputPath, ordinal, start);
    }

    /// <summary>Pauses or resumes the active FFmpeg publisher.</summary>
    public async Task<BroadcastSessionSnapshot> TogglePauseAsync(Guid itemId, CancellationToken cancellationToken)
    {
        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is null || _process.HasExited || _feed is null || _itemId != itemId
                || _status is not (BroadcastSessionStatus.Running or BroadcastSessionStatus.Paused))
            {
                throw new InvalidOperationException("No active broadcast exists for this item.");
            }

            _feed.Paused = !_feed.Paused;
            _status = _feed.Paused ? BroadcastSessionStatus.Paused : BroadcastSessionStatus.Running;
            return GetSnapshot();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    /// <summary>Stops the active publisher, if any.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var completion = _completion;
        try
        {
            if (_process is null)
            {
                _status = BroadcastSessionStatus.Stopped;
                _failure = null;
                return;
            }

            _stopRequested = true;
            _status = BroadcastSessionStatus.Stopping;
            LogStoppingPublisher(_logger, _process.Id, null);
            await _feedCancellation!.CancelAsync().ConfigureAwait(false);

            // Once stop begins, finish cleanup even if the caller disconnects.
            var exitTask = _process.WaitForExitAsync(CancellationToken.None);
            if (await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None)).ConfigureAwait(false) != exitTask
                && !_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // FFmpeg may have exited between the state check and the stop request.
        }
        finally
        {
            _sessionLock.Release();
        }

        await completion!.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _completion?.GetAwaiter().GetResult();
        _sessionLock.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task ObserveExitAsync(Process process, Task<string?> feed, Task diagnostics, CancellationTokenSource feedCancellation)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        await feedCancellation.CancelAsync().ConfigureAwait(false);
        string? failure;
        try
        {
            failure = await feed.ConfigureAwait(false);
            await diagnostics.ConfigureAwait(false);
        }
        catch (Exception)
        {
            failure = "The media feed or its diagnostics stopped unexpectedly.";
        }

        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var exitCode = process.ExitCode;
            LogPublisherExited(_logger, process.Id, exitCode, null);
            _failure = _stopRequested ? null : failure ?? (exitCode == 0 ? null : $"FFmpeg exited with code {exitCode}.");
            _status = _failure is null ? BroadcastSessionStatus.Stopped : BroadcastSessionStatus.Failed;
            Volatile.Write(ref _publisherPid, 0);
            _process = null;
            _feed = null;
            _feedCancellation = null;
            feedCancellation.Dispose();
            process.Dispose();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task CollectDiagnosticsAsync(Process process, string token, string whipUrl)
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            AddDiagnostic(Redact(line, token, whipUrl));
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        string token,
        string videoBitrate,
        PluginConfiguration configuration)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        var arguments = new[]
        {
            "-hide_banner", "-nostdin", "-f", "matroska", "-probesize", "32", "-analyzeduration", "1", "-i", "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0",
            "-c:v", "libx264", "-profile:v", "baseline", "-pix_fmt", "yuv420p",
            "-preset", "veryfast", "-tune", "zerolatency", "-bf", "0", "-g", "48", "-b:v", videoBitrate,
            "-c:a", "libopus", "-ar", "48000", "-ac", "2", "-b:a", "128k",
            "-f", "whip", "-authorization", token, configuration.WhipUrl,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static string CapabilityFailure(FfmpegCapabilities capabilities)
    {
        if (capabilities.Error is not null)
        {
            return $"Unable to inspect Jellyfin FFmpeg: {capabilities.Error}";
        }

        return "Jellyfin FFmpeg requires the whip muxer and libx264/libopus encoders.";
    }

    private static PluginConfiguration GetConfiguration()
        => Plugin.Instance?.Configuration ?? throw new InvalidOperationException("Plugin configuration is unavailable.");

    private static void ValidateConfiguration(PluginConfiguration configuration)
    {
        if (!Uri.TryCreate(configuration.WhipUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(endpoint.UserInfo)
            || (endpoint.Scheme == "http" && !configuration.AllowInsecureHttp))
        {
            throw new InvalidOperationException("Configure a valid HTTPS WHIP URL. HTTP requires explicit opt-in.");
        }

    }

    private string? ViewerUrl(PluginConfiguration? configuration)
    {
        if (configuration is null
            || _itemId is null
            || !Uri.TryCreate(configuration.WhipUrl, UriKind.Absolute, out var whipUri))
        {
            return null;
        }

        var baseUri = new Uri(whipUri.GetLeftPart(UriPartial.Authority));
        return _itemId is null ? null : new Uri(baseUri, _itemId.Value.ToString("N", CultureInfo.InvariantCulture)).ToString();
    }

    private static string Redact(string value, string token, string whipUrl)
        => value.Replace(whipUrl, "[WHIP URL]", StringComparison.Ordinal).Replace(token, "[REDACTED]", StringComparison.Ordinal);

    private void AddDiagnostic(string line)
    {
        _diagnostics.Enqueue(line);
        while (_diagnostics.Count > DiagnosticLimit && _diagnostics.TryDequeue(out _))
        {
        }
    }

    private void ResetSession(Video video)
    {
        _diagnostics.Clear();
        _failure = null;
        _itemId = video.Id;
        _itemName = video.Name;
        _startedAt = null;
        _stopRequested = false;
    }
}
