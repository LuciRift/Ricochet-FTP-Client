using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using static Ricochet.Ftp.Services.ToneSynth;

namespace Ricochet.Ftp.Services;

/// <summary>
/// The console's sounds: nine of them, synthesised, cached and played.
/// </summary>
/// <remarks>
/// <para>
/// The composition is here and the arithmetic is in <see cref="ToneSynth"/>.
/// Each sound is written as notes from one pentatonic set, and the shape of
/// each says what kind of thing happened before the person has read anything:
/// </para>
/// <list type="bullet">
/// <item><description>Something arriving <b>rises</b>.</description></item>
/// <item><description>Something ending or failing <b>falls</b>.</description></item>
/// <item><description>Something the person did themselves is <b>short, low
/// and quiet</b>, because they already know.</description></item>
/// <item><description>Background comings and goings are <b>very quiet and
/// high</b>, so they sit under a conversation rather than interrupting
/// it.</description></item>
/// </list>
/// <para>
/// Levels are set so the nine are subjectively even. A high short tick has to
/// be written louder than a low ring to be heard at all, which is why the
/// numbers below are not uniform.
/// </para>
/// </remarks>
public sealed class SoundService : ISoundCue, IDisposable
{
    private readonly Dictionary<Sound, byte[]> _rendered = new();
    private readonly List<MediaPlayer> _players = new();
    private readonly Lock _gate = new();

    /// <summary>Overlapping sounds need somewhere to play. Four is enough for
    /// a burst of arrivals without a pool that can starve.</summary>
    private const int Voices = 4;

    public SoundService()
    {
        for (var i = 0; i < Voices; i++)
        {
            _players.Add(new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Alerts });
        }
    }

    /// <summary>Everything off, for someone who wants the console silent.</summary>
    public bool Muted { get; set; }

    /// <summary>0 to 1, over the whole set.</summary>
    public double Volume { get; set; } = 0.7;

    /// <summary>
    /// Which sounds are allowed. Visitors coming and going is off by default:
    /// on a busy store it is a tick every few seconds, which stops being
    /// information and becomes a dripping tap.
    /// </summary>
    public Dictionary<Sound, bool> Enabled { get; } =
        Enum.GetValues<Sound>().ToDictionary(sound => sound, SoundPalette.DefaultOn);

    /// <summary>When true, nothing is played while the window has focus, for
    /// somebody who wants to be told only when they are looking
    /// elsewhere.</summary>
    public bool OnlyWhenUnfocused { get; set; }

    /// <summary>Set by the window as its activation changes.</summary>
    public bool WindowHasFocus { get; set; } = true;

    private byte[] WaveFor(Sound sound)
    {
        lock (_gate)
        {
            if (_rendered.TryGetValue(sound, out var cached)) return cached;
            var wave = ToneSynth.Render(SoundPalette.Score(sound));
            _rendered[sound] = wave;
            return wave;
        }
    }

    /// <summary>
    /// Play one, if it is wanted. Never throws and never blocks: a console
    /// that cannot make a noise, because there is no audio device or it is in
    /// use, must still answer support.
    /// </summary>
    public void Play(Sound sound)
    {
        if (Muted || Volume <= 0) return;
        if (Enabled.TryGetValue(sound, out var on) && !on) return;
        if (OnlyWhenUnfocused && WindowHasFocus) return;

        try
        {
            var wave = WaveFor(sound);
            var player = Free();
            if (player is null) return;

            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(wave);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            }

            player.Volume = Math.Clamp(Volume, 0, 1);
            player.Source = MediaSource.CreateFromStream(stream, "audio/wav");
            player.Play();
        }
        catch (Exception)
        {
            // No device, no mixer, or the session was taken. Silence is the
            // right failure here; there is nothing to tell anybody.
        }
    }

    /// <summary>
    /// Plays regardless of whether the event is enabled, for the preview
    /// buttons beside each one in the settings view. A preview the person
    /// asked for should play even while that sound is switched off, which is
    /// how they decide whether to switch it on.
    /// </summary>
    public void Preview(Sound sound)
    {
        var wasMuted = Muted;
        var only = OnlyWhenUnfocused;
        var enabled = Enabled.TryGetValue(sound, out var on) && on;
        try
        {
            Muted = false;
            OnlyWhenUnfocused = false;
            Enabled[sound] = true;
            Play(sound);
        }
        finally
        {
            Muted = wasMuted;
            OnlyWhenUnfocused = only;
            Enabled[sound] = enabled;
        }
    }

    private MediaPlayer? Free()
    {
        foreach (var player in _players)
        {
            if (player.PlaybackSession.PlaybackState is not MediaPlaybackState.Playing
                and not MediaPlaybackState.Opening
                and not MediaPlaybackState.Buffering)
            {
                return player;
            }
        }
        // Everything is busy, which means four sounds are already playing.
        // A fifth would be noise, so it is dropped.
        return null;
    }

    public void Dispose()
    {
        foreach (var player in _players) player.Dispose();
        _players.Clear();
    }
}
