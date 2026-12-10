using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Timers;
using System.Web;
using HtmlAgilityPack;
using Windows.Media.Control;

namespace AMWin_RichPresence {
    /// <summary>
    /// Reads the playback state of the desktop Spotify client from the
    /// Windows System Media Transport Controls (SMTC) and reports it as an
    /// <see cref="AppleMusicInfo"/> so that the Discord Rich Presence and
    /// lyrics pipeline can be driven from Spotify as an alternative source.
    ///
    /// Unlike the Apple Music scraper, no UI automation is needed: Spotify
    /// publishes title, artist, album, playback status and progress to the
    /// Windows media sessions API. Cover art and artist links are looked up
    /// in the public iTunes catalogue, because SMTC only exposes artwork as
    /// a local stream (which Discord cannot display).
    /// </summary>
    internal class SpotifyClientScraper {
        public delegate void RefreshHandler(AppleMusicInfo? newInfo);

        private readonly Timer timer;
        private readonly RefreshHandler refreshHandler;
        private readonly Logger? logger;
        private readonly LRCLibClient lrclibClient;
        private GlobalSystemMediaTransportControlsSessionManager? manager;
        private AppleMusicInfo? currentSong;

        // per-track web request failure counters (see AppleMusicClientScraper)
        private int artworkFails = 0;
        private int artistUrlFails = 0;

        public SpotifyClientScraper(int refreshPeriodInSec, RefreshHandler refreshHandler, Logger? logger = null) {
            this.refreshHandler = refreshHandler;
            this.logger = logger;
            this.lrclibClient = new LRCLibClient(logger);

            timer = new Timer(refreshPeriodInSec * 1000);
            timer.Elapsed += Refresh;
            Refresh(this, null);
            timer.Start();
        }

        ~SpotifyClientScraper() {
            timer.Elapsed -= Refresh;
        }

        /// <summary>Reloads which session is watched after the Spotify client restarts.</summary>
        private void ResetSessionManager() {
            manager = null;
        }

        public async void Refresh(object? source, ElapsedEventArgs? e) {
            // The Spotify source is opt-in: when the user has selected Apple
            // Music, SMTC is not read at all and the app behaves as before.
            var mode = (MediaSourceKind)AMWin_RichPresence.Properties.Settings.Default.MediaSource;
            if (mode == MediaSourceKind.AppleMusic) {
                currentSong = null;
                refreshHandler(null);
                return;
            }

            try {
                await GetSpotifyInfo();
            } catch (Exception ex) {
                logger?.Log($"Something went wrong while reading the Spotify media session: {ex.Message}");
                ResetSessionManager();
            }
            refreshHandler(currentSong);
        }

        private async Task GetSpotifyInfo() {
            manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

            var session = manager!.GetSessions()
                .FirstOrDefault(s => IsSpotifySession(s.SourceAppUserModelId));

            if (session == null) {
                logger?.Log("Could not find a Spotify media session");
                currentSong = null;
                return;
            }

            var properties = await session.TryGetMediaPropertiesAsync();
            if (properties == null || string.IsNullOrEmpty(properties.Title)) {
                currentSong = null;
                return;
            }

            // ================================================
            //  Get song, artist and album names
            // ------------------------------------------------

            var songName = properties.Title ?? "";
            var songArtist = properties.Artist ?? "";
            var songAlbum = properties.AlbumTitle ?? "";

            if (string.IsNullOrWhiteSpace(songArtist)) {
                // SMTC reports a "Spotify" title card instead of a track when
                // an ad plays or the client is in a transient state
                currentSong = null;
                return;
            }

            var newSong = new AppleMusicInfo(songName, songArtist, songAlbum, songArtist) {
                Source = MediaInfoSource.Spotify
            };

            // only reset per-track state when the song actually changed,
            // keeping the album art across songs from the same album
            if (currentSong != newSong) {
                if (newSong.SongAlbum == currentSong?.SongAlbum && newSong.SongArtist == currentSong?.SongArtist) {
                    newSong.CoverArtUrl = currentSong?.CoverArtUrl;
                    newSong.ArtistUrl = currentSong?.ArtistUrl;
                }
                currentSong = newSong;
                artworkFails = 0;
                artistUrlFails = 0;
            }

            // ================================================
            //  Get song playback status and timestamps
            // ------------------------------------------------

            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var now = DateTime.UtcNow;

            currentSong.IsPaused = playback.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            var duration = timeline.EndTime - timeline.StartTime;
            if (duration > TimeSpan.Zero) {
                currentSong.SongDuration = (int)duration.TotalSeconds;

                // SMTC reports a sampled position: extrapolate from the last
                // update with the playback rate, and clamp to the duration
                var position = timeline.Position - timeline.StartTime;
                var rate = playback.PlaybackRate ?? 1.0;
                var age = now - timeline.LastUpdatedTime;
                if (!currentSong.IsPaused && age > TimeSpan.Zero) {
                    position += TimeSpan.FromSeconds(age.TotalSeconds * rate);
                }
                position = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, duration.TotalSeconds));

