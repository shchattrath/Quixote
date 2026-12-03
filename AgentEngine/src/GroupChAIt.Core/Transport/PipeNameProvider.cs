using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace GroupChAIt.Core.Transport;

public static class PipeNameProvider
{
  public static string GetCurrentUserName()
  {
    if (!OperatingSystem.IsWindows())
    {
      throw new PlatformNotSupportedException(
        "GroupChAIt's current-user pipe name is Windows-only.");
    }

    var sid = WindowsIdentity.GetCurrent().User?.Value
      ?? throw new InvalidOperationException("The current Windows user SID is unavailable.");

    return CreateForUserSid(sid);
  }

  public static string CreateForUserSid(string userSid)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(userSid);

    var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userSid));
    var suffix = Convert.ToHexString(bytes.AsSpan(0, 8));
    return $"groupchait-v1-{suffix}".ToLowerInvariant();
  }
}
