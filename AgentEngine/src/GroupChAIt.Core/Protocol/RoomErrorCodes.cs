namespace GroupChAIt.Core.Protocol;

public static class RoomErrorCodes
{
  public const string HostUnavailable = "HOST_UNAVAILABLE";
  public const string InvalidToken = "INVALID_TOKEN";
  public const string ProfileInUse = "PROFILE_IN_USE";
  public const string NotJoined = "NOT_JOINED";
  public const string EpochClosed = "EPOCH_CLOSED";
  public const string IncompatibleVersion = "INCOMPATIBLE_VERSION";
  public const string InvalidArgument = "INVALID_ARGUMENT";
  public const string ForbiddenRole = "FORBIDDEN_ROLE";
  public const string TooLarge = "TOO_LARGE";
  public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
  public const string UnknownEvent = "UNKNOWN_EVENT";
  public const string NotTarget = "NOT_TARGET";
  public const string StoreFailed = "STORE_FAILED";
  public const string UnsupportedClient = "UNSUPPORTED_CLIENT";
  public const string RoomNotReady = "ROOM_NOT_READY";
  public const string MediaNotConfigured = "MEDIA_NOT_CONFIGURED";
  public const string MediaSearchFailed = "MEDIA_SEARCH_FAILED";
}
