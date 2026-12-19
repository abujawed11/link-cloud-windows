using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LinkCloudPlayer.Models;

/// <summary>
/// Turns scene-style file names into a display title, e.g.
/// "Sita.Ramam.2022.1080p.AMZN.WEB-DL.Hindi-Telugu.DDP5.1.H.264.mkv"
///   → Title "Sita Ramam", Year 2022, Quality "1080p", Languages [Hindi, Telugu].
/// Episodes are recognised too (feature-roadmap.md, Phase 3):
/// "Mirzapur.S01E03.Bhaukaal.1080p.AMZN.WEB-DL.mkv"
///   → Title "Mirzapur" (the show), Season 1, Episode 3, EpisodeTitle "Bhaukaal".
/// </summary>
public static partial class TitleParser
{
    /// <param name="Title">The movie's title, or for an episode the show's name.</param>
    /// <param name="Season">Null when the name gives only an episode number ("Ep 5").</param>
    public record Result(string Title, int? Year, string? Quality, IReadOnlyList<string> Languages,
        int? Season = null, int? Episode = null, string? EpisodeTitle = null)
    {
        public bool IsEpisode => Episode is not null;
    }

    // "S01E02", "S1 E2", "S01 EP02", "S01-E02", "Season 1 Episode 2"
    [GeneratedRegex(@"\bS(?:eason)?\s?(\d{1,2})\s?-?\s?E(?:p(?:isode)?)?\s?(\d{1,3})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisodeRx();

    // "1x02" (two-digit episode, so "1920x1080" and "5.1x264" don't count)
    [GeneratedRegex(@"\b(\d{1,2})x(\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CrossEpisodeRx();

    // "Episode 5", "Ep05", "Ep. 5", "E05" (no season)
    [GeneratedRegex(@"\b(?:Episode|Ep|E)\s?[-#]?\s?(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeOnlyRx();

    // A second episode number of a double episode: "S01E01-E02" → "-E02".
    [GeneratedRegex(@"^\s*-?\s*E\d{1,3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraEpisodeRx();

    [GeneratedRegex(@"(?<!\d)(19[2-9]\d|20[0-4]\d)(?!\d)")]
    private static partial Regex YearRx();

    [GeneratedRegex(@"\b(2160p|1080p|720p|576p|480p|4k|uhd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex QualityRx();

    // Release/encoding tags that mark where the real title ends when there is no year.
    [GeneratedRegex(@"\b(2160p|1080p|720p|576p|480p|4k|uhd|web[- ]?dl|web[- ]?rip|bluray|blu[- ]ray|brrip|bdrip|hdrip|dvdrip|dvdscr|hdtv|hdcam|camrip|x264|x265|h ?26[45]|hevc|10bit|aac|ac3|ddp?\d|dts|amzn|nf|dsnp|hmax|dual audio|multi audio|uncut|proper|repack|hindi|tamil|telugu|english|malayalam|kannada|bengali|marathi)\b", RegexOptions.IgnoreCase)]
    private static partial Regex JunkRx();

    // "www.SiteName.com - Movie..." / "[Group] Movie..."
    [GeneratedRegex(@"^\s*(www\.[\w-]+\.\w+|[\w-]+\.(com|org|net|in|io|me|to|cc|xyz))\s*-\s*", RegexOptions.IgnoreCase)]
    private static partial Regex SitePrefixRx();

    [GeneratedRegex(@"^\s*\[[^\]]*\]\s*")]
    private static partial Regex BracketPrefixRx();

    private static readonly string[] KnownLanguages =
    [
        "Hindi", "English", "Tamil", "Telugu", "Malayalam", "Kannada", "Bengali", "Marathi", "Punjabi",
        "Urdu", "Gujarati", "Japanese", "Korean", "Chinese", "Spanish", "French", "German", "Italian",
        "Russian", "Arabic", "Turkish", "Portuguese",
    ];

    /// <param name="hasExtension">False for a name the user typed (rename), so "Ep. 3" isn't cut as an extension.</param>
    public static Result Parse(string fileName, bool hasExtension = true)
    {
        var name = hasExtension ? Path.GetFileNameWithoutExtension(fileName) : fileName.Trim();
        name = SitePrefixRx().Replace(name, "");
        name = BracketPrefixRx().Replace(name, "");

        var s = Regex.Replace(name, @"[._]+", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();

        string? quality = null;
        var q = QualityRx().Match(s);
        if (q.Success)
        {
            var v = q.Value.ToLowerInvariant();
            quality = v is "2160p" or "4k" or "uhd" ? "4K" : v;
        }

        var languages = KnownLanguages
            .Select(l => (lang: l, idx: s.IndexOf(l, StringComparison.OrdinalIgnoreCase)))
            .Where(x => x.idx >= 0)
            .OrderBy(x => x.idx)
            .Select(x => x.lang)
            .ToList();

        if (ParseEpisode(s, quality, languages) is { } episode) return episode;

        int? year = null;
        string? title = null;
        foreach (Match m in YearRx().Matches(s))
        {
            var before = CleanTitle(s[..m.Index]);
            if (before.Length == 0) continue; // e.g. a film actually called "2012"
            title = before;
            year = int.Parse(m.Value, CultureInfo.InvariantCulture);
            break;
        }

        if (title is null)
        {
            var junk = JunkRx().Match(s);
            title = junk.Success && junk.Index > 0 ? CleanTitle(s[..junk.Index]) : CleanTitle(s);
        }
        if (title.Length == 0) title = name;

        return new Result(title, year, quality, languages);
    }

    /// <summary>
    /// An episode when the name has an episode tag with the show's name before
    /// it: the text before the tag (minus year and release tags) is the show,
    /// the text after it, up to the release tags, the episode's title.
    /// </summary>
    private static Result? ParseEpisode(string s, string? quality, IReadOnlyList<string> languages)
    {
        int? season = null;
        int episode;
        var m = SeasonEpisodeRx().Match(s);
        if (!m.Success) m = CrossEpisodeRx().Match(s);
        if (m.Success)
        {
            season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            m = EpisodeOnlyRx().Match(s);
            if (!m.Success) return null;
            episode = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        // The show: "Mirzapur 2018 Hindi" → "Mirzapur" (2018).
        var show = s[..m.Index];
        int? year = null;
        foreach (Match y in YearRx().Matches(show))
        {
            var before = CleanTitle(show[..y.Index]);
            if (before.Length == 0) continue;
            show = before;
            year = int.Parse(y.Value, CultureInfo.InvariantCulture);
            break;
        }
        var junk = JunkRx().Match(show);
        if (junk.Success && junk.Index > 0) show = show[..junk.Index];
        show = CleanTitle(show);
        if (show.Length == 0) return null; // "S01E03 - …": no show name to group by

        // The episode's title: "Bhaukaal 1080p AMZN" → "Bhaukaal".
        var rest = ExtraEpisodeRx().Replace(s[(m.Index + m.Length)..], "");
        var end = rest.Length;
        var restJunk = JunkRx().Match(rest);
        if (restJunk.Success) end = restJunk.Index;
        var restYear = YearRx().Match(rest);
        if (restYear.Success && restYear.Index < end) end = restYear.Index;
        var episodeTitle = CleanTitle(rest[..end]).TrimStart('-', ' ', ':').Trim();

        return new Result(show, year, quality, languages, season, episode,
            episodeTitle.Length > 1 && episodeTitle.Any(char.IsLetter) ? episodeTitle : null);
    }

    /// <summary>Key that puts "Mirzapur", "mirzapur" and "Mirza-pur" in the same show.</summary>
    public static string SeriesKey(string title) =>
        new string(title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string CleanTitle(string s) => s.Trim().TrimEnd('(', '[', '-', ' ', '{').Trim();
}

/// <summary>Maps ISO 639 codes from media tracks ("hin", "tel", "en") to display names.</summary>
public static class LanguageNames
{
    private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    // ISO 639-2/B codes that differ from the /T codes .NET cultures use.
    private static readonly Dictionary<string, string> BibliographicCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fre"] = "French", ["ger"] = "German", ["chi"] = "Chinese", ["dut"] = "Dutch", ["gre"] = "Greek",
        ["per"] = "Persian", ["cze"] = "Czech", ["rum"] = "Romanian", ["slo"] = "Slovak", ["bur"] = "Burmese",
    };

    public static string? FromCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        code = code.Trim();
        if (code.Equals("und", StringComparison.OrdinalIgnoreCase) || code.Equals("mis", StringComparison.OrdinalIgnoreCase))
            return null;

        lock (Cache)
        {
            if (Cache.TryGetValue(code, out var cached)) return cached;
            var name = Lookup(code);
            Cache[code] = name;
            return name;
        }
    }

    private static string Lookup(string code)
    {
        if (BibliographicCodes.TryGetValue(code, out var b)) return b;
        var culture = CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(c =>
            c.ThreeLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase)
            || c.TwoLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase));
        if (culture is not null && culture.EnglishName is { Length: > 0 } en && !en.StartsWith("Unknown"))
            return en.Split(' ')[0];
        // Not a code - probably already a name ("Hindi"); keep as is.
        return code.Length > 3 ? code : code.ToUpperInvariant();
    }
}
