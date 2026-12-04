using System.Diagnostics;
using System.Security.Cryptography;
using Jellyfin.Plugin.BroadcastBox.Services;

// Exercise the real FFmpeg decoder, relay and publisher input without contacting any server.
var ffmpeg = args.Length == 0 ? "ffmpeg" : args[0];
var directory = Directory.CreateTempSubdirectory("broadcast-box-test-");
try
{
    var fixture = Path.Combine(directory.FullName, "fixture.mkv");
    using (var generate = Start("-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=1.5",
        "-f", "lavfi", "-i", "sine=r=48000:f=997:d=1.3", "-c:v", "ffv1", "-c:a", "pcm_s16le", fixture))
    {
        await generate.WaitForExitAsync();
        Check(generate.ExitCode == 0, "failed to generate fixture");
    }

    var baseline = await RunAsync(fixture, hasAudio: true, (_, _, _) => { });
    const int pauseAfter = 12;
    const int pausedFrames = 45;
    var paused = await RunAsync(fixture, hasAudio: true, (feed, _, count) =>
    {
        if (count == pauseAfter)
        {
            feed.Paused = true;
        }
        else if (count == pauseAfter + pausedFrames)
        {
            feed.Paused = false;
        }
    });
    var silentHash = Convert.ToHexString(SHA256.HashData(new byte[RawMediaMuxer.AudioBytesPerFrame]));
    Check(baseline.Video.Length == 45 && baseline.Audio.Length == 45, "unexpected baseline duration");
    Check(paused.Video.Length == baseline.Video.Length + pausedFrames, "the output clock stopped");
    Check(paused.Audio.Length == paused.Video.Length, "video and audio clocks diverged");
    Check(paused.Video.Skip(pauseAfter).Take(pausedFrames).All(hash => hash == paused.Video[pauseAfter - 1]), "video moved during pause");
    Check(paused.Audio.Skip(pauseAfter).Take(pausedFrames).All(hash => hash == silentHash), "audio played during pause");
    Check(WithoutPause(paused.Video).SequenceEqual(baseline.Video), "resume skipped or repeated source video");
    Check(WithoutPause(paused.Audio).SequenceEqual(baseline.Audio), "resume skipped or repeated source audio");
    Check(baseline.Audio[^1] == silentHash && baseline.Audio[0] != silentHash, "short audio was not padded with silence");

    var stopped = await RunAsync(fixture, hasAudio: false, (feed, lifetime, count) =>
    {
        if (count == pauseAfter)
        {
            feed.Paused = true;
        }
        else if (count == pauseAfter + 10)
        {
            lifetime.Cancel();
        }
    });
    Check(stopped.Video.Length == pauseAfter + 10, "stop while paused did not close publisher input");
    Check(stopped.Audio.All(hash => hash == silentHash), "video-only input was not silent");
    Console.WriteLine("PASS: held frame and silence, continuous timestamps, exact source resume, and stop while paused.");

    // Include both levels of FFmpeg filter escaping and a nonzero embedded source clock.
    var trickyName = OperatingSystem.IsWindows() ? "text [2], 'alt';.srt" : "text [2], 'alt';:\\.srt";
    var external = Path.Combine(directory.FullName, trickyName);
    var other = Path.Combine(directory.FullName, "other.srt");
    await File.WriteAllTextAsync(external, "1\n00:00:00,200 --> 00:00:00,650\nSelected caption\n");
    await File.WriteAllTextAsync(other, "1\n00:00:00,200 --> 00:00:00,650\nDifferent caption\n");
    var embedded = Path.Combine(directory.FullName, Path.ChangeExtension(trickyName, "mkv"));
    using (var mux = Start("-hide_banner", "-loglevel", "error", "-i", fixture, "-i", other, "-i", external,
        "-map", "0:v", "-map", "0:a", "-map", "1:s", "-map", "2:s", "-c", "copy", "-output_ts_offset", "5", embedded))
    {
        await mux.WaitForExitAsync();
        Check(mux.ExitCode == 0, "failed to create embedded subtitle fixture");
    }

    var ffprobe = args.Length > 1 ? args[1] : "ffprobe";
    var start = await TextSubtitleBurnIn.ProbeSourceStartAsync(ffprobe, embedded, CancellationToken.None);
    Check(start == 5, "the embedded subtitle fixture should start at 5 seconds");
    var sidecar = await RunAsync(fixture, hasAudio: true, (_, _, _) => { }, new TextSubtitleBurnIn(external));
    var selected = await RunAsync(embedded, hasAudio: true, (feed, _, count) =>
    {
        if (count == pauseAfter) feed.Paused = true;
        if (count == pauseAfter + pausedFrames) feed.Paused = false;
    }, new TextSubtitleBurnIn(embedded, 1, start));
    Check(sidecar.Video[0] == baseline.Video[0] && sidecar.Video[^1] == baseline.Video[^1], "subtitle appeared outside its cue");
    Check(sidecar.Video[pauseAfter - 1] != baseline.Video[pauseAfter - 1], "selected sidecar caption was not burned in");
    Check(WithoutPause(selected.Video).SequenceEqual(sidecar.Video), "embedded track selection or cue timing differed from the sidecar");
    Check(selected.Video.Skip(pauseAfter).Take(pausedFrames).All(hash => hash == sidecar.Video[pauseAfter - 1]),
        "the embedded caption did not stay frozen with the frame");
    Console.WriteLine("PASS: selected embedded and sidecar text tracks burn in at the right time and freeze with the video.");

    static IEnumerable<string> WithoutPause(string[] hashes) => hashes.Take(pauseAfter).Concat(hashes.Skip(pauseAfter + pausedFrames));
}
finally
{
    directory.Delete(recursive: true);
}

