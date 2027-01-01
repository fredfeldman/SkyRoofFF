using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MathNet.Numerics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using VE3NEA;

namespace SkyRoof
{
  // Writes the whole SDR bandwidth to disk, unprocessed, as a SigMF recording: the samples go to the
  // .sigmf-data file, and the sampling rate, center frequency and time go to the .sigmf-meta file.
  // At millions of samples per second the recording does not fit in memory, and it is too large for a .wav file
  public class RawSignalRecorder : IDisposable
  {
    public const string DATA_EXTENSION = ".sigmf-data";
    public const string META_EXTENSION = ".sigmf-meta";

    // stop before the disk is full, other programs need some space too
    public const long MIN_FREE_BYTES = 2L << 30;

    // how much data may wait for a slow disk. The samples that do not fit are dropped
    private const long MAX_QUEUED_BYTES = 256L << 20;

    // when the clock and the sample count disagree by more than this, some samples are missing
    private const double MAX_TIME_ERROR_SECONDS = 1;

    private record struct Block(byte[] Data, int SampleCount, DateTime Utc, double Frequency, bool AfterGap);

    private readonly double SampleRate;
    private readonly string Hardware;
    private readonly string Description;
    private readonly FileStream Stream;
    private readonly DriveInfo Drive;
    private readonly BlockingCollection<Block> Queue = new();
    private readonly Thread Thread;
    private readonly object QueueLock = new();
    private readonly JArray Captures = new();

    private long queuedBytes;
    private long samplesWritten;
    private long samplesDropped;
    private bool isGap;
    private bool isStopped;

    // the last SigMF segment
    private long segmentStart;
    private DateTime segmentUtc;
    private double segmentFrequency;

    // without the extension
    public readonly string BaseFileName;
    public long SamplesWritten => Interlocked.Read(ref samplesWritten);
    public long SamplesDropped => Interlocked.Read(ref samplesDropped);
    public long BytesWritten => SamplesWritten * Marshal.SizeOf<Complex32>();
    public TimeSpan Duration => TimeSpan.FromSeconds(SamplesWritten / SampleRate);

    // why the recording has ended, null if it was stopped by the user
    public string? Error { get; private set; }

    // all data are in the file. Called in the writer thread
    public event EventHandler? Finished;

    public RawSignalRecorder(string baseFileName, double sampleRate, string hardware, string description)
    {
      BaseFileName = baseFileName;
      SampleRate = sampleRate;
      Hardware = hardware;
      Description = description;

      Drive = new DriveInfo(Path.GetFullPath(baseFileName));
      if (Drive.AvailableFreeSpace < MIN_FREE_BYTES) throw new IOException("Not enough free disk space");

      // the blocks are large, no need to buffer them again
      Stream = new FileStream(baseFileName + DATA_EXTENSION, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 0);

      // a foreground thread: the program does not exit until the data are saved
      Thread = new Thread(ThreadProcedure) { Name = GetType().Name };
      Thread.Start();
    }

    // called in the SDR thread, must neither wait nor throw exceptions
    public void AddSamples(DataEventArgs<Complex32> e, double frequency)
    {
      var source = MemoryMarshal.AsBytes(e.Data.AsSpan(0, e.Count));

      lock (QueueLock)
      {
        // the SDR thread may still call this after Dispose
        if (isStopped) return;

        if (Interlocked.Read(ref queuedBytes) + source.Length > MAX_QUEUED_BYTES)
        {
          Interlocked.Add(ref samplesDropped, e.Count);
          isGap = true;
          return;
        }

        var data = ArrayPool<byte>.Shared.Rent(source.Length);
        source.CopyTo(data);
        Interlocked.Add(ref queuedBytes, source.Length);

        // e.Utc is when the last sample of the block was received
        var utc = e.Utc.AddSeconds(-e.Count / SampleRate);
        Queue.Add(new Block(data, e.Count, utc, frequency, isGap));
        isGap = false;
      }
    }

    // returns at once, the Finished event is called when the queued data are saved
    public void Stop()
    {
      lock (QueueLock)
      {
        if (isStopped) return;
        isStopped = true;
        Queue.CompleteAdding();
      }
    }

    public void Dispose()
    {
      Stop();
      Thread.Join();
      Queue.Dispose();
    }




    //----------------------------------------------------------------------------------------------
    //                                     writer thread
    //----------------------------------------------------------------------------------------------
    private void ThreadProcedure()
    {
      try
      {
        using (Stream) WriteBlocks();
        SaveMetadata();
      }
      catch (Exception ex)
      {
        Log.Error(ex, "Raw signal capture failed");
        Error = ex.Message;
        Stop();
        TrySaveMetadata();
      }

      Finished?.Invoke(this, EventArgs.Empty);
    }

    private void WriteBlocks()
    {
      int sampleSize = Marshal.SizeOf<Complex32>();
      long nextCheck = 0;

      foreach (var block in Queue.GetConsumingEnumerable())
      {
        // once a second
        if (samplesWritten >= nextCheck)
        {
          if (Drive.AvailableFreeSpace < MIN_FREE_BYTES) throw new IOException("Disk is almost full");
          nextCheck = samplesWritten + (long)SampleRate;
        }

        int byteCount = block.SampleCount * sampleSize;
        bool isFirst = Captures.Count == 0;
        AddSegmentIfNeeded(block);

        // the recording is readable even if the program does not get to the end of it
        if (isFirst) SaveMetadata();

        Stream.Write(block.Data, 0, byteCount);
        Interlocked.Add(ref samplesWritten, block.SampleCount);
        Interlocked.Add(ref queuedBytes, -byteCount);
        ArrayPool<byte>.Shared.Return(block.Data);
      }
    }

    // a new segment starts when the SDR is tuned to another frequency, and after the missing samples
    private void AddSegmentIfNeeded(Block block)
    {
      var expectedUtc = segmentUtc.AddSeconds((samplesWritten - segmentStart) / SampleRate);
      bool isTimeWrong = Math.Abs((block.Utc - expectedUtc).TotalSeconds) > MAX_TIME_ERROR_SECONDS;
      if (Captures.Count > 0 && block.Frequency == segmentFrequency && !block.AfterGap && !isTimeWrong) return;

      segmentStart = samplesWritten;
      segmentUtc = block.Utc;
      segmentFrequency = block.Frequency;

      Captures.Add(new JObject
      {
        ["core:sample_start"] = segmentStart,
        ["core:frequency"] = segmentFrequency,
        ["core:datetime"] = segmentUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
      });
    }

    private void SaveMetadata()
    {
      var metadata = new JObject
      {
        ["global"] = new JObject
        {
          ["core:datatype"] = "cf32_le",
          ["core:sample_rate"] = SampleRate,
          ["core:version"] = "1.0.0",
          ["core:num_channels"] = 1,
          ["core:hw"] = Hardware,
          ["core:recorder"] = Utils.GetVersionString(),
          ["core:description"] = Description,
        },
        ["captures"] = Captures,
        ["annotations"] = new JArray(),
      };

      File.WriteAllText(BaseFileName + META_EXTENSION, metadata.ToString(Formatting.Indented));
    }

    private void TrySaveMetadata()
    {
      try { SaveMetadata(); }
      catch (Exception ex) { Log.Error(ex, "Unable to save the raw signal metadata"); }
    }
  }
}
