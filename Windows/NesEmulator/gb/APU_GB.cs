using System;
using System.IO;

namespace NesEmulator.Gb;

/// <summary>Read-only snapshot of one GB sound channel, for bridges that re-voice GB audio on other sound chips.</summary>
public readonly struct GbApuChannelView
{
    public readonly bool Enabled, DacOn, Left, Right;
    /// <summary>Current volume 0-15. For the wave channel: the output level mapped to 0/15/7/3 (mute/100%/50%/25%).</summary>
    public readonly int Volume;
    /// <summary>Wave channel only: the raw NR32 output level code 0-3.</summary>
    public readonly int WaveLevelCode;
    /// <summary>11-bit period register value (pulse/wave); 0 for noise.</summary>
    public readonly int Period;
    /// <summary>Pulse only: duty 0-3 (12.5/25/50/75%).</summary>
    public readonly int Duty;
    /// <summary>Noise only: NR43 clock shift 0-15, divisor code 0-7, and the 7-bit (short) LFSR mode.</summary>
    public readonly int NoiseShift, NoiseDivisorCode;
    public readonly bool NoiseShortMode;

    public GbApuChannelView(bool enabled, bool dacOn, bool left, bool right, int volume, int waveLevelCode, int period,
        int duty, int noiseShift, int noiseDivisorCode, bool noiseShortMode)
    {
        Enabled = enabled; DacOn = dacOn; Left = left; Right = right; Volume = volume; WaveLevelCode = waveLevelCode;
        Period = period; Duty = duty; NoiseShift = noiseShift; NoiseDivisorCode = noiseDivisorCode; NoiseShortMode = noiseShortMode;
    }
}

/// <summary>
/// Game Boy / Game Boy Color sound: two pulse channels (the first with sweep), the wave channel and noise.
/// The unit runs on a 2 MHz clock (half the 4.194304 MHz base clock); the board reports both edges of the DIV bit that clocks the
/// 512 Hz DIV-APU ("frame sequencer"). Start-up delays, the duty position that survives a trigger, the envelope's clock line and
/// lock, NRx2 "zombie" writes, the sweep's delayed calculation and the noise counter's alignment follow what SameSuite's apu tests
/// measure through PCM12/PCM34 on CPU CGB E (the model is the one SameBoy documents for those tests), cross-checked with blargg's
/// dmg_sound / cgb_sound and gambatte's sound tests. Where older chip revisions are said to differ (CPU CGB C and earlier, the DMG)
/// and no test in the collection shows it, the unit behaves as the tested one.
/// Output is box-filtered to 48 kHz stereo and high-passed like the real output capacitor.
/// Sources: Pan Docs "Audio", "Audio Registers", "Audio details"; blargg's dmg_sound / cgb_sound notes; SameSuite apu.
/// </summary>
public sealed class APU_GB : IGbApu
{
    /// <summary>Channels the sound monitor (BrokenDev D8) silences, one bit each (1 pulse 1, 2 pulse 2, 4 wave, 8 noise): 0, and nothing changes, unless its window is open and a channel muted. Only the mix: NR52 and every register read as before.</summary>
    public int DebugMute;
    public string CoreName => "GB";
    private const int BaseClock = 4194304;
    public int SampleRate => 48000;

    public readonly GbModel Model;
    public readonly byte[] WaveRam = new byte[16];
    /// <summary>Butchering mode (corruption/Butcher.cs): the wave channel's sample fetch pins. Null when off.</summary>
    public Butcher? Butcher;

    /// <summary>Optional hook for the plugin's "push an instrument into the running game" (null, the default, leaves the unit exactly as it always was). See <see cref="IGbApuOverride"/>.</summary>
    public IGbApuOverride? Override { get; set; }

    // Read-back OR masks for FF10-FF2F.
    private static readonly byte[] ReadMask =
    {
        0x80, 0x3F, 0x00, 0xFF, 0xBF,  0xFF, 0x3F, 0x00, 0xFF, 0xBF,
        0x7F, 0xFF, 0x9F, 0xFF, 0xBF,  0xFF, 0xFF, 0x00, 0x00, 0xBF,
        0x00, 0x00, 0x70,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
    };
    // Bit n set = duty step n outputs high.
    private static readonly byte[] DutyMask = { 0x80, 0x81, 0xE1, 0x7E };
    private static readonly int[] LengthMax = { 64, 64, 256, 64 };

    private readonly byte[] regs = new byte[0x20];   // FF10-FF2F as last written
    private bool power;
    // The DIV-APU ("frame sequencer"): events since power on, mod 8. Odd count after the step = length, 3 mod 4 = sweep, 7 = envelope.
    private int fsStep;
    private int skipDiv;              // power-on glitch: 1 = the next DIV-APU event is skipped, 2 = it was skipped (the one after does not count)
    private int lfDiv = 1;            // phase of the 2 MHz APU clock against the 1 MHz one
    private int tHalf;                // an odd T-cycle carried to the next Tick (the unit runs at 2 MHz)
    private bool externalRise;        // the board reports DIV's rising edges itself (else: 4096 T after each falling edge)
    private int riseLeft;             // T-cycles to the self-timed rising edge; 0 = none pending
    private bool divHigh;             // level of the DIV bit that clocks the DIV-APU, as far as the edges reported tell

    // Per channel (0 pulse1, 1 pulse2, 2 wave, 3 noise)
    private readonly bool[] enabled = new bool[4];
    private readonly bool[] lenEnabled = new bool[4];
    private readonly int[] length = new int[4];        // clocks left; 0 = expired
    private readonly int[] freq = new int[4];          // 11-bit period value (pulse/wave)
    private readonly int[] volume = new int[4];        // envelope volume (pulse/noise)
    private readonly int[] volCountdown = new int[4];  // envelope period counter
    private readonly bool[] envClock = new bool[4];    // the envelope's clock line is high (it ticks on the next DIV-APU event)
    private readonly bool[] envLocked = new bool[4];   // the envelope reached its end and no longer moves (until a trigger)
    private readonly bool[] envShouldLock = new bool[4];
    private readonly int[] samples = new int[4];       // the digital output each channel last drove (what PCM12/PCM34 show)

    // Pulses: 2 MHz ticks to the next duty step minus one; the duty position survives a trigger (only power-off resets it)
    private readonly int[] sqCountdown = new int[2];
    private readonly int[] dutyPos = new int[2];
    private readonly bool[] sqSuppressed = new bool[2];  // started from off: outputs 0 until its first duty step
    private readonly bool[] sqDidTick = new bool[2];

    // Sweep (channel 1)
    private int sweepCountdown;       // counts up to 7
    private int sweepCalcCountdown;   // 2 MHz ticks to the end of the running frequency calculation; 0 = none
    private int sweepAddend, sweepShadow, sweepCompletedAddend, sweepRestartHold;
    private bool sweepUnshifted, sweepShadowLoaded, sweepOn;

