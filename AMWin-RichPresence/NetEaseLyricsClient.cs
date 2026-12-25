using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace AMWin_RichPresence {
    // Fallback lyrics source: NetEase Cloud Music (music.163.com) public, unauthenticated API.
    // Used when LRCLIB has no matching synced lyrics; NetEase has much wider coverage of Korean tracks.
    internal class NetEaseLyricsClient {
        private const int SearchLimit = 10;
        private const double DurationToleranceSeconds = 10.0;
        private const double TitleMatchThreshold = 0.85;
        private const string SearchUrl = "https://music.163.com/api/search/get";
        private const string LyricUrl = "https://music.163.com/api/song/lyric";

        private static readonly HttpClient NetEaseHttpClient = CreateHttpClient();
        private Logger? logger;

        public NetEaseLyricsClient(Logger? logger = null) {
            this.logger = logger;
        }

        private static HttpClient CreateHttpClient() {
            var client = new HttpClient {
                Timeout = TimeSpan.FromSeconds(8)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
            return client;
        }

        // matchTitles / matchArtists are every name the playing track may be known under: the localized
        // Apple Music name plus the English / romanized name from the Apple Music URL. They default to
        // the query names themselves.
        public async Task<LyricResult?> GetSyncedLyrics(string title, string artist, int? durationSeconds = null, IReadOnlyList<string>? matchTitles = null, IReadOnlyList<string>? matchArtists = null) {
            if (string.IsNullOrWhiteSpace(title)) return null;

            try {
                var query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
                var url = $"{SearchUrl}?s={Uri.EscapeDataString(query)}&type=1&limit={SearchLimit}&offset=0";
                logger?.Log($"[NetEase] Searching for song: {query}");
                var response = await NetEaseHttpClient.GetStringAsync(url);
                using var document = JsonDocument.Parse(response);
                var root = document.RootElement;

                if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object) return null;
                if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return null;

                var acceptedTitles = matchTitles != null && matchTitles.Count > 0 ? matchTitles : new[] { title };
                var acceptedArtists = matchArtists != null && matchArtists.Count > 0 ? matchArtists : new[] { artist };
                var match = PickBestMatch(songs, acceptedTitles, acceptedArtists, durationSeconds);
                if (match == null) {
                    logger?.Log($"[NetEase] No song matched: {title} - {artist}");
                    return null;
                }
                logger?.Log($"[NetEase] Matched \"{match.Name}\" by {string.Join(", ", match.Artists)} ({match.DurationMs / 1000.0:0.0} s) for {title} - {artist}");

                var lyricText = await FetchLyricText(match.Id);
                if (string.IsNullOrWhiteSpace(lyricText)) {
                    logger?.Log($"[NetEase] No synced lyrics for matched song {match.Id}: {match.Name}");
                    return null;
                }

                var lines = LrcParser.Parse(lyricText);
                if (lines.Count == 0) {
                    logger?.Log($"[NetEase] Lyric text had no usable synced lines for song {match.Id}: {match.Name}");
                    return null;
                }

                return new LyricResult {
                    Lyrics = lines,
                    Duration = match.DurationMs > 0 ? (int?)Math.Round(match.DurationMs / 1000.0) : null,
                    Source = "NetEase"
                };
            } catch (Exception ex) {
                logger?.Log($"[NetEase] Error fetching lyrics: {ex.Message}");
                return null;
            }
        }

        private async Task<string?> FetchLyricText(long songId) {
            var url = $"{LyricUrl}?os=pc&id={songId}&lv=-1&kv=-1&tv=-1";
            var response = await NetEaseHttpClient.GetStringAsync(url);
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;

            if (root.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.Number && codeProp.GetInt32() != 200) {
                return null;
            }
            // instrumental / uncollected tracks have no real lyrics
            if (IsTrue(root, "nolyric") || IsTrue(root, "uncollected") || IsTrue(root, "pureMusic")) {
                return null;
            }

            if (!root.TryGetProperty("lrc", out var lrc) || lrc.ValueKind != JsonValueKind.Object) return null;
            if (!lrc.TryGetProperty("lyric", out var lyricProp) || lyricProp.ValueKind != JsonValueKind.String) return null;
            return lyricProp.GetString();
        }

        private static bool IsTrue(JsonElement element, string propertyName) {
            return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.True;
        }

        private class NetEaseSong {
            public long Id;
            public string Name = string.Empty;
            public List<string> Artists = new List<string>();
            public List<string> Aliases = new List<string>();
            public double DurationMs;
        }

        private static NetEaseSong? ParseSong(JsonElement song) {
            if (song.ValueKind != JsonValueKind.Object) return null;
            if (!song.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id)) return null;

            var candidate = new NetEaseSong { Id = id };
            candidate.Name = song.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;

            if (song.TryGetProperty("artists", out var artistsProp) && artistsProp.ValueKind == JsonValueKind.Array) {
                foreach (var artist in artistsProp.EnumerateArray()) {
                    if (artist.ValueKind == JsonValueKind.Object &&
                        artist.TryGetProperty("name", out var artistNameProp) &&
                        artistNameProp.ValueKind == JsonValueKind.String) {
                        var artistName = artistNameProp.GetString();
                        if (!string.IsNullOrWhiteSpace(artistName)) candidate.Artists.Add(artistName!);
                    }
                }
            }

            foreach (var aliasField in new[] { "alias", "transNames" }) {
                if (song.TryGetProperty(aliasField, out var aliasProp) && aliasProp.ValueKind == JsonValueKind.Array) {
                    foreach (var alias in aliasProp.EnumerateArray()) {
                        if (alias.ValueKind != JsonValueKind.String) continue;
                        var aliasText = alias.GetString();
                        if (!string.IsNullOrWhiteSpace(aliasText)) candidate.Aliases.Add(aliasText!);
                    }
                }
            }

            if (song.TryGetProperty("duration", out var durationProp) && durationProp.ValueKind == JsonValueKind.Number) {
                candidate.DurationMs = durationProp.GetDouble();
            }
            return candidate;
        }

        private NetEaseSong? PickBestMatch(JsonElement songs, IReadOnlyList<string> matchTitles, IReadOnlyList<string> matchArtists, int? durationSeconds) {
            NetEaseSong? best = null;
            double bestScore = 0;
            int rank = 0;
            bool queryAsksForVersion = matchTitles.Any(t => LyricMatcher.HasVersionTag(t));

            foreach (var songElement in songs.EnumerateArray()) {
                int currentRank = rank++;
                var candidate = ParseSong(songElement);
                if (candidate == null) continue;

                double? durationDiff = null;
                if (durationSeconds != null && candidate.DurationMs > 0) {
                    durationDiff = Math.Abs(candidate.DurationMs / 1000.0 - durationSeconds.Value);
                    if (durationDiff > DurationToleranceSeconds) continue;
                }

                // Do not match live / instrumental / karaoke / cover versions unless the title asks for one
                if (LyricMatcher.HasVersionTag(candidate.Name) && !queryAsksForVersion) continue;

                // Compare against every accepted name of the track: the localized title / artist and the
                // English / romanized name from the Apple Music URL.
                double titleScore = LyricMatcher.BestTitleSimilarity(matchTitles, candidate.Name, candidate.Aliases);
                double artistScore = LyricMatcher.BestArtistSimilarity(matchArtists, candidate.Artists);
                bool titleExact = matchTitles.Any(t => LyricMatcher.IsExactTitle(t, candidate.Name));
                bool closeDuration = durationDiff != null && durationDiff.Value <= LyricMatcher.ScriptMismatchDurationToleranceSeconds;
                bool scriptMismatch = matchArtists.Any(artist => candidate.Artists.Any(candidateArtist => LyricMatcher.IsScriptMismatch(artist, candidateArtist)));

                // A strong title match with a close duration is accepted even when the artist is written in
                // another script (잔나비 on Apple Music, JANNABI on NetEase), at any result rank.
                bool acceptable = (titleScore >= TitleMatchThreshold && artistScore >= 0.4)
                    || (titleExact && currentRank <= 2)                          // same title, artist written in another script
                    || (titleExact && scriptMismatch)                            // same title, artist in another script (any rank / no duration)
                    || (artistScore >= 0.9 && titleScore >= 0.5)
                    || (artistScore >= 0.9 && titleScore < 0.5 && currentRank <= 2) // localized title found via the query
                    || (titleScore >= TitleMatchThreshold && closeDuration && scriptMismatch);
                if (!acceptable) continue;

                double durationScore = durationDiff == null ? 0.75 : Math.Max(0.0, 1.0 - durationDiff.Value / DurationToleranceSeconds);
                double score = titleScore * 0.40 + artistScore * 0.45 + durationScore * 0.15 - currentRank * 0.001;

                if (best == null || score > bestScore) {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }
    }
}
