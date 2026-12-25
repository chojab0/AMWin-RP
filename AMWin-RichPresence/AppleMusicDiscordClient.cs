using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using AMWin_RichPresence;
using DiscordRPC;
using Localisation = AMWin_RichPresence.Properties.Localisation;

internal class AppleMusicDiscordClient {
    public enum RPStatusDisplayOptions {
        Artist = 0, AppleMusic = 1, SongName = 2, Lyrics = 3
     }

    public static RPStatusDisplayOptions StatusDisplayOptionFromIndex(int i) {
        return (RPStatusDisplayOptions)i;
    }

    public RPStatusDisplayOptions statusDisplayOptions;
    DiscordRpcClient? client;
    string discordClientID;
    bool enabled = false;
    Logger? logger;
    int maxStringLength = 127;
    string? songLyrics = null;
    volatile bool isConnected = false;
    DiscordClientType preferredClient;
    // Snapshot of the presence payload last actually sent to Discord while connected.
    // null means "nothing sent yet" and forces the next SetPresence call to go through.
    PresenceSnapshot? lastSentPresence = null;

    public AppleMusicDiscordClient(
        string discordClientID,
        bool enabled = true,
        RPStatusDisplayOptions statusDisplayOptions = RPStatusDisplayOptions.Artist,
        Logger? logger = null,
        DiscordClientType preferredClient = DiscordClientType.Auto
    ) {
        this.discordClientID = discordClientID;
        this.enabled = enabled;
        this.statusDisplayOptions = statusDisplayOptions;
        this.logger = logger;
        this.preferredClient = preferredClient;

        if (enabled) {
            InitClient();
        }
    }

    private string TrimString(string str, uint maxLength = 127) {
        return str.Length > maxStringLength ? str.Substring(0, maxStringLength - 1) : str;
    }

    // Discord draws State and LargeImageText as one line each, and the compact profile card cuts a
    // line off past roughly this width. Hangul / CJK characters take two columns and ASCII one:
    // "오월 하늘엔 휘파람이 분대요" is 12 Hangul (24) + 3 spaces = 27 columns and fits on one line.
    private const int MaxSingleLineLyricWidth = 30;

    private static int GetCharDisplayWidth(Rune rune) {
        if (Rune.IsWhiteSpace(rune)) return 1;
        int value = rune.Value;
        bool wide = (value >= 0x1100 && value <= 0x115F)     // Hangul Jamo
            || (value >= 0x2E80 && value <= 0xA4CF)           // CJK radicals, kana, CJK unified ideographs
            || (value >= 0xAC00 && value <= 0xD7A3)           // Hangul syllables
            || (value >= 0xF900 && value <= 0xFAFF)           // CJK compatibility ideographs
            || (value >= 0xFE30 && value <= 0xFE4F)           // CJK compatibility forms
            || (value >= 0xFF00 && value <= 0xFF60)           // Fullwidth forms
            || (value >= 0xFFE0 && value <= 0xFFE6)
            || (value >= 0x1F000 && value <= 0x1FAFF);        // Emoji
        return wide ? 2 : 1;
    }

    private static int GetDisplayWidth(string text) {
        int width = 0;
        foreach (var rune in text.EnumerateRunes()) width += GetCharDisplayWidth(rune);
        return width;
    }