Process Start(params string[] arguments)
{
    var start = new ProcessStartInfo(ffmpeg)
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    return Process.Start(start)!;
}

static void Check(bool passed, string message)
{
    if (!passed)
    {
        throw new InvalidOperationException(message);
    }
}

async Task<(string[] Video, string[] Audio)> RunAsync(string fixture, bool hasAudio,
    Action<BroadcastMediaFeed, CancellationTokenSource, int> onFrame, TextSubtitleBurnIn? subtitle = null)
{
    using var sink = Start("-hide_banner", "-loglevel", "warning", "-nostdin", "-f", "matroska", "-probesize", "32",
        "-analyzeduration", "1", "-i", "pipe:0", "-map", "0:v:0", "-map", "0:a:0", "-c:v", "rawvideo", "-threads:v", "1",
        "-af", "asetnsamples=n=1600:p=0", "-c:a", "pcm_s16le", "-f", "framehash", "pipe:1");
    using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var feed = new BroadcastMediaFeed(ffmpeg, fixture, 1280, 720, hasAudio, Console.Error.WriteLine, subtitle);
    var hashes = sink.StandardOutput.ReadToEndAsync();
    try
    {
        using var output = new FrameCountingStream(sink.StandardInput.BaseStream, count => onFrame(feed, lifetime, count));
        var error = await feed.RunAsync(output, lifetime.Token);
        Check(error is null, error ?? string.Empty);
        await sink.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(sink.ExitCode == 0, "FFmpeg publisher input failed");
    }
    finally
    {
        if (!sink.HasExited)
        {
            sink.Kill();
        }
    }

    var rows = (await hashes).Split('\n').Where(line => line.Length != 0 && line[0] != '#')
        .Select(line => line.Split(',', StringSplitOptions.TrimEntries)).ToArray();
    var video = ParseTrack("0");
    var audio = ParseTrack("1");
    return (video, audio);

    string[] ParseTrack(string track) => rows.Where(row => row[0] == track).Select((row, i) =>
    {
        var expectedPts = track == "0" ? i : i * 1600;
        Check(long.Parse(row[2]) == expectedPts, $"unexpected timestamp on track {track}: {row[2]} != {expectedPts}");
        return row[^1].ToUpperInvariant();
    }).ToArray();
}

sealed class FrameCountingStream(Stream sink, Action<int> onFrame) : Stream
{
    private int _count;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await sink.WriteAsync(buffer, cancellationToken);
        if (buffer.Length == RawMediaMuxer.AudioBytesPerFrame)
        {
            onFrame(++_count);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            sink.Dispose();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
