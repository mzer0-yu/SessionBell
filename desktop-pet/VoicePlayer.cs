using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class VoicePlayer
{
    private const double PeakLimit = 30800;
    private const double SpeechBoost = 1.45;
    private const double MaximumGain = 2 * SpeechBoost;
    private const long MaxAudioBytes = 32L * 1024 * 1024;
    private const uint Done = 1;
    private const uint CallbackEvent = 0x00050000;

    private static int Main(string[] args)
    {
        if (args.Length < 2 || args.Length > 5) return 1;
        try
        {
            using (var stop = args.Length >= 3 ? EventWaitHandle.OpenExisting(args[2]) : null)
            using (var pause = args.Length >= 4 ? EventWaitHandle.OpenExisting(args[3]) : null)
            using (var reader = new BinaryReader(File.OpenRead(args[0])))
                Play(reader, args[1], stop, pause, args.Length == 5 ? args[4] : null);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return error is InvalidDataException || error is EndOfStreamException ? 2 : 1;
        }
    }

    private static void Play(BinaryReader reader, string volumeFile, EventWaitHandle stop, EventWaitHandle pause, string fadeFile)
    {
        WaveFormat format;
        long dataLength = ReadWave(reader, out format);
        if (dataLength == 0) throw new InvalidDataException("The voice recording has no audio samples.");
        if (dataLength > MaxAudioBytes) throw new InvalidDataException("Voice announcement is too long.");
        short[] audio = ReadPlaybackAudio(reader, (int)(dataLength / sizeof(short)), format.Channels, (int)format.SampleRate);
        float[] ceiling = BuildGainCeiling(audio, format.Channels, (int)format.SampleRate);
        using (var completed = new AutoResetEvent(false))
            PlayBuffers(audio, format, volumeFile, ceiling, completed, stop, pause, fadeFile);
    }

    private static short[] ReadPlaybackAudio(BinaryReader reader, int sampleCount, int channels, int sampleRate)
    {
        int frames = sampleCount / channels;
        int lead = sampleRate * 30 / 1000;
        int tail = sampleRate * 100 / 1000;
        int fadeIn = Math.Max(1, Math.Min(frames / 2, sampleRate * 12 / 1000));
        int fadeOut = Math.Max(1, Math.Min(frames / 2, sampleRate * 20 / 1000));
        var audio = new short[(lead + frames + tail) * channels];
        for (int frame = 0; frame < frames; frame++)
        {
            double edge = Math.Min(1, Math.Min(frame / (double)fadeIn, (frames - 1 - frame) / (double)fadeOut));
            double gain = edge * edge * (3 - 2 * edge);
            for (int ch = 0; ch < channels; ch++)
                audio[(lead + frame) * channels + ch] = (short)Math.Round(reader.ReadInt16() * gain);
        }
        return audio;
    }

    private static void PlayBuffers(short[] audio, WaveFormat format, string volumeFile, float[] ceiling,
        AutoResetEvent completed, EventWaitHandle stop, EventWaitHandle pause, string fadeFile)
    {
        IntPtr device;
        Check(waveOutOpen(out device, uint.MaxValue, ref format, completed.SafeWaitHandle.DangerousGetHandle(),
            IntPtr.Zero, CallbackEvent));
        var buffers = new OutputBuffer[4];
        bool drained = false;
        try
        {
            // Prime the queue before starting the device, even for short clips.
            Check(waveOutPause(device));
            int sampleRate = (int)format.SampleRate;
            int frames = Math.Max(1, sampleRate * 25 / 1000);
            var samples = new short[frames * format.Channels];
            for (int i = 0; i < buffers.Length; i++) buffers[i] = new OutputBuffer(device, samples.Length);
            int preferred = ReadVolume(volumeFile, 100);
            double gain = preferred / 100.0;
            int next = 0;
            bool started = false;
            int fadeTotal = 0;
            int fadeRemaining = 0;
            Func<bool> canContinue = () => {
                if (fadeTotal == 0 && stop != null && stop.WaitOne(0))
                {
                    if (!started || (pause != null && pause.WaitOne(0))) return false;
                    int duration = ReadStopFade(fadeFile);
                    if (duration == 0) return false;
                    int queuedFrames = 0;
                    if (duration >= 500)
                        foreach (var pending in buffers)
                            if (pending.Pending) queuedFrames += frames;
                    fadeTotal = Math.Max(1, sampleRate * duration / 1000 - queuedFrames);
                    fadeRemaining = fadeTotal;
                }
                return WaitForResume(device, pause, stop, started);
            };
            for (int offset = 0; offset < audio.Length;)
            {
                OutputBuffer buffer = buffers[next];
                if (!buffer.Wait(completed, canContinue)) return;
                int count = Math.Min(samples.Length, audio.Length - offset);
                Array.Copy(audio, offset, samples, 0, count);
                Array.Clear(samples, count, samples.Length - count);
                preferred = ReadVolume(volumeFile, preferred);
                gain = ApplyGain(samples, count, format.Channels, preferred, gain, ceiling, offset / format.Channels);
                if (fadeTotal > 0) fadeRemaining = FadeStop(samples, count, format.Channels, fadeRemaining, fadeTotal);
                buffer.Queue(samples);
                if (fadeTotal > 0 && fadeRemaining == 0) break;
                offset += count;
                next = (next + 1) % buffers.Length;
                if (!started && (next == 0 || offset == audio.Length))
                {
                    Check(waveOutRestart(device));
                    started = true;
                }
            }
            foreach (var buffer in buffers)
                if (!buffer.Wait(completed, canContinue)) return;
            drained = true;
        }
        finally
        {
            if (!drained) waveOutReset(device);
            foreach (var buffer in buffers) if (buffer != null) buffer.Dispose();
            waveOutClose(device);
        }
    }

    private static bool WaitForResume(IntPtr device, EventWaitHandle pause, EventWaitHandle stop, bool started)
    {
        if (pause == null || !pause.WaitOne(0)) return true;
        if (started) Check(waveOutPause(device));
        while (pause.WaitOne(0))
            if (stop.WaitOne(25)) return false;
        if (stop.WaitOne(0)) return false;
        if (started) Check(waveOutRestart(device));
        return true;
    }

    private static int ReadStopFade(string file)
    {
        if (file == null) return 12;
        try
        {
            int value;
            if (int.TryParse(File.ReadAllText(file).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
                && value >= 0 && value <= 1000) return value;
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
        return 12;
    }

    private static int FadeStop(short[] samples, int count, int channels, int remaining, int total)
    {
        int fadeFrames = Math.Min(count / channels, remaining);
        for (int frame = 0; frame < fadeFrames; frame++)
        {
            double gain = (remaining - frame - 1.0) / total;
            for (int ch = 0; ch < channels; ch++)
                samples[frame * channels + ch] = (short)Math.Round(samples[frame * channels + ch] * gain);
        }
        int end = fadeFrames * channels;
        Array.Clear(samples, end, samples.Length - end);
        return remaining - fadeFrames;
    }

    private static int ReadVolume(string file, int previous)
    {
        try
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                int volume;
                return int.TryParse(reader.ReadToEnd().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out volume)
                    && volume >= 0 && volume <= 200 ? volume : previous;
            }
        }
        catch (IOException) { return previous; }
        catch (UnauthorizedAccessException) { return previous; }
    }

    private static float[] BuildGainCeiling(short[] samples, int channels, int sampleRate)
    {
        var ceiling = new float[samples.Length / channels];
        for (int frame = 0; frame < ceiling.Length; frame++)
        {
            int peak = 1;
            for (int ch = 0; ch < channels; ch++)
                peak = Math.Max(peak, Math.Abs((int)samples[frame * channels + ch]));
            ceiling[frame] = (float)Math.Max(1, Math.Min(MaximumGain, PeakLimit / peak));
        }

        // Look ahead to peaks so attenuation is already in place when they arrive.
        float attack = (float)(MaximumGain - 1) / Math.Max(1, sampleRate * 8 / 1000);
        for (int i = ceiling.Length - 2; i >= 0; i--)
            ceiling[i] = Math.Min(ceiling[i], ceiling[i + 1] + attack);

        float release = (float)(MaximumGain - 1) / Math.Max(1, sampleRate * 65 / 1000);
        for (int i = 1; i < ceiling.Length; i++)
            ceiling[i] = Math.Min(ceiling[i], ceiling[i - 1] + release);
        return ceiling;
    }

    private static double ApplyGain(short[] samples, int count, int channels, int volume, double previous,
        float[] ceiling, int firstFrame)
    {
        double energy = 0;
        for (int i = 0; i < count; i++) energy += (double)samples[i] * samples[i];
        double rms = Math.Sqrt(energy / count);
        // Raise spoken sections while tapering the extra gain to zero in quiet sections.
        double speech = Math.Max(0, Math.Min(1, (rms - 320) / (1300 - 320)));
        double target = volume / 100.0 * (1 + (SpeechBoost - 1) * speech);
        int frames = count / channels;
        int ramp = Math.Max(1, frames / (speech == 0 ? 10 : 3));
        for (int frame = 0; frame < frames; frame++)
        {
            double gain = previous + (target - previous) * Math.Min(1.0, (frame + 1.0) / ramp);
            gain = Math.Min(gain, ceiling[firstFrame + frame]);
            for (int ch = 0; ch < channels; ch++)
            {
                int index = frame * channels + ch;
                samples[index] = (short)Math.Round(samples[index] * gain);
            }
        }
        return target;
    }

    private static long ReadWave(BinaryReader reader, out WaveFormat format)
    {
        if (ReadTag(reader) != "RIFF") throw new InvalidDataException("Expected RIFF audio.");
        reader.ReadUInt32();
        if (ReadTag(reader) != "WAVE") throw new InvalidDataException("Expected WAVE audio.");
        format = new WaveFormat();
        var stream = reader.BaseStream;
        while (stream.Length - stream.Position >= 8)
        {
            string tag = ReadTag(reader);
            uint length = reader.ReadUInt32();
            long offset = stream.Position;
            if (length > stream.Length - offset) throw new InvalidDataException("Truncated audio chunk.");
            if (tag == "fmt " && length >= 16)
            {
                format.Tag = reader.ReadUInt16();
                format.Channels = reader.ReadUInt16();
                format.SampleRate = reader.ReadUInt32();
                format.BytesPerSecond = reader.ReadUInt32();
                format.BlockAlign = reader.ReadUInt16();
                format.Bits = reader.ReadUInt16();
            }
            if (tag == "data")
            {
                if (format.Tag != 1 || format.Bits != 16 || format.Channels < 1 || format.Channels > 2 ||
                    format.SampleRate < 8000 || format.SampleRate > 192000 || format.BlockAlign != format.Channels * 2 ||
                    length % format.BlockAlign != 0) throw new InvalidDataException("Expected 16-bit PCM audio.");
                return length;
            }
            stream.Position = offset + length + (length & 1);
        }
        throw new InvalidDataException("Audio data missing.");
    }

    private static string ReadTag(BinaryReader reader) { return Encoding.ASCII.GetString(reader.ReadBytes(4)); }
    private static void Check(uint result)
    {
        if (result != 0) throw new IOException("Windows audio error " + result);
    }

    private sealed class OutputBuffer : IDisposable
    {
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(WaveHeader));
        private readonly IntPtr device;
        private readonly IntPtr header;
        private readonly IntPtr data;
        private bool queued;

        public OutputBuffer(IntPtr device, int sampleCount)
        {
            this.device = device;
            data = Marshal.AllocHGlobal(sampleCount * sizeof(short));
            header = Marshal.AllocHGlobal((int)HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = data, Length = (uint)(sampleCount * sizeof(short)) }, header, false);
            try { Check(waveOutPrepareHeader(device, header, HeaderSize)); }
            catch { Marshal.FreeHGlobal(header); Marshal.FreeHGlobal(data); throw; }
        }

        public bool Pending
        {
            get { return queued && (((WaveHeader)Marshal.PtrToStructure(header, typeof(WaveHeader))).Flags & Done) == 0; }
        }

        public bool Wait(AutoResetEvent completed, Func<bool> waitForResume)
        {
            int remaining = 5000;
            for (;;)
            {
                if (!waitForResume()) return false;
                if (!Pending)
                {
                    queued = false;
                    return true;
                }
                int started = Environment.TickCount;
                completed.WaitOne(25);
                remaining -= unchecked(Environment.TickCount - started);
                if (remaining <= 0 && Pending) throw new IOException("The audio device stopped responding.");
            }
        }

        public void Queue(short[] samples)
        {
            Marshal.Copy(samples, 0, data, samples.Length);
            Check(waveOutWrite(device, header, HeaderSize));
            queued = true;
        }

        public void Dispose()
        {
            waveOutUnprepareHeader(device, header, HeaderSize);
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint SampleRate, BytesPerSecond;
        public ushort BlockAlign, Bits, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint Length, Recorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }

    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr device, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutPause(IntPtr device);
    [DllImport("winmm.dll")] private static extern uint waveOutRestart(IntPtr device);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr device);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr device);
}