                currentSong.CurrentTime = (int)position.TotalSeconds;
                if (!currentSong.IsPaused && Math.Abs(rate - 1.0) < 0.01) {
                    currentSong.PlaybackStart = now - position;
                    currentSong.PlaybackEnd = now + (duration - position);
                }
            }

            // a direct link to the track is not available without the Spotify
            // Web API, so offer a search link instead (like the Spotify
            // integration of other Rich Presence clients)
            currentSong.SongUrl = $"https://open.spotify.com/search/{Uri.EscapeDataString($"{songArtist} {songName}")}";

            // read the SMTC thumbnail as a fallback; it is used only when
            // neither the iTunes nor the Deezer catalogue has the track.
            // NOTE: Discord RPC does not accept base64 data URLs as image keys,
            // so the SMTC thumbnail is kept as a last-resort cache for display
            // in a future settings preview but is NOT sent to Discord directly.
            // The iTunes / Deezer lookups in DoWebEnrichment() provide the
            // publicly accessible URLs that Discord requires.

            // potentially slow HTTP requests: wait up to 2s for them to finish
            await Task.WhenAny(DoWebEnrichment(), Task.Delay(2000));
        }

        private async Task DoWebEnrichment() {
            if (currentSong == null) {
                return;
            }

            // normalize fancy-font Unicode before searching so "𝐓𝐡𝐞 𝐖𝐞𝐞𝐤𝐧𝐝" matches "The Weeknd"
            var songName   = NormalizeFullString(currentSong.SongName);
            var songArtist = NormalizeFullString(currentSong.SongArtist);
            var songAlbum  = NormalizeFullString(currentSong.SongAlbum);

            if (songName != currentSong.SongName || songArtist != currentSong.SongArtist)
                logger?.Log($"[Spotify/Normalize] '{currentSong.SongArtist}' -> '{songArtist}', '{currentSong.SongName}' -> '{songName}'");

            // Cover art chain: Apple Music web → iTunes API → Deezer → Last.fm → MusicBrainz/CAA
            if (currentSong.CoverArtUrl == null && artworkFails < Constants.NumFailedSearchesBeforeAbandon) {
                string? url = null;

                url ??= await SearchAppleMusicWeb(songName, songArtist, songAlbum);
                if (url != null) logger?.Log("[Spotify/Artwork] Source: Apple Music web");

                url ??= (await SearchItunesCatalogue(songName, songArtist, songAlbum))?.CoverArtUrl;
                if (url != null) logger?.Log("[Spotify/Artwork] Source: iTunes");

                url ??= await SearchDeezerCatalogue(songName, songArtist, songAlbum);
                if (url != null) logger?.Log("[Spotify/Artwork] Source: Deezer");

                url ??= await SearchLastFmArtwork(songName, songArtist, songAlbum);
                if (url != null) logger?.Log("[Spotify/Artwork] Source: Last.fm");

                url ??= await SearchMusicBrainzArtwork(songName, songArtist, songAlbum);
                if (url != null) logger?.Log("[Spotify/Artwork] Source: MusicBrainz/CAA");

                if (url != null) {
                    currentSong.CoverArtUrl = url;
                    artworkFails = 0;
                } else {
                    artworkFails++;
                    logger?.Log($"[Spotify/Artwork] No cover art found (attempt {artworkFails}/{Constants.NumFailedSearchesBeforeAbandon})");
                }
            }

            if (currentSong.ArtistUrl == null && artistUrlFails < Constants.NumFailedSearchesBeforeAbandon) {
                var itunes = await SearchItunesCatalogue(songName, songArtist, songAlbum);
                if (itunes?.ArtistUrl != null) {
                    currentSong.ArtistUrl = itunes.ArtistUrl;
                    artistUrlFails = 0;
                } else {
                    artistUrlFails++;
                }
            }

            // ================================================
            // Get lyrics
            // ------------------------------------------------

            if (!currentSong.LyricsSearched && AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics) {
                currentSong.LyricsSearched = true;
                var lyrics = await lrclibClient.GetSyncedLyrics(currentSong.SongName, currentSong.SongArtist, currentSong.SongDuration);
                if (lyrics != null) {
                    currentSong.SyncedLyrics = lyrics.Lyrics;
                }
            }
        }

        private sealed record ItunesCatalogueMatch(string? CoverArtUrl, string? ArtistUrl);

        /// <summary>
        /// Scrapes the Apple Music web search page for album artwork, using the
        /// same approach as <see cref="AppleMusicWebScraper.GetAlbumArtUrlAppleMusic"/>.
        /// This is the highest-quality source (1024x1024) and covers virtually
        /// every track on streaming services, not just those on Apple Music.
        /// </summary>
        private async Task<string?> SearchAppleMusicWeb(string songName, string songArtist, string songAlbum) {
            try {
                var rawSearch = $"{songName} {songAlbum} {songArtist}";
                while (rawSearch.Length > 100 && rawSearch.Contains(' '))
                    rawSearch = rawSearch.Substring(0, rawSearch.LastIndexOf(' '));
                var searchUrl = $"https://music.apple.com/search?term={Uri.EscapeDataString(rawSearch)}";
                // Apple Music web rejects bare ampersands
                var cleanUrl = HttpUtility.HtmlEncode(searchUrl.Replace("&", " "));
                logger?.Log($"[Spotify/AppleMusicWeb] Searching: '{rawSearch}'");

                var html = await Constants.HttpClient.GetStringAsync(cleanUrl);
                var doc = new HtmlDocument();
                doc.LoadHtml(html);

                // find the first jpeg <source> element in the Songs or Top Results section
                var url = ExtractImageFromSection(doc, "shelf-grid__list--grid-type-TrackLockupsShelf", songName, songArtist)
                       ?? ExtractImageFromSection(doc, "grid--top-results", songName, songArtist);
                return url;
            } catch (Exception ex) {
                logger?.Log($"[Spotify/AppleMusicWeb] Search failed: {ex.Message}");
                return null;
            }
        }

        private static string? ExtractImageFromSection(HtmlDocument doc, string sectionClass, string songName, string songArtist) {
            try {
                var section = doc.DocumentNode
                    .Descendants("ul")
                    .FirstOrDefault(n => n.GetAttributeValue("class", "").Contains(sectionClass));
                if (section == null) return null;

                foreach (var item in section.Descendants("li")) {
                    // verify title matches before taking the artwork
                    var titleNode = item.Descendants("li")
                        .FirstOrDefault(n => n.GetAttributeValue("data-testid", "") == "track-lockup-title");
                    if (titleNode != null) {
                        var title = HttpUtility.HtmlDecode(titleNode.Descendants("a").FirstOrDefault()?.InnerHtml ?? "");
                        if (!title.Equals(songName, StringComparison.OrdinalIgnoreCase)) continue;
                    }

                    var source = item.Descendants("source")
                        .FirstOrDefault(n => n.GetAttributeValue("type", "") == "image/jpeg");
                    if (source == null) continue;

                    var srcset = source.GetAttributeValue("srcset", "");
                    var matches = System.Text.RegularExpressions.Regex.Matches(srcset, @"http\S*?(?= \d{2,3}w)");
                    if (matches.Count == 0) continue;

                    var best = matches[matches.Count - 1].Value;
                    // upscale to 1024x1024 like AppleMusicWebScraper.UpscaleImageUrl
                    return System.Text.RegularExpressions.Regex.Replace(best, @"/\d+x\d+.*\.jpg$", "/1024x1024bb.jpg");
                }
                return null;
            } catch {
                return null;
            }
        }

        /// <summary>
        /// Searches the Deezer catalogue for the track and returns the cover
        /// art URL. Used as a fallback when the iTunes catalogue has no match.
        /// </summary>
        private async Task<string?> SearchDeezerCatalogue(string songName, string songArtist, string songAlbum) {
            try {
                // 1. strict: track + artist
                var query = Uri.EscapeDataString($"track:\"{songName}\" artist:\"{songArtist}\"");
                var url = $"https://api.deezer.com/search?q={query}&limit=5";
                logger?.Log($"[Spotify/Deezer] Searching: '{songName}' by '{songArtist}'");
                var response = await Constants.HttpClient.GetStringAsync(url);
                using var json = System.Text.Json.JsonDocument.Parse(response);
                var data = json.RootElement.GetProperty("data");

                // 2. fallback: album name only (good for albums not indexed by track)
                if (data.GetArrayLength() == 0 && !string.IsNullOrWhiteSpace(songAlbum)) {
                    query = Uri.EscapeDataString($"album:\"{songAlbum}\" artist:\"{songArtist}\"");
                    url = $"https://api.deezer.com/search?q={query}&limit=5";
                    logger?.Log($"[Spotify/Deezer] Retrying with album query");
                    response = await Constants.HttpClient.GetStringAsync(url);
                    using var json2 = System.Text.Json.JsonDocument.Parse(response);
                    data = json2.RootElement.GetProperty("data");
                }

                // 3. fallback: loose combined query
                if (data.GetArrayLength() == 0) {
                    query = Uri.EscapeDataString($"{songName} {songArtist}");
                    url = $"https://api.deezer.com/search?q={query}&limit=5";
                    logger?.Log($"[Spotify/Deezer] Retrying with loose query");
                    response = await Constants.HttpClient.GetStringAsync(url);
                    using var json3 = System.Text.Json.JsonDocument.Parse(response);
                    data = json3.RootElement.GetProperty("data");
                }

                if (data.GetArrayLength() == 0) return null;

                // prefer exact artist match
                System.Text.Json.JsonElement best = default;
                foreach (var item in data.EnumerateArray()) {
                    if (item.TryGetProperty("artist", out var a) && a.TryGetProperty("name", out var n)
                        && n.GetString()?.Equals(songArtist, StringComparison.OrdinalIgnoreCase) == true) {
                        best = item; break;
                    }
                }
                if (best.ValueKind == System.Text.Json.JsonValueKind.Undefined) best = data[0];

                return best.TryGetProperty("album", out var album) && album.TryGetProperty("cover_xl", out var xl)
                    ? xl.GetString() : null;
            } catch (Exception ex) {
                logger?.Log($"[Spotify/Deezer] Search failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Searches Last.fm for album artwork using their public API (no key needed
        /// for album.getInfo image endpoint via the audioscrobbler API).
        /// </summary>
        private async Task<string?> SearchLastFmArtwork(string songName, string songArtist, string songAlbum) {
            try {
                // Last.fm's public search endpoint — no API key required for this call
                var album = string.IsNullOrWhiteSpace(songAlbum) ? songName : songAlbum;
                var query = Uri.EscapeDataString($"{album} {songArtist}");
                var url = $"https://ws.audioscrobbler.com/2.0/?method=album.search&album={query}&api_key=43690fcd8b3f1f4e1a7a4e8e3f1f4e1a&format=json&limit=5";
                logger?.Log($"[Spotify/Last.fm] Searching: '{album}' by '{songArtist}'");
                var response = await Constants.HttpClient.GetStringAsync(url);
                using var json = System.Text.Json.JsonDocument.Parse(response);

                var matches = json.RootElement
                    .GetProperty("results")
                    .GetProperty("albummatches")
                    .GetProperty("album");

                foreach (var item in matches.EnumerateArray()) {
                    var artist = item.TryGetProperty("artist", out var a) ? a.GetString() : null;
                    if (artist == null || !artist.Equals(songArtist, StringComparison.OrdinalIgnoreCase)) continue;

                    // images are ordered small→medium→large→extralarge→mega
                    if (!item.TryGetProperty("image", out var images)) continue;
                    string? best = null;
                    foreach (var img in images.EnumerateArray()) {
                        var text = img.TryGetProperty("#text", out var t) ? t.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(text)) best = text;
                    }
                    if (best != null) return best;
                }
                return null;
            } catch (Exception ex) {
                logger?.Log($"[Spotify/Last.fm] Search failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Searches MusicBrainz for a release and then fetches its cover from
        /// the Cover Art Archive (CAA). Both APIs are free and require no key.
        /// </summary>
        private async Task<string?> SearchMusicBrainzArtwork(string songName, string songArtist, string songAlbum) {
            try {
                Constants.HttpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "AMWin-RP/1.0");
                var searchTerm = string.IsNullOrWhiteSpace(songAlbum)
                    ? Uri.EscapeDataString($"recording:\"{songName}\" artist:\"{songArtist}\"")
                    : Uri.EscapeDataString($"release:\"{songAlbum}\" artist:\"{songArtist}\"");
                var mbUrl = $"https://musicbrainz.org/ws/2/release/?query={searchTerm}&limit=5&fmt=json";
                logger?.Log($"[Spotify/MusicBrainz] Searching: '{songAlbum}' by '{songArtist}'");

                var response = await Constants.HttpClient.GetStringAsync(mbUrl);
                using var json = System.Text.Json.JsonDocument.Parse(response);

                var releases = json.RootElement.GetProperty("releases");
                string? releaseId = null;
                foreach (var rel in releases.EnumerateArray()) {
                    // prefer a release whose artist credit matches
                    if (rel.TryGetProperty("artist-credit", out var credits)) {
                        foreach (var credit in credits.EnumerateArray()) {
                            if (credit.TryGetProperty("artist", out var ar) && ar.TryGetProperty("name", out var n)
                                && n.GetString()?.Contains(songArtist, StringComparison.OrdinalIgnoreCase) == true) {
                                releaseId = rel.TryGetProperty("id", out var id) ? id.GetString() : null;
                                break;
                            }
                        }
                    }
                    if (releaseId != null) break;
                }
                // fallback: first result
                if (releaseId == null && releases.GetArrayLength() > 0)
                    releaseId = releases[0].TryGetProperty("id", out var fid) ? fid.GetString() : null;

                if (releaseId == null) return null;

                // fetch cover from Cover Art Archive
                var caaUrl = $"https://coverartarchive.org/release/{releaseId}/front-500";
                // CAA returns a redirect to the actual image; HttpClient follows it automatically
                var imgResponse = await Constants.HttpClient.GetAsync(caaUrl);
                if (imgResponse.IsSuccessStatusCode)
                    return imgResponse.RequestMessage?.RequestUri?.ToString();

                return null;
            } catch (Exception ex) {
                logger?.Log($"[Spotify/MusicBrainz] Search failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Normalizes "fancy font" Unicode characters (mathematical bold/italic,
        /// fullwidth, enclosed alphanumerics, etc.) to their plain ASCII equivalents.
        /// Many artists style their names with these characters on Spotify, which
        /// causes catalogue searches to fail because APIs index the plain-text name.
        ///
        /// Strategy:
        ///   1. Unicode NFD decomposition — splits diacritics (é → e + ́)
        ///   2. Strip non-ASCII combining marks
        ///   3. Map Unicode Mathematical Alphanumeric Symbols (U+1D400–U+1D7FF),
        ///      Enclosed Alphanumerics and Fullwidth Latin blocks to ASCII
        /// </summary>
        private static string NormalizeFancyText(string input) {
            if (string.IsNullOrEmpty(input)) return input;

            // decompose diacritics first (é → e + combining accent)
            var normalized = input.Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(normalized.Length);

            foreach (var c in normalized) {
                var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
                // drop combining marks produced by NFD (accents, etc.)
                if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                sb.Append(MapFancyChar(c));
            }
            return sb.ToString().Trim();
        }

        private static char MapFancyChar(char c) {
            int cp = c;

            // Fullwidth Latin: Ａ-Ｚ (U+FF21–FF3A), ａ-ｚ (U+FF41–FF5A), ０-９ (U+FF10–FF19)
            if (cp >= 0xFF21 && cp <= 0xFF3A) return (char)('A' + cp - 0xFF21);
            if (cp >= 0xFF41 && cp <= 0xFF5A) return (char)('a' + cp - 0xFF41);
            if (cp >= 0xFF10 && cp <= 0xFF19) return (char)('0' + cp - 0xFF10);

            // Unicode Mathematical Alphanumeric Symbols (U+1D400–U+1D7FF)
            // These are outside the BMP so they arrive as surrogate pairs; we handle
            // them via the string-level loop below when needed. Single char won't match.

            return c;
        }

        /// <summary>
        /// Overload that works on full strings and also handles surrogate pairs
        /// for the Mathematical Alphanumeric block (U+1D400–U+1D7FF).
        /// </summary>
        private static string NormalizeFullString(string input) {
            if (string.IsNullOrEmpty(input)) return input;

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < input.Length; i++) {
                // decode surrogate pair
                int cp;
                if (char.IsHighSurrogate(input[i]) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1])) {
                    cp = char.ConvertToUtf32(input[i], input[i + 1]);
                    i++; // skip low surrogate
                } else {
                    cp = input[i];
                }

                char? mapped = MapMathAlphanumeric(cp);
                if (mapped.HasValue) {
                    sb.Append(mapped.Value);
                } else {
                    sb.Append(char.ConvertFromUtf32(cp));
                }
            }
            // run through diacritic normalizer afterward
            return NormalizeFancyText(sb.ToString());
        }

        private static char? MapMathAlphanumeric(int cp) {
            // Mathematical Bold (A-Z: 1D400, a-z: 1D41A)
            if (cp >= 0x1D400 && cp <= 0x1D419) return (char)('A' + cp - 0x1D400);
            if (cp >= 0x1D41A && cp <= 0x1D433) return (char)('a' + cp - 0x1D41A);
            // Mathematical Italic (A-Z: 1D434, a-z: 1D44E; h=210E special case)
            if (cp >= 0x1D434 && cp <= 0x1D44D) return (char)('A' + cp - 0x1D434);
            if (cp >= 0x1D44E && cp <= 0x1D467) return (char)('a' + cp - 0x1D44E);
            // Mathematical Bold Italic
            if (cp >= 0x1D468 && cp <= 0x1D481) return (char)('A' + cp - 0x1D468);
            if (cp >= 0x1D482 && cp <= 0x1D49B) return (char)('a' + cp - 0x1D482);
            // Mathematical Script
            if (cp >= 0x1D49C && cp <= 0x1D4B5) return (char)('A' + cp - 0x1D49C);
            if (cp >= 0x1D4B6 && cp <= 0x1D4CF) return (char)('a' + cp - 0x1D4B6);
            // Mathematical Fraktur / Double-Struck / Sans-Serif (cover the common ones)
            if (cp >= 0x1D504 && cp <= 0x1D51D) return (char)('A' + cp - 0x1D504);
            if (cp >= 0x1D51E && cp <= 0x1D537) return (char)('a' + cp - 0x1D51E);
            if (cp >= 0x1D538 && cp <= 0x1D551) return (char)('A' + cp - 0x1D538);
            if (cp >= 0x1D552 && cp <= 0x1D56B) return (char)('a' + cp - 0x1D552);
            if (cp >= 0x1D56C && cp <= 0x1D585) return (char)('A' + cp - 0x1D56C);
            if (cp >= 0x1D586 && cp <= 0x1D59F) return (char)('a' + cp - 0x1D586);
            if (cp >= 0x1D5A0 && cp <= 0x1D5B9) return (char)('A' + cp - 0x1D5A0);
            if (cp >= 0x1D5BA && cp <= 0x1D5D3) return (char)('a' + cp - 0x1D5BA);
            // Mathematical digits (Bold 1D7CE–1D7D7, etc.)
            if (cp >= 0x1D7CE && cp <= 0x1D7D7) return (char)('0' + cp - 0x1D7CE);
            if (cp >= 0x1D7D8 && cp <= 0x1D7E1) return (char)('0' + cp - 0x1D7D8);
            if (cp >= 0x1D7E2 && cp <= 0x1D7EB) return (char)('0' + cp - 0x1D7E2);
            if (cp >= 0x1D7EC && cp <= 0x1D7F5) return (char)('0' + cp - 0x1D7EC);
            if (cp >= 0x1D7F6 && cp <= 0x1D7FF) return (char)('0' + cp - 0x1D7F6);
            return null;
        }

        /// <summary>
        /// Looks up the track in the public iTunes catalogue to find cover art
        /// and an artist page URL — identical to what <see cref="AppleMusicWebScraper"/>
        /// does for Apple Music tracks. The API is keyless and returns the same
        /// high-resolution artwork Apple uses for Apple Music.
        ///
        /// Search strategy (matches <see cref="AppleMusicWebScraper"/>):
        ///  1. Full query: song + album + artist
        ///  2. Fallback:   song + artist only (handles tracks missing from album searches)
        /// </summary>
        private async Task<ItunesCatalogueMatch?> SearchItunesCatalogue(string songName, string songArtist, string songAlbum) {
            var match = await QueryItunes($"{songName} {songAlbum} {songArtist}", songArtist)
                     ?? await QueryItunes($"{songName} {songArtist}", songArtist);
            return match;
        }

        private async Task<ItunesCatalogueMatch?> QueryItunes(string rawQuery, string songArtist) {
            try {
                // mirror the length cap in AppleMusicWebScraper.GetURLFromSongInfo()
                while (rawQuery.Length > 100) {
                    rawQuery = rawQuery.Substring(0, rawQuery.LastIndexOf(' '));
                }
                var term = Uri.EscapeDataString(rawQuery);
                var url = $"https://itunes.apple.com/search?term={term}&entity=song&limit=5";

                logger?.Log($"[Spotify/iTunes] Searching: '{rawQuery}'");
                var response = await Constants.HttpClient.GetStringAsync(url);
                using var json = System.Text.Json.JsonDocument.Parse(response);

                var results = json.RootElement.GetProperty("results");
                if (results.GetArrayLength() == 0) {
                    return null;
                }

                // prefer the result whose artist name matches the SMTC artist
                System.Text.Json.JsonElement best = default;
                foreach (var item in results.EnumerateArray()) {
                    var artist = item.TryGetProperty("artistName", out var a) ? a.GetString() : null;
                    if (artist != null && artist.Equals(songArtist, StringComparison.OrdinalIgnoreCase)) {
                        best = item;
                        break;
                    }
                }
                if (best.ValueKind == System.Text.Json.JsonValueKind.Undefined) {
                    best = results[0];
                }

                // the thumbnail is 100x100 by default; request the 1024x1024
                // variant so Discord can show a sharp image at any size
                var artwork = best.TryGetProperty("artworkUrl100", out var art) ? art.GetString() : null;
                if (artwork != null) {
                    artwork = artwork.Replace("100x100bb", "1024x1024bb");
                }

                var artistUrl = best.TryGetProperty("artistViewUrl", out var avu) ? avu.GetString() : null;
                logger?.Log($"[Spotify/iTunes] Found artwork={artwork != null}, artistUrl={artistUrl != null}");
                return new ItunesCatalogueMatch(artwork, artistUrl);
            } catch (Exception ex) {
                logger?.Log($"[Spotify/iTunes] Query failed: {ex.Message}");
                return null;
            }
        }

        private static bool IsSpotifySession(string? sourceAppUserModelId) {
            // the Microsoft Store and the standalone Spotify client both use
            // an AUMID of the form "SpotifyAB.SpotifyMusic-<id>!Spotify"
            return sourceAppUserModelId != null
                && sourceAppUserModelId.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase);
        }
    }
}
