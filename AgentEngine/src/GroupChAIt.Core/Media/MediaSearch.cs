using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Core.Media;

public sealed record MediaSearchItem(
  string Type,
  string Url,
  string? MimeType,
  string? Title,
  string Provider,
  string? PreviewUrl = null,
  int? Width = null,
  int? Height = null)
{
  public RoomAttachmentInput ToAttachmentInput()
  {
    return new RoomAttachmentInput(
      Type,
      Url,
      MimeType,
      Title,
      Provider,
      PreviewUrl,
      Width,
      Height);
  }
}

public sealed record MediaProviderStatus(
  string ProviderId,
  string AttachmentType,
  bool Configured,
  string EnvVar);

public sealed record MediaSearchResult(
  bool Configured,
  string? Provider,
  IReadOnlyList<MediaSearchItem> Items,
  string? SetupHint = null);

/// <summary>
/// Pluggable discovery backend for a single attachment type (for example "gif", "sticker", or "image").
/// </summary>
public interface IMediaSearchProvider
{
  string ProviderId { get; }
  string AttachmentType { get; }
  string EnvVar { get; }
  bool IsConfigured { get; }

  Task<IReadOnlyList<MediaSearchItem>> SearchAsync(
    string query,
    int limit,
    CancellationToken cancellationToken);
}

public sealed class MediaSearchRegistry
{
  private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(5);
  private readonly IReadOnlyList<IMediaSearchProvider> _providers;

  public MediaSearchRegistry(IEnumerable<IMediaSearchProvider> providers)
  {
    _providers = providers.ToArray();
  }

  public static MediaSearchRegistry CreateDefault(HttpClient? httpClient = null)
  {
    var client = httpClient ?? new HttpClient();
    return new MediaSearchRegistry(
    [
      new KlipyGifProvider(client),
      new GiphyGifProvider(client)
    ]);
  }

  public IReadOnlyList<MediaProviderStatus> GetStatuses()
  {
    return _providers
      .Select(p => new MediaProviderStatus(
        p.ProviderId,
        p.AttachmentType,
        p.IsConfigured,
        p.EnvVar))
      .ToArray();
  }

  public async Task<MediaSearchResult> SearchAsync(
    string attachmentType,
    string query,
    int limit = 8,
    string? providerId = null,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(attachmentType);
    var trimmedQuery = query?.Trim() ?? string.Empty;
    if (trimmedQuery.Length is < 1 or > 120)
    {
      throw new ArgumentException(
        "Media search query must be 1-120 characters.",
        nameof(query));
    }

    limit = Math.Clamp(limit, 1, 12);

    var matching = _providers
      .Where(p => string.Equals(p.AttachmentType, attachmentType, StringComparison.OrdinalIgnoreCase))
      .Where(p => string.IsNullOrWhiteSpace(providerId) ||
        string.Equals(p.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
      .ToArray();

    var provider = matching.FirstOrDefault(p => p.IsConfigured);
    if (provider is null)
    {
      var envVars = matching
        .Select(p => p.EnvVar)
        .Where(v => !string.IsNullOrWhiteSpace(v))
        .Distinct(StringComparer.Ordinal)
        .ToArray();
      var hint = envVars.Length > 0
        ? $"Set {string.Join(" or ", envVars)} to enable {attachmentType} search."
        : $"No media provider is registered for attachment type '{attachmentType}'.";
      return new MediaSearchResult(false, null, [], hint);
    }

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(SearchTimeout);
    var items = await provider.SearchAsync(trimmedQuery, limit, timeout.Token)
      .ConfigureAwait(false);
    return new MediaSearchResult(true, provider.ProviderId, items);
  }
}
