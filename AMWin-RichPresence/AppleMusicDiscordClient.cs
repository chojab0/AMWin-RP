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

    private string GetTrimmedArtistList(AppleMusicInfo amInfo) {
        if (amInfo.ArtistList?.Count > 1) {
            return $"{amInfo.ArtistList.First()}, Various Artists";
        } else {
            return amInfo.SongArtist; // TODO fix this so it always prevents string length violations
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
                    statusState = TrimString(songLyrics);
                    lyricInState = true;
                } else {
                    statusDisplay = StatusDisplayType.Details;
                }
                break;
        }

        // Discord draws LargeImageText as a third line under State. When the lyric line is already in
        // State, repeating it here shows the same line twice, so show the artist (album if missing) instead.
        var largeImageText = songLyrics ?? (showAlbumTitle ? songAlbum : "");
        if (lyricInState) {
            var artistName = amInfo.SongArtist?.Trim();
            largeImageText = string.IsNullOrEmpty(artistName)
                ? songAlbum.TrimEnd('\u0000')
                : songArtist.TrimEnd('\u0000');
        }

        try {
            var rp = new RichPresence() {
                Details = songName,
                State = statusState,
                Assets = new Assets() {
                    LargeImageKey = (showBigImage ? amInfo.CoverArtUrl : null) ?? Constants.DiscordAppleMusicImageKey ?? "",
                    LargeImageText = largeImageText,
                    SmallImageKey = "",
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

            if (amInfo.IsPaused) {
                rp.Assets.SmallImageKey = Constants.DiscordAppleMusicPauseImageKey ?? "";
            } else if (showSmallImage) {
                rp.Assets.SmallImageKey = ((!showBigImage || amInfo.CoverArtUrl == null) ? Constants.DiscordAppleMusicPlayImageKey : Constants.DiscordAppleMusicImageKey) ?? "";
            }

            // add timestamps, if they're there
            if (!amInfo.IsPaused && amInfo.PlaybackStart != null && amInfo.PlaybackEnd != null) {
                rp = rp.WithTimestamps(new Timestamps((DateTime)amInfo.PlaybackStart, (DateTime)amInfo.PlaybackEnd));
            }

            if (client == null) {
                logger?.Log($"Tried to set Discord RP, but no client");
            } else {
                client.SetPresence(rp);
                // the IPC pipe can be down while the client keeps retrying, e.g. Discord
                // restarting, or the pipe dropping along with a dock change
                var what = isConnected ? "Set" : "Queued (not connected to Discord)";
                logger?.Log($"{what} Discord RP:\n{amInfo}");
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
        client.OnReady += (_, _) => isConnected = true;
        client.OnConnectionFailed += (_, _) => isConnected = false;
        client.OnClose += (_, _) => isConnected = false;
        client.Initialize();
    }
    private void DeinitClient() {
        isConnected = false;
        if (client != null) {
            client.Deinitialize();
            client.Dispose();
            client = null;
        }
    }
}