    // Wave
    private int waveTimer;            // 2 MHz ticks to the next sample fetch
    private int wavePos;              // index 0-31 of the last sample fetched
    private byte waveBuffer;          // last byte fetched
    private bool waveFetched;         // the fetch happened on the 2 MHz tick just before this CPU access (the DMG's access window)

    // Noise: a 14-bit counter clocked every "divisor" ticks; the LFSR steps on a rising edge of the counter bit NR43 selects
    private int lfsr;                 // 15 bits, 0 after a trigger; bit 0 is the output
    private int noiseCounter, noiseCountdown, noiseDelta, noiseAlignment, noiseDelayedStart;
    private bool noiseReloaded;       // the counter reloaded on the tick just before this CPU access

    // Mixer / resampler
    private float mixL, mixR;
    private double accL, accR;
    private int accN, sampleLeft = 87, sampleErr;
    private float capL, capR;
    private readonly float hpFactor = (float)Math.Pow(0.999958, BaseClock / 48000.0);
    private readonly short[] ring = new short[1 << 16];
    private int ringHead, ringCount;

    public APU_GB(GbModel model)
    {
        Model = model;
        if (model == GbModel.Cgb)
            for (int i = 0; i < 16; i++) WaveRam[i] = (byte)((i & 1) != 0 ? 0xFF : 0x00);
    }

    private bool Dmg => Model == GbModel.Dmg;

    public void ResetPostBoot()
    {
        WriteRegister(0x26, 0x00);
        WriteRegister(0x26, 0x80);
        fsStep = Dmg ? 1 : 0; skipDiv = 0;      // the boot ROM switched the unit on long ago: no power-on glitch pending
        WriteRegister(0x10, 0x80);
        WriteRegister(0x11, 0x80);
        WriteRegister(0x12, 0xF3);
        WriteRegister(0x13, 0xC1);
        WriteRegister(0x14, 0x87);
        volume[0] = 0;                // the boot chime has decayed; channel 1 stays on but silent
        envLocked[0] = true;
        samples[0] = 0;
        // Where the boot chime left the duty unit (fitted on the gambatte tests that never power-cycle the unit).
        sqSuppressed[0] = false; dutyPos[0] = Dmg ? 2 : 6; sqCountdown[0] = Dmg ? 13 : 75;
        WriteRegister(0x21, 0x00);    // noise envelope register (NR42)
        WriteRegister(0x24, 0x77);
        WriteRegister(0x25, 0xF3);
        Remix();
    }

    // ---- Channel views ----

    public GbApuChannelView Channel(int n)
    {
        bool left = (regs[0x15] & (0x10 << n)) != 0, right = (regs[0x15] & (1 << n)) != 0;
        switch (n)
        {
            case 0:
            case 1:
                return new GbApuChannelView(enabled[n], PulseNoiseDac(n), left, right, volume[n], 0, freq[n],
                    regs[n * 5 + 1] >> 6, 0, 0, false);
            case 2:
            {
                int code = (regs[0x0C] >> 5) & 3;
                return new GbApuChannelView(enabled[2], (regs[0x0A] & 0x80) != 0, left, right,
                    code switch { 1 => 15, 2 => 7, 3 => 3, _ => 0 }, code, freq[2], 0, 0, 0, false);
            }
            default:
            {
                byte nr43 = regs[0x12];
                return new GbApuChannelView(enabled[3], PulseNoiseDac(3), left, right, volume[3], 0, 0, 0,
                    nr43 >> 4, nr43 & 7, (nr43 & 8) != 0);
            }
        }
    }

    public int NR50 => regs[0x14];
    public int NR51 => regs[0x15];
    public bool PowerOn => power;

    // ---- Timing ----

    public void Tick(int tCycles)
    {
        if (riseLeft > 0 && !externalRise)
        {
            // Self-timed rising edge of the DIV bit, for hosts that only report the falling one (half a period after it).
            if (tCycles >= riseLeft)
            {
                int first = riseLeft;
                riseLeft = 0;
                Run(first);
                DivRise();
                tCycles -= first;
            }
            else riseLeft -= tCycles;
        }
        Run(tCycles);
    }

    private void Run(int tCycles)
    {
        tCycles += tHalf;
        tHalf = tCycles & 1;
        int ticks = tCycles >> 1;
        while (ticks > 0)
        {
            int n = ticks;
            if (power)
            {
                if (noiseDelayedStart > 0 && noiseDelayedStart < n) n = noiseDelayedStart;
                if (SweepCalcRunning && sweepCalcCountdown < n) n = sweepCalcCountdown;
                if (enabled[0] && sqCountdown[0] < n) n = sqCountdown[0] + 1;
                if (enabled[1] && sqCountdown[1] < n) n = sqCountdown[1] + 1;
                if (enabled[2] && waveTimer < n) n = waveTimer;
                if (enabled[3] || Dmg)
                {
                    if (noiseCountdown == 0) noiseCountdown = NoiseDivisor();
                    if (noiseCountdown < n) n = noiseCountdown;
                }
            }
            if (n < 1) n = 1;
            Accumulate(n * 2);
            ticks -= n;
            if (!power) continue;

            bool dirty = false, startNoise = false;
            waveFetched = false; noiseReloaded = false;
            if (noiseDelayedStart > 0 && (noiseDelayedStart -= n) == 0) startNoise = true;
            lfDiv ^= n & 1;
            noiseAlignment += n;

            if (sweepRestartHold > 0) sweepRestartHold = sweepRestartHold > n ? sweepRestartHold - n : 0;
            if (SweepCalcRunning && (sweepCalcCountdown -= n) == 0)
            {
                // The overflow check comes only now, some ticks after the frequency was changed (or after a trigger).
                if (sweepRestartHold == 0) { sweepShadow = freq[0]; sweepShadowLoaded = true; }
                if ((regs[0x00] & 8) != 0) sweepAddend ^= 0x7FF;
                if (sweepShadow + sweepAddend > 0x7FF && (regs[0x00] & 8) == 0) { enabled[0] = false; samples[0] = 0; dirty = true; }
                sweepCompletedAddend = sweepAddend;
            }
            for (int c = 0; c < 2; c++)
            {
                if (!enabled[c]) continue;
                if (n > sqCountdown[c])
                {
                    sqCountdown[c] = (freq[c] ^ 0x7FF) * 2 + 1;
                    dutyPos[c] = (dutyPos[c] + 1) & 7;
                    sqSuppressed[c] = false;
                    sqDidTick[c] = true;
                    UpdateSquareSample(c);
                    dirty = true;
                }
                else sqCountdown[c] -= n;
            }

            if (enabled[2] && (waveTimer -= n) == 0)
            {
                waveTimer = 2048 - freq[2];
                wavePos = (wavePos + 1) & 31;
                waveBuffer = Butcher?.SampleFaults != null ? Butcher.SampleRead(wavePos >> 1, 4, a => WaveRam[a & 15]) : WaveRam[wavePos >> 1];
                waveFetched = true;
                UpdateWaveSample();
                dirty = true;
            }

            if (enabled[3] || Dmg)
            {
                if ((noiseCountdown -= n) == 0)
                {
                    noiseCountdown = NoiseDivisor() + noiseDelta;
                    noiseDelta = 0;
                    int shift = regs[0x12] >> 4;
                    bool oldBit = (noiseCounter >> shift & 1) != 0;
                    noiseCounter = (noiseCounter + 1) & 0x3FFF;
                    if (!oldBit && (noiseCounter >> shift & 1) != 0) { StepLfsr((regs[0x12] & 8) != 0); dirty = true; }
                    noiseReloaded = true;
                }
            }

            if (startNoise) { TriggerNoise(); WriteLengthEnable(3, regs[0x13]); dirty = true; }
            if (dirty) Remix();
        }
    }

