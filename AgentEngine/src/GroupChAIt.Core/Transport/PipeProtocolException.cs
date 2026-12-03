namespace GroupChAIt.Core.Transport;

public sealed class PipeProtocolException(
  string errorCode,
  string message,
  Exception? innerException = null)
  : Exception(message, innerException)
{
  public string ErrorCode { get; } = errorCode;
}
