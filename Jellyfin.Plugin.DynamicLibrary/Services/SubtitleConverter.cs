using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Utility for converting subtitle formats.
/// </summary>
public static partial class SubtitleConverter
{
    [GeneratedRegex(@"(\d{2}:\d{2}:\d{2}),(\d{3})", RegexOptions.Compiled)]
    private static partial Regex SrtTimestampRegex();

    [GeneratedRegex(@"(\d{2}:\d{2}:\d{2}\.\d{3})\s*-->\s*(\d{2}:\d{2}:\d{2}\.\d{3})[^\n]*\n([\s\S]*?)(?=\n\n|\n*$)", RegexOptions.Compiled)]
    private static partial Regex VttCueRegex();

    [GeneratedRegex(@"^NOTE fps=([\d.]+)", RegexOptions.Multiline)]
    private static partial Regex FpsNoteRegex();

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}\.\d{3}\s*-->\s*\d{2}:\d{2}:\d{2}\.\d{3}", RegexOptions.Multiline)]
    private static partial Regex VttTimingLineRegex();

    [GeneratedRegex(@"\d{2}:\d{2}:\d{2}\.\d{3}")]
    private static partial Regex VttTimestampRegex();

    [GeneratedRegex(@"\{\\[^}]*\}")]
    private static partial Regex AssOverrideTagRegex();

    /// <summary>
    /// Convert SRT subtitle content to WebVTT format.
    /// </summary>
    /// <param name="srtContent">The SRT content to convert.</param>
    /// <returns>WebVTT formatted content.</returns>
    public static string SrtToWebVtt(string srtContent)
    {
        if (string.IsNullOrEmpty(srtContent))
        {
            return "WEBVTT\n\n";
        }

        var sb = new StringBuilder();
        sb.AppendLine("WEBVTT");
        sb.AppendLine();

        // Replace SRT timestamp separator (comma) with WebVTT separator (period)
        // SRT: 00:01:23,456 --> 00:01:25,789
        // VTT: 00:01:23.456 --> 00:01:25.789
        var converted = SrtTimestampRegex().Replace(srtContent, "$1.$2");

        // Remove BOM if present
        if (converted.StartsWith('\uFEFF'))
        {
            converted = converted[1..];
        }

        // Normalize line endings
        converted = converted.Replace("\r\n", "\n").Replace("\r", "\n");

        // SRTs converted from ASS keep override tags such as {\pos(640,345)\b1}, which
        // players would show as text. Drop them and turn ASS line breaks into real ones.
        converted = AssOverrideTagRegex().Replace(converted, string.Empty)
            .Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");

        // Remove sequence numbers at the start of subtitle blocks
        // SRT format: "1\n00:00:00,000 --> 00:00:01,000\nText"
        // WebVTT doesn't require them but they're allowed
        sb.Append(converted.TrimStart());

        return sb.ToString();
    }

    /// <summary>
    /// Add a note with the frame rate the subtitle was timed for, so it is still known after a restart.
    /// </summary>
    public static string AddFps(string vttContent, double fps)
    {
        var header = vttContent.IndexOf('\n', StringComparison.Ordinal) + 1;
        return fps > 0 && header > 0
            ? vttContent.Insert(header, FormattableString.Invariant($"\nNOTE fps={fps}\n"))
            : vttContent;
    }

    /// <summary>
    /// Read the note written by <see cref="AddFps"/>; 0 when there is none.
    /// </summary>
    public static double ReadFps(string vttContent)
    {
        var match = FpsNoteRegex().Match(vttContent);
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps) ? fps : 0;
    }

    /// <summary>
    /// Get the factor that turns the times of a subtitle made for one frame rate into those of a video with another.
    /// Only the 25 fps (PAL) release of a film runs at a different speed than the rest; 29.97 fps repeats frames instead.
    /// 23.976 and 24 are treated as the same, because subtitles are often labelled with the wrong one of the two.
    /// </summary>
    public static double GetTimeScale(double subtitleFps, double videoFps)
    {
        var from = PlaybackFps(subtitleFps);
        var to = PlaybackFps(videoFps);
        return from > 0 && to > 0 && (from == 25) != (to == 25) ? from / to : 1;
    }

    /// <summary>
    /// Whether the cues still fit in a video of the given length after multiplying their times by the factor.
    /// If not, the subtitle was not made for the frame rate it is labelled with. The last two cues are
    /// ignored, because uploaders put adverts there, sometimes after the end of the video.
    /// </summary>
    public static bool FitsAfterScaling(string vttContent, double factor, double videoSeconds)
    {
        var cues = VttTimingLineRegex().Matches(vttContent);
        if (cues.Count == 0)
        {
            return true;
        }

        var start = ParseVttTimestamp(VttTimestampRegex().Match(cues[Math.Max(0, cues.Count - 3)].Value).Value);
        return start * factor <= videoSeconds * TimeSpan.TicksPerSecond;
    }

    /// <summary>
    /// Multiply every cue time by the factor.
    /// </summary>
    public static string ScaleTimes(string vttContent, double factor) =>
        VttTimingLineRegex().Replace(vttContent, line => VttTimestampRegex().Replace(line.Value, time =>
            TimeSpan.FromTicks((long)(ParseVttTimestamp(time.Value) * factor)).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)));

    private static double PlaybackFps(double fps) => fps switch
    {
        > 24.9 and < 25.1 or > 49.9 and < 50.1 => 25,
        > 23.99 and < 24.1 => 24,
        > 23.9 and < 24 or > 29.9 and < 29.98 or > 59.9 and < 59.95 => 24000.0 / 1001,
        _ => 0
    };

    /// <summary>
    /// Get ISO 639-1 language code from ISO 639-2 or other formats.
    /// </summary>
    public static string NormalizeLanguageCode(string language)
    {
        if (string.IsNullOrEmpty(language))
        {
            return "en";
        }

        // OpenSubtitles uses ISO 639-1 (2-letter) codes
        return language.ToLowerInvariant() switch
        {
            "eng" => "en",
            "spa" => "es",
            "fra" or "fre" => "fr",
            "deu" or "ger" => "de",
            "ita" => "it",
            "por" => "pt",
            "rus" => "ru",
            "jpn" => "ja",
            "kor" => "ko",
            "zho" or "chi" => "zh",
            "ara" => "ar",
            "hin" => "hi",
            "nld" or "dut" => "nl",
            "pol" => "pl",
            "tur" => "tr",
            "swe" => "sv",
            "nor" => "no",
            "dan" => "da",
            "fin" => "fi",
            "ces" or "cze" => "cs",
            "hun" => "hu",
            "ron" or "rum" => "ro",
            "ell" or "gre" => "el",
            "heb" => "he",
            "ind" => "id",
            "msa" or "may" => "ms",
            "ukr" => "uk",
            "tha" => "th",
            "vie" => "vi",
            _ => language.Length > 2 ? language[..2].ToLowerInvariant() : language.ToLowerInvariant()
        };
    }

    /// <summary>
    /// Get display name for a language code.
    /// </summary>
    public static string GetLanguageDisplayName(string languageCode)
    {
        if (string.IsNullOrEmpty(languageCode))
        {
            return "Unknown";
        }

        return languageCode.ToLowerInvariant() switch
        {
            "en" => "English",
            "es" => "Spanish",
            "fr" => "French",
            "de" => "German",
            "it" => "Italian",
            "pt" => "Portuguese",
            "ru" => "Russian",
            "ja" => "Japanese",
            "ko" => "Korean",
            "zh" => "Chinese",
            "ar" => "Arabic",
            "hi" => "Hindi",
            "nl" => "Dutch",
            "pl" => "Polish",
            "tr" => "Turkish",
            "sv" => "Swedish",
            "no" => "Norwegian",
            "da" => "Danish",
            "fi" => "Finnish",
            "cs" => "Czech",
            "hu" => "Hungarian",
            "ro" => "Romanian",
            "el" => "Greek",
            "he" => "Hebrew",
            "id" => "Indonesian",
            "ms" => "Malay",
            "uk" => "Ukrainian",
            "th" => "Thai",
            "vi" => "Vietnamese",
            _ => languageCode.ToUpperInvariant()
        };
    }

    /// <summary>
    /// Convert WebVTT content to Jellyfin TrackEvents JSON format.
    /// Used when player requests .js format for custom subtitle rendering.
    /// </summary>
    /// <param name="vttContent">The WebVTT content to convert.</param>
    /// <returns>JSON string with TrackEvents array.</returns>
    public static string WebVttToTrackEvents(string vttContent)
    {
        var trackEvents = new List<TrackEvent>();

        if (string.IsNullOrEmpty(vttContent))
        {
            return JsonSerializer.Serialize(new { TrackEvents = trackEvents });
        }

        // Normalize line endings
        var content = vttContent.Replace("\r\n", "\n").Replace("\r", "\n");

        var id = 1;
        foreach (Match match in VttCueRegex().Matches(content))
        {
            var startTicks = ParseVttTimestamp(match.Groups[1].Value);
            var endTicks = ParseVttTimestamp(match.Groups[2].Value);
            var text = match.Groups[3].Value.Trim();

            // Skip empty cues
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            trackEvents.Add(new TrackEvent
            {
                Id = id.ToString(),
                Text = text,
                StartPositionTicks = startTicks,
                EndPositionTicks = endTicks
            });
            id++;
        }

        return JsonSerializer.Serialize(new { TrackEvents = trackEvents });
    }

    /// <summary>
    /// Parse VTT timestamp to ticks (100-nanosecond units).
    /// Format: HH:MM:SS.mmm
    /// </summary>
    private static long ParseVttTimestamp(string timestamp)
    {
        var parts = timestamp.Split(':');
        if (parts.Length != 3)
        {
            return 0;
        }

        if (!int.TryParse(parts[0], out var hours) ||
            !int.TryParse(parts[1], out var minutes))
        {
            return 0;
        }

        var secondsParts = parts[2].Split('.');
        if (secondsParts.Length != 2 ||
            !int.TryParse(secondsParts[0], out var seconds) ||
            !int.TryParse(secondsParts[1], out var milliseconds))
        {
            return 0;
        }

        var totalMs = ((hours * 3600L) + (minutes * 60L) + seconds) * 1000L + milliseconds;
        return totalMs * 10000L;  // Convert to ticks (10,000 ticks = 1ms)
    }

    /// <summary>
    /// TrackEvent for Jellyfin JSON subtitle format.
    /// </summary>
    private sealed class TrackEvent
    {
        public string Id { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public long StartPositionTicks { get; set; }
        public long EndPositionTicks { get; set; }
    }
}
