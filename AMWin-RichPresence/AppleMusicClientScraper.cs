using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Timers;

namespace AMWin_RichPresence {

    internal class AppleMusicInfo: IEquatable<AppleMusicInfo> {
        // the following fields are only valid if HasSong is true.
        // DateTimes are in UTC.
        public string SongName;
        public string SongSubTitle;
        public string SongAlbum;
        public string SongArtist;
        public bool IsPaused = true;
        public DateTime? PlaybackStart;
        public DateTime? PlaybackEnd;
        public int? SongDuration = null;
        public List<string>? ArtistList = null;
        public string? CoverArtUrl = null;
        public string? SongUrl = null;
        public string? ArtistUrl = null;
        public int? CurrentTime = null;
        public List<LyricLine>? SyncedLyrics = null;
        public bool LyricsSearched = false;

        public AppleMusicInfo(string songName, string songSubTitle, string songAlbum, string songArtist) {
            this.SongName = Sanitize(songName);
            this.SongSubTitle = Sanitize(songSubTitle);
            this.SongAlbum = Sanitize(songAlbum);
            this.SongArtist = Sanitize(songArtist);
        }

        private static string Sanitize(string s) {
            if (string.IsNullOrEmpty(s)) return s;
            // Remove common invisible/formatting characters used by Apple Music
            return Regex.Replace(s, @"[\u200B-\u200F\u202A-\u202E]", "").Trim();
        }

        public override string ToString() {
            var str = $"[AppleMusicInfo] {SongName} by {SongArtist} on {SongAlbum}";
            if (SongDuration != null) {
                str += $"\n| Duration:  {SongDuration} sec";
            }
            if (CoverArtUrl != null) {
                str += $"\n| Album art: {CoverArtUrl}";
            }
            return str;
        }
        public void Print() {
            Trace.WriteLine(ToString());
        }

        public bool Equals(AppleMusicInfo? other) {
            return other is not null && other!.SongName == SongName && other!.SongArtist == SongArtist && other!.SongSubTitle == SongSubTitle;
        }
        public override bool Equals(object? obj) => Equals(obj as AppleMusicInfo);
        public static bool operator == (AppleMusicInfo? a1, AppleMusicInfo? a2) {
            if (a1 is null && a2 is null) {
                return true;
            } else if (a1 is null || a2 is null) {
                return false;
            } else {
                return a1.Equals(a2);
            }
        }
        public static bool operator != (AppleMusicInfo? a1, AppleMusicInfo? a2) {
            return !(a1 == a2);
        }

        public override int GetHashCode() {
            return SongName.GetHashCode() ^ SongArtist.GetHashCode() ^ SongSubTitle.GetHashCode();
        }
    }

    internal class AppleMusicClientScraper {
        struct WebReqFailCounters {
            public int MaxFails = Constants.NumFailedSearchesBeforeAbandon;

            public int SongDuration = 0;
            public int AlbumArt = 0;
            public int ArtistList = 0;
            public int SongUrl = 0;
            public int ArtistUrl = 0;

            public WebReqFailCounters() { }
        };

        private static readonly Regex ComposerPerformerRegex = new Regex(@"By\s.*?\s\u2014", RegexOptions.Compiled);

        public delegate void RefreshHandler(AppleMusicInfo? newInfo);
        string? lastFmApiKey;
        Timer timer;
        RefreshHandler refreshHandler;
        AppleMusicInfo? currentSong;
        public bool composerAsArtist; // for classical music, treat composer (not performer) as artist
        Logger? logger;
        double? previousSongProgress;
        string appleMusicRegion;
        WebReqFailCounters webReqFails = new();
        LRCLibClient lrclibClient;

        public AppleMusicClientScraper(string? lastFmApiKey, int refreshPeriodInSec, bool composerAsArtist, string appleMusicRegion, RefreshHandler refreshHandler, Logger? logger = null) {
            this.refreshHandler = refreshHandler;
            this.logger = logger;
            this.lastFmApiKey = lastFmApiKey;
            this.composerAsArtist = composerAsArtist;
            this.appleMusicRegion = appleMusicRegion;
            this.lrclibClient = new LRCLibClient(logger);

            timer = new Timer(refreshPeriodInSec * 1000);
            timer.Elapsed += Refresh;
            Refresh(this, null);
            timer.Start();
        }

