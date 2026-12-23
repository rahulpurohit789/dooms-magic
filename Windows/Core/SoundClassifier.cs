namespace DoomsMagic;

/// Windows has no system sound classifier, so the cues are read from the signal itself.
/// Audio of any supported rate is brought to 16 kHz and described three ways:
///   · a 4 ms energy envelope against an adaptive noise floor finds sharp onsets,
///   · the attack, the decay and the spectrum of each onset separate a finger snap
///     from a clap, a knock and from the start of a word,
///   · a slower spectral view tracks speech, music and steady whistled tones.
/// Every tenth of a second it reports one frame in the shape the Mac classifier
/// reports, so the same gates decide what counts as a cue.
sealed class SoundClassifier
{
    public const string Snapping = "finger_snapping", Clapping = "clapping", Knocking = "knock",
        Whistling = "whistling", Speech = "speech", Music = "music", Noise = "noise", Silence = "silence";

    /// The seconds of sound each reported frame closes.
    public const double FrameInterval = 0.1;
    /// The stretch of recent sound that speech is judged over, as on the Mac.
    public const double WindowDuration = 0.75;

    const int Rate = 16000;
    const int Hop = 64;                 // 4 ms of envelope
    const int Bins = 512;               // 32 ms of spectrum
    const int ContextHops = 4;          // one spectral view every 16 ms
    const int FrameHops = 25;           // one reported frame every 100 ms
    const int DecisionHops = 40;        // an onset is judged 160 ms after it began
    const int QuietHops = 40;           // the stretch before an onset that must be quiet
    const int HeldFrames = 3;           // overlapping frames that repeat one cue
    const int SpeechViews = 47;         // 0.75 s of spectral views
    const int MusicViews = 125;         // 2 s of spectral views
    const int WhistleViews = 16;        // a tone must hold for a quarter second
    const double Quietest = -80;        // decibels below full scale

    const int RingMask = (1 << 15) - 1, EnvelopeMask = 1023, ViewMask = 127;
    const byte Active = 1, Voiced = 2, Tonal = 4;

    readonly Action<AudioClassificationFrame> deliverFrame;
    readonly Action fail;
    bool failed;

    // Rate conversion.
    double sourceRate, step, phase;
    bool primed;
    float previous;
    readonly double[] lowpass = new double[10];
    readonly double[] lowpassState = new double[4];

    // The last two seconds of sound and of its envelope.
    readonly float[] ring = new float[RingMask + 1];
    readonly double[] envelope = new double[EnvelopeMask + 1];
    long written, hops, frames;
    double hopEnergy;
    int hopFill;

    // Onsets.
    double floor = Quietest;
    long onset = -1, latest = -100000, earlier = -100000;
    double onsetFloor, onsetPeak;

    // Speech, music and tones.
    readonly byte[] views = new byte[ViewMask + 1];
    long viewCount;
    double contextFloor = Quietest;
    int toneRun;
    double toneFrequency, toneStrength;
    bool toneReported;

    // The cue being reported.
    string? cue, rival;
    double cueConfidence, rivalConfidence;
    int cueFrames;

