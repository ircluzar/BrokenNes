using System.IO;

namespace NesEmulator.Gb;

/// <summary>
/// What BOARD_GB needs from a sound chip. APU_GB is the real one; cross-console bridges implement this to put a
/// Game Boy game's sound through another console's audio hardware.
/// </summary>
public interface IGbApu
{
    string CoreName { get; }
    void ResetPostBoot();
    /// <summary>Advance by T-cycles of the 4.194304 MHz base clock.</summary>
    void Tick(int tCycles);
    /// <summary>512 Hz frame-sequencer step (falling edge of DIV bit 4, bit 5 at double speed).</summary>
    void FrameSequencerStep();
    /// <summary>Rising edge of the same DIV bit (half a period later, unless DIV was written). Optional: a sound chip that is not told
    /// times it itself.</summary>
    void FrameSequencerRise() { }
    /// <summary>The board states the level of that DIV bit where no edge tells it: after a reset, and after loading a state that does
    /// not carry it. (Switching the unit on while the bit is high skips the first DIV-APU event.) Optional.</summary>
    void DivLevel(bool high) { }
    /// <summary>Registers $FF10-$FF3F by their low byte.</summary>
    byte ReadRegister(int reg);
    void WriteRegister(int reg, byte v);
    /// <summary>CGB only: PCM12 ($76: channel 2 high nibble, channel 1 low) and PCM34 ($77: channel 4 high, channel 3 low), the channels'
    /// digital outputs. A sound chip that does not expose them reads $FF (the default: the foreign units keep what they always read).</summary>
    byte ReadPcm(int reg) => 0xFF;
    int SampleRate { get; }
    /// <summary>Interleaved stereo 16-bit samples; returns the number of shorts written.</summary>
    int ReadSamples(short[] buffer);
    void SaveState(BinaryWriter w);
    void LoadState(BinaryReader r);
}

/// <summary>
/// Optional, for Game Boy sound chips whose NR52 status or NRx4 read-back does not tell which channels are sounding and at what period (the foreign
/// APU ports keep their originals' register quirks): a live core swap (GbSession.RetriggerSounding) asks this instead, so the notes keep playing.
/// </summary>
public interface IGbSoundingChannels
{
    /// <summary>Bit n set: channel n (0 = square 1, 1 = square 2, 2 = wave, 3 = noise) is sounding.</summary>
    int SoundingMask { get; }
    /// <summary>The high 3 bits of channel n's 11-bit period (NRx4 bits 0-2); 0 for noise.</summary>
    int PeriodHigh(int channel);
}