    /// <summary>
    /// <paramref name="calls"/> times Tick(<paramref name="tPerCall"/>) at once (2 or 4 T-cycles a call), with bit-identical samples
    /// and state: the board lets the unit fall behind and calls this before anything looks at it or changes it. It goes from one
    /// channel event to the next instead of from one M-cycle to the next, and only a noise step that reaches the output is an event.
    ///
    /// The mix is summed in doubles from products "level x T-cycles" rounded to float. Every level is a multiple of 2^-27 and at most
    /// 4 (see Remix), so the double sums are exact in any order and grouping, and so are the products by 1, 2 and 4. The one rounding
    /// that shows is a product by 3: it happens at single speed only, when a sample ends 1 or 3 T-cycles into an M-cycle that no
    /// event split in two. <see cref="AccumulateRun"/> adds that rounding error back.
    /// </summary>
    internal void TickMany(int calls, int tPerCall)
    {
        if (riseLeft > 0 && !externalRise || Butcher != null || tPerCall != 2 && tPerCall != 4) { while (calls-- > 0) Tick(tPerCall); return; }
        // A running sweep calculation (up to 19 ticks) can switch channel 1 off, and a delayed noise start (6 ticks) begins a channel:
        // these stay M-cycle by M-cycle, because where a channel's timer stops depends on it. Both start in a register write or a
        // DIV-APU event, never on the way.
        while (calls > 0 && power && (SweepCalcRunning || noiseDelayedStart > 0)) { Tick(tPerCall); calls--; }
        int ticks = calls * tPerCall >> 1, at = 0;   // at: 2 MHz ticks since the first M-cycle's start
        bool byFour = tPerCall == 4;
        while (ticks > 0)
        {
            int n = ticks;
            bool noiseRuns = false;
            int noiseStep = 0, reloads = 0;   // ticks and reloads to the next LFSR step, when it can change the output
            if (power)
            {
                if (enabled[0] && sqCountdown[0] < n) n = sqCountdown[0] + 1;
                if (enabled[1] && sqCountdown[1] < n) n = sqCountdown[1] + 1;
                if (enabled[2] && waveTimer < n) n = waveTimer;
                if (enabled[3] || Dmg)
                {
                    noiseRuns = true;
                    if (noiseCountdown == 0) noiseCountdown = NoiseDivisor();
                    // At volume 0 the output stays 0 whatever the LFSR does: its steps are caught up with, not waited for.
                    if (enabled[3] && (volume[3] | samples[3]) != 0)
                    {
                        reloads = ReloadsToNoiseStep();
                        if (reloads != 0)
                        {
                            noiseStep = reloads == 1 ? noiseCountdown : noiseCountdown + noiseDelta + (reloads - 1) * NoiseDivisor();
                            if (noiseStep < n) n = noiseStep;
                        }
                    }
                }
            }
            if (n < 1) n = 1;
            AccumulateRun(n * 2, at * 2, byFour, noiseRuns);
            at += n; ticks -= n;
            if (!power) continue;

            // A mix only has to be made again when an output moved (or the sound monitor's mute did).
            bool dirty = DebugMute != mixedMute;
            waveFetched = false; noiseReloaded = false;
            lfDiv ^= n & 1;
            noiseAlignment += n;

            if (sweepRestartHold > 0) sweepRestartHold = sweepRestartHold > n ? sweepRestartHold - n : 0;
            for (int c = 0; c < 2; c++)
            {
                if (!enabled[c]) continue;
                if (n > sqCountdown[c])
                {
                    sqCountdown[c] = (freq[c] ^ 0x7FF) * 2 + 1;
                    dutyPos[c] = (dutyPos[c] + 1) & 7;
                    sqSuppressed[c] = false;
                    sqDidTick[c] = true;
                    int was = samples[c];
                    UpdateSquareSample(c);
                    if (samples[c] != was) dirty = true;
                }
                else sqCountdown[c] -= n;
            }

            if (enabled[2] && (waveTimer -= n) == 0)
            {
                waveTimer = 2048 - freq[2];
                wavePos = (wavePos + 1) & 31;
                waveBuffer = WaveRam[wavePos >> 1];
                waveFetched = true;
                int was = samples[2];
                UpdateWaveSample();
                if (samples[2] != was) dirty = true;
            }

            if (noiseRuns)
            {
                int was = samples[3];
                if (noiseStep != 0 && n == noiseStep)
                {
                    noiseCountdown = NoiseDivisor() + (reloads == 1 ? noiseDelta : 0);
                    noiseDelta = 0;
                    noiseCounter = (noiseCounter + reloads) & 0x3FFF;
                    noiseReloaded = true;
                    StepLfsr((regs[0x12] & 8) != 0);
                }
                else AdvanceNoise(n);
                if (samples[3] != was) dirty = true;
            }
            if (dirty) Remix();
        }
    }

    /// <summary>Which of the noise counter's coming reloads steps the LFSR (1 = the next; 0 = none ever: the selected bit never rises).</summary>
    private int ReloadsToNoiseStep()
    {
        int shift = regs[0x12] >> 4;
        if (shift > 13) return 0;
        int span = 2 << shift, reloads = (1 << shift) - (noiseCounter & (span - 1));
        return reloads > 0 ? reloads : reloads + span;
    }

    /// <summary>The noise timer <paramref name="n"/> ticks on, with every reload and LFSR step in them.</summary>
    private void AdvanceNoise(int n)
    {
        if (n < noiseCountdown) { noiseCountdown -= n; return; }
        int divisor = NoiseDivisor(), left = n - noiseCountdown, reloads = 1, period = divisor + noiseDelta;
        noiseDelta = 0;
        if (left < period) noiseCountdown = period - left;
        else
        {
            left -= period;
            reloads += 1 + left / divisor; left %= divisor;
            noiseCountdown = divisor - left;
        }
        noiseReloaded = left == 0;
        int shift = regs[0x12] >> 4, steps = 0;
        if (shift <= 13)
        {
            // Rises of the selected bit: how often the counter passes half a span.
            int half = 1 << shift, low = noiseCounter & (2 * half - 1);
            steps = (low + half + reloads >> shift + 1) - (low + half >> shift + 1);
        }
        noiseCounter = (noiseCounter + reloads) & 0x3FFF;
        for (int i = 0; i < steps; i++) StepLfsr((regs[0x12] & 8) != 0);
    }

