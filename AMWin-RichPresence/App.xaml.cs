﻿using Hardcodet.Wpf.TaskbarNotification;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Localisation = AMWin_RichPresence.Properties.Localisation;
using MessageBox = Wpf.Ui.Controls.MessageBox;
using MessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace AMWin_RichPresence {
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application {
        private static readonly CultureInfo InitialUICulture = CultureInfo.CurrentUICulture;
        private const string OpenSettingsWindowArg = "--open-settings-window";

        private TaskbarIcon? taskbarIcon;
        private AppleMusicClientScraper amScraper;
        private AppleMusicDiscordClient discordClient;
        private AppleMusicDiscordClient spotifyDiscordClient;
        private AppleMusicLastFmScrobbler lastFmScrobblerClient;
        private AppleMusicListenBrainzScrobbler listenBrainzScrobblerClient;
        private SpotifyClientScraper? spotifyScraper;
        private Logger? logger;

        // which player is currently playing, used by the Automatic source mode
        private volatile bool appleMusicPlaying = false;
        private volatile bool spotifyPlaying = false;

        /// <summary>
        /// Whether the given player may currently publish the Discord Rich
        /// Presence, according to the selected music source. In Automatic
        /// mode Spotify takes priority while it is playing.
        /// </summary>
        internal bool ShouldPublishPresence(MediaInfoSource source) {
            var mode = (MediaSourceKind)AMWin_RichPresence.Properties.Settings.Default.MediaSource;
            return mode switch {
                MediaSourceKind.Spotify => source == MediaInfoSource.Spotify,
                _ => source == MediaInfoSource.AppleMusic
            };
        }

        internal static string NormalizeLanguageCode(string? languageCode) {
            return languageCode?.Trim().ToLowerInvariant() switch {
                "en" => "en",
                "de" => "de",
                "tr" => "tr",
                "ko" => "ko",
                "ja" => "ja",
                "ru" => "ru",
                "es" => "es",
                "es-MX" => "es-MX",
                _ => ""
            };
        }

        internal static void ApplyLanguagePreference() {
            var languageCode = NormalizeLanguageCode(AMWin_RichPresence.Properties.Settings.Default.Language);
            var culture = languageCode == ""
                ? InitialUICulture
                : CultureInfo.GetCultureInfo(languageCode);

            Thread.CurrentThread.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            Localisation.Culture = culture;
        }

        internal static void RestartApplication(bool openSettingsWindow = false) {
            var exePath = Constants.ExePath;
            if (!string.IsNullOrWhiteSpace(exePath)) {
                Process.Start(new ProcessStartInfo {
                    FileName = exePath,
                    Arguments = openSettingsWindow ? OpenSettingsWindowArg : "",
                    UseShellExecute = true
                });
            }
            Application.Current.Shutdown();
        }

        public LastFmCredentials lastFmCredentials {
            get {
                var creds = new LastFmCredentials();
                creds.apiKey = AMWin_RichPresence.Properties.Settings.Default.LastfmAPIKey;
                creds.apiSecret = AMWin_RichPresence.Properties.Settings.Default.LastfmSecret;
                creds.username = AMWin_RichPresence.Properties.Settings.Default.LastfmUsername;
                creds.password = SettingsWindow.GetLastFMPassword();
                return creds;
            }
        }

        public ListenBrainzCredentials listenBrainzCredentials {
            get {
                var creds = new ListenBrainzCredentials();
                creds.userToken = AMWin_RichPresence.Properties.Settings.Default.ListenBrainzUserToken;
                return creds;
            }
        }

        public App() {
            ApplyLanguagePreference();

            // make logger
            try {
                logger = new Logger();
                logger.Log("Application started");
                logger.Log($"{Environment.OSVersion}");
                logger.Log($"Using UI language: {CultureInfo.CurrentUICulture.Name}");
            } catch {
                logger = null;
            }

            // try to auto detect region
            if (AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion == "") {
                var region = RegionInfo.CurrentRegion.Name.ToLower();
                if (Constants.ValidAppleMusicRegions.Contains(region)) {
                    AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion = region;
                } else {
                    AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion = Constants.DefaultAppleMusicRegion;
                }
                AMWin_RichPresence.Properties.Settings.Default.Save();
            }
            logger?.Log($"Using region {AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion}");

            // check for updates
            if (AMWin_RichPresence.Properties.Settings.Default.CheckForUpdatesOnStartup) {
                _ = CheckForUpdates();
            }

            // start Discord RPC
            var statusDisplayOptions = (AppleMusicDiscordClient.RPStatusDisplayOptions)AMWin_RichPresence.Properties.Settings.Default.RPDisplayChoice;
            var classicalComposerAsArtist = AMWin_RichPresence.Properties.Settings.Default.ClassicalComposerAsArtist;
            var preferredDiscordClient = (DiscordClientType)AMWin_RichPresence.Properties.Settings.Default.DiscordClientPreference;
            discordClient = new(Constants.DiscordClientID, enabled: false, statusDisplayOptions: statusDisplayOptions, logger: logger, preferredClient: preferredDiscordClient);
            // Dedicated client for Spotify — connects with the Spotify-named application
            // so Discord shows "Listening to Spotify" instead of "Listening to AMWin-RichPresence"
            spotifyDiscordClient = new(Constants.DiscordSpotifyClientID, enabled: false, statusDisplayOptions: statusDisplayOptions, logger: logger, preferredClient: preferredDiscordClient);

            // start Last.FM scrobbler
            var amRegion = AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion;
            lastFmScrobblerClient = new AppleMusicLastFmScrobbler(region: amRegion, logger: logger);
            _ = lastFmScrobblerClient.init(lastFmCredentials);

            var lastFMApiKey = AMWin_RichPresence.Properties.Settings.Default.LastfmAPIKey;
            if (lastFMApiKey == null || lastFMApiKey == "") {
                logger?.Log("No Last.FM API key found");
            }

            // start ListenBrainz scrobbler
            listenBrainzScrobblerClient = new AppleMusicListenBrainzScrobbler(region: amRegion, logger: logger);
            _ = listenBrainzScrobblerClient.init(listenBrainzCredentials);

            // start Apple Music scraper
            amScraper = new(lastFMApiKey, Constants.RefreshPeriod, classicalComposerAsArtist, AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion, (newInfo) => {

                appleMusicPlaying = newInfo != null && !newInfo.IsPaused;

                // don't update scraper if Apple Music is paused or not open
                if (newInfo != null && (AMWin_RichPresence.Properties.Settings.Default.ShowRPWhenMusicPaused || !newInfo.IsPaused)) {

                    // Discord RP update: in Spotify/Automatic source mode the
                    // Rich Presence is driven by the Spotify session instead
                    if (ShouldPublishPresence(MediaInfoSource.AppleMusic)) {
                        if (AMWin_RichPresence.Properties.Settings.Default.EnableDiscordRP) {
                            spotifyDiscordClient.Disable();
                            discordClient.Enable();
                            discordClient.SetPresence(newInfo,
                                AMWin_RichPresence.Properties.Settings.Default.ShowAppleMusicIcon,
                                AMWin_RichPresence.Properties.Settings.Default.EnableRPCoverImages,
                                AMWin_RichPresence.Properties.Settings.Default.ShowAlbumTitle && !AMWin_RichPresence.Properties.Settings.Default.HideAlbumName);
                        } else {
                            discordClient.Disable();
                        }
                    }

                    // Last.FM scrobble update
                    if (AMWin_RichPresence.Properties.Settings.Default.LastfmEnable) {
                        lastFmScrobblerClient.Scrobbleit(newInfo);
                    }

                    // ListenBrainz scrobble update
                    if (AMWin_RichPresence.Properties.Settings.Default.ListenBrainzEnable) {
                        listenBrainzScrobblerClient.Scrobbleit(newInfo);
                    }
                } else {
                    // only clear the presence when no other source owns it
                    if (ShouldPublishPresence(MediaInfoSource.AppleMusic) && !spotifyPlaying) {
                        discordClient.Disable();
                    }
                }
            }, logger);

            // start the Spotify session watcher. It is opt-in: the scraper
            // only reads the Windows media sessions when the selected music
            // source is Spotify or Automatic, and it never touches the
            // Last.FM/ListenBrainz scrobblers (Spotify has its own
            // integrations there)
            spotifyScraper = new(Constants.RefreshPeriod, (newInfo) => {

                spotifyPlaying = newInfo != null && !newInfo.IsPaused;

                if (ShouldPublishPresence(MediaInfoSource.Spotify)) {
                    if (newInfo != null && (AMWin_RichPresence.Properties.Settings.Default.ShowRPWhenMusicPaused || !newInfo.IsPaused)) {
                        if (AMWin_RichPresence.Properties.Settings.Default.EnableDiscordRP) {
                            // use the dedicated Spotify client so Discord shows "Listening to Spotify"
                            discordClient.Disable();
                            spotifyDiscordClient.Enable();
                            spotifyDiscordClient.SetPresence(newInfo,
                                false,
                                AMWin_RichPresence.Properties.Settings.Default.EnableRPCoverImages,
                                AMWin_RichPresence.Properties.Settings.Default.ShowAlbumTitle && !AMWin_RichPresence.Properties.Settings.Default.HideAlbumName);
                        } else {
                            spotifyDiscordClient.Disable();
                        }
                    } else if (!appleMusicPlaying) {
                        // only clear the presence when no other source owns it
                        spotifyDiscordClient.Disable();
                    }
                }
            }, logger);
        }

        protected override void OnStartup(StartupEventArgs e) {
            base.OnStartup(e);
            taskbarIcon = (TaskbarIcon)FindResource("TaskbarIcon");
            if (e.Args.Contains(OpenSettingsWindowArg, StringComparer.OrdinalIgnoreCase)) {
                Current.Dispatcher.BeginInvoke(new Action(() => {
                    var settingsWindow = new SettingsWindow();
                    settingsWindow.Show();
                    settingsWindow.Focus();
                }));
            }
        }

        private void Application_Exit(object sender, ExitEventArgs e) {
            taskbarIcon?.Dispose();
            discordClient.Disable();
            spotifyDiscordClient.Disable();
            logger?.Log("Application finished");
        }

        internal void UpdateRPStatusDisplay(AppleMusicDiscordClient.RPStatusDisplayOptions newVal) {
            discordClient.statusDisplayOptions = newVal;
            spotifyDiscordClient.statusDisplayOptions = newVal;
        }

        internal void UpdateDiscordClientPreference(DiscordClientType newClient) {
            discordClient.SetPreferredClient(newClient);
            spotifyDiscordClient.SetPreferredClient(newClient);
        }

        /// <summary>
        /// Called when the user changes the music source in the settings.
        /// Clears the presence of whichever client is no longer active so
        /// the stale status disappears from Discord immediately.
        /// </summary>
        internal void UpdateMediaSource() {
            var mode = (MediaSourceKind)AMWin_RichPresence.Properties.Settings.Default.MediaSource;
            if (mode == MediaSourceKind.AppleMusic) {
                spotifyDiscordClient.Disable();
            } else if (mode == MediaSourceKind.Spotify) {
                discordClient.Disable();
            }
            // in Auto mode both clients may legitimately be active, so we
            // let the next scraper tick sort out which one publishes
        }

        internal async Task<bool> UpdateLastfmCreds() {
            return await lastFmScrobblerClient.UpdateCredsAsync(lastFmCredentials);
        }

        internal async Task<bool> UpdateListenBrainzCreds() {
            return await listenBrainzScrobblerClient.UpdateCredsAsync(listenBrainzCredentials);
        }

        internal void UpdateRegion() {
            var region = AMWin_RichPresence.Properties.Settings.Default.AppleMusicRegion;
            logger?.Log($"Changed region to {region}");
            amScraper.ChangeRegion(region);
        }

        internal void UpdateScraperPreferences(bool composerAsArtist) {
            amScraper.composerAsArtist = composerAsArtist;
        }

        internal async Task CheckForUpdates() {
            try {
                static int StringVerToInt(string v) {
                    var verStr = v[1..].Split("b")[0].Replace(".", "").PadRight(4, '0');
                    return int.Parse(verStr);
                }

                if (!Constants.HttpClient.DefaultRequestHeaders.UserAgent.Any()) {
                    Constants.HttpClient.DefaultRequestHeaders.Add("User-Agent", "AMWin-RP");
                }

                var result = await Constants.HttpClient.GetStringAsync(Constants.GithubReleasesApiUrl);
                using var json = JsonDocument.Parse(result);

                var verLocal = Constants.ProgramVersionBase;
                var verRemote = json.RootElement.GetProperty("name").GetString()!;

                var numverLocal = StringVerToInt(verLocal);
                var numverRemote = StringVerToInt(verRemote);

                // TODO add support for multiple beta versions (i.e. b1 and b2)
                if (numverRemote > numverLocal || (numverRemote == numverLocal && verLocal.Contains('b') && !verRemote.Contains('b'))) {
                    Application.Current.Dispatcher.Invoke((Action)async delegate {
                        var result = await new MessageBox {
                            Title = Localisation.Message_AppUpdate_Title,
                            Content = Localisation.Message_AppUpdate,
                            IsCloseButtonEnabled = false,
                            PrimaryButtonText = Localisation.Message_Yes,
                            SecondaryButtonText = Localisation.Message_No
                        }.ShowDialogAsync();

                        if (result == MessageBoxResult.Primary) {
                            Process.Start(new ProcessStartInfo {
                                FileName = Constants.GithubReleasesUrl,
                                UseShellExecute = true
                            });
                        }
                    });
                } else {
                    logger?.Log("No AMWin-RP updates available.");
                }
            } catch (Exception e) {
                logger?.Log($"Could not check for AMWin-RP updates: {e.Message}");
            }
        }
    }
}
