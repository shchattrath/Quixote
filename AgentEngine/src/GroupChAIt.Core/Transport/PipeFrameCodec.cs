using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using GroupChAIt.Core.Protocol;

namespace GroupChAIt.Core.Transport;

/// <summary>Frames are a little-endian int32 length prefix plus a UTF-8 JSON body. Length is validated before allocation, so a peer cannot force oversized buffers.</summary>
public static class PipeFrameCodec
{
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
  {
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
  };

  public static async Task WriteAsync<T>(
    Stream stream,
    T value,
    CancellationToken cancellationToken)
  {
    var body = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    if (body.Length > GroupChAItProtocol.MaximumFrameBytes)
    {
      throw new PipeProtocolException(
        RoomErrorCodes.TooLarge,
        $"Pipe frame exceeds {GroupChAItProtocol.MaximumFrameBytes} bytes.");
    }

    var frameLength = sizeof(int) + body.Length;
    var frame = ArrayPool<byte>.Shared.Rent(frameLength);
    try
    {
      BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
      body.CopyTo(frame, sizeof(int));
      await stream.WriteAsync(frame.AsMemory(0, frameLength), cancellationToken);
      await stream.FlushAsync(cancellationToken);
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(frame);
    }
  }

  public static async Task<T> ReadAsync<T>(
    Stream stream,
    CancellationToken cancellationToken)
  {
    var lengthPrefix = new byte[sizeof(int)];
    await ReadExactlyAsync(stream, lengthPrefix, cancellationToken);
    var length = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);

    if (length <= 0 || length > GroupChAItProtocol.MaximumFrameBytes)
    {
      throw new PipeProtocolException(
        RoomErrorCodes.TooLarge,
        "Pipe frame length is invalid or exceeds the allowed limit.");
    }

    var body = new byte[length];
    await ReadExactlyAsync(stream, body, cancellationToken);

    try
    {
      return JsonSerializer.Deserialize<T>(body, JsonOptions)
        ?? throw new PipeProtocolException(
          RoomErrorCodes.InvalidArgument,
          "Pipe frame contained a null value.");
    }
    catch (JsonException error)
    {
      throw new PipeProtocolException(
        RoomErrorCodes.InvalidArgument,
        "Pipe frame was not valid protocol JSON.",
        error);
    }
  }

  private static async Task ReadExactlyAsync(
    Stream stream,
    Memory<byte> buffer,
    CancellationToken cancellationToken)
  {
    var remaining = buffer;

    while (!remaining.IsEmpty)
    {
      var read = await stream.ReadAsync(remaining, cancellationToken);
      if (read == 0)
      {
        throw new EndOfStreamException("Pipe closed before the frame completed.");
      }

      remaining = remaining[read..];
    }
  }
}