    /// <summary>Accumulate for a run of <paramref name="t"/> T-cycles with one mix, starting <paramref name="start"/> T-cycles after an
    /// M-cycle boundary, with the float rounding of the M-cycle by M-cycle sum (see <see cref="TickMany"/>).</summary>
    private void AccumulateRun(int t, int start, bool byFour, bool noiseRuns)
    {
        if (t < sampleLeft)
        {
            accL += (double)mixL * t; accR += (double)mixR * t; accN += t; sampleLeft -= t;
            return;
        }
        int at = start, end = start + t;
        while (at < end)
        {
            int m = end - at < sampleLeft ? end - at : sampleLeft;
            accL += (double)mixL * m; accR += (double)mixR * m; accN += m;
            at += m; sampleLeft -= m;
            if (sampleLeft != 0) continue;
            // The M-cycle this sample ends in was summed in pieces of 3 and 1 when it is whole inside this run.
            int middle = (at & ~3) + 2;
            bool rounded = byFour && (at & 1) != 0 && middle > start && middle < end && !(noiseRuns && NoiseReloadsAt((middle - start) >> 1));
            double errL = 0, errR = 0;
            if (rounded) { errL = (double)(float)(mixL * 3f) - (double)mixL * 3; errR = (double)(float)(mixR * 3f) - (double)mixR * 3; }
            if (rounded && (at & 3) == 3) { accL += errL; accR += errR; }
            EmitSample();
            if (rounded && (at & 3) == 1) { accL += errL; accR += errR; }
        }
    }

    /// <summary>The noise counter reloads <paramref name="ticks"/> ticks from now (it splits that M-cycle's sum in two).</summary>
    private bool NoiseReloadsAt(int ticks)
    {
        ticks -= noiseCountdown;
        if (ticks <= 0) return ticks == 0;
        int divisor = NoiseDivisor();
        ticks -= divisor + noiseDelta;
        return ticks >= 0 && ticks % divisor == 0;
    }

    private bool SweepCalcRunning => sweepCalcCountdown > 0 && ((regs[0x00] & 7) != 0 || sweepUnshifted || sweepCalcCountdown <= 3);

    private int NoiseDivisor()
    {
        int d = (regs[0x12] & 7) << 2;
        return d == 0 ? 2 : d;
    }

    private void StepLfsr(bool narrow)
    {
        int mask = narrow ? 0x4040 : 0x4000;
        bool high = ((lfsr ^ (lfsr >> 1) ^ 1) & 1) != 0;
        lfsr >>= 1;
        if (high) lfsr |= mask; else lfsr &= ~mask;
        if (enabled[3]) samples[3] = (lfsr & 1) * volume[3];
    }

    private void UpdateSquareSample(int c)
    {
        if (sqSuppressed[c]) return;
        samples[c] = ((DutyMask[regs[c * 5 + 1] >> 6] >> dutyPos[c]) & 1) * volume[c];
    }

    private void UpdateWaveSample()
    {
        int s = (wavePos & 1) == 0 ? waveBuffer >> 4 : waveBuffer & 15;
        int code = (regs[0x0C] >> 5) & 3;
        samples[2] = code == 0 ? 0 : s >> (code - 1);
    }

    private void Accumulate(int t)
    {
        while (t > 0)
        {
            int m = t < sampleLeft ? t : sampleLeft;
            accL += mixL * m; accR += mixR * m; accN += m;
            t -= m; sampleLeft -= m;
            if (sampleLeft == 0) EmitSample();
        }
    }

    // ---- DIV-APU ----

    /// <summary>Falling edge of the DIV bit (512 Hz): length, sweep and envelope clocks.</summary>
    public void FrameSequencerStep()
    {
        if (!externalRise) riseLeft = 4096;
        divHigh = false;
        if (!power) return;
        if (skipDiv == 1) { skipDiv = 2; return; }
        if (skipDiv == 2) skipDiv = 0;
        else fsStep = (fsStep + 1) & 7;

        if (fsStep == 7)
            for (int c = 0; c < 4; c++)
                if (c != 2 && !envClock[c]) volCountdown[c] = (volCountdown[c] - 1) & 7;

        for (int c = 0; c < 4; c++)
            if (c != 2 && envClock[c]) TickEnvelope(c);

        if ((fsStep & 1) != 0)
            for (int c = 0; c < 4; c++)
                if (lenEnabled[c] && length[c] > 0 && --length[c] == 0) { enabled[c] = false; samples[c] = 0; }

        if ((fsStep & 3) == 3)
        {
            sweepCountdown = (sweepCountdown + 1) & 7;
            TriggerSweepCalculation();
        }
        Remix();
    }

    /// <summary>Rising edge of the same DIV bit: an envelope whose period counter ran out raises its clock line here and ticks on the
    /// next falling edge. Hosts that do not call this get it timed half a period (4096 T-cycles) after each <see cref="FrameSequencerStep"/>.</summary>
    public void FrameSequencerRise()
    {
        externalRise = true; riseLeft = 0;
        DivRise();
    }

    /// <summary>The level of the DIV bit, from the board. A board that states the level also reports every edge, so the self-timed
    /// rise stops (it fired during the speed-switch stall, where DIV stands still, and left a stale high level). A unit that is
    /// never told starts low and times its own rises: standalone use has no DIV.</summary>
    public void DivLevel(bool high) { divHigh = high; externalRise = true; riseLeft = 0; }

    private void DivRise()
    {
        divHigh = true;
        if (!power) return;
        for (int c = 0; c < 4; c++)
        {
            if (c == 2 || !enabled[c] || volCountdown[c] != 0) continue;
            byte nrx2 = regs[c * 5 + 2];
            volCountdown[c] = nrx2 & 7;
            SetEnvelopeClock(c, (nrx2 & 7) != 0, (nrx2 & 8) != 0, volume[c]);
        }
    }

    private void SetEnvelopeClock(int c, bool value, bool up, int vol)
    {
        if (envClock[c] == value) return;
        if (value)
        {
            envClock[c] = true;
            envShouldLock[c] = vol == 15 && up || vol == 0 && !up;
        }
        else
        {
            envClock[c] = false;
            envLocked[c] |= envShouldLock[c];
        }
    }

    private void TickEnvelope(int c)
    {
        byte nrx2 = regs[c * 5 + 2];
        if (envLocked[c]) return;
        if ((nrx2 & 7) == 0) return;
        SetEnvelopeClock(c, false, false, 0);
        if (envLocked[c]) return;
        volume[c] = (volume[c] + ((nrx2 & 8) != 0 ? 1 : -1)) & 15;
        if (!enabled[c]) return;
        if (c == 3) samples[3] = (lfsr & 1) * volume[3];
        else UpdateSquareSample(c);
    }