        ~AppleMusicClientScraper() {
            timer.Elapsed -= Refresh;
        }

        public void ChangeRegion(string region) {
            this.appleMusicRegion = region;
            Refresh(this, null);
        }

        public async void Refresh(object? source, ElapsedEventArgs? e) {
            try {
                await GetAppleMusicInfo();
            } catch (Exception ex) {
                logger?.Log($"Something went wrong while scraping: {ex}");
            }
            refreshHandler(currentSong);
        }

        public async Task GetAppleMusicInfo() {
            var amProcesses = Process.GetProcessesByName("AppleMusic");
            var processIds = amProcesses.Select(p => p.Id).ToList();
            foreach (var p in amProcesses) {
                p.Dispose();
            }
            if (processIds.Count == 0) {
                logger?.Log("Could not find an AppleMusic.exe process");
                currentSong = null;
                return;
            }

            // reads throw COMException 0x80040201 once Apple Music rebuilds its UI tree
            using var automation = new UIA3Automation();

            // find apple music windows
            var windows = new List<AutomationElement>();
            foreach (var processId in processIds) {
                windows.AddRange(Try(() => automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(processId))) ?? []);
            }

            // a display change (docking, undocking, sleep/wake) can drop the windows out of the UIA desktop tree 
            if (windows.Count == 0) {
                logger?.Log("No windows found on desktop, enumerating top-level windows instead");
                foreach (var hWnd in Win32.GetTopLevelWindows(processIds)) {
                    var window = Try(() => automation.FromHandle(hWnd));
                    if (window != null) {
                        windows.Add(window);
                    }
                }
            }

            // find an apple music window that we can extract information from
            AutomationElement? amSongPanel = null;
            var isMiniPlayer = false;
            foreach (var window in windows) {
                // TODO: can localisation change the window name of the Mini Player?
                if (Try(() => window.Name)?.Replace(" ", "") == "MiniPlayer") {
                    // preference the mini player because it always has timestamps visible
                    var miniPanel = Try(() => window.FindFirstDescendant(cf => cf.ByClassName("InputSiteWindowClass")));
                    if (miniPanel != null) {
                        (amSongPanel, isMiniPlayer) = (miniPanel, true);
                        break;
                    }
                } else {
                    amSongPanel ??= Try(() => window.FindFirstDescendant(cf => cf.ByAutomationId("TransportBar")));
                }
            }

            if (isMiniPlayer) {
                logger?.Log("Using Mini Player");
            }

            if (amSongPanel == null) {
                logger?.Log("Apple Music song panel is not initialised or missing");
                currentSong = null;
                return;
            }

            // ================================================
            //  Get song fields
            // ------------------------------------------------

            var songFieldsPanel = isMiniPlayer ? amSongPanel : amSongPanel.FindFirstChild("LCD");
            var songFields = songFieldsPanel?.FindAllChildren(cf => cf.ByAutomationId("myScrollViewer")) ?? [];

            // ================================================
            //  Check if there is a song playing
            // ------------------------------------------------

            // an active mini player must have a song 
            if (songFields.Length < 2 || (!isMiniPlayer && songFields.Length != 2)) {
                currentSong = null;
                return;
            }

            // ================================================
            //  Get song, artist and album names
            // ------------------------------------------------

            var songNameElement = songFields[0];
            var songAlbumArtistElement = songFields[1];


            // the upper rectangle is the song name; the bottom rectangle is the author/album
            // lower .Bottom = higher up on the screen (?)
            if (songNameElement.BoundingRectangle.Bottom > songAlbumArtistElement.BoundingRectangle.Bottom) {
                songNameElement = songFields[1];
                songAlbumArtistElement = songFields[0];
            }

            var songName = songNameElement.Name;
            var songAlbumArtist = songAlbumArtistElement.Name;

            // Apple Music draws long titles as a scrolling marquee and feeds the animation the same
            // title repeated several times so the loop has no seam. UI Automation exposes that
            // repeated string as the element name (e.g. "Title Title Title" for a 42-char title on
            // the full player), which broke both the Discord display and the lyrics lookup. Collapse
            // exact repeats of a real phrase in every window, not only the mini player.
            songName = DeduplicateRepeatedText(songName);
            songAlbumArtist = DeduplicateRepeatedText(songAlbumArtist);