    // Splits a lyric line that is too wide for one Discord line into two lines. The break is placed at a
    // space near the visual midpoint that keeps the first line within one line width (or at a character
    // boundary when the line has no space). Lines that already fit are returned unchanged as the first part.
    private static (string First, string Second) SplitLyricLine(string lyric, int maxWidth) {
        int totalWidth = GetDisplayWidth(lyric);
        if (totalWidth <= maxWidth) return (lyric, string.Empty);

        double half = totalWidth / 2.0;
        int bestSpace = -1;
        int fallbackSpace = -1;
        double bestDelta = double.MaxValue;
        double fallbackDelta = double.MaxValue;
        int charIndex = 0;
        int widthBefore = 0;
        foreach (var rune in lyric.EnumerateRunes()) {
            int runeLength = rune.Utf16SequenceLength;
            if (Rune.IsWhiteSpace(rune) && charIndex > 0 && charIndex + runeLength < lyric.Length) {
                double delta = Math.Abs(widthBefore - half);
                if (widthBefore <= maxWidth && delta < bestDelta) {
                    bestDelta = delta;
                    bestSpace = charIndex;
                }
                if (delta < fallbackDelta) {
                    fallbackDelta = delta;
                    fallbackSpace = charIndex;
                }
            }
            widthBefore += GetCharDisplayWidth(rune);
            charIndex += runeLength;
        }

        if (bestSpace < 0) bestSpace = fallbackSpace;

        string first, second;
        if (bestSpace > 0) {
            first = lyric.Substring(0, bestSpace).TrimEnd();
            second = lyric.Substring(bestSpace).TrimStart();
        } else {
            // no space to break at: split at the character boundary closest to the midpoint
            int splitIndex = 0;
            int width = 0;
            int index = 0;
            foreach (var rune in lyric.EnumerateRunes()) {
                int runeWidth = GetCharDisplayWidth(rune);
                if (index > 0 && width + runeWidth > half) break;
                width += runeWidth;
                index += rune.Utf16SequenceLength;
                splitIndex = index;
            }
            if (splitIndex <= 0 || splitIndex >= lyric.Length) return (lyric, string.Empty);
            first = lyric.Substring(0, splitIndex).Trim();
            second = lyric.Substring(splitIndex).Trim();
        }

        if (first.Length == 0 || second.Length == 0) return (lyric, string.Empty);
        return (first, second);
    }

    private string GetTrimmedArtistList(AppleMusicInfo amInfo) {
        if (amInfo.ArtistList?.Count > 1) {
            return $"{amInfo.ArtistList.First()}, Various Artists";
        } else {
            return amInfo.SongArtist; // TODO fix this so it always prevents string length violations
        }
    }

    // The fields of the RichPresence payload that matter for change detection. Discord's IPC rate
    // limit (~5 updates / 20s) is easily spent by App.xaml.cs calling SetPresence every 2s tick,
    // so an identical payload is suppressed and only real changes reach Discord.
    private sealed record PresenceSnapshot {
        public string? Details { get; init; }
        public string? State { get; init; }
        public string? LargeImageKey { get; init; }
        public string? LargeImageText { get; init; }
        public string? SmallImageKey { get; init; }
        public StatusDisplayType StatusDisplay { get; init; }
        public bool IsPaused { get; init; }
        public int ButtonCount { get; init; }
        public string? SongUrl { get; init; }
        public string? ArtistUrl { get; init; }
        public DateTime? PlaybackStart { get; init; }
        public DateTime? PlaybackEnd { get; init; }

        // UIA scraping reports the playback position with 1-2s of jitter between ticks, so timestamps
        // within this tolerance count as unchanged; a real seek moves them far more than 2.5s.
        private const double TimestampToleranceSeconds = 2.5;

        private static bool TimestampsMatch(DateTime? a, DateTime? b) {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            return Math.Abs((a.Value - b.Value).TotalSeconds) <= TimestampToleranceSeconds;
        }

        public bool Matches(PresenceSnapshot other) {
            return Details == other.Details
                && State == other.State
                && LargeImageKey == other.LargeImageKey
                && LargeImageText == other.LargeImageText
                && SmallImageKey == other.SmallImageKey
                && StatusDisplay == other.StatusDisplay
                && IsPaused == other.IsPaused
                && ButtonCount == other.ButtonCount
                && SongUrl == other.SongUrl
                && ArtistUrl == other.ArtistUrl
                && TimestampsMatch(PlaybackStart, other.PlaybackStart)
                && TimestampsMatch(PlaybackEnd, other.PlaybackEnd);
        }
    }

