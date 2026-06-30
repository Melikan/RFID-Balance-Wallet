using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;

namespace Playland.Services;

/// <summary>
/// SonMicro SM130 SPV1 UART protokol istemcisi.
/// Çerçeve: FF | Node(00) | Length | Cmd | Data... | Checksum
/// Checksum = 0xFF hariç tüm baytların toplamı mod 256.
/// </summary>
public sealed class Sm130ProtocolService : IDisposable
{
    public const byte CmdFirmwareVersion = 0x81;
    public const byte CmdSeekForTag = 0x82;
    public const byte CmdSelectTag = 0x83;
    public const byte CmdAuthenticate = 0x85;
    public const byte CmdReadBlock = 0x86;
    public const byte CmdWriteBlock = 0x89;

    public const byte KeyTypeA = 0xAA;
    public const byte StatusLoginSuccess = 0x4C;
    public const byte ErrorNoTag = 0x4E;
    public const byte ErrorRfOff = 0x55;

    private readonly SerialPort _port = new();
    private readonly object _sync = new();
    private readonly List<byte> _rxBuffer = new();
    private TaskCompletionSource<Sm130Frame>? _pending;
    private byte _pendingCommand;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private bool _disposed;

    public bool IsOpen => _port.IsOpen;
    public string PortName => _port.PortName;
    public int BaudRate => _port.BaudRate;

    public event Action<string>? Log;

    public static byte[] BuildFrame(byte command, ReadOnlySpan<byte> data = default)
    {
        var length = (byte)(1 + data.Length);
        var frame = new byte[4 + length];
        frame[0] = 0xFF;
        frame[1] = 0x00;
        frame[2] = length;
        frame[3] = command;
        data.CopyTo(frame.AsSpan(4, data.Length));
        frame[3 + length] = ComputeChecksum(frame.AsSpan(1, 2 + length));
        return frame;
    }

    public static byte ComputeChecksum(ReadOnlySpan<byte> bytesWithoutHeader)
    {
        int sum = 0;
        foreach (var b in bytesWithoutHeader)
            sum += b;
        return (byte)(sum & 0xFF);
    }

    public static bool TryParseFrame(ReadOnlySpan<byte> buffer, int startIndex, out Sm130Frame frame, out int consumed)
    {
        frame = default;
        consumed = 0;

        if (startIndex >= buffer.Length)
            return false;

        var slice = buffer[startIndex..];
        if (slice.Length < 5 || slice[0] != 0xFF)
            return false;

        var length = slice[2];
        if (length < 1)
            return false;

        var total = 4 + length;
        if (slice.Length < total)
            return false;

        var expected = ComputeChecksum(slice.Slice(1, 2 + length));
        var actual = slice[3 + length];
        if (expected != actual)
            return false;

        var payload = slice.Slice(3, length);
        frame = new Sm130Frame(payload[0], payload.Slice(1).ToArray());
        consumed = startIndex + total;
        return true;
    }

    public void Open(string portName, int baudRate = 38400)
    {
        if (_port.IsOpen)
            Close();

        _port.PortName = portName;
        _port.BaudRate = baudRate;
        _port.DataBits = 8;
        _port.Parity = Parity.None;
        _port.StopBits = StopBits.One;
        _port.Handshake = Handshake.None;
        _port.ReadTimeout = 50;
        _port.WriteTimeout = 1000;
        _port.DtrEnable = true;
        _port.RtsEnable = true;
        _port.ReceivedBytesThreshold = 1;
        _port.Open();

        _readerCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReaderLoop(_readerCts.Token));