            // the mini player duplicates the album/artist string by a power of two (when hovered over) to mimic an infinite scroll effect; that also applies to short strings
            if (isMiniPlayer) {
                songName = DeduplicatedString(songName) ?? songName;
                songAlbumArtist = DeduplicatedString(songAlbumArtist) ?? songAlbumArtist;
            }

            string songArtist = "";
            string songAlbum = "";
            string? songPerformer = null;

            // parse song string into album and artist
            try {
                var songInfo = ParseSongAlbumArtist(songAlbumArtist, composerAsArtist);
                songArtist = songInfo.Item1;
                songAlbum = songInfo.Item2;
                songPerformer = songInfo.Item3;
            } catch (Exception ex) {
                logger?.Log($"Could not parse '{songAlbumArtist}' into artist and album: {ex}");
            }

            // ================================================
            //  Initialise basic song data and web scraper
            // ------------------------------------------------

            var newSong = new AppleMusicInfo(songName, songAlbumArtist, songAlbum, songArtist);

            // only clear out the current song if song is new
            if (currentSong != newSong) {
                // keep the same album art if it's another song in the same album
                if (newSong.SongAlbum == currentSong?.SongAlbum && newSong.SongArtist == currentSong?.SongArtist) {
                    newSong.CoverArtUrl = currentSong.CoverArtUrl;
                }
                currentSong = newSong;
                webReqFails = new();
                previousSongProgress = null;
            }

            // when searching for song info, use the performer as the artist instead of composer
            var webScraper = new AppleMusicWebScraper(songName, songAlbum, songPerformer ?? songArtist, appleMusicRegion, logger, lastFmApiKey);

            // ================================================
            //  Get song playback status
            // ------------------------------------------------

            // check if the song is paused or not
            var playPauseButton = amSongPanel.FindFirstChild("TransportControl_PlayPauseStop");
            var songProgressSlider = (isMiniPlayer ? amSongPanel.FindFirstChild("Scrubber") : amSongPanel.FindFirstChild("LCD")?.FindFirstChild("LCDScrubber"))?.Patterns.RangeValue.Pattern;
            var songProgressPercent = songProgressSlider == null ? 0 : songProgressSlider.Value / songProgressSlider.Maximum;

            // grab playback status directly from Apple Music for English languages
            if (playPauseButton?.Name == "Play" || playPauseButton?.Name == "Pause") {
                currentSong.IsPaused = playPauseButton.Name == "Play";

            } else { // ... otherwise fallback to tracking song progress
                currentSong.IsPaused = previousSongProgress != null && songProgressPercent == previousSongProgress;
                previousSongProgress = songProgressPercent;
            }

            // ================================================
            //  Get song timestamps
            // ------------------------------------------------

            int? currentTime = null;
            int? remainingDuration = null;
                
            var currentTimeElement = songFieldsPanel?.FindFirstChild(cf => cf.ByAutomationId("CurrentTime"));
            var remainingDurationElement = songFieldsPanel?.FindFirstChild(cf => cf.ByAutomationId("Duration"));

            // use the Apple Music timestamps, if visible
            if (currentTimeElement != null && remainingDurationElement != null) {
                currentTime = ParseTimeString(currentTimeElement!.Name);
                remainingDuration = ParseTimeString(remainingDurationElement!.Name);

                currentSong.PlaybackStart = DateTime.UtcNow - new TimeSpan(0, 0, currentTime ?? 0);
                currentSong.PlaybackEnd = DateTime.UtcNow + new TimeSpan(0, 0, remainingDuration ?? 0);
            }

            // potentially slow HTTP request
            // wait up to 2s for the req to finish
            await Task.WhenAny(DoWebScrapes(webScraper, songProgressPercent), Task.Delay(2000));
        }