    static readonly double[] hann = Enumerable.Range(0, Bins)
        .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Bins - 1))).ToArray();
    readonly double[] real = new double[Bins], imaginary = new double[Bins], power = new double[Bins / 2];

    public SoundClassifier(Action<AudioClassificationFrame> deliverFrame, Action fail)
    {
        this.deliverFrame = deliverFrame;
        this.fail = fail;
    }

    public static bool Supports(double rate) => rate >= 8000 && rate <= 384000;

    public void Analyze(float[] samples, double rate)
    {
        if (failed || samples.Length == 0) return;
        if (!Supports(rate)) { Fail(); return; }
        foreach (float sample in samples)
            if (!float.IsFinite(sample)) { Fail(); return; }

        // Full scale is the loudest a microphone can deliver; anything beyond it would overflow the filters.
        if (rate == Rate)
        {
            foreach (float sample in samples) Push(Math.Clamp(sample, -1f, 1f));
            return;
        }
        if (rate != sourceRate) Retune(rate);
        foreach (float raw in samples)
        {
            float sample = Math.Clamp(raw, -1f, 1f);
            float current = step > 1 ? Smooth(sample) : sample;
            if (!primed)
            {
                primed = true;
                previous = current;
                Push(current);
                phase = step;
                continue;
            }
            while (phase <= 1)
            {
                Push((float)(previous + (current - previous) * phase));
                phase += step;
            }
            phase -= 1;
            previous = current;
        }
    }

    /// Closes the stream with a short silence so that a sound at its very end is still judged.
    public void Finish()
    {
        if (failed) return;
        for (int i = 0; i < (DecisionHops + 2 * FrameHops) * Hop; i++) Push(0);
    }

    void Fail()
    {
        failed = true;
        fail();
    }

    void Retune(double rate)
    {
        sourceRate = rate;
        step = rate / Rate;
        phase = 0;
        primed = false;
        Array.Clear(lowpassState);
        // Two low-pass sections keep sound above the new band from folding into it.
        double[] sharpness = { 0.5412, 1.3066 };
        for (int section = 0; section < 2; section++)
        {
            double w = 2 * Math.PI * 7200 / rate, alpha = Math.Sin(w) / (2 * sharpness[section]);
            double a0 = 1 + alpha, b1 = (1 - Math.Cos(w)) / a0;
            lowpass[section * 5] = b1 / 2;
            lowpass[section * 5 + 1] = b1;
            lowpass[section * 5 + 2] = b1 / 2;
            lowpass[section * 5 + 3] = -2 * Math.Cos(w) / a0;
            lowpass[section * 5 + 4] = (1 - alpha) / a0;
        }
    }

    float Smooth(float sample)
    {
        double value = sample;
        for (int section = 0; section < 2; section++)
        {
            int c = section * 5, s = section * 2;
            double output = lowpass[c] * value + lowpassState[s];
            lowpassState[s] = lowpass[c + 1] * value - lowpass[c + 3] * output + lowpassState[s + 1];
            lowpassState[s + 1] = lowpass[c + 2] * value - lowpass[c + 4] * output;
            value = output;
        }
        return (float)value;
    }

    void Push(float sample)
    {
        ring[written++ & RingMask] = sample;
        hopEnergy += (double)sample * sample;
        if (++hopFill < Hop) return;
        double level = Decibels(hopEnergy / Hop);
        hopEnergy = 0;
        hopFill = 0;
        CloseHop(level);
    }

    static double Decibels(double meanSquare) => 10 * Math.Log10(meanSquare + 1e-12);

    double Envelope(long hop) => hop < 0 ? -120 : envelope[hop & EnvelopeMask];

    void CloseHop(double level)
    {
        envelope[hops & EnvelopeMask] = level;

        // An onset stands well clear of the noise floor and arrives within a few milliseconds.
        // A far stronger one takes over from a weaker sound that is still being judged.
        double recent = Math.Max(Envelope(hops - 2), Envelope(hops - 3));
        bool sharp = level >= Math.Max(floor + 15, -45) && level - recent >= 9;
        if (sharp && (onset < 0 || (hops - onset > 3 && level >= onsetPeak + 12)))
        {
            if (onset < 0) earlier = latest;
            latest = hops;
            onset = hops;
            onsetFloor = floor;
            onsetPeak = level;
        }
        else if (onset >= 0)
        {
            onsetPeak = Math.Max(onsetPeak, level);
            if (hops == onset + DecisionHops)
            {
                Judge();
                onset = -1;
            }
        }

        // The floor follows quiet quickly and rises slowly, 12 dB a second.
        if (level < floor) floor += (level - floor) * 0.05;
        else floor = Math.Min(level, floor + 12.0 * Hop / Rate);
        floor = Math.Max(floor, Quietest);

        hops++;
        if (hops % ContextHops == 0 && written >= Bins) View();
        if (hops % FrameHops == 0) Report();
    }

    static double Rise(double value, double from, double to) => Math.Clamp((value - from) / (to - from), 0, 1);
    static double Fall(double value, double from, double to) => 1 - Rise(value, from, to);

    /// Judges the sound that began at the onset: how fast it rose, how long it rang,
    /// how far it stood out, and where its energy sits in the spectrum.
    void Judge()
    {
        double peak = double.NegativeInfinity;
        long peakHop = onset;
        for (long hop = onset; hop <= onset + DecisionHops; hop++)
            if (Envelope(hop) > peak) { peak = Envelope(hop); peakHop = hop; }
        long last = onset;
        for (long hop = onset; hop <= onset + DecisionHops; hop++)
            if (Envelope(hop) >= peak - 20) last = hop;
        double before = -120;
        for (long hop = onset - QuietHops; hop <= onset - 2; hop++) before = Math.Max(before, Envelope(hop));

        double attack = peakHop - onset;
        double extent = (last - onset + 1) * 1000.0 * Hop / Rate;
        double contrast = peak - before;
        double clearance = peak - onsetFloor;

        long start = Math.Max(0, (onset - 1) * Hop);
        for (int i = 0; i < Bins; i++)
        {
            real[i] = start + i < written ? ring[(start + i) & RingMask] : 0;
            imaginary[i] = 0;
        }
        Transform();
        double low = Band(100, 1000), middle = Band(1000, 2000), high = Band(2000, 8000);
        double total = low + middle + high + 1e-20;
        double centroid = 0;
        for (int bin = 4; bin < Bins / 2; bin++) centroid += bin * (double)Rate / Bins * power[bin];
        centroid /= total;
        low /= total;
        middle /= total;

        // Shared by every sharp cue: a fast attack out of quiet, well above the room,
        // and not one more click in a run of them, as typing is.
        double apart = (onset - earlier) * (double)Hop / Rate;
        double sharp = Fall(attack, 3, 6) * Rise(contrast, 12, 20) * Rise(clearance, 15, 25) * Rise(apart, 0.3, 0.6);
        var scores = new (string Identifier, double Score)[]
        {
            // A snap is over within a few hundredths of a second and rings high.
            (Snapping, sharp * Fall(extent, 40, 72) * Rise(centroid, 1800, 2600) * Fall(low, 0.08, 0.25)),
            // A clap rings longer and spreads across the middle of the spectrum.
            (Clapping, sharp * Rise(extent, 16, 32) * Fall(extent, 140, 164) * Rise(low + middle, 0.15, 0.35) *
                Rise(centroid, 700, 1100) * Fall(centroid, 3000, 4000)),
            // A knock is a dull thud: nearly all of it sits low.
            (Knocking, sharp * Fall(extent, 120, 164) * Rise(low, 0.6, 0.8) * Fall(centroid, 700, 1100))
        };
        Array.Sort(scores, (a, b) => b.Score.CompareTo(a.Score));
        if (!(scores[0].Score >= 0.5)) return;
        Hold(scores[0].Identifier, scores[0].Score, scores[1].Identifier, scores[1].Score);
    }

    void Hold(string identifier, double score, string? other, double otherScore)
    {
        cue = identifier;
        cueConfidence = 0.999 * score;
        rival = other;
        rivalConfidence = 0.999 * otherScore;
        cueFrames = HeldFrames;
    }

    double Band(double from, double to)
    {
        double sum = 0;
        int first = (int)Math.Ceiling(from * Bins / Rate), end = Math.Min(Bins / 2, (int)Math.Ceiling(to * Bins / Rate));
        for (int bin = first; bin < end; bin++) sum += power[bin];
        return sum;
    }

    /// One spectral view of the last 32 ms: is it sound at all, is it voiced, is it a single tone.
    void View()
    {
        double energy = 0;
        for (int i = 0; i < Bins; i++)
        {
            double sample = ring[(written - Bins + i) & RingMask];
            energy += sample * sample;
            real[i] = sample * hann[i];
            imaginary[i] = 0;
        }
        Transform();
        double level = Decibels(energy / Bins);
        double total = Band(100, 8000) + 1e-20;
        double low = Band(100, 1000) / total;

        // Peaks against their own neighbourhood: harmonics stand out, any kind of noise does not.
        double logSum = 0, sum = 0;
        int count = 0;
        for (int bin = 4; bin < 128; bin++)
        {
            double around = 0;
            int wide = 0;
            for (int near = Math.Max(4, bin - 8); near <= Math.Min(Bins / 2 - 1, bin + 8); near++, wide++) around += power[near];
            double ratio = power[bin] / (around / wide + 1e-20);
            logSum += Math.Log(ratio + 1e-9);
            sum += ratio;
            count++;
        }
        double flatness = Math.Exp(logSum / count) / (sum / count + 1e-20);

        int strongest = 16;
        for (int bin = 16; bin <= 160; bin++) if (power[bin] > power[strongest]) strongest = bin;
        double tone = 0;
        for (int bin = strongest - 2; bin <= strongest + 2; bin++) tone += power[bin];
        double dominance = tone / total;
        double frequency = strongest * (double)Rate / Bins;

        bool active = level >= Math.Max(contextFloor + 9, -50);
        bool single = active && dominance >= 0.8;
        bool harmonic = active && !single && flatness <= 0.35;
        byte flags = 0;
        if (active) flags |= Active;
        if (harmonic) flags |= Tonal;
        if (harmonic && low >= 0.5) flags |= Voiced;
        views[viewCount++ & ViewMask] = flags;

        // Steady noise becomes the new floor. Tonal sound never does, so music keeps counting as music.
        if (level < contextFloor) contextFloor += (level - contextFloor) * 0.1;
        else if (!harmonic && !single) contextFloor = Math.Min(level, contextFloor + 1.0 * ContextHops * Hop / Rate);
        contextFloor = Math.Max(contextFloor, Quietest);

        if (single && (toneRun == 0 || Math.Abs(frequency - toneFrequency) <= 0.12 * toneFrequency))
        {
            toneRun++;
            toneStrength += dominance;
        }
        else
        {
            toneRun = single ? 1 : 0;
            toneStrength = single ? dominance : 0;
            toneReported = false;
        }
        toneFrequency = frequency;
        if (toneRun >= WhistleViews && !toneReported)
        {
            toneReported = true;
            Hold(Whistling, Math.Min(1, toneStrength / toneRun), null, 0);
        }
    }

    double Share(byte flag, int span)
    {
        int found = 0;
        for (long view = Math.Max(0, viewCount - span); view < viewCount; view++)
            if ((views[view & ViewMask] & flag) != 0) found++;
        return (double)found / span;
    }

    void Report()
    {
        double timestamp = frames++ * FrameInterval;
        double music = Rise(Share(Active, MusicViews), 0.75, 0.92) * Rise(Share(Tonal, MusicViews), 0.3, 0.6);
        double speech = Rise(Share(Voiced, SpeechViews), 0.08, 0.35);
        speech *= 1 - music;
        double activity = Share(Active, SpeechViews);

        string top;
        double confidence;
        var others = new List<(string Identifier, double Confidence)> { (Speech, speech), (Music, music) };
        if (cueFrames > 0)
        {
            cueFrames--;
            top = cue!;
            confidence = cueConfidence;
            if (rival != null) others.Add((rival, rivalConfidence));
        }
        else if (music >= 0.3 && music >= speech)
        {
            (top, confidence) = (Music, music);
            others.RemoveAt(1);
        }
        else if (speech >= 0.3)
        {
            (top, confidence) = (Speech, speech);
            others.RemoveAt(0);
        }
        else
        {
            (top, confidence) = activity > 0.1 ? (Noise, activity) : (Silence, 1 - activity);
        }

        var second = others.OrderByDescending(other => other.Confidence).First();
        deliverFrame(new AudioClassificationFrame(timestamp, top, confidence)
        {
            CompetingIdentifier = second.Confidence > 0.01 ? second.Identifier : null,
            CompetingConfidence = second.Confidence > 0.01 ? second.Confidence : null,
            MusicConfidence = music,
            SpeechConfidence = speech
        });
    }

    /// Fills the power spectrum from the 512 samples in the work buffers.
    void Transform()
    {
        for (int i = 1, j = 0; i < Bins; i++)
        {
            int bit = Bins >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }
        for (int length = 2; length <= Bins; length <<= 1)
        {
            double angle = -2 * Math.PI / length;
            double stepReal = Math.Cos(angle), stepImaginary = Math.Sin(angle);
            for (int i = 0; i < Bins; i += length)
            {
                double turnReal = 1, turnImaginary = 0;
                for (int k = 0; k < length / 2; k++)
                {
                    int a = i + k, b = a + length / 2;
                    double r = real[b] * turnReal - imaginary[b] * turnImaginary;
                    double m = real[b] * turnImaginary + imaginary[b] * turnReal;
                    real[b] = real[a] - r;
                    imaginary[b] = imaginary[a] - m;
                    real[a] += r;
                    imaginary[a] += m;
                    double next = turnReal * stepReal - turnImaginary * stepImaginary;
                    turnImaginary = turnReal * stepImaginary + turnImaginary * stepReal;
                    turnReal = next;
                }
            }
        }
        for (int bin = 0; bin < Bins / 2; bin++) power[bin] = real[bin] * real[bin] + imaginary[bin] * imaginary[bin];
    }
}

