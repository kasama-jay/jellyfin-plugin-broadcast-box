using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Jellyfin.Plugin.BroadcastBox.Services;

// The source clock advances only when we consume a frame and its PCM block. The muxer
// owns a separate, always advancing output clock, so pausing never pauses the publisher.
internal sealed class BroadcastMediaFeed(
    string encoderPath,
    string inputPath,
    int width,
    int height,
    bool hasAudio,
    Action<string> diagnostic,
    TextSubtitleBurnIn? subtitle = null)
{
    private volatile bool _paused;

    internal bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    internal async Task<string?> RunAsync(Stream output, CancellationToken cancellationToken)
    {
        // Fit the display aspect ratio (including anamorphic input) into an even-sized square-pixel canvas.
        var scale = FormattableString.Invariant($"scale='max(2,trunc(min({width},{height}*dar)/2)*2)':'max(2,trunc(min({height},{width}/dar)/2)*2)'");
        var filter = FormattableString.Invariant($"fps={RawMediaMuxer.FramesPerSecond}:start_time=0,{scale},setsar=1,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,format=yuv420p");
        if (subtitle is not null)
        {
            filter += ',' + subtitle.CreateFilter();
        }

        using var video = CreateDecoder(
            "-map", "0:v:0", "-filter_threads", "2", "-vf", filter,
            "-c:v", "rawvideo", "-threads:v", "1", "-f", "rawvideo", "pipe:1");
        using var audio = hasAudio ? CreateDecoder(
            "-map", "0:a:0", "-af", "aresample=async=1:first_pts=0", "-c:a", "pcm_s16le",
            "-ar", RawMediaMuxer.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", RawMediaMuxer.Channels.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1") : null;
        var videoDiagnostics = Task.CompletedTask;
        var audioDiagnostics = Task.CompletedTask;
        try
        {
            video.Start();
            videoDiagnostics = ReadDiagnosticsAsync(video, "video decoder");
            if (audio is not null)
            {
                audio.Start();
                audioDiagnostics = ReadDiagnosticsAsync(audio, "audio decoder");
            }

            await PumpAsync(output, video, audio, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Win32Exception)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                diagnostic($"Media feed: {exception.Message}");
                return "The media feed stopped unexpectedly; see publisher diagnostics.";
            }

            return null;
        }
        finally
        {
            // EOF lets the publisher flush and close WHIP; stdin carries media, not commands.
            output.Close();
            KillDecoder(video);
            if (audio is not null)
            {
                KillDecoder(audio);
            }

            await Task.WhenAll(videoDiagnostics, audioDiagnostics).ConfigureAwait(false);
        }
    }

    private async Task PumpAsync(Stream output, Process video, Process? audio, CancellationToken cancellationToken)
    {
        var videoStream = video.StandardOutput.BaseStream;
        var audioStream = audio?.StandardOutput.BaseStream;
        var muxer = new RawMediaMuxer(output, width, height);
        var nextFrame = new byte[width * height * 3 / 2];
        var heldFrame = new byte[nextFrame.Length];
        var samples = new byte[RawMediaMuxer.AudioBytesPerFrame];
        var silence = new byte[samples.Length];
        var pending = false;
        var haveFrame = false;
        await muxer.WriteHeaderAsync(cancellationToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / RawMediaMuxer.FramesPerSecond));
        do
        {
            // A pause can arrive while a read is in progress. Keep that frame and audio
            // staged for resume rather than advancing the source a second time.
            if (!pending && (!Paused || !haveFrame))
            {
                var bytesRead = await videoStream.ReadAtLeastAsync(nextFrame, nextFrame.Length, false, cancellationToken).ConfigureAwait(false);
                if (bytesRead < nextFrame.Length)
                {
                    await video.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    if (video.ExitCode != 0 || bytesRead != 0 || !haveFrame)
                    {
                        throw new IOException($"Video decoder ended with code {video.ExitCode} without a complete frame.");
                    }

                    break;
                }

                if (audioStream is not null)
                {
                    var count = await audioStream.ReadAtLeastAsync(samples, samples.Length, false, cancellationToken).ConfigureAwait(false);
                    if (count < samples.Length)
                    {
                        await audio!.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                        if (audio.ExitCode != 0)
                        {
                            throw new IOException($"Audio decoder ended with code {audio.ExitCode}.");
                        }

                        samples.AsSpan(count).Clear();
                        audioStream = null; // The remaining source video plays with silence.
                    }
                }
                else
                {
                    samples.AsSpan().Clear();
                }

                pending = true;
            }

            if (Paused)
            {
                await muxer.WriteFrameAsync(haveFrame ? heldFrame : nextFrame, silence, cancellationToken).ConfigureAwait(false);
            }
            else if (pending)
            {
                await muxer.WriteFrameAsync(nextFrame, samples, cancellationToken).ConfigureAwait(false);
                (heldFrame, nextFrame) = (nextFrame, heldFrame);
                pending = false;
                haveFrame = true;
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }

    private Process CreateDecoder(params string[] arguments)
    {
        var start = new ProcessStartInfo(encoderPath)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "warning", "-threads", "auto", "-copyts", "-start_at_zero", "-i", inputPath }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        return new Process { StartInfo = start };
    }

    private async Task ReadDiagnosticsAsync(Process decoder, string name)
    {
        while (await decoder.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            diagnostic($"{name}: {line}");
        }
    }

    private static void KillDecoder(Process decoder)
    {
        try
        {
            if (!decoder.HasExited)
            {
                decoder.Kill();
                decoder.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
            // The decoder either never started or exited before Kill.
        }
    }
}
