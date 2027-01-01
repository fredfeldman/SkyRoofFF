using VE3NEA;
using VE3NEA.SkyTlm.Deframing;

namespace SkyRoof
{
  /// <summary>
  /// Makes transfer frames of the LRPT symbols: convolutional code, differential code, frame synchronization, scrambler and
  /// four interleaved Reed-Solomon codewords, as described in the CCSDS standards.
  /// </summary>
  public class LrptDeframer
  {
    public const int FRAME_BYTES = 1024;
    /// <summary>The length of the frame without the synchronization word and the check symbols</summary>
    public const int DATA_BYTES = 4 * 223;
    public const uint SYNC_WORD = 0x1ACFFC1D;

    private const int CODEWORDS = 4;
    private const int FRAME_BITS = 8 * FRAME_BYTES;
    private const int MAX_SYNC_ERRORS = 3, MAX_EXPECTED_SYNC_ERRORS = 9;

    // the block that is decoded at once, and how much the decoder needs before and after it to make reliable decisions
    private const int BLOCK_BITS = 4096;
    private const int MARGIN_BITS = 128;
    private const int WINDOW_BITS = BLOCK_BITS + 2 * MARGIN_BITS;
    // With more errors than that the decoder tries if another alignment is better. The rate is only about 0.12 when the
    // alignment is wrong: the decoder finds a similar valid sequence for anything
    private const double MAX_ERROR_RATE = 0.05;

    private static readonly int[] Polynomials = [0x4F, 0x6D];

    // The demodulator does not know the phase of the signal. The pair of code symbols starts with either part of the
    // offset symbol, and one of the parts may be inverted. If both are, the differential code takes care of that.
    private readonly record struct Alignment(int Shift, bool Inverted, bool Swapped);
    private static readonly Alignment[] Alignments = (
      from shift in new[] { 0, 1 } from inverted in new[] { false, true } from swapped in new[] { false, true }
      select new Alignment(shift, inverted, swapped)).ToArray();

    private readonly List<float> Symbols = new();
    private readonly byte[] CodeSymbols = new byte[2 * (WINDOW_BITS + 6)];
    private readonly byte[] Packed = new byte[WINDOW_BITS / 8 + 8];
    private readonly byte[] Bits = new byte[WINDOW_BITS], BestBits = new byte[WINDOW_BITS];
    private Alignment Current;

    // the decoded bits that have not been used yet. The first one is needed for the differential decoder only
    private readonly List<byte> Stream = new();
    private bool SyncExpected;
    private bool DualBasis, Differential = true;

    public int FrameCount { get; private set; }
    public int BadFrameCount { get; private set; }
    public int CorrectedBytes { get; private set; }
    /// <summary>The share of the symbols that were received with a wrong sign</summary>
    public double ErrorRate { get; private set; } = 0.5;

    /// <summary>A frame without errors, <see cref="DATA_BYTES"/> long. The array is not used again</summary>
    public event Action<byte[]>? FrameReceived;

    public void AddSymbol(float inPhase, float quadrature)
    {
      Symbols.Add(inPhase);
      Symbols.Add(quadrature);
      if (Symbols.Count < 2 * WINDOW_BITS + 2) return;

      DecodeBlock();
      Symbols.RemoveRange(0, 2 * BLOCK_BITS);
    }




    //----------------------------------------------------------------------------------------------
    //                                    convolutional code
    //----------------------------------------------------------------------------------------------
    private void DecodeBlock()
    {
      ErrorRate = Decode(Current);
      Bits.CopyTo(BestBits, 0);

      if (ErrorRate > MAX_ERROR_RATE)
      {
        var best = Current;
        foreach (var alignment in Alignments)
        {
          if (alignment == Current) continue;
          double errorRate = Decode(alignment);
          if (errorRate >= ErrorRate) continue;
          ErrorRate = errorRate;
          best = alignment;
          Bits.CopyTo(BestBits, 0);
        }

        // the bits before the change do not continue in the new ones
        if (best != Current)
        {
          Stream.Clear();
          SyncExpected = false;
        }
        Current = best;
      }

      for (int i = MARGIN_BITS; i < MARGIN_BITS + BLOCK_BITS; i++) Stream.Add(BestBits[i]);
      FindFrames();
    }

