using System;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Text;

namespace ControllerCounter
{
    internal sealed class DragRecordSound : IDisposable
    {
        private readonly SoundPlayer[] tones = new SoundPlayer[3];

        public void Play(double meters)
        {
            int tier = meters >= 1.0 ? 2 : meters >= 0.25 ? 1 : 0;
            try
            {
                var player = tones[tier] ?? (tones[tier] = new SoundPlayer(CreateTone(880 * Math.Pow(1.26, tier))));
                player.Play();
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is TimeoutException)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        public void Dispose()
        {
            foreach (var player in tones)
            {
                if (player == null) continue;
                player.Stop();
                player.Stream.Dispose();
                player.Dispose();
            }
        }

        private static MemoryStream CreateTone(double frequency)
        {
            const int sampleRate = 22050;
            const int samples = sampleRate / 5;
            const int dataBytes = samples * sizeof(short);
            var stream = new MemoryStream(44 + dataBytes);
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataBytes);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)1); // PCM
                writer.Write((short)1); // Mono
                writer.Write(sampleRate);
                writer.Write(sampleRate * sizeof(short));
                writer.Write((short)sizeof(short));
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataBytes);

                for (int i = 0; i < samples; i++)
                {
                    double time = (double)i / sampleRate;
                    double attack = Math.Min(1, time / 0.003);
                    double first = Math.Sin(2 * Math.PI * frequency * time) * Math.Exp(-45 * time);
                    double secondTime = Math.Max(0, time - 0.035);
                    double second = Math.Sin(2 * Math.PI * frequency * 1.5 * secondTime) * Math.Exp(-28 * secondTime);
                    double metallic = Math.Sin(2 * Math.PI * frequency * 2.7 * time) * Math.Exp(-65 * time);
                    writer.Write((short)(8000 * attack * (first + 0.65 * second + 0.25 * metallic)));
                }
            }
            stream.Position = 0;
            return stream;
        }
    }
}
