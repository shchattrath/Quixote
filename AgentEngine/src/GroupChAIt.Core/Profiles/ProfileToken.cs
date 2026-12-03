using System.Security.Cryptography;
using System.Text;

namespace GroupChAIt.Core.Profiles;

public static class ProfileToken
{
  public static string Generate()
  {
    return Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
  }

  public static string Hash(string rawToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);

    var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
    return Convert.ToHexString(bytes);
  }
}
