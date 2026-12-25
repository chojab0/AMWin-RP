using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AMWin_RichPresence {
    // Text helpers shared by the Discord presence code. Discord measures Details / State /
    // LargeImageText in UTF-8 bytes (128) and button labels in UTF-8 bytes (32; the
    // DiscordRichPresence library's Button.Label setter only accepts 31), so everything here
    // works on runes and never splits a multi-byte character or a surrogate pair.
    internal static class DiscordText {
        public const int MaxFieldBytes = 128;          // Details, State, LargeImageText, SmallImageText
        public const int MaxButtonLabelBytes = 31;     // Discord documents 32 bytes; library Button.Label allows 31
        public const int MaxButtonUrlBytes = 512;
        public const int MaxButtonCount = 2;
        public const int MaxAssetKeyLength = 256;

        // Cuts text to at most maxBytes of UTF-8 without breaking a character in half.
        public static string TruncateUtf8(string? text, int maxBytes) {
            if (string.IsNullOrEmpty(text) || maxBytes <= 0) return string.Empty;
            var value = text!;
            if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;

            var builder = new StringBuilder();
            int used = 0;
            foreach (var rune in value.EnumerateRunes()) {
                int size = rune.Utf8SequenceLength;
                if (used + size > maxBytes) break;
                builder.Append(rune.ToString());
                used += size;
            }
            return builder.ToString().TrimEnd();
        }

        // Trims and clamps a Discord presence text field to 128 UTF-8 bytes.
        public static string ClampField(string? text, int maxBytes = MaxFieldBytes) {
            return TruncateUtf8((text ?? string.Empty).Trim(), maxBytes);
        }

        // Valid absolute http / https URL that fits Discord's 512 byte button URL limit.
        public static bool IsValidHttpUrl(string? url, out string normalized) {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(url)) return false;
            var text = url!.Trim();
            if (text.Length > MaxButtonUrlBytes || Encoding.UTF8.GetByteCount(text) > MaxButtonUrlBytes) return false;
            foreach (char c in text) {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (string.IsNullOrEmpty(uri.Host)) return false;
            normalized = text;
            return true;
        }

        // A Discord application (client) ID is a numeric snowflake: 17-20 digits today.
        public static bool TryNormalizeClientId(string? raw, out string clientId) {
            clientId = string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var text = raw!.Trim();
            if (text.Length < 17 || text.Length > 20) return false;
            foreach (char c in text) {
                if (c < '0' || c > '9') return false;
            }
            clientId = text;
            return true;
        }

        // Discord asset keys are uploaded image names (or https URLs). Anything with whitespace,
        // control characters, a non-http URI scheme or more than 256 characters is rejected so a
        // typo can never turn into a broken image key.
        public static string? SanitizeAssetKey(string? raw) {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var key = raw!.Trim();
            foreach (char c in key) {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return null;
            }
            if (key.Length > MaxAssetKeyLength || Encoding.UTF8.GetByteCount(key) > MaxAssetKeyLength) return null;
            if (key.IndexOf(':') >= 0) {
                return IsValidHttpUrl(key, out _) ? key : null;
            }
            return key;
        }

        // Appends " · addition" to existing text only when the result still fits in maxBytes of
        // UTF-8, so a lyric line is never truncated to make room for the counter.
        public static string AppendIfItFits(string? existing, string? addition, int maxBytes = MaxFieldBytes, string separator = " · ") {
            var baseText = existing ?? string.Empty;
            if (string.IsNullOrEmpty(addition)) return baseText;
            if (string.IsNullOrWhiteSpace(baseText)) return TruncateUtf8(addition, maxBytes);
            var combined = baseText + separator + addition;
            return Encoding.UTF8.GetByteCount(combined) <= maxBytes ? combined : baseText;
        }
    }

    internal sealed record DiscordButtonSpec(string Label, string Url) {
        // Stable key used by PresenceSnapshot to detect button (label / URL) changes.
        public static string BuildKey(IEnumerable<DiscordButtonSpec> buttons) {
            return string.Join("\n", buttons.Select(b => b.Label + "\u001F" + b.Url));
        }
    }

    internal static class DiscordButtons {
        // Builds at most two clickable Discord buttons:
        //   1. "Apple Music에서 듣기" -> current song's Apple Music URL
        //   2. "Sync에서 같이 듣기"   -> Sync URL (setting, default https://sync-player-olive.vercel.app)
        // When one of the two toggles is off, upstream's "View artist" button takes the free slot.
        // Invalid URLs or labels are dropped instead of being handed to DiscordRPC (which throws on
        // validation failures and would abort the whole presence update).
        public static List<DiscordButtonSpec> Build(
            bool showAppleMusicButton, string? appleMusicUrl,
            bool showSyncButton, string? syncUrl,
            string? artistUrl,
            string appleMusicLabel, string syncLabel, string artistLabel) {

            var buttons = new List<DiscordButtonSpec>();

            void TryAdd(string? label, string? url) {
                if (buttons.Count >= DiscordText.MaxButtonCount) return;
                if (!DiscordText.IsValidHttpUrl(url, out var cleanUrl)) return;
                var cleanLabel = DiscordText.TruncateUtf8((label ?? string.Empty).Trim(), DiscordText.MaxButtonLabelBytes).Trim();
                if (cleanLabel.Length == 0) return;
                buttons.Add(new DiscordButtonSpec(cleanLabel, cleanUrl));
            }

            if (showAppleMusicButton) TryAdd(appleMusicLabel, appleMusicUrl);
            if (showSyncButton) TryAdd(syncLabel, syncUrl);
            if (!showAppleMusicButton || !showSyncButton) TryAdd(artistLabel, artistUrl);

            return buttons;
        }
    }

    internal enum LyricDecorationStyle {
        None = 0,
        CornerBrackets = 1,   // 「 가사 」
        CurlyQuotes = 2,      // “가사”
        NotePrefix = 3,       // ♪ 가사
        NoteBoth = 4,         // ♪ 가사 ♪
    }

    internal static class LyricDecorator {
        public const int StyleCount = 5;

        public static LyricDecorationStyle FromIndex(int index) {
            return Enum.IsDefined(typeof(LyricDecorationStyle), index)
                ? (LyricDecorationStyle)index
                : LyricDecorationStyle.CornerBrackets;
        }

        // Wraps inner text with prefix / suffix, trimming the inner text (never the marks) to stay
        // inside maxBytes UTF-8 so the closing bracket / quote is kept.
        public static string WithAffixes(string? inner, string prefix, string suffix, int maxBytes = DiscordText.MaxFieldBytes) {
            var text = (inner ?? string.Empty).Trim();
            prefix ??= string.Empty;
            suffix ??= string.Empty;

            int prefixBytes = Encoding.UTF8.GetByteCount(prefix);
            int suffixBytes = Encoding.UTF8.GetByteCount(suffix);
            if (prefixBytes + suffixBytes > maxBytes) {
                suffix = string.Empty;
                suffixBytes = 0;
                if (prefixBytes > maxBytes) {
                    prefix = DiscordText.TruncateUtf8(prefix, maxBytes);
                    prefixBytes = Encoding.UTF8.GetByteCount(prefix);
                }
            }

            int innerBudget = maxBytes - prefixBytes - suffixBytes;
            var result = prefix + DiscordText.TruncateUtf8(text, innerBudget);
            if (suffix.Length > 0 && Encoding.UTF8.GetByteCount(result) + suffixBytes <= maxBytes) {
                result += suffix;
            }
            return result;
        }

        // Decorates a lyric that is shown on one line (second = "") or split onto two lines:
        // bracket / quote pairs put the opening mark on the first line and the closing mark on the
        // second line; "♪ 가사" puts the note on the first line only; "♪ 가사 ♪" closes on line two.
        public static (string First, string Second) Decorate(LyricDecorationStyle style, string? first, string? second, int maxBytes = DiscordText.MaxFieldBytes) {
            string line1 = (first ?? string.Empty).Trim();
            string line2 = (second ?? string.Empty).Trim();
            bool twoLines = line2.Length > 0;

            switch (style) {
                case LyricDecorationStyle.CornerBrackets:
                    return twoLines
                        ? (WithAffixes(line1, "「 ", string.Empty, maxBytes), WithAffixes(line2, string.Empty, " 」", maxBytes))
                        : (WithAffixes(line1, "「 ", " 」", maxBytes), string.Empty);
                case LyricDecorationStyle.CurlyQuotes:
                    return twoLines
                        ? (WithAffixes(line1, "“", string.Empty, maxBytes), WithAffixes(line2, string.Empty, "”", maxBytes))
                        : (WithAffixes(line1, "“", "”", maxBytes), string.Empty);
                case LyricDecorationStyle.NotePrefix:
                    return twoLines
                        ? (WithAffixes(line1, "♪ ", string.Empty, maxBytes), DiscordText.TruncateUtf8(line2, maxBytes))
                        : (WithAffixes(line1, "♪ ", string.Empty, maxBytes), string.Empty);
                case LyricDecorationStyle.NoteBoth:
                    return twoLines
                        ? (WithAffixes(line1, "♪ ", string.Empty, maxBytes), WithAffixes(line2, string.Empty, " ♪", maxBytes))
                        : (WithAffixes(line1, "♪ ", " ♪", maxBytes), string.Empty);
                default:
                    return twoLines
                        ? (DiscordText.TruncateUtf8(line1, maxBytes), DiscordText.TruncateUtf8(line2, maxBytes))
                        : (DiscordText.TruncateUtf8(line1, maxBytes), string.Empty);
            }
        }

        public static string DecorateSingle(LyricDecorationStyle style, string? text, int maxBytes = DiscordText.MaxFieldBytes) {
            return Decorate(style, text, string.Empty, maxBytes).First;
        }
    }

    // Frames for the intro / interlude wave. One frame lasts TicksPerFrame refreshes (6 s at the
    // 2 s refresh period) so the wave sends at most ~3 presence updates per 20 s, comfortably under
    // Discord's IPC limit of 5 updates / 20 s.
    internal static class InterludeWave {
        public const int TicksPerFrame = 3;
        private static readonly string[] Frames = {
            "♪ • • •",
            "♫ • •",
            "• ♪ • •",
            "• • ♫ •",
        };

        public static int FrameCount => Frames.Length;

        public static string FrameAt(int frameIndex) {
            if (frameIndex < 0) frameIndex = -frameIndex;
            return Frames[frameIndex % Frames.Length];
        }

        public static string FrameForTick(int tick) {
            if (tick < 0) tick = 0;
            return FrameAt((tick / TicksPerFrame) % Frames.Length);
        }
    }

    // Daily play statistics persisted as JSON in %LocalAppData%\AMWin-RichPresence\play_stats.json
    // and reset automatically at local midnight.
    internal sealed class DailyPlayStats {
        public string Date { get; set; } = string.Empty;   // local date, yyyy-MM-dd
        public int Count { get; set; }
        public string? LastTrack { get; set; }             // key of the last counted track
    }

    internal static class DailyPlayCounter {
        public static string DateKey(DateTime localNow) {
            return localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        // Clears the counter when the local date changed (midnight reset).
        public static bool RollDay(DailyPlayStats stats, DateTime localNow) {
            var today = DateKey(localNow);
            if (string.Equals(stats.Date, today, StringComparison.Ordinal)) return false;
            stats.Date = today;
            stats.Count = 0;
            stats.LastTrack = null;
            return true;
        }

        // Counts a track only when its identity differs from the last counted track. Repeats the
        // same track (pause / resume, refresh ticks, app restart with the song still playing) are
        // ignored. Returns true when the stats changed and should be saved.
        public static bool RegisterPlay(DailyPlayStats stats, string? trackKey, DateTime localNow) {
            bool changed = RollDay(stats, localNow);
            var key = (trackKey ?? string.Empty).Trim();
            if (key.Length == 0) return changed;
            if (!string.Equals(stats.LastTrack, key, StringComparison.Ordinal)) {
                stats.Count++;
                stats.LastTrack = key;
                changed = true;
            }
            return changed;
        }
    }

    internal static class DailyPlayStatsStore {
        public static string FilePath => Path.Combine(Constants.AppDataFolder, "play_stats.json");

        public static DailyPlayStats Load() {
            try {
                if (File.Exists(FilePath)) {
                    var json = File.ReadAllText(FilePath, Encoding.UTF8);
                    var stats = JsonSerializer.Deserialize<DailyPlayStats>(json);
                    if (stats != null) {
                        if (string.IsNullOrWhiteSpace(stats.Date)) stats.Date = string.Empty;
                        if (stats.Count < 0) stats.Count = 0;
                        return stats;
                    }
                }
            } catch {
                // unreadable or corrupt file: start fresh instead of crashing
            }
            return new DailyPlayStats();
        }

        public static bool Save(DailyPlayStats stats) {
            try {
                Directory.CreateDirectory(Constants.AppDataFolder);
                var json = JsonSerializer.Serialize(stats);
                File.WriteAllText(FilePath, json, Encoding.UTF8);
                return true;
            } catch {
                return false;
            }
        }
    }
}