    public void SetPresence(AppleMusicInfo amInfo, bool showSmallImage, bool showBigImage, bool showAlbumTitle) {
        if (!enabled) {
            return;
        }

        var songName = TrimString(amInfo.SongName);
        var songSubtitle = amInfo.SongSubTitle.Length > maxStringLength ? amInfo.SongSubTitle.Replace(amInfo.SongArtist, GetTrimmedArtistList(amInfo)) : amInfo.SongSubTitle;
        var songArtist = amInfo.SongArtist.Length > maxStringLength ? GetTrimmedArtistList(amInfo) : amInfo.SongArtist;
        var songAlbum = TrimString(amInfo.SongAlbum);

        // hack to show 1-character song names
        while (songName.Length < 2) {
            songName += "\u0000";
        }
        //
        // hack to show 1-character album names
        while (songAlbum.Length < 2) {
            songAlbum += "\u0000";
        }

        // hack to show 1-character artist names
        while (songArtist.Length < 2) {
            songArtist += "\u0000";
        }

        if (ASCIIEncoding.Unicode.GetByteCount(songArtist) > 128) {
            // TODO fix this to account for multibyte unicode characters
            songArtist = songArtist.Substring(0, 60) + "...";
        }
        // update lyrics
        if (AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics && amInfo.SyncedLyrics != null) {
            var currentTime = amInfo.CurrentTime != null ? TimeSpan.FromSeconds((int)amInfo.CurrentTime) : (DateTime.UtcNow - (amInfo.PlaybackStart ?? DateTime.UtcNow));
            // positive offset looks up the lyric line ahead of the playback position so that line is shown earlier
            var syncOffset = Math.Clamp(AMWin_RichPresence.Properties.Settings.Default.LyricSyncOffset, Constants.MinLyricSyncOffset, Constants.MaxLyricSyncOffset);
            currentTime += TimeSpan.FromSeconds(syncOffset);
            songLyrics = LRCLibClient.GetCurrentLyric(amInfo.SyncedLyrics, currentTime);
        } else {
            songLyrics = null;
        }

        // pick the subtitle format to show
        var statusDisplay = StatusDisplayType.Details;
        var statusState = songArtist;
        var lyricInState = false;
        switch (statusDisplayOptions) {
            case RPStatusDisplayOptions.Artist:
                statusDisplay = StatusDisplayType.State;
                break;
            case RPStatusDisplayOptions.AppleMusic:
                statusDisplay = StatusDisplayType.Name;
                break;
            case RPStatusDisplayOptions.SongName:
                statusDisplay = StatusDisplayType.Details;
                break;
            case RPStatusDisplayOptions.Lyrics:
                // Discord shows the field picked by StatusDisplayType as the status line ("Listening to <field>").
                // Put the current lyric line in State so it becomes the status line, with the song name in Details below it.
                // Without a lyric line to show (lyrics off, no synced lyrics, or an instrumental break) fall back to the song name.
                if (!string.IsNullOrWhiteSpace(songLyrics)) {
                    statusDisplay = StatusDisplayType.State;
                    statusState = TrimString(songLyrics.Trim());
                    lyricInState = true;
                } else {
                    statusDisplay = StatusDisplayType.Details;
                }
                break;
        }

        // Discord draws LargeImageText as a third line under State. When the lyric line is already in
        // State, repeating it here shows the same line twice, so a short line shows the artist (album if
        // missing) here; a line too wide for one Discord line is wrapped onto this third line instead.
        var largeImageText = songLyrics ?? (showAlbumTitle ? songAlbum : "");
        if (lyricInState) {
            var (firstHalf, secondHalf) = SplitLyricLine(songLyrics!.Trim(), MaxSingleLineLyricWidth);
            if (secondHalf.Length > 0) {
                statusState = TrimString(firstHalf);
                largeImageText = TrimString(secondHalf);
            } else {
                var artistName = amInfo.SongArtist?.Trim();
                largeImageText = string.IsNullOrEmpty(artistName)
                    ? songAlbum.TrimEnd('\u0000')
                    : songArtist.TrimEnd('\u0000');
            }
        }

        try {
            var largeImageKey = (showBigImage ? amInfo.CoverArtUrl : null) ?? Constants.DiscordAppleMusicImageKey ?? "";
            var smallImageKey = "";
            if (amInfo.IsPaused) {
                smallImageKey = Constants.DiscordAppleMusicPauseImageKey ?? "";
            } else if (showSmallImage) {
                smallImageKey = ((!showBigImage || amInfo.CoverArtUrl == null) ? Constants.DiscordAppleMusicPlayImageKey : Constants.DiscordAppleMusicImageKey) ?? "";
            }

            // add timestamps, if they're there
            DateTime? playbackStart = null;
            DateTime? playbackEnd = null;
            if (!amInfo.IsPaused && amInfo.PlaybackStart != null && amInfo.PlaybackEnd != null) {
                playbackStart = amInfo.PlaybackStart;
                playbackEnd = amInfo.PlaybackEnd;
            }

            // App.xaml.cs calls SetPresence every RefreshPeriod (2s). Discord's IPC allows only a
            // handful of updates per 20s, so resending an identical payload would burn that budget
            // on duplicate ticks and delay real lyric transitions. Compare with the last snapshot
            // actually handed to Discord and skip the call when nothing changed.
            var snapshot = new PresenceSnapshot {
                Details = songName,
                State = statusState,
                LargeImageKey = largeImageKey,
                LargeImageText = largeImageText,
                SmallImageKey = smallImageKey,
                StatusDisplay = statusDisplay,
                IsPaused = amInfo.IsPaused,
                ButtonCount = (amInfo.SongUrl != null ? 1 : 0) + (amInfo.ArtistUrl != null ? 1 : 0),
                SongUrl = amInfo.SongUrl,
                ArtistUrl = amInfo.ArtistUrl,
                PlaybackStart = playbackStart,
                PlaybackEnd = playbackEnd,
            };

            var previous = lastSentPresence;
            if (client == null) {
                logger?.Log($"Tried to set Discord RP, but no client");
            } else if (isConnected && previous != null && previous.Matches(snapshot)) {
                // Unchanged since the last send: skip SetPresence and don't spam the log.
                return;
            } else {
                var rp = new RichPresence() {
                    Details = songName,
                    State = statusState,
                    Assets = new Assets() {
                        LargeImageKey = largeImageKey,
                        LargeImageText = largeImageText,
                        SmallImageKey = smallImageKey,
                        SmallImageText = ""
                    },
                    Type = ActivityType.Listening,
                    StatusDisplay = statusDisplay,
                };

                var buttons = new List<Button>();

                if (amInfo.SongUrl != null) {
                    buttons.Add(new Button() {
                        Label = Localisation.DiscordButton_ListenOnAppleMusic,
                        Url = amInfo.SongUrl
                    });
                }

                if (amInfo.ArtistUrl != null) {
                    buttons.Add(new Button() {
                        Label = Localisation.DiscordButton_ViewArtist,
                        Url = amInfo.ArtistUrl
                    });
                }

                if (buttons.Count > 0) {
                    rp.Buttons = buttons.ToArray();
                }

                if (playbackStart != null && playbackEnd != null) {
                    rp = rp.WithTimestamps(new Timestamps(playbackStart.Value, playbackEnd.Value));
                }

                client.SetPresence(rp);
                // the IPC pipe can be down while the client keeps retrying, e.g. Discord
                // restarting, or the pipe dropping along with a dock change
                var what = isConnected ? "Set" : "Queued (not connected to Discord)";
                logger?.Log($"{what} Discord RP:\n{amInfo}");
                // Only remember it as sent while connected; a queued presence must be sent again.
                if (isConnected) {
                    lastSentPresence = snapshot;
                }
            }

            } catch (Exception ex) {
                logger?.Log($"Couldn't set Discord RP:\n{ex}");
            }

    }
    public void Enable() {
        if (enabled) {
            return;
        }
        enabled = true;
        InitClient();
    }
    public void Disable() {
        if (!enabled) {
            return;
        }
        enabled = false;
        client?.ClearPresence();
        DeinitClient();
    }
    public void SetPreferredClient(DiscordClientType newClient) {
        if (preferredClient == newClient) {
            return;
        }
        preferredClient = newClient;

        if (enabled) {
            client?.ClearPresence();
            DeinitClient();
            InitClient();
        }
    }
    private void InitClient() {
        int pipe = -1;
        if (preferredClient != DiscordClientType.Auto) {
            var resolved = DiscordPipeFinder.FindPipeForClient(preferredClient, logger);
            if (resolved != null) {
                pipe = resolved.Value;
            }
        }
        client = new DiscordRpcClient(discordClientID, pipe: pipe, logger: logger);
        // Any connect/disconnect invalidates the snapshot so a reconnect always sends a fresh presence.
        client.OnReady += (_, _) => {
            isConnected = true;
            lastSentPresence = null;
        };
        client.OnConnectionFailed += (_, _) => {
            isConnected = false;
            lastSentPresence = null;
        };
        client.OnClose += (_, _) => {
            isConnected = false;
            lastSentPresence = null;
        };
        client.Initialize();
    }
    private void DeinitClient() {
        isConnected = false;
        lastSentPresence = null;
        if (client != null) {
            client.Deinitialize();
            client.Dispose();
            client = null;
        }
    }
}
