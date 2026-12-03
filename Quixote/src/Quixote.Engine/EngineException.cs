namespace Quixote.Engine;

public enum EngineErrorKind
{
  Unknown,
  Unavailable,
  InvalidRequest,
  Unauthorized,
  Forbidden,
  NotFound,
  Conflict,
  PayloadTooLarge,
  RateLimited,
  Protocol,
}

public sealed class EngineException : Exception
{
  public EngineException(
    EngineErrorKind kind,
    string message,
    int? statusCode = null,
    TimeSpan? retryAfter = null,
    Exception? innerException = null)
    : base(message, innerException)
  {
    Kind = kind;
    StatusCode = statusCode;
    RetryAfter = retryAfter;
  }

  public EngineErrorKind Kind { get; }

  public int? StatusCode { get; }

  public TimeSpan? RetryAfter { get; }
}
