using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;

namespace AMWin_RichPresence {
    /// <summary>
    /// Fetches time-synced lyrics from lrc.red (https://lrc.red).
    /// Search flow: search by title + artist to obtain an ISRC, then fetch the
    /// LRC file keyed by that ISRC. Results are cached locally alongside the
    /// LRCLib cache so network requests are made at most once per track.
    ///
    /// Terms of use: requests must include an identifying User-Agent, and
    /// lrc.red must be credited wherever its data is shown.
    /// </summary>
    internal class LrcRedClient {
        private const string BaseUrl   = "https://lrc.red";
        private const string SearchUrl = BaseUrl + "/search.json";
        private const string UserAgent = "AMWin-RP/1.0 (https://github.com/PKBeam/AMWin-RP; amwinrp@users.noreply.github.com)";

        // Reuse the same cache folder as LRCLibClient; files are distinguished
        // by the "[lrcred]" prefix so there is no naming clash.
        private static string CacheFolder => Path.Combine(Constants.AppDataFolder, "LyricCache");

        private readonly Logger? logger;

        public LrcRedClient(Logger? logger = null) {
            this.logger = logger;
            if (!Directory.Exists(CacheFolder)) {
                Directory.CreateDirectory(CacheFolder);
            }
        }

        /// <summary>
        /// Returns synced lyrics for the given track, or null when lrc.red has
        /// no timestamped LRC for it. Results are persisted to the local cache.
        /// </summary>
        public async Task<LyricResult?> GetSyncedLyrics(string title, string artist, int? durationSeconds = null) {
            // Check local cache first
            var cached = LoadFromCache(title, artist);
            if (cached != null) {
                logger?.Log($"[lrc.red] Loaded from cache: {title} - {artist}");
                return cached;
            }

            try {
                var isrc = await SearchIsrc(title, artist, durationSeconds);
                if (isrc == null) {
                    var primary = GetPrimaryArtist(artist);
                    if (primary != artist) {
                        logger?.Log($"[lrc.red] Retrying with primary artist: {primary}");
                        isrc = await SearchIsrc(title, primary, durationSeconds);
                    }
                }

                if (isrc == null) {
                    logger?.Log($"[lrc.red] No ISRC found for: {title} - {artist}");
                    return null;
                }

                var result = await FetchLrcByIsrc(isrc);
                if (result != null) {
                    SaveToCache(title, artist, result);
                }
                return result;
            } catch (Exception ex) {
                logger?.Log($"[lrc.red] Error: {ex.Message}");
                return null;
            }
        }

        // ── cache helpers ────────────────────────────────────────────────────

        private string GetCacheFilePath(string title, string artist) {
            var fileName = $"[lrcred]{artist} - {title}.json";
            foreach (char c in Path.GetInvalidFileNameChars()) {
                fileName = fileName.Replace(c, '_');
            }
            return Path.Combine(CacheFolder, fileName);
        }

        private LyricResult? LoadFromCache(string title, string artist) {
            var path = GetCacheFilePath(title, artist);
            if (!File.Exists(path)) return null;
            try {
                var json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<LyricResult>(json);
            } catch (Exception ex) {
                logger?.Log($"[lrc.red] Error reading cache: {ex.Message}");
                return null;
            }
        }

        private void SaveToCache(string title, string artist, LyricResult result) {
            var path = GetCacheFilePath(title, artist);
            try {
                var json = JsonSerializer.Serialize(result);
                File.WriteAllText(path, json);
                logger?.Log($"[lrc.red] Saved to cache: {title} - {artist}");
            } catch (Exception ex) {
                logger?.Log($"[lrc.red] Error writing cache: {ex.Message}");
            }
        }

        // ── network helpers ──────────────────────────────────────────────────

        private async Task<string?> SearchIsrc(string title, string artist, int? durationSeconds) {
            var q = HttpUtility.UrlEncode($"{title} {artist}");
            var url = $"{SearchUrl}?q={q}";
            logger?.Log($"[lrc.red] Searching: {url}");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", UserAgent);

            var response = await Constants.HttpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) {
                logger?.Log($"[lrc.red] Search returned HTTP {(int)response.StatusCode}");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("hits", out var hits) ||
                hits.ValueKind != JsonValueKind.Array ||
                hits.GetArrayLength() == 0) {
                return null;
            }

            foreach (var hit in hits.EnumerateArray()) {
                if (durationSeconds != null && hit.TryGetProperty("duration", out var durProp)) {
                    if (Math.Abs(durProp.GetDouble() - durationSeconds.Value) > 5) continue;
                }

                if (hit.TryGetProperty("isrc", out var isrcProp)) {
                    var isrc = isrcProp.GetString();
                    if (!string.IsNullOrWhiteSpace(isrc)) {
                        logger?.Log($"[lrc.red] Found ISRC: {isrc}");
                        return isrc;
                    }
                }
            }

            return null;
        }

        private async Task<LyricResult?> FetchLrcByIsrc(string isrc) {
            var url = $"{BaseUrl}/s/{isrc}.lrc";
            logger?.Log($"[lrc.red] Fetching LRC: {url}");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", UserAgent);

            var response = await Constants.HttpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) {
                logger?.Log($"[lrc.red] LRC fetch returned HTTP {(int)response.StatusCode}");
                return null;
            }

            var lrcText = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(lrcText)) return null;

            var lines = ParseLrc(lrcText);
            if (lines == null || lines.Count == 0) {
                logger?.Log($"[lrc.red] No timestamped lines in LRC for ISRC {isrc} — skipping");
                return null;
            }

            logger?.Log($"[lrc.red] Got {lines.Count} lyric lines for ISRC {isrc}");
            return new LyricResult { Lyrics = lines };
        }

        private static List<LyricLine>? ParseLrc(string lrcContent) {
            var lines = new List<LyricLine>();
            var regex = new System.Text.RegularExpressions.Regex(
                @"^\[(?<min>\d+):(?<sec>\d+\.\d+)\](?<text>.*)$",
                System.Text.RegularExpressions.RegexOptions.Compiled);

            foreach (var raw in lrcContent.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)) {
                var m = regex.Match(raw);
                if (!m.Success) continue;

                var min = int.Parse(m.Groups["min"].Value);
                var sec = double.Parse(m.Groups["sec"].Value, System.Globalization.CultureInfo.InvariantCulture);
                lines.Add(new LyricLine {
                    Time = TimeSpan.FromMinutes(min) + TimeSpan.FromSeconds(sec),
                    Text = m.Groups["text"].Value.Trim()
                });
            }

            return lines.Count > 0 ? lines.OrderBy(l => l.Time).ToList() : null;
        }

        private static string GetPrimaryArtist(string artist) {
            if (string.IsNullOrWhiteSpace(artist)) return artist;
            var separators = new[] { " & ", " , ", ",", " feat. ", " ft. ", " / " };
            var primary = artist;
            foreach (var sep in separators) {
                var idx = primary.IndexOf(sep, StringComparison.OrdinalIgnoreCase);
                if (idx > 0) primary = primary.Substring(0, idx);
            }
            return primary.Trim();
        }
    }
}