/// Controlled media: the same synthetic sounds for the tests and for the desktop checks.
/// Levels are peak amplitudes between 0 and 1.
static class SoundFixture
{
    public static float[] Silence(double seconds, double rate = 16000) => new float[(int)(seconds * rate)];

    public static float[] Noise(double seconds, double level, int seed = 1, double rate = 16000)
    {
        var random = new Random(seed);
        var samples = Silence(seconds, rate);
        for (int i = 0; i < samples.Length; i++) samples[i] = (float)(level * (random.NextDouble() * 2 - 1));
        return samples;
    }

    /// A finger snap: a few high resonances that die away within hundredths of a second.
    public static float[] Snap(double level = 0.8, double rate = 16000)
    {
        var samples = Silence(0.06, rate);
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / rate;
            double ring = 0.5 * Math.Sin(2 * Math.PI * 2400 * t) + 0.35 * Math.Sin(2 * Math.PI * 3300 * t + 1) +
                0.25 * Math.Sin(2 * Math.PI * 4500 * t + 2);
            samples[i] = (float)(level * Math.Exp(-t / 0.004) * ring / 1.1);
        }
        return samples;
    }

    /// A hand clap: a burst of mid-band noise that rings several times longer than a snap.
    public static float[] Clap(double level = 0.8, int seed = 7, double rate = 16000)
    {
        var samples = Band(Noise(0.25, 1, seed, rate), 1500, 0.8, rate);
        for (int i = 0; i < samples.Length; i++) samples[i] *= (float)Math.Exp(-i / rate / 0.022);
        return Scaled(samples, level);
    }

    /// A knock on wood: a low thud.
    public static float[] Knock(double level = 0.8, double rate = 16000)
    {
        var samples = Silence(0.2, rate);
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / rate;
            samples[i] = (float)(Math.Exp(-t / 0.025) * (Math.Sin(2 * Math.PI * 180 * t) + 0.6 * Math.Sin(2 * Math.PI * 320 * t)));
        }
        return Scaled(samples, level);
    }

    /// A whistled note with a little vibrato.
    public static float[] Whistle(double seconds = 0.6, double level = 0.4, double rate = 16000)
    {
        var samples = Silence(seconds, rate);
        double angle = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / rate, edge = Math.Min(1, Math.Min(t, seconds - t) / 0.02);
            angle += 2 * Math.PI * (1800 + 25 * Math.Sin(2 * Math.PI * 5 * t)) / rate;
            samples[i] = (float)(level * edge * Math.Sin(angle));
        }
        return samples;
    }

    /// Speech-like sound: voiced syllables with moving formants, pauses, and the bursts
    /// of consonants before and after some of them.
    public static float[] Speech(double seconds, double pitch = 120, double level = 0.4, int seed = 3, double rate = 16000)
    {
        var random = new Random(seed);
        var samples = Silence(seconds, rate);
        double at = 0.05;
        while (at < seconds - 0.4)
        {
            double length = 0.12 + 0.14 * random.NextDouble();
            double tone = pitch * (0.9 + 0.2 * random.NextDouble()), glide = 0.9 + 0.2 * random.NextDouble();
            double first = 300 + 500 * random.NextDouble(), second = 900 + 1400 * random.NextDouble();
            if (random.NextDouble() < 0.3) Burst(samples, at - 0.02, 0.008, 0.5 * level, random, rate);
            int begin = (int)(at * rate), count = (int)(length * rate);
            double angle = 0;
            for (int i = 0; i < count && begin + i < samples.Length; i++)
            {
                double t = i / rate, progress = t / length;
                double shape = Math.Min(1, Math.Min(t / 0.03, (length - t) / 0.05));
                angle += 2 * Math.PI * tone * (1 + (glide - 1) * progress) / rate;
                double value = 0, weight = 0;
                for (int harmonic = 1; harmonic * tone < 3800; harmonic++)
                {
                    double f = harmonic * tone;
                    double gain = Peak(f, first, 90) + 0.6 * Peak(f, second, 120) + 0.25 * Peak(f, 2500, 160) + 0.02;
                    value += gain * Math.Sin(harmonic * angle);
                    weight += gain;
                }
                samples[begin + i] += (float)(level * shape * value / weight * 2.5);
            }
            if (random.NextDouble() < 0.3) Burst(samples, at + length + 0.07, 0.012, 0.3 * level, random, rate);
            at += length + 0.04 + 0.12 * random.NextDouble();
        }
        return Limited(samples);
    }

    /// Music-like sound: sustained chords that change without a gap, a low drum and a hi-hat.
    public static float[] Music(double seconds, double level = 0.3, int seed = 5, double rate = 16000)
    {
        var random = new Random(seed);
        var samples = Silence(seconds, rate);
        double[][] chords = { new[] { 220.0, 277.2, 329.6 }, new[] { 196.0, 246.9, 293.7 }, new[] { 261.6, 329.6, 392.0 } };
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / rate, value = 0;
            foreach (double note in chords[(int)(t / 0.5) % chords.Length])
                for (int harmonic = 1; harmonic <= 6; harmonic++)
                    value += Math.Sin(2 * Math.PI * note * harmonic * t) / harmonic;
            double beat = t % 0.5, hat = t % 0.25;
            value += 2.5 * Math.Exp(-beat / 0.05) * Math.Sin(2 * Math.PI * 60 * beat);
            value += 1.2 * Math.Exp(-hat / 0.008) * (random.NextDouble() * 2 - 1);
            samples[i] = (float)(level * (1 + 0.1 * Math.Sin(2 * Math.PI * 3 * t)) * value / 5);
        }
        return Limited(samples);
    }

    /// Adds a sound to a longer recording, starting at the given second.
    public static float[] Place(float[] recording, double at, float[] sound, double rate = 16000)
    {
        int begin = (int)(at * rate);
        for (int i = 0; i < sound.Length && begin + i < recording.Length; i++)
            recording[begin + i] = Math.Clamp(recording[begin + i] + sound[i], -1f, 1f);
        return recording;
    }

    /// A mono 16-bit WAV file.
    public static byte[] Wave(float[] samples, int rate = 16000)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + samples.Length * 2);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(samples.Length * 2);
        foreach (float sample in samples) writer.Write((short)Math.Round(Math.Clamp(sample, -1f, 1f) * 32767));
        writer.Flush();
        return stream.ToArray();
    }

    static double Peak(double frequency, double center, double width) =>
        1 / (1 + Math.Pow((frequency - center) / width, 2));

    static void Burst(float[] samples, double at, double length, double level, Random random, double rate)
    {
        int begin = Math.Max(0, (int)(at * rate)), count = (int)(length * rate);
        float last = 0;
        for (int i = 0; i < count && begin + i < samples.Length; i++)
        {
            float value = (float)(random.NextDouble() * 2 - 1);
            samples[begin + i] += (float)(level * (value - last) / 2);
            last = value;
        }
    }

    static float[] Band(float[] samples, double center, double sharpness, double rate)
    {
        double w = 2 * Math.PI * center / rate, alpha = Math.Sin(w) / (2 * sharpness), a0 = 1 + alpha;
        double b0 = alpha / a0, a1 = -2 * Math.Cos(w) / a0, a2 = (1 - alpha) / a0;
        double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i], y = b0 * x - b0 * x2 - a1 * y1 - a2 * y2;
            (x2, x1, y2, y1) = (x1, x, y1, y);
            samples[i] = (float)y;
        }
        return samples;
    }

    static float[] Scaled(float[] samples, double level)
    {
        float peak = samples.Max(sample => Math.Abs(sample));
        if (peak > 0) for (int i = 0; i < samples.Length; i++) samples[i] = (float)(samples[i] * level / peak);
        return samples;
    }

    static float[] Limited(float[] samples)
    {
        for (int i = 0; i < samples.Length; i++) samples[i] = Math.Clamp(samples[i], -1f, 1f);
        return samples;
    }
}