        private async Task DoWebScrapes(AppleMusicWebScraper webScraper, double songProgressPercent) {
            if (currentSong == null) {
                return;
            }

            // web query for song duration if we don't have it
            if (currentSong.SongDuration == null && webReqFails.SongDuration < webReqFails.MaxFails) {
                var result = await webScraper.GetSongDuration();
                if (result == null) {
                    webReqFails.SongDuration++;
                    if (webReqFails.SongDuration == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetSongDuration.");
                    }
                } else {
                    webReqFails.SongDuration = 0;
                }
                currentSong.SongDuration = ParseTimeString(result);
            }

            if (currentSong.SongDuration != null) {
                int currentTime = (int)(songProgressPercent * currentSong.SongDuration);
                int remainingDuration = (int)((1 - songProgressPercent) * currentSong.SongDuration);

                currentSong.CurrentTime = currentTime;
                currentSong.PlaybackStart = DateTime.UtcNow - new TimeSpan(0, 0, (int)currentTime);
                currentSong.PlaybackEnd = DateTime.UtcNow + new TimeSpan(0, 0, (int)remainingDuration);
            }

            // ================================================
            //  Get song cover art  
            // ------------------------------------------------

            if (currentSong.CoverArtUrl == null && webReqFails.AlbumArt<webReqFails.MaxFails) {
                var result = await webScraper.GetAlbumArtUrl();
                if (result == null) {
                    webReqFails.AlbumArt++;
                    if (webReqFails.AlbumArt == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetAlbumArt.");
                    }
                } else {
                    webReqFails.AlbumArt = 0;
                }
                currentSong.CoverArtUrl = result;
            }

            // ================================================
            //  Get song artists, as a list
            // ------------------------------------------------

            if (currentSong.ArtistList == null && webReqFails.ArtistList < webReqFails.MaxFails) {
                var result = await webScraper.GetArtistList();
                if (result.Count == 0) {
                    webReqFails.ArtistList++;
                    if (webReqFails.ArtistList == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetArtistList.");
                    }
                } else {
                    webReqFails.ArtistList = 0;
                }
                currentSong.ArtistList = result;
                if (currentSong.ArtistList.Count == 0) {
                    currentSong.ArtistList = null;
                }

            }

            // ================================================
            // Get music url
            // ------------------------------------------------

            if (currentSong.SongUrl == null && webReqFails.SongUrl < webReqFails.MaxFails) {
                var result = await webScraper.GetSongUrl();
                if (result == null) {
                    webReqFails.SongUrl++;
                    if (webReqFails.SongUrl == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetSongUrl.");
                    }
                } else {
                    webReqFails.SongUrl = 0;
                }
                currentSong.SongUrl = result;
            }

            // ================================================
            // Get artist url
            // ------------------------------------------------

            if (currentSong.ArtistUrl == null && webReqFails.ArtistUrl < webReqFails.MaxFails) {
                var result = await webScraper.GetArtistUrl();
                if (result == null) {
                    webReqFails.ArtistUrl++;
                    if (webReqFails.ArtistUrl == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetArtistUrl.");
                    }
                } else {
                    webReqFails.ArtistUrl = 0;
                }
                currentSong.ArtistUrl = result;
            }

            // ================================================
            // Get lyrics
            // ------------------------------------------------

            if (!currentSong.LyricsSearched && AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics) {
                currentSong.LyricsSearched = true;
                // The Apple Music URLs let the lookup retry with the English / romanized names when the
                // localized title / artist have no lyrics on LRCLIB or NetEase.
                var result = await lrclibClient.GetSyncedLyrics(currentSong.SongName, currentSong.SongArtist, currentSong.SongDuration, currentSong.SongUrl, currentSong.ArtistUrl);
                if (result != null) {
                    currentSong.SyncedLyrics = result.Lyrics;
                } else if ((currentSong.SongUrl == null && webReqFails.SongUrl < webReqFails.MaxFails)
                        || (currentSong.ArtistUrl == null && webReqFails.ArtistUrl < webReqFails.MaxFails)) {
                    // A URL is still being fetched (this lookup ran without it): let a later refresh
                    // retry the lookup once the URL is available.
                    currentSong.LyricsSearched = false;
                }
            }
        }

        // one stale window shouldn't abort the whole scrape
        private T? Try<T>(Func<T?> f) where T : class {
            try {
                return f();
            } catch (Exception ex) {
                logger?.Log($"Could not read Apple Music UI: {ex.Message}");
                return null;
            }
        }

