using System;
using System.IO;
using System.Text;
using System.Threading;

internal static class VoicePlayerEscapeCheck
{
    private static void Main(string[] args)
    {
        string wave = Path.Combine(args[0], "escape-check.wav");
        string volume = Path.Combine(args[0], "volume.txt");
        File.WriteAllText(volume, "0");
        WriteSilence(wave);
        string[] playback = { wave, volume };

        int polls = 0;
        Expect(3, VoicePlayer.Run(playback, () => ++polls == 16), "Escape during playback");
        Expect(0, VoicePlayer.Run(playback, () => true), "Escape held across recordings");
        polls = 0;
        Expect(3, VoicePlayer.Run(playback, () => ++polls <= 4 || polls == 16), "Escape released and pressed again");

        string stopName = @"Local\SessionBellEscapeCheckStop-" + Guid.NewGuid().ToString("N");
        string pauseName = @"Local\SessionBellEscapeCheckPause-" + Guid.NewGuid().ToString("N");
        using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName))
        using (var pause = new EventWaitHandle(true, EventResetMode.ManualReset, pauseName))
        {
            polls = 0;
            Expect(3, VoicePlayer.Run(new[] { wave, volume, stopName, pauseName }, () => ++polls == 5),
                "Escape during pause");
            string pcm = Path.Combine(args[0], "speech.pcm");
            string done = Path.Combine(args[0], "done");
            File.WriteAllBytes(pcm, new byte[48000]);
            File.WriteAllText(done, "");
            string[] stream = { "--pcm-stream", pcm, volume, stopName, pauseName, Path.Combine(args[0], "fade") };
            polls = 0;
            Expect(3, VoicePlayer.Run((string[])stream.Clone(), () => ++polls == 5), "Escape during streamed pause");
            pause.Reset();
            polls = 0;
            Expect(3, VoicePlayer.Run((string[])stream.Clone(), () => ++polls == 24), "Escape during streamed playback");
            Expect(0, VoicePlayer.Run(stream, () => false), "Full streamed playback");
        }
        Console.WriteLine("VoicePlayer Escape checks passed.");
    }

    private static void WriteSilence(string path)
    {
        const int SampleRate = 24000;
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + SampleRate * 2);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(SampleRate);
            writer.Write(SampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(SampleRate * 2);
            writer.Write(new byte[SampleRate * 2]);
        }
    }

    private static void Expect(int expected, int actual, string scenario)
    {
        if (expected != actual)
            throw new InvalidOperationException(scenario + ": expected exit " + expected + ", got " + actual);
    }
}
