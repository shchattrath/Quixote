using System.Text.Json;

namespace Quixote.Engine;

public sealed class GitHubIdentityService
{
  private static readonly JsonSerializerOptions JsonOptions =
    new(JsonSerializerDefaults.Web) { WriteIndented = true };

  private readonly string _filePath;
  private readonly Func<string, string?> _getEnvironmentVariable;
  private readonly SemaphoreSlim _gate = new(1, 1);

  public GitHubIdentityService(
    string? filePath = null,
    Func<string, string?>? getEnvironmentVariable = null)
  {
    _filePath = filePath ?? Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "Quixote",
      "github-identity.json");
    _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
  }

  public GitHubAgentIdentity Identity { get; private set; } = new();

  public async Task LoadAsync(CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (!File.Exists(_filePath))
    {
      return;
    }

    try
    {
      await using var stream = File.OpenRead(_filePath);
      Identity = await JsonSerializer.DeserializeAsync<GitHubAgentIdentity>(
        stream,
        JsonOptions,
        token) ?? new GitHubAgentIdentity();
      Validate(Identity);
    }
    catch (JsonException error)
    {
      throw new InvalidDataException(
        $"Quixote GitHub identity file is invalid: {_filePath}",
        error);
    }
  }

  public async Task<GitHubAgentIdentity> SetAsync(
    GitHubAgentIdentity identity,
    CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(identity);
    Validate(identity);
    token.ThrowIfCancellationRequested();

    await _gate.WaitAsync(token);
    try
    {
      var directory = Path.GetDirectoryName(_filePath)!;
      Directory.CreateDirectory(directory);
      var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        await using (var stream = new FileStream(
          tempPath,
          FileMode.CreateNew,
          FileAccess.Write,
          FileShare.None,
          16 * 1024,
          FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
          await JsonSerializer.SerializeAsync(stream, identity, JsonOptions, token);
        }
        File.Move(tempPath, _filePath, overwrite: true);
        Identity = identity;
        return identity;
      }
      finally
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
    }
    finally
    {
      _gate.Release();
    }
  }

  public AgentFraming ApplyToFraming(AgentFraming framing)
  {
    ArgumentNullException.ThrowIfNull(framing);
    if (!Identity.Enabled)
    {
      return framing;
    }

    var guidance = FramingGuidance();
    if (framing.Instructions?.EndsWith(guidance, StringComparison.Ordinal) == true)
    {
      return framing;
    }

    var instructions = string.IsNullOrWhiteSpace(framing.Instructions)
      ? guidance
      : framing.Instructions + "\n\n" + guidance;
    return framing with { Instructions = instructions };
  }

  public AgentFraming RemoveFromFraming(AgentFraming framing)
  {
    ArgumentNullException.ThrowIfNull(framing);
    var instructions = framing.Instructions;
    if (string.IsNullOrWhiteSpace(instructions))
    {
      return framing;
    }

    const string marker = "GitHub PR identity is enabled.";
    var guidanceIndex = instructions.LastIndexOf(
      marker,
      StringComparison.Ordinal);
    if (guidanceIndex >= 0)
    {
      instructions = instructions[..guidanceIndex]
        .TrimEnd('\r', '\n');
      if (instructions.Length == 0)
      {
        instructions = null;
      }
    }
    return framing with { Instructions = instructions };
  }

  public IReadOnlyDictionary<string, string> BuildEnvironment()
  {
    var identity = Identity;
    if (!identity.Enabled)
    {
      return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    var environment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["GIT_AUTHOR_NAME"] = identity.DisplayName,
      ["GIT_AUTHOR_EMAIL"] = identity.NoreplyEmail,
      ["GIT_COMMITTER_NAME"] = identity.DisplayName,
      ["GIT_COMMITTER_EMAIL"] = identity.NoreplyEmail,
    };
    if (!string.IsNullOrWhiteSpace(identity.TokenEnvironmentVariable))
    {
      var token = _getEnvironmentVariable(identity.TokenEnvironmentVariable);
      if (!string.IsNullOrWhiteSpace(token))
      {
        environment["GH_TOKEN"] = token;
      }
    }
    return environment;
  }

  public string FramingGuidance()
  {
    var identity = Identity;
    var tokenGuidance = string.IsNullOrWhiteSpace(identity.TokenEnvironmentVariable)
      ? "Use the normal authenticated gh identity; do not request or persist a token."
      : $"For gh PR authentication, use GH_TOKEN resolved at runtime from {identity.TokenEnvironmentVariable}; never persist the token.";
    return
      $"GitHub PR identity is enabled. Attribute commits to @{identity.Handle} using " +
      $"{identity.NoreplyEmail}, end commit messages with `{identity.CoAuthorTrailer}`, " +
      $"and append `{identity.PrAttributionFooter}` to PR bodies. {tokenGuidance}";
  }

  private static void Validate(GitHubAgentIdentity identity)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(identity.Handle);
    ArgumentException.ThrowIfNullOrWhiteSpace(identity.DisplayName);
    ArgumentException.ThrowIfNullOrWhiteSpace(identity.NoreplyEmail);
    if (identity.Handle.Any(char.IsControl) ||
        identity.DisplayName.Any(character => char.IsControl(character) && character != '\t') ||
        identity.NoreplyEmail.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
    {
      throw new ArgumentException("GitHub identity values must be single-line text.");
    }
    if (!identity.Handle.All(character =>
      char.IsAsciiLetterOrDigit(character) || character is '-' or '[' or ']'))
    {
      throw new ArgumentException(
        "GitHub handle may contain only letters, digits, hyphens, and bot brackets.");
    }
    if (!identity.NoreplyEmail.Contains('@', StringComparison.Ordinal))
    {
      throw new ArgumentException("GitHub noreply email must contain '@'.");
    }
    if (identity.TokenEnvironmentVariable is { Length: > 0 } name &&
        !name.All(character =>
          char.IsAsciiLetterOrDigit(character) || character == '_'))
    {
      throw new ArgumentException(
        "GitHub token environment variable may contain only letters, digits, and underscores.");
    }
  }
}
