namespace AMWin_RichPresence {
    /// <summary>
    /// The media player a track was reported by. Determines which artwork
    /// fallback and Discord buttons are used for the Rich Presence.
    /// </summary>
    public enum MediaInfoSource {
        AppleMusic = 0,
        Spotify = 1
    }

    /// <summary>
    /// Which media player should drive the Discord Rich Presence.
    /// Stored as an int in the settings (Properties.Settings.MediaSource).
    /// </summary>
    public enum MediaSourceKind {
        AppleMusic = 0,
        Spotify = 1
    }
}