    private void TriggerSweepCalculation()
    {
        byte nr10 = regs[0x00];
        if ((nr10 & 0x70) == 0 || sweepCountdown != 7) return;
        if (!sweepOn) { sweepCountdown = (nr10 >> 4 & 7) ^ 7; return; }   // a trigger with period 0 and shift 0 switched the sweep unit off
        if ((nr10 & 7) != 0)
        {
            // Until the first calculation after a trigger has latched the period, the unit works from the period register itself
            // (a trigger with shift 0 starts no calculation: a shift written later must still sweep from the note's period).
            if (!sweepShadowLoaded) { sweepShadow = freq[0]; sweepShadowLoaded = true; sweepAddend = freq[0] >> (nr10 & 7); if ((nr10 & 8) != 0) sweepAddend ^= 0x7FF; }
            freq[0] = (sweepAddend + sweepShadow + ((nr10 & 8) != 0 ? 1 : 0)) & 0x7FF;
        }
        if (sweepRestartHold == 0) sweepAddend = freq[0] >> (nr10 & 7);
        // The recalculation and its overflow check come after a delay that grows with the shift.
        sweepCalcCountdown = (nr10 & 7) * 2 + 5 - lfDiv;
        sweepUnshifted = (nr10 & 7) == 0;
        sweepCountdown = (nr10 >> 4 & 7) ^ 7;
    }

    // ---- Mixing ----

    private bool PulseNoiseDac(int c) => (regs[c * 5 + 2] & 0xF8) != 0;

    private static readonly float[] DacLevel = Levels();
    private static float[] Levels() { var t = new float[16]; for (int d = 0; d < 16; d++) t[d] = 1f - d / 7.5f; return t; }
    private int mixedMute;   // DebugMute as the last Remix saw it

    private void Remix()
    {
        mixedMute = DebugMute;
        float l = 0, r = 0;
        byte nr51 = regs[0x15];
        for (int c = 0; c < 4; c++)
        {
            bool dac = c == 2 ? (regs[0x0A] & 0x80) != 0 : PulseNoiseDac(c);
            if (!dac || !power) continue;
            int d = enabled[c] && (DebugMute & (1 << c)) == 0 ? samples[c] : 0;   // DebugMute: the sound monitor's mute (BrokenDev D8), 0 unless it is open
            float a = DacLevel[d & 15];
            if ((nr51 & (0x10 << c)) != 0) l += a;
            if ((nr51 & (1 << c)) != 0) r += a;
        }
        byte nr50 = regs[0x14];
        mixL = l * (((nr50 >> 4) & 7) + 1) / 8f;
        mixR = r * ((nr50 & 7) + 1) / 8f;
    }

    private void EmitSample()
    {
        // 4194304 / 48000 = 87 + 18304/48000 T-cycles per sample
        sampleErr += 18304;
        if (sampleErr >= 48000) { sampleErr -= 48000; sampleLeft = 88; } else sampleLeft = 87;

        float inL = (float)(accL / accN), inR = (float)(accR / accN);
        accL = accR = 0; accN = 0;
        float outL = inL - capL, outR = inR - capR;
        capL = inL - outL * hpFactor;
        capR = inR - outR * hpFactor;

        Push(ToShort(outL)); Push(ToShort(outR));
    }

    private static short ToShort(float v)
    {
        int s = (int)(v * 7000f);
        return (short)(s > 32767 ? 32767 : s < -32768 ? -32768 : s);
    }

    private void Push(short s)
    {
        if (ringCount == ring.Length) { ringHead = (ringHead + 1) & (ring.Length - 1); ringCount--; }  // drop oldest
        ring[(ringHead + ringCount) & (ring.Length - 1)] = s;
        ringCount++;
    }

    public int ReadSamples(short[] buffer)
    {
        int n = Math.Min(ringCount, buffer.Length) & ~1;
        for (int i = 0; i < n; i++) buffer[i] = ring[(ringHead + i) & (ring.Length - 1)];
        ringHead = (ringHead + n) & (ring.Length - 1);
        ringCount -= n;
        return n;
    }

    // ---- Registers ----

    public byte ReadRegister(int reg)
    {
        if (reg >= 0x30 && reg <= 0x3F) return ReadWave(reg - 0x30);
        if (reg < 0x10 || reg > 0x2F) return 0xFF;
        if (reg == 0x26)
        {
            int v = 0x70 | (power ? 0x80 : 0);
            for (int c = 0; c < 4; c++) if (enabled[c]) v |= 1 << c;
            return (byte)v;
        }
        return (byte)(regs[reg - 0x10] | ReadMask[reg - 0x10]);
    }

    /// <summary>PCM12 / PCM34 (CGB): each channel's digital output 0-15, before its DAC. A channel that is off reads 0 (so does
    /// everything with the APU off, and a channel whose DAC is off, because turning a DAC off turns its channel off).</summary>
    public byte ReadPcm(int reg)
    {
        if (Dmg) return 0xFF;
        if (!power) return 0;
        return reg == 0x76 ? (byte)(Digital(1) << 4 | Digital(0)) : reg == 0x77 ? (byte)(Digital(3) << 4 | Digital(2)) : (byte)0xFF;
    }

    /// <summary>The digital output of a channel, 0 when it is off.</summary>
    private int Digital(int c) => enabled[c] ? samples[c] : 0;

    private byte ReadWave(int i)
    {
        if (!enabled[2]) return WaveRam[i];
        // While playing, the CPU sees the byte the channel is on; the DMG only manages it on the fetch cycle.
        if (Dmg && !waveFetched) return 0xFF;
        return WaveRam[wavePos >> 1];
    }

    private void WriteWave(int i, byte v)
    {
        if (!enabled[2]) { WaveRam[i] = v; return; }
        if (Dmg && !waveFetched) return;
        WaveRam[wavePos >> 1] = v;
    }

    // ---- instrument extraction probe (BrokenNes2 Extract: read-only, allocation-free, nothing in any machine state; the default path never sets the observer) ----
    /// <summary>Called with every register write (reg = the low byte, $10-$3F) before it takes effect.</summary>
    public Action<int, byte>? RegisterWriteObserver;
    public bool ChannelOn(int c) => enabled[c & 3];
    /// <summary>The envelope volume of a pulse / noise channel (0-15).</summary>
    public int ChannelVolume(int c) => volume[c & 3];
    /// <summary>The 11-bit period of a pulse / wave channel (the sweep's current one on square 1).</summary>
    public int ChannelFreq(int c) => freq[c & 3];
    /// <summary>A register as last written ($10-$2F), without the read-back mask.</summary>
    public byte RawRegister(int reg) => reg is >= 0x10 and <= 0x2F ? regs[reg - 0x10] : (byte)0xFF;

