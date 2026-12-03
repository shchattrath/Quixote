namespace Quixote.Engines.GroupChAIt;

public sealed class GroupChAItEngineOptions
{
  public required string BaseUrl { get; init; }

  internal Uri ResolveBaseUri()
  {
    if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
      uri.Scheme != Uri.UriSchemeHttp ||
      !uri.IsLoopback ||
      !string.IsNullOrEmpty(uri.UserInfo) ||
      uri.Port <= 0)
    {
      throw new ArgumentException(
        "GroupChAIt BaseUrl must be an HTTP loopback URL with an explicit port.",
        nameof(BaseUrl));
    }

    var builder = new UriBuilder(uri)
    {
      Path = uri.AbsolutePath.TrimEnd('/') + "/",
      Query = "",
      Fragment = ""
    };
    return builder.Uri;
  }
}
