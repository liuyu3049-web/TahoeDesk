using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace TahoeDesk.Core.SystemControl;

/// <summary>
/// WinRT GlobalSystemMediaTransportControlsSessionManager adapter for the Control Center Now Playing card.
/// </summary>
public sealed class MediaSessionService
{
    private GlobalSystemMediaTransportControlsSessionManager? _cachedManager;

    private async Task<GlobalSystemMediaTransportControlsSessionManager?> GetManagerAsync()
    {
        if (_cachedManager is not null) return _cachedManager;
        _cachedManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
        return _cachedManager;
    }

    public async Task<MediaSessionInfo> GetCurrentMediaAsync(
        string? lastTitle = null,
        string? lastArtist = null,
        byte[]? previousThumbnail = null)
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            var session = manager?.GetCurrentSession();
            if (session is null)
            {
                return MediaSessionInfo.Empty;
            }

            var props = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
            var playback = session.GetPlaybackInfo();
            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            string title = props?.Title?.Trim() ?? string.Empty;
            string artist = props?.Artist?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
            {
                return MediaSessionInfo.Empty;
            }

            // Skip re-reading album art stream on every poll tick when track metadata hasn't changed!
            bool sameTrack = !string.IsNullOrEmpty(lastTitle)
                && string.Equals(title, lastTitle, StringComparison.Ordinal)
                && string.Equals(artist, lastArtist ?? string.Empty, StringComparison.Ordinal);

            byte[]? thumbBytes = sameTrack ? previousThumbnail : null;
            if (!sameTrack && props?.Thumbnail is not null)
            {
                try
                {
                    using var stream = await props.Thumbnail.OpenReadAsync().AsTask().ConfigureAwait(false);
                    using var netStream = stream.AsStreamForRead();
                    using var ms = new MemoryStream();
                    await netStream.CopyToAsync(ms).ConfigureAwait(false);
                    if (ms.Length > 0 && ms.Length < 4 * 1024 * 1024)
                    {
                        thumbBytes = ms.ToArray();
                    }
                }
                catch { }
            }

            return new MediaSessionInfo(true, title, artist, isPlaying, thumbBytes);
        }
        catch
        {
            _cachedManager = null;
            return MediaSessionInfo.Empty;
        }
    }

    public async Task<bool> TogglePlayPauseAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            var session = manager?.GetCurrentSession();
            return session is not null && await session.TryTogglePlayPauseAsync();
        }
        catch { _cachedManager = null; return false; }
    }

    public async Task<bool> NextTrackAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            var session = manager?.GetCurrentSession();
            return session is not null && await session.TrySkipNextAsync();
        }
        catch { _cachedManager = null; return false; }
    }

    public async Task<bool> PreviousTrackAsync()
    {
        try
        {
            var manager = await GetManagerAsync().ConfigureAwait(false);
            var session = manager?.GetCurrentSession();
            return session is not null && await session.TrySkipPreviousAsync();
        }
        catch { _cachedManager = null; return false; }
    }
}