        // e.g. parse "-1:30" to 90 seconds
        private static int? ParseTimeString(string? time) {

            if (string.IsNullOrWhiteSpace(time)) {
                return null;
            }

            // A valid time string should not be the song name (case-insensitive check for common time-like titles)
            // Most durations are less than an hour, and Apple Music format is usually M:SS or -M:SS
            if (!Regex.IsMatch(time, @"^-?\d{1,3}:\d{2}$")) {
                return null;
            }

            // remove leading "-"
            string cleanTime = time;
            if (cleanTime.Contains('-')) {
                cleanTime = cleanTime.Split('-')[1];
            }

            var parts = cleanTime.Split(':');
            if (parts.Length < 2) return null;

            if (int.TryParse(parts[0], out int min) && int.TryParse(parts[1], out int sec)) {
                return min * 60 + sec;
            }

            return null;
        }

        private static Tuple<string, string, string?> ParseSongAlbumArtist(string songAlbumArtist, bool composerAsArtist) {
            string songArtist;
            string songAlbum;
            string? songPerformer = null;

            // some classical songs add "By " before the composer's name
            var songComposerPerformer = ComposerPerformerRegex.Matches(songAlbumArtist);
            if (songComposerPerformer.Count > 0) {
                var songComposer = songAlbumArtist.Split(" \u2014 ")[0].Remove(0, 3);
                songPerformer = songAlbumArtist.Split(" \u2014 ")[1];
                songArtist = composerAsArtist ? songComposer : songPerformer;
                songAlbum = RemoveTrailingArtist(songAlbumArtist.Split(" \u2014 ")[2], songArtist);
            } else {
                // U+2014 is the emdash used by the Apple Music app, not the standard "-" character on the keyboard!
                var songSplit = songAlbumArtist.Split(" \u2014 ");
                if (songSplit.Length > 1) {
                    songArtist = songSplit[0];
                    songAlbum = RemoveTrailingArtist(songSplit[1], songArtist);
                } else { // no emdash, probably custom music
                    // TODO find a better way to handle this?
                    songArtist = songSplit[0];
                    songAlbum = songSplit[0];
                }
            }
            return new(songArtist, songAlbum, songPerformer);
        }

        // Apple Music's scrolling album line wraps around and can leave the artist name appended to
        // the album text ("Artist \u2014 Album Artist", upstream issues #200/#216/#235). Strip only that
        // duplicate tail: a self-titled album (album == artist) and titles that legitimately end in
        // the artist name ("The Best of Michael Bubl\u00e9") are left alone.
        private static readonly string[] AlbumTrailingConnectors = {
            "of", "to", "for", "with", "by", "from", "feat.", "ft.", "featuring", "vs.", "versus",
            "&", "and", "x", "\u00d7", "-", "\u2013", "\u2014", "the", "a", "an"
        };

        private static string RemoveTrailingArtist(string album, string artist) {
            if (string.IsNullOrWhiteSpace(album) || string.IsNullOrWhiteSpace(artist)) return album;
            var trimmedAlbum = album.Trim();
            var trimmedArtist = artist.Trim();
            var suffix = " " + trimmedArtist;
            // nothing left in front of the artist means the album is the artist (self-titled)
            if (trimmedAlbum.Length <= suffix.Length) return album;
            if (!trimmedAlbum.EndsWith(suffix, StringComparison.Ordinal)) return album;

            var head = trimmedAlbum.Substring(0, trimmedAlbum.Length - suffix.Length).TrimEnd();
            if (head.Length == 0) return album;

            var lastWord = head.Split(' ').LastOrDefault() ?? string.Empty;
            if (AlbumTrailingConnectors.Any(c => string.Equals(lastWord, c, StringComparison.OrdinalIgnoreCase))) return album;

            return head;
        }

        // A marquee unit has to be wide enough to be a real title phrase, so chant-like titles
        // ("Bye Bye", "Run Run Run", "La La La", "Na Na Na Na") are never collapsed.
        private const int MinRepeatedUnitWidth = 10;

