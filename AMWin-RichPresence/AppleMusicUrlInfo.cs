using System;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AMWin_RichPresence {
    // Extracts the English / romanized names Apple Music keeps in its URLs so the lyric lookup can
    // retry with them when the localized title / artist have no lyrics (e.g. LRCLIB stores 잔나비's
    // "첫사랑은 안녕히-" as "Just Kids" by "Jannabi").
    //
    // Apple Music links look like one of these (the slug is localized by storefront):
    //   https://music.apple.com/us/song/just-kids/1847217073?l=ko             (/song/ page, English slug)
    //   https://music.apple.com/kr/album/<song-slug>/1847217070?i=1847217073  (track link of the web search:
    //                                                                           the slug is the SONG name, the song ID is "i")
    //   https://music.apple.com/us/artist/jannabi/913424316
    // A plain album link ("/album/<album-slug>/<album-id>" without "?i=") only carries the album name, so
    // its slug is never used as a song title. When the slug is localized too (KR: "첫사랑은-안녕히") the
    // song / artist ID in the URL is resolved against the US storefront with the public iTunes lookup API.
    internal static class AppleMusicUrlInfo {
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex FormatCharRegex = new Regex(@"[\u200B-\u200F\u202A-\u202E\uFEFF]", RegexOptions.Compiled);

        public static bool TryParseAppleMusicUri(string? url, out Uri? uri) {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            var text = url.Trim();
            if (text.StartsWith("/", StringComparison.Ordinal)) {
                // Root-relative href as returned by the Apple Music web search page.
                text = "https://music.apple.com" + text;
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
            var host = parsed.Host;
            if (!host.Equals("music.apple.com", StringComparison.OrdinalIgnoreCase) &&
                !host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            uri = parsed;
            return true;
        }

        // Returns the decoded, human-readable slug right after "/<expectedSegment>/" (e.g. "song" or
        // "artist"), or null when the URL has no such segment, or the slug is empty, numeric or the
        // segment name itself.
        public static string? ExtractSlug(string? url, string expectedSegment) {
            if (string.IsNullOrWhiteSpace(expectedSegment)) return null;
            if (!TryParseAppleMusicUri(url, out var parsed) || parsed == null) return null;

            var segments = GetPathSegments(parsed);
            for (int i = 0; i < segments.Length - 1; i++) {
                if (!segments[i].Equals(expectedSegment, StringComparison.OrdinalIgnoreCase)) continue;
                var slug = NormalizeSlug(segments[i + 1]);
                return IsUsableSlug(slug, expectedSegment) ? slug : null;
            }
            return null;
        }

        // The song ID of an Apple Music track link: the ID after "/song/<slug>/<id>" or the "i" query
        // parameter of a track link on an album path ("/album/<slug>/<albumId>?i=<songId>").
        // The album ID in the path is never returned.
        public static long? ExtractSongId(string? url) {
            if (!TryParseAppleMusicUri(url, out var parsed) || parsed == null) return null;
            var segments = GetPathSegments(parsed);

            int songIndex = Array.FindIndex(segments, s => s.Equals("song", StringComparison.OrdinalIgnoreCase));
            if (songIndex >= 0) {
                for (int i = segments.Length - 1; i > songIndex; i--) {
                    if (TryParseId(segments[i], out long songId)) return songId;
                }
            }

            int albumIndex = Array.FindIndex(segments, s => s.Equals("album", StringComparison.OrdinalIgnoreCase));
            if (albumIndex >= 0) {
                if (TryParseId(GetQueryParameter(parsed, "i"), out long songId)) return songId;
            }
            return null;
        }

        public static long? ExtractArtistId(string? url) {
            if (!TryParseAppleMusicUri(url, out var parsed) || parsed == null) return null;
            var segments = GetPathSegments(parsed);

            int artistIndex = Array.FindIndex(segments, s => s.Equals("artist", StringComparison.OrdinalIgnoreCase));
            if (artistIndex < 0) return null;
            for (int i = segments.Length - 1; i > artistIndex; i--) {
                if (TryParseId(segments[i], out long artistId)) return artistId;
            }
            return null;
        }

        private static string[] GetPathSegments(Uri uri) {
            var raw = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var segments = new string[raw.Length];
            for (int i = 0; i < raw.Length; i++) {
                segments[i] = Uri.UnescapeDataString(raw[i]);
            }
            return segments;
        }

        private static string NormalizeSlug(string rawSlug) {
            if (string.IsNullOrWhiteSpace(rawSlug)) return string.Empty;
            var text = FormatCharRegex.Replace(Uri.UnescapeDataString(rawSlug), string.Empty);
            var buffer = new char[text.Length];
            int length = 0;
            foreach (char c in text) {
                if (char.IsControl(c)) continue;
                buffer[length++] = c == '-' ? ' ' : c;
            }
            return WhitespaceRegex.Replace(new string(buffer, 0, length), " ").Trim();
        }

        private static bool IsUsableSlug(string slug, string expectedSegment) {
            if (string.IsNullOrWhiteSpace(slug)) return false;
            if (slug.Equals(expectedSegment, StringComparison.OrdinalIgnoreCase)) return false;
            // Rejects purely numeric slugs (an ID in the slug slot); any name has at least one letter.
            foreach (char c in slug) {
                if (char.IsLetter(c)) return true;
            }
            return false;
        }

        private static bool TryParseId(string? value, out long id) {
            id = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (!long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long parsedId)) return false;
            if (parsedId <= 0) return false;
            id = parsedId;
            return true;
        }

        private static string? GetQueryParameter(Uri uri, string name) {
            var query = uri.Query;
            if (string.IsNullOrEmpty(query)) return null;
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
                int equalsIndex = pair.IndexOf('=');
                var key = equalsIndex >= 0 ? pair.Substring(0, equalsIndex) : pair;
                if (!Uri.UnescapeDataString(key).Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (equalsIndex < 0) return null;
                return Uri.UnescapeDataString(pair.Substring(equalsIndex + 1).Replace('+', ' '));
            }
            return null;
        }
    }

    internal sealed class AppleMusicCatalogNames {
        public string? TrackName { get; set; }
        public string? ArtistName { get; set; }
    }

    // Resolves an Apple Music song / artist ID against the US storefront with the public, unauthenticated
    // iTunes lookup API. Used when the Apple Music URL slug is localized as well (e.g. the KR storefront
    // links carry "첫사랑은-안녕히" / "잔나비" and only the IDs lead to the English names).
    internal static class AppleMusicCatalogLookup {
        private const string LookupUrl = "https://itunes.apple.com/lookup";
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

        public static async Task<AppleMusicCatalogNames?> LookupUsNames(long? songId, long? artistId, Logger? logger = null) {
            if (songId != null) {
                var names = await Lookup(songId.Value, "song", logger);
                if (names != null) return names;
            }
            if (artistId != null) {
                var names = await Lookup(artistId.Value, "musicArtist", logger);
                if (names != null) return names;
            }
            return null;
        }

        private static async Task<AppleMusicCatalogNames?> Lookup(long id, string entity, Logger? logger) {
            var url = $"{LookupUrl}?id={id.ToString(CultureInfo.InvariantCulture)}&country=us&entity={entity}";
            try {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                var response = await Constants.HttpClient.GetStringAsync(url, timeout.Token);
                using var document = JsonDocument.Parse(response);
                if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return null;

                foreach (var item in results.EnumerateArray()) {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var names = new AppleMusicCatalogNames {
                        TrackName = GetStringProperty(item, "trackName"),
                        ArtistName = GetStringProperty(item, "artistName")
                    };
                    if (names.TrackName != null || names.ArtistName != null) {
                        logger?.Log($"[iTunes] US storefront names for id {id}: track=\"{names.TrackName}\", artist=\"{names.ArtistName}\"");
                        return names;
                    }
                }
                return null;
            } catch (Exception ex) {
                logger?.Log($"[iTunes] Lookup failed for id {id}: {ex.Message}");
                return null;
            }
        }

        private static string? GetStringProperty(JsonElement element, string propertyName) {
            if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
            var value = prop.GetString();
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value!.Trim();
        }
    }
}
