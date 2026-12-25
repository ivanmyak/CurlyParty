using System.Text;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Потокобезопасная запись WAV (PCM 16 бит) с обновлением заголовка при закрытии.</summary>
internal sealed class PcmWavWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly object _sync = new();
    private readonly int _sampleRate;
    private readonly short _channels;
    private readonly short _bitsPerSample;
    private long _dataBytes;
    private bool _disposed;

    /// <summary>Создаёт WAV-файл и резервирует заголовок.</summary>
    /// <param name="path">Путь к создаваемому файлу.</param>
    /// <param name="sampleRate">Частота дискретизации.</param>
    /// <param name="channels">Число каналов.</param>
    /// <param name="bitsPerSample">Разрядность сэмпла.</param>
    public PcmWavWriter(string path, int sampleRate = 48000, short channels = 2, short bitsPerSample = 16)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _bitsPerSample = bitsPerSample;

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        _writer = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: true);
        WriteHeader(0);
    }

    /// <summary>Сколько байт PCM уже записано.</summary>
    public long DataBytes
    {
        get
        {
            lock (_sync)
                return _dataBytes;
        }
    }

    /// <summary>Дописывает PCM-данные в файл.</summary>
    /// <param name="data">Буфер с PCM.</param>
    /// <param name="offset">Смещение в буфере.</param>
    /// <param name="count">Число байт.</param>
    public void Write(byte[] data, int offset, int count)
    {
        if (count <= 0)
            return;

        lock (_sync)
        {
            if (_disposed)
                return;

            _writer.Write(data, offset, count);
            _dataBytes += count;
        }
    }

    private void WriteHeader(long dataBytes)
    {
        var byteRate = _sampleRate * _channels * _bitsPerSample / 8;
        var blockAlign = (short)(_channels * _bitsPerSample / 8);

        _stream.Position = 0;
        _writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        _writer.Write((int)(36 + dataBytes));
        _writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        _writer.Write(Encoding.ASCII.GetBytes("fmt "));
        _writer.Write(16);
        _writer.Write((short)1);
        _writer.Write(_channels);
        _writer.Write(_sampleRate);
        _writer.Write(byteRate);
        _writer.Write(blockAlign);
        _writer.Write(_bitsPerSample);
        _writer.Write(Encoding.ASCII.GetBytes("data"));
        _writer.Write((int)dataBytes);
    }

    /// <summary>Обновляет заголовок WAV и закрывает файл.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            _writer.Flush();
            WriteHeader(_dataBytes);
            _writer.Flush();
            _writer.Dispose();
            _stream.Dispose();
        }
    }
}