    public void WriteRegister(int reg, byte v)
    {
        RegisterWriteObserver?.Invoke(reg, v);
        if (reg >= 0x30 && reg <= 0x3F) { WriteWave(reg - 0x30, v); return; }
        if (reg < 0x10 || reg > 0x2F) return;
        if (reg == 0x26) { WritePower(v); return; }
        if (!power)
        {
            // DMG length counters keep working through power-off; nothing else is writable.
            if (Dmg)
            {
                if (reg == 0x11) length[0] = 64 - (v & 63);
                else if (reg == 0x16) length[1] = 64 - (v & 63);
                else if (reg == 0x1B) length[2] = 256 - v;
                else if (reg == 0x20) length[3] = 64 - (v & 63);
            }
            return;
        }

        int idx = reg - 0x10;
        byte old = regs[idx];
        regs[idx] = v;
        switch (reg)
        {
            case 0x10:
            {
                // Leaving negate mode after a negated calculation kills the channel.
                if (sweepShadow + sweepCompletedAddend + ((old & 8) != 0 ? 1 : 0) > 0x7FF && (v & 8) == 0) { enabled[0] = false; samples[0] = 0; }
                TriggerSweepCalculation();
                break;
            }
            case 0x11: length[0] = 64 - (v & 63); break;    // a new duty shows at the next duty step
            case 0x16: length[1] = 64 - (v & 63); break;
            case 0x1B: length[2] = 256 - v; break;
            case 0x20: length[3] = 64 - (v & 63); break;
            case 0x12: WriteEnvelope(0, v, old); break;
            case 0x17: WriteEnvelope(1, v, old); break;
            case 0x21: WriteEnvelope(3, v, old); break;
            case 0x1A: if ((v & 0x80) == 0) { enabled[2] = false; samples[2] = 0; } break;
            case 0x1C: if (enabled[2]) UpdateWaveSample(); break;
            case 0x13: freq[0] = (freq[0] & 0x700) | v; break;
            case 0x18: freq[1] = (freq[1] & 0x700) | v; break;
            case 0x1D: freq[2] = (freq[2] & 0x700) | v; break;
            case 0x14: WriteSquareControl(0, v, old); break;
            case 0x19: WriteSquareControl(1, v, old); break;
            case 0x1E: WriteWaveControl(v); break;
            case 0x22: WriteNoiseClock(v, old); break;
            case 0x23: WriteNoiseControl(v); break;
        }
        Remix();
    }

    /// <summary>NRx2. Clearing the top five bits turns the DAC and the channel off. On a channel that is on, the write disturbs the
    /// envelope ("zombie mode"): how depends on the old and new period and direction (as measured on CPU CGB E by SameSuite's
    /// nrx2_glitch tests; older revisions are said to differ and are not modelled).</summary>
    private void WriteEnvelope(int c, byte v, byte old)
    {
        if ((v & 0xF8) == 0) { enabled[c] = false; samples[c] = 0; return; }
        if (!enabled[c]) return;
        EnvelopeGlitch(c, v, old);
        if (c == 3) samples[3] = (lfsr & 1) * volume[3];
        else UpdateSquareSample(c);
    }

    private void EnvelopeGlitch(int c, byte v, byte old)
    {
        if (envClock[c]) volCountdown[c] = v & 7;
        bool shouldTick = (v & 7) != 0 && (old & 7) == 0 && !envLocked[c];
        bool shouldInvert = ((v ^ old) & 8) != 0;
        if ((v & 0xF) == 8 && (old & 0xF) == 8 && !envLocked[c]) shouldTick = true;
        if (shouldInvert)
        {
            if ((v & 8) != 0)
            {
                if ((old & 7) == 0 && !envLocked[c]) volume[c] ^= 0xF;
                else volume[c] = (0xE - volume[c]) & 0xF;
                shouldTick = false;
            }
            else volume[c] = (0x10 - volume[c]) & 0xF;
        }
        if (shouldTick) volume[c] = (volume[c] + ((v & 8) != 0 ? 1 : -1)) & 0xF;
        else if ((v & 7) == 0 && envClock[c]) SetEnvelopeClock(c, false, false, 0);
    }

    /// <summary>The length part every NRx4 shares: enabling length while the DIV-APU's next step does not clock length clocks it once now.</summary>
    private void WriteLengthEnable(int c, byte v)
    {
        if ((v & 0x40) != 0 && !lenEnabled[c] && (fsStep & 1) != 0 && length[c] > 0 && --length[c] == 0)
        {
            if ((v & 0x80) != 0) length[c] = LengthMax[c] - 1;
            else { enabled[c] = false; samples[c] = 0; }
        }
        lenEnabled[c] = (v & 0x40) != 0;
    }

    private void WriteSquareControl(int c, byte v, byte old)
    {
        bool wasActive = enabled[c];
        // Moving the period's top bits from 7 to something lower just as the timer reloaded: the reload keeps the old period.
        if ((v & 0x80) == 0 && enabled[c] && (old & 7) == 7 && (v & 7) != 7
            && sqDidTick[c] && sqCountdown[c] >> 1 == (freq[c] ^ 0x7FF))
        {
            dutyPos[c] = (dutyPos[c] - 1) & 7;
            sqSuppressed[c] = false;
        }
        freq[c] = (freq[c] & 0xFF) | ((v & 7) << 8);
        if ((v & 0x80) != 0)
        {
            Override?.OnTrigger(this, c);      // (null unless the plugin pushed an instrument into the game)
            // The duty position is not reset by a trigger; the first step comes a few ticks later than a full period.
            envLocked[c] = false; envClock[c] = false; sqDidTick[c] = false;
            sqCountdown[c] = (freq[c] ^ 0x7FF) * 2 + (enabled[c] ? 4 : 6) - lfDiv;
            byte nrx2 = regs[c * 5 + 2];
            volume[c] = nrx2 >> 4;
            volCountdown[c] = nrx2 & 7;
            if (enabled[c]) UpdateSquareSample(c);   // already on: the new volume shows at once, at the duty step it is on
            else if ((nrx2 & 0xF8) != 0)
            {
                enabled[c] = true;
                samples[c] = 0;
                sqSuppressed[c] = true;
            }
            if (length[c] == 0) { length[c] = 64; lenEnabled[c] = false; }
            if (c == 0)
            {
                byte nr10 = regs[0x00];
                sweepShadow = 0; sweepShadowLoaded = false;
                sweepOn = (nr10 & 0x77) != 0;
                sweepCompletedAddend = 0;
                if ((nr10 & 7) != 0)
                {
                    // With a shift, the overflow check also runs after a trigger.
                    sweepCalcCountdown = (nr10 & 7) * 2 + 5 - lfDiv + (wasActive ? 0 : 2);
                    sweepUnshifted = false;
                    sweepAddend = freq[0] >> (nr10 & 7);
                }
                else sweepAddend = 0;
                sweepRestartHold = 2 - lfDiv + (Dmg ? 0 : 2);
                sweepCountdown = (nr10 >> 4 & 7) ^ 7;
            }
        }
        WriteLengthEnable(c, v);
    }

