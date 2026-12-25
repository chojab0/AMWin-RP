using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace AMWin_RichPresence {
    internal class LyricResult {
        public List<LyricLine>? Lyrics { get; set; }
        public int? Duration { get; set; }
        public string? Source { get; set; }
        public int CacheVersion { get; set; }
    }

    internal class LyricLine {
        public TimeSpan Time { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    // Result of looking up the lyric state at a playback position:
    //   CurrentLine - the lyric line active now (last kept line when ExtendLyricsLine fills a gap), or ""
    //   IsGap       - true during the intro or an instrumental break where no lyric line is active
    //   NextLine    - the next non-empty lyric line that has not started yet, or ""
    internal readonly record struct LyricPlaybackState(string CurrentLine, bool IsGap, string NextLine);

    // Parses LRC text into timed lyric lines.
    // Handles [mm:ss.xx] (LRCLIB, centiseconds), [mm:ss.xxx] (NetEase, milliseconds), [mm:ss] and
    // several timestamps on one line. Skips metadata tags ([ar:..], [ti:..], [by:..]), credit lines
    // ("作词 : ...") and placeholder lines ("暂无歌词", "纯音乐，请欣赏").
    internal static class LrcParser {
        private static readonly Regex TimestampRegex = new Regex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
        private static readonly Regex CreditAsciiRegex = new Regex(
            @"\b(lyrics?|composed?|composer|arranged?|arranger|produced?|producer|mixed?|mixing|master(?:ed|ing)?|written?|writers?|writting|vocals?|guitars?|bass|drums?|piano|keys?|keyboards?|strings?|recorded?|recording|engineered?|engineer|audio|editor|directed|original|publisher|title|a&r|isrc|op|sp)\b\s*(?:by)?\s*[:：]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly string[] CreditKeywords = {
            "作词", "作詞", "作曲", "编曲", "編曲", "词", "詞", "曲", "词曲", "詞曲", "制作", "製作", "监制", "監製", "出品", "发行", "發行", "统筹", "企划", "企劃",
            "录音", "錄音", "混音", "缩混", "縮混", "母带", "母帶", "和声", "和聲", "合声", "合聲", "和音", "合音", "编写", "編寫", "人声", "人聲", "音频", "音頻",
            "演唱", "演奏", "配唱", "伴唱", "旁白", "主讲", "主唱", "原唱", "翻唱", "声乐", "聲樂", "合唱", "管乐", "管樂", "弦乐", "弦樂", "打击", "打擊", "打击乐", "打擊樂",
            "吉他", "贝斯", "貝斯", "贝司", "钢琴", "鋼琴", "键盘", "鍵盤", "琴", "鼓", "萨克斯", "薩克斯", "笛", "号", "號", "提琴", "口琴", "风琴", "風琴", "古筝", "古箏", "琵琶", "二胡",
            "合成", "效果", "采样", "採樣", "编程", "編程", "导演", "導演", "剪辑", "剪輯", "摄影", "攝影", "设计", "設計", "封面", "造型", "化妆", "化妝", "发型", "髮型",
            "版权", "版權", "厂牌", "廠牌", "营销", "營銷", "推广", "推廣", "出品人"
        };
        private static readonly string[] PlaceholderPhrases = {
            "暂无歌词", "暫無歌詞", "纯音乐", "純音樂", "请您欣赏", "請您欣賞", "此歌曲为没有填词的", "此歌曲為沒有填詞的"
        };

        public static List<LyricLine> Parse(string? lrcContent) {
            var lines = new List<LyricLine>();
            if (string.IsNullOrEmpty(lrcContent)) return lines;

            var rawLines = lrcContent.TrimStart('\uFEFF').Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in rawLines) {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                var timestamps = new List<Match>();
                int position = 0;
                while (position < line.Length) {
                    var match = TimestampRegex.Match(line, position);
                    if (!match.Success || match.Index != position) break;
                    timestamps.Add(match);
                    position += match.Length;
                }
                if (timestamps.Count == 0) continue;

                var text = line.Substring(position).Trim();
                if (IsCreditLine(text) || IsPlaceholderLyric(text)) continue;

                foreach (var match in timestamps) {
                    int minutes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    int seconds = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    double fraction = match.Groups[3].Success
                        ? double.Parse("0." + match.Groups[3].Value, CultureInfo.InvariantCulture)
                        : 0;
                    lines.Add(new LyricLine {
                        Time = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds + fraction),
                        Text = text
                    });
                }
            }

            return lines.OrderBy(l => l.Time).ToList();
        }

        private static bool IsCreditLine(string text) {
            if (string.IsNullOrWhiteSpace(text)) return false;
            int colonIndex = text.IndexOfAny(new[] { ':', '：' });
            if (colonIndex <= 0 || colonIndex > 24) return false;

            var prefix = text.Substring(0, colonIndex).Trim();
            var value = text.Substring(colonIndex + 1).Trim();
            if (prefix.Length == 0 || value.Length == 0) return false;

            if (CreditAsciiRegex.IsMatch(text.Substring(0, colonIndex + 1))) return true;
            return CreditKeywords.Any(keyword => prefix.Contains(keyword, StringComparison.Ordinal));
        }

        private static bool IsPlaceholderLyric(string text) {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.Equals("instrumental", StringComparison.OrdinalIgnoreCase)) return true;
            return PlaceholderPhrases.Any(phrase => text.Contains(phrase, StringComparison.Ordinal));
        }
    }

    // Normalized fuzzy matching for lyric search results. Search APIs fall back to album / artist name
    // matches when the exact track is missing, so a result is only accepted when the track title
    // (and ideally the artist) actually matches the song that is playing.
    internal static class LyricMatcher {
        private static readonly Regex BracketedTextRegex = new Regex(@"\([^)]*\)|\[[^\]]*\]|（[^）]*）|【[^】]*】", RegexOptions.Compiled);
        private static readonly Regex NonWordRegex = new Regex(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex ArtistSeparatorRegex = new Regex(@"\s*(?:,|&|/|;|\bfeat\.?\b|\bft\.?\b|\bwith\b|\band\b)\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Live / instrumental / karaoke / cover versions should not be matched against the studio track
        private static readonly Regex VersionTagRegex = new Regex(
            @"(?<![a-z])(live|inst|instrumental|karaoke|cover|remix|acoustic|sped\s*up|slowed|nightcore|ver|version|edit|remaster|remastered|demo|mr|arr|tribute|parody|reprise|ost)(?![a-z])" +
            @"|라이브|반주|커버|리믹스|어쿠스틱|노래방|버전|리마스터|데모|경음악|연주",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Artist names written in another script cannot be compared by text similarity
        // (Apple Music: 잔나비, LRCLIB / NetEase: JANNABI). For those, a strong title match plus a
        // close duration is accepted instead.
        public const double ScriptMismatchDurationToleranceSeconds = 4.0;
        private const int MinSubTitleLength = 2;
        private static readonly Regex HangulOrCjkRegex = new Regex(@"[\u1100-\u11FF\u2E80-\u9FFF\u3040-\u30FF\u3130-\u318F\uAC00-\uD7A3]", RegexOptions.Compiled);
        private static readonly Regex AsciiLetterRegex = new Regex(@"[A-Za-z]", RegexOptions.Compiled);
        private static readonly Regex FeatureTagRegex = new Regex(@"^\s*(?:feat\.?|ft\.?|with)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string Normalize(string? text, bool stripBrackets = true) {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            if (stripBrackets) normalized = BracketedTextRegex.Replace(normalized, " ");
            normalized = NonWordRegex.Replace(normalized, " ");
            return WhitespaceRegex.Replace(normalized, " ").Trim();
        }

        public static bool HasVersionTag(string? text) {
            return !string.IsNullOrEmpty(text) && VersionTagRegex.IsMatch(text);
        }

        // Every comparable form of a title: the base title without brackets plus each bracketed part.
        // Search sources store localized titles inside parentheses (LRCLIB: "ASTEARSGOBY (슬픔이여안녕)",
        // "A thought on an autumn night (가을밤에 든 생각)"), so the playing title "슬픔이여안녕" has to be
        // compared with the bracketed subtitle as well as with the base title. Feature credits
        // ("(feat. ...)") and version tags ("(Live)", "(Inst.)", ...) are not titles and are skipped.
        public static List<string> TitleVariants(string? text) {
            var variants = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return variants;

            var baseTitle = Compact(Normalize(text));
            if (baseTitle.Length > 0) variants.Add(baseTitle);

            var lowered = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            foreach (Match match in BracketedTextRegex.Matches(lowered)) {
                if (match.Value.Length <= 2) continue;
                var inner = match.Value.Substring(1, match.Value.Length - 2);
                if (FeatureTagRegex.IsMatch(inner) || HasVersionTag(inner)) continue;
                var subTitle = Compact(Normalize(inner));
                if (subTitle.Length < MinSubTitleLength) continue;
                if (!variants.Contains(subTitle)) variants.Add(subTitle);
            }
            return variants;
        }

        public static bool IsExactTitle(string? title, string? candidateTitle) {
            var queryVariants = TitleVariants(title);
            if (queryVariants.Count == 0) return false;
            var candidateVariants = TitleVariants(candidateTitle);
            return queryVariants.Any(query => candidateVariants.Contains(query));
        }

        public static double TitleSimilarity(string? title, string? candidateTitle, IEnumerable<string?>? aliases = null) {
            var queryVariants = TitleVariants(title);
            if (queryVariants.Count == 0) return 0;

            var candidateVariants = new List<string>(TitleVariants(candidateTitle));
            if (aliases != null) {
                foreach (var alias in aliases) candidateVariants.AddRange(TitleVariants(alias));
            }
            if (candidateVariants.Count == 0) return 0;

            double best = 0;
            foreach (var query in queryVariants) {
                foreach (var candidate in candidateVariants) {
                    if (candidate == query) return 1.0;

                    double similarity = StringSimilarity(query, candidate);
                    if (candidate.Contains(query, StringComparison.Ordinal) || query.Contains(candidate, StringComparison.Ordinal)) {
                        double lengthRatio = (double)Math.Min(query.Length, candidate.Length) / Math.Max(query.Length, candidate.Length);
                        if (lengthRatio >= 0.6) similarity = Math.Max(similarity, 0.9);
                    }
                    best = Math.Max(best, similarity);
                }
            }
            return best;
        }

        // True when one artist name is written in Hangul/CJK only and the other one in Latin letters only
        // ("잔나비" vs "JANNABI"). Mixed names like "JANNABI(잔나비)" are not a mismatch.
        public static bool IsScriptMismatch(string? artist, string? candidateArtist) {
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(candidateArtist)) return false;
            bool artistAsian = HangulOrCjkRegex.IsMatch(artist);
            bool artistLatin = AsciiLetterRegex.IsMatch(artist);
            bool candidateAsian = HangulOrCjkRegex.IsMatch(candidateArtist);
            bool candidateLatin = AsciiLetterRegex.IsMatch(candidateArtist);
            return (artistAsian && !artistLatin && candidateLatin && !candidateAsian)
                || (candidateAsian && !candidateLatin && artistLatin && !artistAsian);
        }

        public static double ArtistSimilarity(string? artist, IEnumerable<string?> candidateArtists) {
            if (string.IsNullOrWhiteSpace(artist)) return 0;

            var variants = new List<string> { artist };
            variants.AddRange(ArtistSeparatorRegex.Split(artist).Where(part => !string.IsNullOrWhiteSpace(part)));

            double best = 0;
            foreach (var variant in variants) {
                // keep bracket content for artist names, e.g. "JANNABI(잔나비)" also matches "잔나비"
                var query = Normalize(variant, stripBrackets: false);
                var queryCompact = Compact(query);
                if (queryCompact.Length == 0) continue;

                foreach (var candidateArtist in candidateArtists) {
                    var candidate = Normalize(candidateArtist, stripBrackets: false);
                    var candidateCompact = Compact(candidate);
                    if (candidateCompact.Length == 0) continue;
                    if (candidateCompact == queryCompact) return 1.0;

                    if (candidateCompact.Length >= 2 && queryCompact.Length >= 2 &&
                        (candidateCompact.Contains(queryCompact, StringComparison.Ordinal) || queryCompact.Contains(candidateCompact, StringComparison.Ordinal))) {
                        best = Math.Max(best, 0.9);
                        continue;
                    }

                    var queryTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                    var candidateTokens = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                    if (queryTokens.Count > 0 && candidateTokens.Count > 0) {
                        best = Math.Max(best, (double)queryTokens.Count(candidateTokens.Contains) / queryTokens.Union(candidateTokens).Count());
                    }
                }
            }
            return best;
        }

        // Best score against every accepted name of the playing track: the localized Apple Music
        // title / artist plus the English / romanized name read from the Apple Music URL.
        public static double BestTitleSimilarity(IEnumerable<string?> titles, string? candidateTitle, IEnumerable<string?>? candidateAliases = null) {
            double best = 0;
            foreach (var title in titles) {
                if (string.IsNullOrWhiteSpace(title)) continue;
                best = Math.Max(best, TitleSimilarity(title, candidateTitle, candidateAliases));
            }
            return best;
        }

        public static double BestArtistSimilarity(IEnumerable<string?> artists, IEnumerable<string?> candidateArtists) {
            double best = 0;
            var candidateList = candidateArtists as IList<string?> ?? candidateArtists.ToList();
            foreach (var artist in artists) {
                if (string.IsNullOrWhiteSpace(artist)) continue;
                best = Math.Max(best, ArtistSimilarity(artist, candidateList));
            }
            return best;
        }

        private static string Compact(string value) => value.Replace(" ", string.Empty);

        private static double StringSimilarity(string a, string b) {
            if (a.Length == 0 && b.Length == 0) return 1.0;
            if (a.Length == 0 || b.Length == 0) return 0.0;

            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;

            for (int i = 1; i <= a.Length; i++) {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++) {
                    int substitutionCost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + substitutionCost);
                }
                (previous, current) = (current, previous);
            }

            return 1.0 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
        }
    }

    internal class LRCLibClient {
        private const int CurrentCacheVersion = 4;
        private const double DurationToleranceSeconds = 5.0;
        private const double TitleMatchThreshold = 0.85;

        private Logger? logger;
        private NetEaseLyricsClient netEaseClient;
        private static string CacheFolder => Path.Combine(Constants.AppDataFolder, "LyricCache");

        public LRCLibClient(Logger? logger = null) {
            this.logger = logger;
            this.netEaseClient = new NetEaseLyricsClient(logger);
            if (!Directory.Exists(CacheFolder)) {
                Directory.CreateDirectory(CacheFolder);
            }
        }

        private string GetCacheFileName(string title, string artist) {
            // Create a human-readable filename: Artist - Title.json
            var fileName = $"{artist} - {title}.json";
            
            // Remove illegal characters for Windows filenames
            foreach (char c in Path.GetInvalidFileNameChars()) {
                fileName = fileName.Replace(c, '_');
            }
            
            return fileName;
        }

        // Looks up synced lyrics: the localized Apple Music names first (LRCLIB, then NetEase), and if
        // those find nothing the English / romanized names taken from the Apple Music URLs (SongUrl is
        // a /song/ link or a track link on an album path, ArtistUrl an /artist/ link).
        public async Task<LyricResult?> GetSyncedLyrics(string title, string artist, int? durationSeconds = null, string? songUrl = null, string? artistUrl = null) {
            var result = await SearchLocalizedLyrics(title, artist, durationSeconds);
            if (result != null) return result;

            // LRCLIB and NetEase store some Korean releases under their English title (e.g. 잔나비
            // "첫사랑은 안녕히-" is "Just Kids" on LRCLIB), so retry with the URL names when the
            // localized ones found nothing.
            var (alternateTitle, alternateArtist) = await GetAppleMusicAlternateNames(title, artist, songUrl, artistUrl);
            if (alternateTitle == null && alternateArtist == null) return null;

            logger?.Log($"[LRCLib] Localized names found no lyrics. Retrying with Apple Music URL names: title={alternateTitle ?? "(same)"}, artist={alternateArtist ?? "(same)"}");
            return await SearchAlternateLyrics(title, artist, alternateTitle, alternateArtist, durationSeconds);
        }

        private async Task<LyricResult?> SearchLocalizedLyrics(string title, string artist, int? durationSeconds) {
            var result = await SearchAndCacheLyrics(title, artist, title, artist, new[] { title }, new[] { artist }, durationSeconds);
            if (result != null) return result;

            // Fallback: try with only the primary artist if the full list fails
            string primaryArtist = GetPrimaryArtist(artist);
            if (primaryArtist != artist) {
                logger?.Log($"[LRCLib] Full artist search failed. Retrying with primary artist: {primaryArtist}");
                result = await SearchAndCacheLyrics(title, artist, title, primaryArtist, new[] { title }, new[] { primaryArtist }, durationSeconds);
                if (result != null) return result;
            }

            // Fallback: NetEase Cloud Music has much better synced lyric coverage for Korean / indie tracks
            logger?.Log($"[LRCLib] No synced lyrics found. Falling back to NetEase Cloud Music: {title} - {artist}");
            var netEaseResult = await netEaseClient.GetSyncedLyrics(title, artist, durationSeconds);
            if (netEaseResult?.Lyrics != null && netEaseResult.Lyrics.Count > 0) {
                await SaveCache(title, artist, netEaseResult);
                logger?.Log($"[NetEase] Using lyrics from NetEase Cloud Music: {title} - {artist} ({netEaseResult.Lyrics.Count} lines)");
                return netEaseResult;
            }

            return null;
        }

        // Second pass with the English / romanized names from the Apple Music URL. Every candidate
        // result may match either the localized name or the URL name, and the duration filter stays in
        // place so other tracks of the same album (LADYBIRD for 초록을거머쥔우리는) are still rejected.
        private async Task<LyricResult?> SearchAlternateLyrics(string title, string artist, string? alternateTitle, string? alternateArtist, int? durationSeconds) {
            var matchTitles = BuildMatchNames(title, alternateTitle);
            var matchArtists = BuildMatchNames(artist, alternateArtist);

            foreach (var (queryTitle, queryArtist) in BuildAlternateQueries(title, artist, alternateTitle, alternateArtist)) {
                var result = await SearchAndCacheLyrics(title, artist, queryTitle, queryArtist, matchTitles, matchArtists, durationSeconds);
                if (result != null) return result;

                string queryPrimaryArtist = GetPrimaryArtist(queryArtist);
                if (!IsSameName(queryPrimaryArtist, queryArtist)) {
                    logger?.Log($"[LRCLib] Full artist search failed. Retrying with primary artist: {queryPrimaryArtist}");
                    result = await SearchAndCacheLyrics(title, artist, queryTitle, queryPrimaryArtist, matchTitles, matchArtists, durationSeconds);
                    if (result != null) return result;
                }

                logger?.Log($"[LRCLib] No synced lyrics found. Falling back to NetEase Cloud Music: {queryTitle} - {queryArtist}");
                var netEaseResult = await netEaseClient.GetSyncedLyrics(queryTitle, queryArtist, durationSeconds, matchTitles, matchArtists);
                if (netEaseResult?.Lyrics != null && netEaseResult.Lyrics.Count > 0) {
                    await SaveCache(title, artist, netEaseResult);
                    logger?.Log($"[NetEase] Using lyrics from NetEase Cloud Music: {queryTitle} - {queryArtist} ({netEaseResult.Lyrics.Count} lines)");
                    return netEaseResult;
                }
            }

            return null;
        }

        // English / romanized names for the fallback lookup, taken from the Apple Music URLs:
        //   - the slug of a /song/<slug>/<id> or /artist/<slug>/<id> link when it differs from the
        //     localized name (US storefront links carry "just-kids" / "jannabi"),
        //   - otherwise the song / artist ID in the URL is resolved against the US storefront with the
        //     public iTunes lookup API (KR storefront links carry "첫사랑은-안녕히" / "잔나비", so only
        //     the ID leads to the English names). Album links without "?i=" have no song ID and are ignored.
        private async Task<(string? Title, string? Artist)> GetAppleMusicAlternateNames(string title, string artist, string? songUrl, string? artistUrl) {
            string? slugTitle = AppleMusicUrlInfo.ExtractSlug(songUrl, "song");
            string? slugArtist = AppleMusicUrlInfo.ExtractSlug(artistUrl, "artist");
            string? alternateTitle = PickDifferentName(title, slugTitle);
            string? alternateArtist = PickDifferentName(artist, slugArtist);

            if (alternateTitle != null && alternateArtist != null) return (alternateTitle, alternateArtist);

            long? songId = AppleMusicUrlInfo.ExtractSongId(songUrl);
            long? artistId = AppleMusicUrlInfo.ExtractArtistId(artistUrl);
            if (songId == null && artistId == null) return (alternateTitle, alternateArtist);

            var names = await AppleMusicCatalogLookup.LookupUsNames(songId, artistId, logger);
            if (names == null) return (alternateTitle, alternateArtist);

            alternateTitle ??= PickDifferentName(title, names.TrackName);
            alternateArtist ??= PickDifferentName(artist, names.ArtistName);
            return (alternateTitle, alternateArtist);
        }

        // Fallback queries: (alternate title, alternate artist), (alternate title, primary artist) and
        // (primary title, alternate artist), skipping any pair already searched with the localized names.
        private static List<(string Title, string Artist)> BuildAlternateQueries(string title, string artist, string? alternateTitle, string? alternateArtist) {
            var queries = new List<(string Title, string Artist)>();
            string primaryArtist = GetPrimaryArtist(artist);

            void Add(string? queryTitle, string? queryArtist) {
                if (string.IsNullOrWhiteSpace(queryTitle) || string.IsNullOrWhiteSpace(queryArtist)) return;
                if (IsSameName(queryTitle, title) && (IsSameName(queryArtist, artist) || IsSameName(queryArtist, primaryArtist))) return;
                foreach (var existing in queries) {
                    if (IsSameName(existing.Title, queryTitle) && IsSameName(existing.Artist, queryArtist)) return;
                }
                queries.Add((queryTitle!.Trim(), queryArtist!.Trim()));
            }

            if (alternateTitle != null && alternateArtist != null) Add(alternateTitle, alternateArtist);
            if (alternateTitle != null) Add(alternateTitle, artist);
            if (alternateArtist != null) Add(title, alternateArtist);

            return queries;
        }

        private static List<string> BuildMatchNames(params string?[] names) {
            var result = new List<string>();
            foreach (var name in names) {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var trimmed = name!.Trim();
                if (result.Any(existing => IsSameName(existing, trimmed))) continue;
                result.Add(trimmed);
            }
            return result;
        }

        private static string? PickDifferentName(string primary, string? candidate) {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            var trimmed = candidate!.Trim();
            if (IsSameName(primary, trimmed)) return null;
            return trimmed;
        }

        private static bool IsSameName(string? first, string? second) {
            return LyricMatcher.Normalize(first) == LyricMatcher.Normalize(second);
        }

        private async Task<LyricResult?> SearchAndCacheLyrics(string title, string artist, string queryTitle, string queryArtist, IReadOnlyList<string> matchTitles, IReadOnlyList<string> matchArtists, int? durationSeconds) {
            // The cache file is keyed by the localized Apple Music names, whichever query found the lyrics.
            var cacheFile = Path.Combine(CacheFolder, GetCacheFileName(title, artist));
            
            // Check local cache first
            if (File.Exists(cacheFile)) {
                try {
                    var cachedJson = await File.ReadAllTextAsync(cacheFile);
                    var cached = JsonSerializer.Deserialize<LyricResult>(cachedJson);
                    // Cache files written before results were verified against the track title may hold
                    // lyrics from another song of the same album, so they are ignored and searched again.
                    if (cached != null && cached.CacheVersion == CurrentCacheVersion && cached.Lyrics != null && cached.Lyrics.Count > 0) {
                        logger?.Log($"[LRCLib] Loading lyrics from local cache ({cached.Source ?? "unknown"}): {title} - {artist}");
                        return cached;
                    }
                    logger?.Log($"[LRCLib] Ignoring outdated or empty cache file: {title} - {artist}");
                } catch (Exception ex) {
                    logger?.Log($"[LRCLib] Error reading cache file: {ex.Message}");
                }
            }

            try {
                var query = HttpUtility.UrlEncode($"{queryTitle} {queryArtist}");
                var url = $"https://lrclib.net/api/search?q={query}";
                
                logger?.Log($"[LRCLib] Searching for lyrics: {url}");
                var response = await Constants.HttpClient.GetStringAsync(url);
                using var document = JsonDocument.Parse(response);
                var results = document.RootElement;

                if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0) {
                    return null;
                }

                var match = PickBestMatch(results, matchTitles, matchArtists, durationSeconds, queryTitle, queryArtist);
                if (match == null) {
                    logger?.Log($"[LRCLib] No result matched the track: {queryTitle} - {queryArtist}");
                    return null;
                }

                var parsedLyrics = LrcParser.Parse(match.SyncedLyrics);
                if (parsedLyrics.Count == 0) {
                    logger?.Log($"[LRCLib] Matched result had no usable synced lyric lines: {queryTitle} - {queryArtist}");
                    return null;
                }

                var result = new LyricResult {
                    Lyrics = parsedLyrics,
                    Duration = match.Duration,
                    Source = "LRCLib"
                };

                await SaveCache(title, artist, result);
                return result;
            } catch (Exception ex) {
                logger?.Log($"[LRCLib] Error fetching lyrics: {ex.Message}");
                return null;
            }
        }

        private class LrcLibMatch {
            public string SyncedLyrics = string.Empty;
            public int? Duration;
            public string TrackName = string.Empty;
            public string ArtistName = string.Empty;
            public double Score;
        }

        private LrcLibMatch? PickBestMatch(JsonElement results, IReadOnlyList<string> matchTitles, IReadOnlyList<string> matchArtists, int? durationSeconds, string queryTitle, string queryArtist) {
            LrcLibMatch? best = null;
            int rank = 0;
            bool queryAsksForVersion = matchTitles.Any(t => LyricMatcher.HasVersionTag(t));

            foreach (var item in results.EnumerateArray()) {
                int currentRank = rank++;
                if (item.ValueKind != JsonValueKind.Object) continue;

                if (!item.TryGetProperty("syncedLyrics", out var syncedLyricsProp) || syncedLyricsProp.ValueKind != JsonValueKind.String) continue;
                var syncedLyrics = syncedLyricsProp.GetString();
                if (string.IsNullOrWhiteSpace(syncedLyrics)) continue;

                var trackName = item.TryGetProperty("trackName", out var trackNameProp) ? trackNameProp.GetString() ?? string.Empty : string.Empty;
                var artistName = item.TryGetProperty("artistName", out var artistNameProp) ? artistNameProp.GetString() ?? string.Empty : string.Empty;
                int? apiDuration = item.TryGetProperty("duration", out var durationProp) && durationProp.ValueKind == JsonValueKind.Number && durationProp.TryGetDouble(out var parsedDuration)
                    ? (int?)Math.Round(parsedDuration)
                    : null;

                double? durationDiff = null;
                if (durationSeconds != null && apiDuration != null) {
                    durationDiff = Math.Abs(apiDuration.Value - durationSeconds.Value);
                    // allow 5 seconds difference
                    if (durationDiff > DurationToleranceSeconds) continue;
                }

                // Do not match live / instrumental / karaoke / cover versions unless the title asks for one
                if (LyricMatcher.HasVersionTag(trackName) && !queryAsksForVersion) continue;

                // Compare against every accepted name of the track: the localized title / artist and the
                // English / romanized name from the Apple Music URL.
                double titleScore = LyricMatcher.BestTitleSimilarity(matchTitles, trackName);
                double artistScore = LyricMatcher.BestArtistSimilarity(matchArtists, new[] { artistName });
                bool titleExact = matchTitles.Any(t => LyricMatcher.IsExactTitle(t, trackName));
                bool closeDuration = durationDiff != null && durationDiff.Value <= LyricMatcher.ScriptMismatchDurationToleranceSeconds;

                // The track title has to match: a search for a track LRCLIB doesn't have can return other
                // tracks from the same album (whose album title contains the title) and show the wrong lyrics.
                // A strong title match with a close duration is accepted even when the artist is written in
                // another script (잔나비 on Apple Music, JANNABI on LRCLIB); other tracks of the same album
                // still fail the title check.
                bool scriptMismatch = matchArtists.Any(artist => LyricMatcher.IsScriptMismatch(artist, artistName));
                bool acceptable = (titleScore >= TitleMatchThreshold && artistScore >= 0.4)
                    || (titleExact && currentRank <= 2)             // same title, artist name written in another script
                    || (titleExact && scriptMismatch)               // same title, artist in another script (any rank / no duration)
                    || (artistScore >= 0.9 && titleScore >= 0.5)    // small title differences (punctuation, feat., ...)
                    || (titleScore >= TitleMatchThreshold && closeDuration && scriptMismatch);
                if (!acceptable) continue;

                double durationScore = durationDiff == null ? 0.75 : Math.Max(0.0, 1.0 - durationDiff.Value / DurationToleranceSeconds);
                double score = titleScore * 0.40 + artistScore * 0.45 + durationScore * 0.15 - currentRank * 0.001;

                if (best == null || score > best.Score) {
                    best = new LrcLibMatch {
                        SyncedLyrics = syncedLyrics,
                        Duration = apiDuration,
                        TrackName = trackName,
                        ArtistName = artistName,
                        Score = score
                    };
                }
            }

            if (best != null) {
                logger?.Log($"[LRCLib] Matched \"{best.TrackName}\" by {best.ArtistName} (score {best.Score:0.00}) for {queryTitle} - {queryArtist}");
            }
            return best;
        }

        private async Task SaveCache(string title, string artist, LyricResult result) {
            if (result.Lyrics == null || result.Lyrics.Count == 0) return;
            result.CacheVersion = CurrentCacheVersion;

            var cacheFile = Path.Combine(CacheFolder, GetCacheFileName(title, artist));
            try {
                var json = JsonSerializer.Serialize(result);
                await File.WriteAllTextAsync(cacheFile, json);
                logger?.Log($"[LRCLib] Saved lyrics to local cache ({result.Source ?? "unknown"}): {title} - {artist}");
            } catch (Exception ex) {
                logger?.Log($"[LRCLib] Error saving cache file: {ex.Message}");
            }
        }

        private static string GetPrimaryArtist(string artist) {
            if (string.IsNullOrWhiteSpace(artist)) return artist;
            // Split by common separators and return the first part
            var separators = new[] { " & ", " , ", ",", " feat. ", " ft. ", " / " };
            string primary = artist;
            foreach (var sep in separators) {
                int index = primary.IndexOf(sep, StringComparison.OrdinalIgnoreCase);
                if (index > 0) {
                    primary = primary.Substring(0, index);
                }
            }
            return primary.Trim();
        }

        public static string GetCurrentLyric(List<LyricLine>? lyrics, TimeSpan currentTime) {
            return GetLyricState(lyrics, currentTime, AMWin_RichPresence.Properties.Settings.Default.ExtendLyricsLine).CurrentLine;
        }

        // Current lyric line, whether the position is inside an intro / instrumental gap (no active
        // lyric line, or a blank gap line), and the next non-empty line for the "다음: ..." preview.
        // When extendGap is true (ExtendLyricsLine) a blank gap line keeps showing the previous line
        // and is not reported as a gap.
        public static LyricPlaybackState GetLyricState(List<LyricLine>? lyrics, TimeSpan currentTime, bool extendGap) {
            if (lyrics == null || lyrics.Count == 0) return new LyricPlaybackState(string.Empty, false, string.Empty);

            int currentIndex = -1;
            for (int i = 0; i < lyrics.Count; i++) {
                if (lyrics[i].Time <= currentTime) {
                    currentIndex = i;
                } else {
                    break;
                }
            }

            string nextLine = string.Empty;
            for (int i = currentIndex + 1; i < lyrics.Count; i++) {
                if (!string.IsNullOrWhiteSpace(lyrics[i].Text)) {
                    nextLine = lyrics[i].Text.Trim();
                    break;
                }
            }

            if (currentIndex < 0) {
                // intro before the first timed line
                return new LyricPlaybackState(string.Empty, true, nextLine);
            }

            var current = lyrics[currentIndex];
            if (string.IsNullOrWhiteSpace(current.Text)) {
                if (extendGap) {
                    for (int i = currentIndex - 1; i >= 0; i--) {
                        if (!string.IsNullOrWhiteSpace(lyrics[i].Text)) {
                            return new LyricPlaybackState(lyrics[i].Text.Trim(), false, nextLine);
                        }
                    }
                    return new LyricPlaybackState(string.Empty, false, nextLine);
                }
                return new LyricPlaybackState(string.Empty, true, nextLine);
            }

            return new LyricPlaybackState(current.Text.Trim(), false, nextLine);
        }
    }
}