    // returns the share of the symbols that the decoder has corrected
    private double Decode(Alignment alignment)
    {
      int first = alignment.Swapped ? 1 : 0;
      for (int i = 0; i < WINDOW_BITS; i++)
      {
        CodeSymbols[2 * i + first] = ToByte(Symbols[2 * i + alignment.Shift]);
        float second = Symbols[2 * i + 1 + alignment.Shift];
        CodeSymbols[2 * i + 1 - first] = ToByte(alignment.Inverted ? -second : second);
      }
      // no information about the tail
      Array.Fill(CodeSymbols, (byte)128, 2 * WINDOW_BITS, 12);

      lock (NativeFec.Viterbi27Gate)
      {
        IntPtr decoder = NativeFec.create_viterbi27(WINDOW_BITS);
        if (decoder == IntPtr.Zero) throw new OutOfMemoryException("Could not create the Viterbi decoder");
        try
        {
          NativeFec.set_viterbi27_polynomial(Polynomials);
          NativeFec.init_viterbi27(decoder, 0);
          NativeFec.update_viterbi27_blk(decoder, CodeSymbols, WINDOW_BITS + 6);
          NativeFec.chainback_viterbi27(decoder, Packed, WINDOW_BITS, 0);
        }
        finally
        {
          NativeFec.delete_viterbi27(decoder);
        }
      }

      int errors = 0, state = 0;
      for (int i = 0; i < WINDOW_BITS; i++)
      {
        int bit = (Packed[i >> 3] >> (7 - (i & 7))) & 1;
        Bits[i] = (byte)bit;
        state = ((state << 1) | bit) & 0x7F;
        if (i < MARGIN_BITS || i >= MARGIN_BITS + BLOCK_BITS) continue;
        for (int p = 0; p < 2; p++)
          if ((int.PopCount(state & Polynomials[p]) & 1) != (CodeSymbols[2 * i + p] >= 128 ? 1 : 0)) errors++;
      }
      return errors / (2d * BLOCK_BITS);
    }

    private static byte ToByte(float value) => (byte)Math.Clamp(128 + 60 * value, 0, 255);




    //----------------------------------------------------------------------------------------------
    //                                          frames
    //----------------------------------------------------------------------------------------------
    private void FindFrames()
    {
      int start = 0;
      while (Stream.Count - start > FRAME_BITS)
      {
        if (IsSync(start) && TryFrame(start))
        {
          start += FRAME_BITS;
          SyncExpected = true;
          continue;
        }
        SyncExpected = false;
        start++;
      }
      Stream.RemoveRange(0, start);
    }

    private bool IsSync(int start)
    {
      int maxErrors = SyncExpected ? MAX_EXPECTED_SYNC_ERRORS : MAX_SYNC_ERRORS;
      uint plain = 0, differential = 0;
      for (int i = 1; i <= 32; i++)
      {
        uint bit = Stream[start + i];
        plain = (plain << 1) | bit;
        differential = (differential << 1) | (bit ^ Stream[start + i - 1]);
      }

      if (uint.PopCount(differential ^ SYNC_WORD) <= maxErrors) { Differential = true; return true; }
      // without the differential code the bits may be inverted
      uint errors = uint.PopCount(plain ^ SYNC_WORD);
      if (errors > maxErrors && errors < 32 - maxErrors) return false;
      Differential = false;
      return true;
    }

    private bool TryFrame(int start)
    {
      var frame = new byte[FRAME_BYTES - 4];
      int inversion = Differential || Stream[start + 1] == (SYNC_WORD >> 31) ? 0 : 1;
      for (int i = 0; i < 8 * frame.Length; i++)
      {
        int bit = Stream[start + 33 + i] ^ (Differential ? Stream[start + 32 + i] : inversion);
        frame[i >> 3] = (byte)((frame[i >> 3] << 1) | bit);
      }
      CcsdsScrambler.XorSequenceInPlace(frame);

      int corrected = Correct(frame, DualBasis);
      if (corrected < 0)
      {
        corrected = Correct(frame, !DualBasis);
        if (corrected >= 0) DualBasis = !DualBasis;
      }
      if (corrected < 0)
      {
        BadFrameCount++;
        return false;
      }

      FrameCount++;
      CorrectedBytes += corrected;
      FrameReceived?.Invoke(frame[..DATA_BYTES]);
      return true;
    }

    // returns the number of corrected bytes, or -1 if there are too many errors. The frame is changed only if it is good
    private static int Correct(byte[] frame, bool dualBasis)
    {
      var codewords = new byte[CODEWORDS][];
      int corrected = 0;
      for (int i = 0; i < CODEWORDS; i++)
      {
        var word = codewords[i] = new byte[255];
        for (int k = 0; k < word.Length; k++) word[k] = frame[k * CODEWORDS + i];
        // the all-zero word is valid too, but it is not a signal
        if (word.All(b => b == 0)) return -1;
        int result = dualBasis ? NativeFec.decode_rs_ccsds(word, null, 0, 0) : NativeFec.decode_rs_8(word, null, 0, 0);
        if (result < 0) return -1;
        corrected += result;
      }

      for (int i = 0; i < CODEWORDS; i++)
        for (int k = 0; k < 255; k++) frame[k * CODEWORDS + i] = codewords[i][k];
      return corrected;
    }
  }
}