    private void WriteWaveControl(byte v)
    {
        freq[2] = (freq[2] & 0xFF) | ((v & 7) << 8);
        if ((v & 0x80) != 0)
        {
            Override?.OnTrigger(this, 2);
            // DMG: retriggering just as the channel fetches a byte corrupts the start of wave RAM.
            if (Dmg && enabled[2] && waveTimer == 1)
            {
                int b = ((wavePos + 1) & 31) >> 1;
                if (b < 4) WaveRam[0] = WaveRam[b];
                else Array.Copy(WaveRam, b & ~3, WaveRam, 0, 4);
            }
            wavePos = 0;
            if ((regs[0x0A] & 0x80) != 0)
            {
                enabled[2] = true;
                samples[2] = WaveShifted(waveBuffer >> 4);   // the buffer still holds the last byte played: no fetch at the trigger
            }
            waveTimer = 2048 - freq[2] + 3;   // first fetch is delayed slightly after trigger
            if (length[2] == 0) { length[2] = 256; lenEnabled[2] = false; }
        }
        WriteLengthEnable(2, v);
    }

    private int WaveShifted(int s)
    {
        int code = (regs[0x0C] >> 5) & 3;
        return code == 0 ? 0 : s >> (code - 1);
    }

    private static readonly byte[] NoiseAlign = { 2, 1, 0, 3 };

    /// <summary>NR43. Changing the shift can itself make the selected counter bit rise, which steps the LFSR.</summary>
    private void WriteNoiseClock(byte v, byte old)
    {
        bool oldBit = (noiseCounter >> (old >> 4) & 1) != 0;
        bool newBit = (noiseCounter >> (v >> 4) & 1) != 0;
        if (noiseReloaded)
        {
            int divisor = NoiseDivisor();
            noiseCountdown = divisor + (divisor == 2 ? 0 : NoiseAlign[noiseAlignment & 3]);
            noiseDelta = 0;
        }
        if (newBit && !oldBit) StepLfsr((v & 8) != 0);
    }

    private void WriteNoiseControl(byte v)
    {
        if ((v & 0x80) != 0)
        {
            Override?.OnTrigger(this, 3);
            envLocked[3] = false; envClock[3] = false;
            if (Dmg && (noiseAlignment & 3) != 0) noiseDelayedStart = 6;   // the DMG starts the channel on its own clock phase
            else TriggerNoise();
        }
        WriteLengthEnable(3, v);
    }

    private void TriggerNoise()
    {
        byte nr43 = regs[0x12], nr42 = regs[0x11];
        int divisor = NoiseDivisor();
        noiseDelta = 0;
        noiseCountdown = divisor + 4;
        if (divisor == 2)
        {
            noiseCountdown += 1 - lfDiv;
        }
        else
        {
            noiseCountdown += NoiseAlign[noiseAlignment & 3];
            if (((noiseAlignment + 1) & 3) < 2)
            {
                if ((nr43 & 7) == 1) { noiseCountdown -= 2; noiseDelta = 2; }
                else noiseCountdown -= 4;
            }
        }
        volume[3] = nr42 >> 4;
        lfsr = 0;
        volCountdown[3] = nr42 & 7;
        if (!enabled[3] && (nr42 & 0xF8) != 0) { enabled[3] = true; samples[3] = 0; }   // already on: the old level stays until the LFSR steps
        if (length[3] == 0) { length[3] = 64; lenEnabled[3] = false; }
    }

    private void WritePower(byte v)
    {
        bool on = (v & 0x80) != 0;
        if (on == power) return;
        if (!on)
        {
            Array.Clear(regs, 0, 0x16);   // FF10-FF25
            for (int c = 0; c < 4; c++)
            {
                enabled[c] = false; lenEnabled[c] = false; freq[c] = 0; volume[c] = 0;
                volCountdown[c] = 0; envClock[c] = false; envLocked[c] = false; envShouldLock[c] = false; samples[c] = 0;
                if (!Dmg) length[c] = 0;
            }
            dutyPos[0] = dutyPos[1] = 0; sqCountdown[0] = sqCountdown[1] = 0;
            sqSuppressed[0] = sqSuppressed[1] = false; sqDidTick[0] = sqDidTick[1] = false;
            sweepCountdown = sweepCalcCountdown = sweepAddend = sweepShadow = sweepCompletedAddend = sweepRestartHold = 0; sweepUnshifted = false; sweepShadowLoaded = false; sweepOn = false;
            wavePos = 0; waveBuffer = 0; waveTimer = 0;
            lfsr = 0; noiseCounter = noiseCountdown = noiseDelta = noiseAlignment = noiseDelayedStart = 0; noiseReloaded = false;
            power = false;
        }
        else
        {
            power = true;
            fsStep = 0; skipDiv = 0; lfDiv = 1;
            // Switched on while the DIV bit that clocks the DIV-APU is high: the first event is skipped.
            if (divHigh) { skipDiv = 1; fsStep = 1; }
        }
        Remix();
    }

    // ---- State ----

    public void SaveState(BinaryWriter w)
    {
        // The first part keeps the layout every earlier build wrote (so the readers before the 2 MHz model still find their fields);
        // the second part, behind its own marker, holds what the 2 MHz model added. An old state has no second part and gets defaults.
        w.Write(regs); w.Write(WaveRam);
        w.Write(power); w.Write(fsStep);
        for (int c = 0; c < 4; c++)
        {
            int timer = c < 2 ? (sqCountdown[c] + 1) * 2 : c == 2 ? waveTimer * 2 : noiseCountdown * 2;
            w.Write(enabled[c]); w.Write(lenEnabled[c]); w.Write(length[c]); w.Write(freq[c]); w.Write(timer);
            w.Write(volume[c]); w.Write(volCountdown[c]); w.Write(regs[c * 5 + 2] & 7); w.Write((regs[c * 5 + 2] & 8) != 0);
        }
        w.Write(dutyPos[0]); w.Write(dutyPos[1]);
        w.Write(sweepShadow); w.Write(sweepCountdown); w.Write(sweepOn); w.Write(false);
        w.Write(wavePos); w.Write(waveBuffer); w.Write(~lfsr & 0x7FFF);
        w.Write(sampleLeft); w.Write(sampleErr); w.Write(capL); w.Write(capR);
        w.Write(AccMagic); w.Write(accL); w.Write(accR); w.Write(accN); w.Write(waveFetched);   // FA-ST-1: the sample in progress, so a load is sample-exact

        w.Write(Model2Magic);
        w.Write(skipDiv); w.Write(lfDiv); w.Write(tHalf); w.Write(externalRise); w.Write(riseLeft); w.Write(divHigh);
        for (int c = 0; c < 4; c++) { w.Write(envClock[c]); w.Write(envLocked[c]); w.Write(envShouldLock[c]); w.Write(samples[c]); }
        for (int c = 0; c < 2; c++) { w.Write(sqCountdown[c]); w.Write(sqSuppressed[c]); w.Write(sqDidTick[c]); }
        w.Write(sweepCalcCountdown); w.Write(sweepAddend); w.Write(sweepCompletedAddend); w.Write(sweepRestartHold); w.Write(sweepUnshifted); w.Write(sweepShadowLoaded); w.Write(sweepOn);
        w.Write(waveTimer);
        w.Write(lfsr); w.Write(noiseCounter); w.Write(noiseCountdown); w.Write(noiseDelta); w.Write(noiseAlignment); w.Write(noiseDelayedStart); w.Write(noiseReloaded);
    }

