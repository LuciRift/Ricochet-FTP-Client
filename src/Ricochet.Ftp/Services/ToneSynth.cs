namespace Ricochet.Ftp.Services;

/// <summary>
/// Makes the console's sounds, rather than shipping recordings of them.
/// </summary>
/// <remarks>
/// <para>
/// Every sound here is a few sine partials under an envelope, rendered to
/// 16-bit PCM once and kept. That is a deliberate choice over bundling audio
/// files: there is nothing to license, nothing to download, nothing that can
/// go missing from a build, and the whole set weighs a few kilobytes of
/// arithmetic instead of a megabyte of assets.
/// </para>
/// <para>
/// The difference between a designed sound and a beep is almost entirely in
/// three things, and all three are here:
/// </para>
/// <list type="number">
/// <item><description><b>An attack.</b> A tone that starts at full amplitude
/// on the first sample contains a step, and a step is a click. A few
/// milliseconds of fade in removes it, and the same at the end.</description></item>
/// <item><description><b>A decay that is not linear.</b> Things that are
/// struck lose energy proportionally, so the amplitude falls exponentially.
/// A linear fade sounds like a volume knob being turned.</description></item>
/// <item><description><b>Harmonics, quietly.</b> A pure sine is thin and
/// synthetic. A second partial an octave up at a fraction of the level, and a
/// twelfth above that quieter still, is enough to read as a small struck
/// object without becoming a chord.</description></item>
/// </list>
/// <para>
/// The pitches are all drawn from one minor pentatonic set so that the nine
/// sounds are a family rather than nine unrelated noises: two of them played
/// close together will never be a semitone apart, which is what makes a set
/// of notifications sound accidental.
/// </para>
/// <para>
/// No dependency on WinUI or the Windows runtime, so the rendering can be
/// tested on its own: a header a player will accept, no clipping, and silence
/// at both ends.
/// </para>
/// </remarks>
public static class ToneSynth
{
    public const int SampleRate = 44100;

    /// <summary>
    /// D minor pentatonic. Named rather than written as numbers at each call
    /// site, so the sounds are composed in notes.
    /// </summary>
    public static class Note
    {
        public const double D3 = 146.83;
        public const double F3 = 174.61;
        public const double A3 = 220.00;
        public const double C4 = 261.63;
        public const double D4 = 293.66;
        public const double F4 = 349.23;
        public const double G4 = 392.00;
        public const double A4 = 440.00;
        public const double C5 = 523.25;
        public const double D5 = 587.33;
        public const double F5 = 698.46;
        public const double A5 = 880.00;
        public const double D6 = 1174.66;
    }

    /// <summary>One struck note inside a sound.</summary>
    /// <param name="Frequency">In hertz.</param>
    /// <param name="StartSeconds">When it is struck, from the start.</param>
    /// <param name="LengthSeconds">How long it rings.</param>
    /// <param name="Level">Peak amplitude, 0 to 1, before the whole sound is
    /// scaled to fit.</param>
    /// <param name="Brightness">How much of the second and third partial to
    /// mix in. 0 is a pure sine; around 0.3 reads as a small wooden or glass
    /// object.</param>
    public readonly record struct Partial(
        double Frequency,
        double StartSeconds,
        double LengthSeconds,
        double Level,
        double Brightness = 0.28);

    /// <summary>
    /// Renders partials to a mono 16-bit PCM WAV file in memory.
    /// </summary>
    public static byte[] Render(IReadOnlyList<Partial> partials, double gain = 1.0)
    {
        if (partials.Count == 0) return Wav(Array.Empty<short>());

        var length = partials.Max(p => p.StartSeconds + p.LengthSeconds);
        // A few milliseconds of true silence at the end, so a player that
        // starts the next sound immediately does not butt one against another.
        var samples = new float[(int)Math.Ceiling((length + 0.01) * SampleRate)];

        foreach (var partial in partials)
        {
            var start = (int)(partial.StartSeconds * SampleRate);
            var count = (int)(partial.LengthSeconds * SampleRate);
            if (count <= 0) continue;

            // Five milliseconds in, three out. Short enough to still read as
            // a tick, long enough that there is no step in the waveform.
            var attack = Math.Min((int)(0.005 * SampleRate), count / 2);
            var release = Math.Min((int)(0.003 * SampleRate), count / 2);

            for (var i = 0; i < count; i++)
            {
                var at = start + i;
                if (at < 0 || at >= samples.Length) continue;

                var seconds = i / (double)SampleRate;
                var through = i / (double)count;

                // Exponential decay: down to about a twentieth by the end,
                // which is where a struck note stops being audible.
                var decay = Math.Exp(-3.0 * through);

                var envelope = decay;
                if (i < attack) envelope *= i / (double)attack;
                if (i > count - release) envelope *= (count - i) / (double)release;

                var angle = 2 * Math.PI * partial.Frequency * seconds;
                var value =
                    Math.Sin(angle)
                    + partial.Brightness * 0.5 * Math.Sin(2 * angle)
                    + partial.Brightness * 0.18 * Math.Sin(3 * angle);

                // Normalised by the partial count the mix can reach, so a
                // bright note is not louder than a dull one at the same level.
                value /= 1 + partial.Brightness * 0.68;

                samples[at] += (float)(value * envelope * partial.Level);
            }
        }

        /*
         * Scaled to fit rather than clipped.
         *
         * Two notes that overlap can sum past full scale, and a clipped peak
         * is audible as a crack - exactly the artefact the attack ramp above
         * exists to avoid. Finding the real peak and scaling to just under
         * full scale keeps the relative levels and cannot distort.
         */
        var peak = 0f;
        foreach (var sample in samples) peak = Math.Max(peak, Math.Abs(sample));

        var scale = peak > 0.0001f ? 0.89f / peak : 0f;
        scale *= (float)Math.Clamp(gain, 0, 1);

        var pcm = new short[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            pcm[i] = (short)Math.Clamp(samples[i] * scale * short.MaxValue, short.MinValue, short.MaxValue);
        }

        return Wav(pcm);
    }

    /// <summary>A canonical 44-byte WAV header followed by the samples.</summary>
    private static byte[] Wav(short[] samples)
    {
        const short channels = 1;
        const short bitsPerSample = 16;
        var dataBytes = samples.Length * sizeof(short);

        using var stream = new MemoryStream(44 + dataBytes);
        using var writer = new BinaryWriter(stream);

        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());

        writer.Write("fmt "u8.ToArray());
        writer.Write(16);                                   // PCM header size
        writer.Write((short)1);                             // PCM, uncompressed
        writer.Write(channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * channels * bitsPerSample / 8); // byte rate
        writer.Write((short)(channels * bitsPerSample / 8));     // block align
        writer.Write(bitsPerSample);

        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in samples) writer.Write(sample);

        writer.Flush();
        return stream.ToArray();
    }
}