        Log?.Invoke($"Bağlantı açıldı: {portName} @ {baudRate}");
    }

    public void Close()
    {
        if (!_port.IsOpen)
            return;

        _readerCts?.Cancel();
        try
        {
            _readerTask?.Wait(500);
        }
        catch
        {
            // Reader döngüsü kapanırken iptal olabilir.
        }

        _readerCts?.Dispose();
        _readerCts = null;
        _readerTask = null;

        _port.Close();
        ResetPending();
        Log?.Invoke("Bağlantı kapatıldı.");
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var fw = await SendCommandAsync(CmdFirmwareVersion, timeoutMs: 1000, ct: ct).ConfigureAwait(false);
            if (fw.Data.Length > 0)
                return true;
        }
        catch
        {
            // Firmware komutu desteklenmiyorsa Select ile dene.
        }

        try
        {
            await SendCommandAsync(CmdSelectTag, timeoutMs: 1000, ct: ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<Sm130Frame> SendCommandAsync(byte command, byte[]? data = null, int timeoutMs = 800, CancellationToken ct = default)
    {
        data ??= Array.Empty<byte>();
        if (!_port.IsOpen)
            throw new InvalidOperationException("Seri port açık değil.");

        var frame = BuildFrame(command, data);
        var tcs = new TaskCompletionSource<Sm130Frame>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_sync)
        {
            _pending?.TrySetCanceled();
            _pending = tcs;
            _pendingCommand = command;
        }

        try
        {
            _port.DiscardInBuffer();
        }
        catch
        {
            // Bazı sanal portlarda desteklenmeyebilir.
        }

        Log?.Invoke($"TX: {ToHex(frame)}");
        _port.Write(frame, 0, frame.Length);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        await using var reg = cts.Token.Register(() =>
        {
            lock (_sync)
            {
                if (_pending == tcs)
                {
                    _pending = null;
                    tcs.TrySetException(new TimeoutException($"Komut zaman aşımı (0x{command:X2})."));
                }
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Polling için senkron Select Tag (0x83). Kart alandaysa UID döner.
    /// </summary>
    public async Task<TagSelectResult> SelectTagAsync(CancellationToken ct = default)
    {
        Sm130Frame response;
        try
        {
            response = await SendCommandAsync(CmdSelectTag, timeoutMs: 600, ct: ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return TagSelectResult.NoTag();
        }

        if (response.Data.Length == 1)
        {
            return response.Data[0] switch
            {
                ErrorNoTag => TagSelectResult.NoTag(),
                ErrorRfOff => TagSelectResult.Failed("RF alanı kapalı (okuyucu RF OFF)."),
                _ => TagSelectResult.Failed($"Select hatası: 0x{response.Data[0]:X2} ('{(char)response.Data[0]}')")
            };
        }

        if (response.Data.Length >= 5)
        {
            var tagType = response.Data[0];
            var uidLength = response.Data.Length >= 8 ? 7 : 4;
            var uid = response.Data.AsSpan(1, uidLength).ToArray();
            return TagSelectResult.Found(tagType, uid);
        }

        return TagSelectResult.Failed($"Beklenmeyen yanıt uzunluğu: {response.Data.Length}");
    }

    public async Task<bool> AuthenticateBlockAsync(byte blockNumber, byte keyType, byte[] key, CancellationToken ct = default)
    {
        var data = new byte[8];
        data[0] = blockNumber;
        data[1] = keyType;
        key.AsSpan(0, 6).CopyTo(data.AsSpan(2));

        var response = await SendCommandAsync(CmdAuthenticate, data, 1000, ct).ConfigureAwait(false);
        return response.Data.Length == 1 && response.Data[0] == StatusLoginSuccess;
    }

    public async Task<byte[]?> ReadBlockAsync(byte blockNumber, CancellationToken ct = default)
    {
        var response = await SendCommandAsync(CmdReadBlock, new[] { blockNumber }, 1000, ct).ConfigureAwait(false);

        if (response.Data.Length == 17)
            return response.Data.AsSpan(1, 16).ToArray();

        if (response.Data.Length == 1)
            Log?.Invoke($"Read blok {blockNumber} hata: 0x{response.Data[0]:X2}");

        return null;
    }

    public async Task<bool> WriteBlockAsync(byte blockNumber, byte[] blockData, CancellationToken ct = default)
    {
        if (blockData.Length != 16)
            throw new ArgumentException("Blok verisi 16 bayt olmalıdır.", nameof(blockData));

        var data = new byte[17];
        data[0] = blockNumber;
        blockData.CopyTo(data, 1);

        var response = await SendCommandAsync(CmdWriteBlock, data, 1500, ct).ConfigureAwait(false);
        return response.Data.Length == 17;
    }

    public static string FormatUid(byte[] uid) =>
        BitConverter.ToString(uid).Replace("-", "", StringComparison.Ordinal);

    public static string DecodeAsciiName(byte[] block)
    {
        var end = Array.IndexOf(block, (byte)0);
        if (end < 0) end = block.Length;
        return Encoding.ASCII.GetString(block, 0, end).Trim();
    }

    public static byte[] EncodeAsciiName(string name)
    {
        var bytes = new byte[16];
        var trimmed = name.Length > 16 ? name[..16] : name;
        Encoding.ASCII.GetBytes(trimmed).CopyTo(bytes, 0);
        return bytes;
    }

    public static int ReadBalance(byte[] block)
    {
        if (block.Length < 4)
            return 0;
        return BitConverter.ToInt32(block, 0);
    }

    public static byte[] BuildBalanceBlock(int balance, byte[]? existingBlock = null)
    {
        var block = existingBlock is { Length: 16 } ? (byte[])existingBlock.Clone() : new byte[16];
        BitConverter.GetBytes(balance).CopyTo(block, 0);
        return block;
    }

    private void ReaderLoop(CancellationToken ct)
    {
        var chunk = new byte[256];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_port.IsOpen)
                    break;

                var available = _port.BytesToRead;
                if (available <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var toRead = Math.Min(available, chunk.Length);
                var read = _port.Read(chunk, 0, toRead);
                if (read <= 0)
                    continue;

                lock (_sync)
                {
                    for (var i = 0; i < read; i++)
                        _rxBuffer.Add(chunk[i]);
                    ProcessBuffer();
                }
            }
            catch (TimeoutException)
            {
                // ReadTimeout ile döngü devam eder.
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                Log?.Invoke($"Okuyucu IO hatası: {ex.Message}");
                Thread.Sleep(50);
            }
            catch (InvalidOperationException) when (ct.IsCancellationRequested || !_port.IsOpen)
            {
                break;
            }
        }
    }

    private void ProcessBuffer()
    {
        while (_rxBuffer.Count > 0)
        {
            var start = _rxBuffer.IndexOf(0xFF);
            if (start < 0)
            {
                _rxBuffer.Clear();
                break;
            }

            if (start > 0)
                _rxBuffer.RemoveRange(0, start);

            if (!TryParseFrame(CollectionsMarshal.AsSpan(_rxBuffer), 0, out var frame, out var consumed))
                break;

            var raw = _rxBuffer.Take(consumed).ToArray();
            _rxBuffer.RemoveRange(0, consumed);
            Log?.Invoke($"RX: {ToHex(raw)}");

            if (_pending != null && frame.Command == _pendingCommand)
            {
                var tcs = _pending;
                _pending = null;
                tcs.TrySetResult(frame);
            }
        }
    }

    private void ResetPending()
    {
        lock (_sync)
        {
            _rxBuffer.Clear();
            _pending?.TrySetCanceled();
            _pending = null;
        }
    }

    private static string ToHex(byte[] data) =>
        BitConverter.ToString(data).Replace("-", " ", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        _port.Dispose();
    }
}

public readonly record struct Sm130Frame(byte Command, byte[] Data);

public readonly record struct TagSelectResult(bool HasTag, byte TagType, byte[] Uid, string? ErrorMessage)
{
    public static TagSelectResult Found(byte tagType, byte[] uid) => new(true, tagType, uid, null);
    public static TagSelectResult NoTag() => new(false, 0, Array.Empty<byte>(), null);
    public static TagSelectResult Failed(string message) => new(false, 0, Array.Empty<byte>(), message);
}