    private const ulong AccMagic = 0x3143434142475FB7UL;
    private const ulong Model2Magic = 0x324D5A484D325FB7UL;
    private const int Model2Bytes = 8 + 4 * 3 + 1 + 4 + 1 + 4 * 7 + 2 * 6 + 4 * 4 + 3 + 4 + 4 * 6 + 1;

    public void LoadState(BinaryReader r)
    {
        r.Read(regs, 0, regs.Length); r.Read(WaveRam, 0, WaveRam.Length);
        power = r.ReadBoolean(); fsStep = r.ReadInt32() & 7;
        Span<int> timer = stackalloc int[4];
        int oldSweepTimer; bool oldSweepNegUsed, oldSweepEnabled;
        for (int c = 0; c < 4; c++)
        {
            enabled[c] = r.ReadBoolean(); lenEnabled[c] = r.ReadBoolean(); length[c] = r.ReadInt32(); freq[c] = r.ReadInt32();
            timer[c] = r.ReadInt32(); volume[c] = r.ReadInt32() & 15; volCountdown[c] = r.ReadInt32() & 7; r.ReadInt32();
            r.ReadBoolean();
        }
        dutyPos[0] = r.ReadInt32() & 7; dutyPos[1] = r.ReadInt32() & 7;
        sweepShadow = r.ReadInt32(); oldSweepTimer = r.ReadInt32(); oldSweepEnabled = r.ReadBoolean(); oldSweepNegUsed = r.ReadBoolean();
        wavePos = r.ReadInt32() & 31; waveBuffer = r.ReadByte(); int oldLfsr = r.ReadInt32();
        sampleLeft = r.ReadInt32(); sampleErr = r.ReadInt32(); capL = r.ReadSingle(); capR = r.ReadSingle();
        accL = accR = 0; accN = 0; waveFetched = false;
        var bs = r.BaseStream;   // the sample in progress (states from before FA-ST-1 start it over)
        if (bs.CanSeek && bs.Length - bs.Position >= 29)
        {
            long at = bs.Position;
            if (r.ReadUInt64() == AccMagic) { accL = r.ReadDouble(); accR = r.ReadDouble(); accN = r.ReadInt32(); waveFetched = r.ReadBoolean(); }
            else bs.Position = at;
        }
        if (sampleLeft <= 0) sampleLeft = 87;

        bool model2 = false;
        if (bs.CanSeek && bs.Length - bs.Position >= Model2Bytes)
        {
            long at = bs.Position;
            if (r.ReadUInt64() == Model2Magic) model2 = true; else bs.Position = at;
        }
        if (model2)
        {
            sweepCountdown = oldSweepTimer & 7;
            skipDiv = r.ReadInt32(); lfDiv = r.ReadInt32() & 1; tHalf = r.ReadInt32() & 1; externalRise = r.ReadBoolean(); riseLeft = r.ReadInt32(); divHigh = r.ReadBoolean();
            for (int c = 0; c < 4; c++) { envClock[c] = r.ReadBoolean(); envLocked[c] = r.ReadBoolean(); envShouldLock[c] = r.ReadBoolean(); samples[c] = r.ReadInt32() & 15; }
            for (int c = 0; c < 2; c++) { sqCountdown[c] = r.ReadInt32(); sqSuppressed[c] = r.ReadBoolean(); sqDidTick[c] = r.ReadBoolean(); }
            sweepCalcCountdown = r.ReadInt32(); sweepAddend = r.ReadInt32(); sweepCompletedAddend = r.ReadInt32(); sweepRestartHold = r.ReadInt32(); sweepUnshifted = r.ReadBoolean(); sweepShadowLoaded = r.ReadBoolean(); sweepOn = r.ReadBoolean();
            waveTimer = r.ReadInt32();
            lfsr = r.ReadInt32() & 0x7FFF; noiseCounter = r.ReadInt32() & 0x3FFF; noiseCountdown = r.ReadInt32(); noiseDelta = r.ReadInt32(); noiseAlignment = r.ReadInt32(); noiseDelayedStart = r.ReadInt32(); noiseReloaded = r.ReadBoolean();
        }
        else
        {
            // A state from the model before this one (T-cycle timers, a 0-7 "next step" counter, an envelope timer 1-8, a sweep timer 1-8,
            // an inverted LFSR): carry over what it knew and start the rest clean.
            // Envelope: the old timer T (1-8) counted envelope clocks to the next volume step; the countdown here counts the
            // same clocks, so T = 1-7 carries over as it is (read above with "& 7"), and T = 8 becomes 0, which the old
            // model only held with period 0, where neither model steps the volume. The clock line and lock start low,
            // so the first step after the load can come one DIV-APU event (1/512 s) late or be one step loose: accepted.
            // The level of the DIV bit is not in such a state: the board states it after the load (DivLevel).
            skipDiv = 0; lfDiv = 1; tHalf = 0; externalRise = false; riseLeft = 0;
            for (int c = 0; c < 4; c++) { envClock[c] = false; envLocked[c] = false; envShouldLock[c] = false; }
            for (int c = 0; c < 2; c++)
            {
                sqCountdown[c] = Math.Max(timer[c] / 2 - 1, 0); sqSuppressed[c] = false; sqDidTick[c] = false;
                samples[c] = ((DutyMask[regs[c * 5 + 1] >> 6] >> dutyPos[c]) & 1) * volume[c];
            }
            waveTimer = timer[2] / 2;
            lfsr = ~oldLfsr & 0x7FFF; samples[3] = (lfsr & 1) * volume[3];
            noiseCounter = 0; noiseCountdown = 0; noiseDelta = 0; noiseAlignment = 0; noiseDelayedStart = 0; noiseReloaded = false;
            UpdateWaveSample();
            sweepCountdown = (7 - oldSweepTimer) & 7;
            sweepCalcCountdown = 0; sweepRestartHold = 0; sweepUnshifted = false; sweepShadowLoaded = true; sweepOn = oldSweepEnabled;
            sweepAddend = sweepShadow >> (regs[0x00] & 7);
            if ((regs[0x00] & 8) != 0) sweepAddend ^= 0x7FF;
            sweepCompletedAddend = oldSweepNegUsed ? sweepAddend : 0;
        }
        if (enabled[2] && waveTimer < 1) waveTimer = 1;   // 0 is the idle value after a power cycle: kept, so save -> load -> save is byte-identical
        if (noiseCountdown < 0) noiseCountdown = 0;
        if (sqCountdown[0] < 0) sqCountdown[0] = 0;
        if (sqCountdown[1] < 0) sqCountdown[1] = 0;
        Remix();
    }
}
