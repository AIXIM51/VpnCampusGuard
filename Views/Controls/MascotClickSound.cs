using System.Buffers.Binary;
using System.IO;
using System.Media;

namespace VpnCampusGuard.Views.Controls;

internal sealed class MascotClickSound
{
    private const int MaxWaveBytes = 1024 * 1024;
    private static readonly Lazy<byte[]> DefaultWave = new(CreateBubbleWave);
    private readonly object _gate = new();
    private SoundPlayer? _player;
    private MemoryStream? _stream;
    private int _revision;

    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "VpnCampusGuard", "sounds");

    internal void Play()
    {
        int revision;
        lock (_gate) revision = ++_revision;
        _ = Task.Run(() =>
        {
            try
            {
                var data = LoadCustomWave() ?? DefaultWave.Value;
                lock (_gate)
                {
                    if (revision != _revision) return;
                    StopPlayer();
                    _stream = new MemoryStream(data, writable: false);
                    _player = new SoundPlayer(_stream);
                    _player.Play();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // 音频设备不可用时保留其余互动。
            }
        });
    }

    internal void Stop()
    {
        SoundPlayer? player;
        MemoryStream? stream;
        lock (_gate)
        {
            _revision++;
            player = _player;
            stream = _stream;
            _player = null;
            _stream = null;
        }
        try { player?.Stop(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            player?.Dispose();
            stream?.Dispose();
        }
    }

    private void StopPlayer()
    {
        _player?.Stop();
        _player?.Dispose();
        _stream?.Dispose();
        _player = null;
        _stream = null;
    }

    private static byte[]? LoadCustomWave()
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(DirectoryPath, "click.wav"));
            if (file.Length is < 44 or > MaxWaveBytes) return null;
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            return IsWave(data) ? data : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool IsWave(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 44 or > MaxWaveBytes || !data[..4].SequenceEqual("RIFF"u8)
            || !data.Slice(8, 4).SequenceEqual("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8) return false;
        int blockAlign = 0;
        uint sampleBytes = 0;
        int offset = 12;
        while (offset <= data.Length - 8)
        {
            var header = data.Slice(offset, 8);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (size > data.Length - offset - 8) return false;
            var chunk = data.Slice(offset + 8, (int)size);
            if (header[..4].SequenceEqual("fmt "u8))
            {
                if (size < 16 || BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1) return false;
                int channels = BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]);
                uint rate = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]);
                int align = channels * bits / 8;
                bool valid = channels is 1 or 2 && bits is 8 or 16 or 24 or 32 && rate is >= 8000 and <= 192000
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk[12..]) == align
                    && BinaryPrimitives.ReadUInt32LittleEndian(chunk[8..]) == rate * align;
                if (!valid) return false;
                blockAlign = align;
            }
            else if (header[..4].SequenceEqual("data"u8))
                sampleBytes = size;
            offset += 8 + (int)size;
            if (offset < data.Length) offset += (int)size & 1;
        }
        return offset == data.Length && blockAlign > 0 && sampleBytes > 0 && sampleBytes % blockAlign == 0;
    }

    internal static byte[] CreateBubbleWave()
    {
        const int rate = 24000;
        const int count = rate * 55 / 1000;
        byte[] wave = new byte[44 + count * 2];
        using var writer = new BinaryWriter(new MemoryStream(wave, writable: true));
        writer.Write("RIFF"u8);
        writer.Write(wave.Length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(count * 2);
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            double t = (double)i / (count - 1);
            phase += 2 * Math.PI * (560 + 1080 * t) / rate;
            double envelope = Math.Min(1, t * 18) * Math.Pow(1 - t, 2);
            writer.Write((short)(Math.Sin(phase) * envelope * 9500));
        }
        return wave;
    }
}
