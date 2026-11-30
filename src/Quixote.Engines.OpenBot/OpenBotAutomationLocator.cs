namespace Quixote.Engines.OpenBot;

public sealed class OpenBotAutomationEndpoint
{
  internal OpenBotAutomationEndpoint(Uri baseUri, string token)
  {
    BaseUri = baseUri;
    Token = token;
  }

  public Uri BaseUri { get; }

  internal string Token { get; }

  public override string ToString() => BaseUri.ToString();
}

/// <summary>
/// Reads OpenBot's <c>url</c>, <c>token</c>, and <c>protocol</c> files. OpenBot picks a new port
/// and token on every start, so callers re-read them for each request instead of caching.
/// </summary>
public sealed class OpenBotAutomationLocator
{
  public const string ExpectedProtocol = "openbot-fork-bridge-v1";

  private readonly string _directory;

  public OpenBotAutomationLocator(OpenBotEngineOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    _directory = options.ResolveAutomationDirectory();
  }

  public string AutomationDirectory => _directory;

  public bool TryLocate(out OpenBotAutomationEndpoint? endpoint, out string? failureReason)
  {
    endpoint = null;
    var urlPath = Path.Combine(_directory, "url");
    var tokenPath = Path.Combine(_directory, "token");
    var protocolPath = Path.Combine(_directory, "protocol");

    string urlText;
    string tokenText;
    string protocolText;
    try
    {
      if (!File.Exists(urlPath) || !File.Exists(tokenPath) || !File.Exists(protocolPath))
      {
        failureReason =
          "OpenBot's bridge is not running. Start OpenBot Fork and turn on Local scripts for at least one agent.";
        return false;
      }

      urlText = File.ReadAllText(urlPath).Trim();
      tokenText = File.ReadAllText(tokenPath).Trim();
      protocolText = File.ReadAllText(protocolPath).Trim();
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      failureReason = $"OpenBot's automation files could not be read: {exception.Message}";
      return false;
    }

    if (!string.Equals(protocolText, ExpectedProtocol, StringComparison.Ordinal))
    {
      failureReason = $"OpenBot's bridge protocol '{protocolText}' is unsupported; expected '{ExpectedProtocol}'.";
      return false;
    }

    // The token is only ever sent to OpenBot's loopback listener; refuse anything else.
    if (!Uri.TryCreate(urlText, UriKind.Absolute, out var baseUri)
      || baseUri.Scheme != Uri.UriSchemeHttp
      || baseUri.Host != "127.0.0.1"
      || baseUri.IsDefaultPort
      || baseUri.AbsolutePath != "/"
      || !string.IsNullOrEmpty(baseUri.Query)
      || !string.IsNullOrEmpty(baseUri.UserInfo))
    {
      failureReason = "OpenBot's automation url is not a http://127.0.0.1:<port> address.";
      return false;
    }

    if (tokenText.Length == 0 || tokenText.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
    {
      failureReason = "OpenBot's automation token is empty or malformed.";
      return false;
    }

    endpoint = new OpenBotAutomationEndpoint(baseUri, tokenText);
    failureReason = null;
    return true;
  }
}
