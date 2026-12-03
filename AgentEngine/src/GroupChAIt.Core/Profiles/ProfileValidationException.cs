namespace GroupChAIt.Core.Profiles;

public sealed class ProfileValidationException(string message)
  : Exception(message);