        // Collapses a string that is the exact same phrase repeated 2+ times, either separated by
        // whitespace ("It's Beginning to Look a Lot like Christmas It's ... It's ...") or glued
        // together ("TitleTitle"). Returns the single copy, or the trimmed input when there is no repeat.
        internal static string DeduplicateRepeatedText(string text) {
            if (string.IsNullOrWhiteSpace(text)) return text;
            var trimmed = text.Trim();

            // whitespace-separated copies: unit + (whitespace + unit)+ must cover the whole string
            for (int unitLength = 1; unitLength * 2 < trimmed.Length; unitLength++) {
                if (char.IsWhiteSpace(trimmed[unitLength - 1]) || !char.IsWhiteSpace(trimmed[unitLength])) continue;
                var unit = trimmed.Substring(0, unitLength);
                if (GetDisplayColumnWidth(unit) < MinRepeatedUnitWidth) continue;
                if (IsFullWhitespaceSeparatedRepeat(trimmed, unit)) return unit;
            }

            // copies glued together without a separator
            for (int unitLength = 1; unitLength * 2 <= trimmed.Length; unitLength++) {
                if (trimmed.Length % unitLength != 0) continue;
                var unit = trimmed.Substring(0, unitLength);
                if (GetDisplayColumnWidth(unit) < MinRepeatedUnitWidth) continue;
                int copies = trimmed.Length / unitLength;
                bool allSame = true;
                for (int i = 1; i < copies && allSame; i++) {
                    allSame = string.CompareOrdinal(trimmed, i * unitLength, unit, 0, unitLength) == 0;
                }
                if (allSame) return unit;
            }

            return trimmed;
        }

        private static bool IsFullWhitespaceSeparatedRepeat(string text, string unit) {
            int pos = 0;
            int copies = 0;
            while (pos < text.Length) {
                if (pos > 0) {
                    int whitespaceStart = pos;
                    while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
                    if (pos == whitespaceStart) return false; // copies must be separated by whitespace
                }
                if (pos + unit.Length > text.Length) return false;
                if (string.CompareOrdinal(text, pos, unit, 0, unit.Length) != 0) return false;
                pos += unit.Length;
                copies++;
            }
            return copies >= 2;
        }

        // Hangul / CJK characters take two terminal columns and ASCII one (same measure the Discord
        // client uses), so 10 columns is roughly 5 Hangul syllables or 10 Latin letters.
        private static int GetDisplayColumnWidth(string text) {
            int width = 0;
            foreach (var rune in text.EnumerateRunes()) {
                if (Rune.IsWhiteSpace(rune)) { width += 1; continue; }
                int value = rune.Value;
                bool wide = (value >= 0x1100 && value <= 0x115F)     // Hangul Jamo
                    || (value >= 0x2E80 && value <= 0xA4CF)           // CJK radicals, kana, CJK unified ideographs
                    || (value >= 0xAC00 && value <= 0xD7A3)           // Hangul syllables
                    || (value >= 0xF900 && value <= 0xFAFF)           // CJK compatibility ideographs
                    || (value >= 0xFE30 && value <= 0xFE4F)           // CJK compatibility forms
                    || (value >= 0xFF00 && value <= 0xFF60)           // Fullwidth forms
                    || (value >= 0xFFE0 && value <= 0xFFE6)
                    || (value >= 0x1F000 && value <= 0x1FAFF);        // Emoji
                width += wide ? 2 : 1;
            }
            return width;
        }

        // if the string is duplicated (power-of-two copies from the mini player, separated by one character), halve it recursively
        private static string? DeduplicatedString(string s) {
            if (string.IsNullOrEmpty(s) || s.Length < 3) return null;
            string firstHalf = s.Substring(0, (s.Length + 1) / 2 - 1);
            string secondHalf = s.Substring((s.Length + 1) / 2);
            if (firstHalf == secondHalf) {
                return DeduplicatedString(firstHalf) ?? firstHalf;
            }
            return null;
        }
    }

    internal static class Win32 {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        // includes windows that got cloaked or parked off-screen by a display change
        public static List<IntPtr> GetTopLevelWindows(ICollection<int> processIds) {
            var hWnds = new List<IntPtr>();
            EnumWindows((hWnd, _) => {
                GetWindowThreadProcessId(hWnd, out var processId);
                // cloaked windows still report as visible, so this only drops helper windows
                if (processIds.Contains((int)processId) && IsWindowVisible(hWnd)) {
                    hWnds.Add(hWnd);
                }
                return true;
            }, IntPtr.Zero);
            return hWnds;
        }
    }
}
