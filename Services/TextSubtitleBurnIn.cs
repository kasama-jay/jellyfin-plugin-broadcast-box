using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.BroadcastBox.Services;

internal sealed record TextSubtitleBurnIn(string Path, int? EmbeddedOrdinal = null, decimal SourceStartSeconds = 0)
{
    internal string CreateFilter()
    {
        // ArgumentList avoids shell quoting, but libavfilter still parses the option value
        // and then the filter graph. Escape each level separately.
        var option = Escape(Path, "\\':");
        var filename = Escape(option, "\\'[],;");
        var filter = $"subtitles=filename={filename}";
        if (EmbeddedOrdinal is int ordinal)
        {
            filter += FormattableString.Invariant($":si={ordinal}");
        }

        if (SourceStartSeconds != 0)
        {
            // The decoder normalizes the source clock to zero, but subtitles= reads the
            // embedded cues with their original timestamps. Restore that clock just for libass.
            var seconds = SourceStartSeconds.ToString(CultureInfo.InvariantCulture);
            var offset = $"round(({seconds})/TB)";
            filter = $"settb=AVTB,setpts=PTS+{offset},{filter},setpts=PTS-{offset}";
        }

        return filter;
    }

    internal static async Task<decimal> ProbeSourceStartAsync(string executable, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Jellyfin's configured ffprobe is required for embedded subtitles.");
        }

        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "default=nw=1:nk=1", "-i", path })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("Jellyfin's configured ffprobe could not be started for embedded subtitles.", exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, errors).ConfigureAwait(false);
            var value = (await output.ConfigureAwait(false)).Trim();
            if (process.ExitCode == 0)
            {
                if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                {
                    return seconds;
                }

                if (value == "N/A" || value.Length == 0)
                {
                    return 0;
                }
            }

            throw new InvalidOperationException("FFprobe could not read the embedded subtitle source timeline.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("FFprobe timed out while reading the embedded subtitle source timeline.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The probe exited between the check and Kill.
                }
            }
        }
    }

    private static string Escape(string value, string special)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (special.Contains(c, StringComparison.Ordinal) || char.IsWhiteSpace(c))
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }
}
