using System.Buffers.Binary;
using System.IO;
using System.Media;
using AmurkaLauncher.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;

namespace AmurkaLauncher.Infrastructure.Services.Notifications;

public sealed class SoftChimeSoundService(ILogger<SoftChimeSoundService>? logger = null) : INotificationSoundService
{
    private const int SampleRate = 44_100;
    private const int BitsPerSample = 16;
    private const int Channels = 1;
    private const double DurationSeconds = 0.54;
    private const double MaxAmplitude = 0.14; // Тихий и мягкий уровень (~ -17 dBFS)

    private readonly Lazy<byte[]> _cachedWav = new(GenerateSoftChimeWavBytes);

    public byte[] BuildSoftUpdateChimeWav() => _cachedWav.Value;

    public void PlayModsUpdateChime()
    {
        try
        {
            byte[] wav = _cachedWav.Value;
            _ = Task.Run(() =>
            {
                try
                {
                    using var stream = new MemoryStream(wav, writable: false);
                    using var player = new SoundPlayer(stream);
                    player.PlaySync();
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "Не удалось воспроизвести мягкий звуковой сигнал уведомления.");
                }
            });
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Ошибка запуска мягкого звукового сигнала уведомления.");
        }
    }

    private static byte[] GenerateSoftChimeWavBytes()
    {
        int sampleCount = (int)(SampleRate * DurationSeconds);
        int dataByteLength = sampleCount * (BitsPerSample / 8) * Channels;
        byte[] buffer = new byte[44 + dataByteLength];

        // RIFF / WAVE PCM header (44 bytes)
        "RIFF"u8.CopyTo(buffer.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), 36 + dataByteLength);
        "WAVE"u8.CopyTo(buffer.AsSpan(8, 4));
        "fmt "u8.CopyTo(buffer.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(22, 2), Channels);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24, 4), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28, 4), SampleRate * Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(32, 2), Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(34, 2), BitsPerSample);
        "data"u8.CopyTo(buffer.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(40, 4), dataByteLength);

        const double note1Start = 0.0;
        const double note2Start = 0.125;

        double[] rawSamples = new double[sampleCount];
        double peak = 0.0;

        for (int i = 0; i < sampleCount; i++)
        {
            double t = i / (double)SampleRate;
            double value = 0.0;

            // Нота 1: мягкий тон D5 (587.33 Hz) + лёгкий обертон D6
            if (t >= note1Start)
            {
                double dt = t - note1Start;
                double attack = dt < 0.014 ? 0.5 * (1.0 - Math.Cos(Math.PI * dt / 0.014)) : 1.0;
                double decay = Math.Exp(-8.5 * dt);
                double tone = Math.Sin(2.0 * Math.PI * 587.33 * dt)
                              + 0.18 * Math.Sin(2.0 * Math.PI * 1174.66 * dt);
                value += tone * attack * decay * 0.72;
            }

            // Нота 2: чистая квинта A5 (880.00 Hz) + кристальный обертон A6
            if (t >= note2Start)
            {
                double dt = t - note2Start;
                double attack = dt < 0.016 ? 0.5 * (1.0 - Math.Cos(Math.PI * dt / 0.016)) : 1.0;
                double decay = Math.Exp(-6.8 * dt);
                double tone = Math.Sin(2.0 * Math.PI * 880.00 * dt)
                              + 0.16 * Math.Sin(2.0 * Math.PI * 1760.00 * dt);
                value += tone * attack * decay * 0.90;
            }

            // Плавный fade-out в конце буфера для исключения щелчка
            double remaining = DurationSeconds - t;
            if (remaining < 0.025)
            {
                double fadeOut = Math.Clamp(remaining / 0.025, 0.0, 1.0);
                value *= 0.5 * (1.0 - Math.Cos(Math.PI * fadeOut));
            }

            rawSamples[i] = value;
            double abs = Math.Abs(value);
            if (abs > peak) peak = abs;
        }

        double scale = peak > 0.0 ? (MaxAmplitude / peak) * short.MaxValue : 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            short pcm = (short)Math.Clamp(Math.Round(rawSamples[i] * scale), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(44 + i * 2, 2), pcm);
        }

        return buffer;
    }
}
