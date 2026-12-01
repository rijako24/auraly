using System.Buffers.Binary;
using System.Text.Json;

namespace Auraly.Pos.Edge.Infrastructure;

// Local, length-prefixed messages shared by POS Edge and the signed desktop.
public static class PosDesktopChannel
{
    public const string ServiceName = "AuralyPosEdge";
    public const string PipeName = "Auraly.Pos.Edge.Desktop";
    private const int MaximumMessageBytes = 32 * 1024 * 1024;

    public static async Task WriteAsync<T>(
        Stream stream, T message, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length > MaximumMessageBytes)
            throw new InvalidDataException("El mensaje excede el tamaño permitido.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(
        Stream stream, CancellationToken cancellationToken, int maximumBytes = MaximumMessageBytes)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is <= 0 or > MaximumMessageBytes || size > maximumBytes)
            throw new InvalidDataException("Tamaño de mensaje local inválido.");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes)
            ?? throw new InvalidDataException("El mensaje local está vacío.");
    }
}

public sealed record PosDesktopAttach(string Version, string? PreviousToken);
public sealed record PosDesktopAttached(string? Token, string? Error);

public enum PosDesktopAction
{
    Preview,
    RenderedPrint,
    OnlineUserSession
}

public sealed record PosDesktopRequest(
    PosDesktopAction Action,
    string? DocumentName = null,
    string? Html = null,
    string? PrinterName = null,
    int? PaperWidthMillimeters = null);

public sealed record PosDesktopReply(
    bool Succeeded, string? AccessToken = null, string? ClientId = null);
