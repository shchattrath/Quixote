using System.Text.Json;
using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Core.Media;

/// <summary>
/// Klipy GIF search provider (free Tenor-compatible replacement). Reads <c>GROUPCHAIT_KLIPY_API_KEY</c>.
/// </summary>
public sealed class KlipyGifProvider(
  HttpClient httpClient,
  Func<string?>? apiKeyProvider = null) : IMediaSearchProvider
{
  public const string DefaultEnvVar = "GROUPCHAIT_KLIPY_API_KEY";

  private readonly Func<string?> _apiKeyProvider =
    apiKeyProvider ?? (() => Environment.GetEnvironmentVariable(DefaultEnvVar));

  public string ProviderId => "klipy";
  public string AttachmentType => RoomAttachmentTypes.Gif;
  public string EnvVar => DefaultEnvVar;
  public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKeyProvider());

  public async Task<IReadOnlyList<MediaSearchItem>> SearchAsync(
    string query,
    int limit,
    CancellationToken cancellationToken)
  {
    var apiKey = _apiKeyProvider()?.Trim();
    if (string.IsNullOrWhiteSpace(apiKey))
    {
      return [];
    }

    var url =
      $"https://api.klipy.com/api/v1/{Uri.EscapeDataString(apiKey)}/gifs/search" +
      $"?q={Uri.EscapeDataString(query)}&per_page={limit}&customer_id=groupchait";
    using var response = await httpClient.GetAsync(url, cancellationToken)
      .ConfigureAwait(false);
    response.EnsureSuccessStatusCode();

    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
      .ConfigureAwait(false);
    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
      .ConfigureAwait(false);

    if (!doc.RootElement.TryGetProperty("data", out var data) ||
        !data.TryGetProperty("data", out var items) ||
        items.ValueKind != JsonValueKind.Array)
    {
      return [];
    }

    var results = new List<MediaSearchItem>();
    foreach (var item in items.EnumerateArray())
    {
      if (!item.TryGetProperty("file", out var file) ||
          file.ValueKind != JsonValueKind.Object)
      {
        continue;
      }

      if (!TrySelectRendition(file, "gif", out var gifUrl, out var width, out var height))
      {
        continue;
      }

      TrySelectRendition(file, "jpg", out var previewUrl, out _, out _);
      var title = item.TryGetProperty("title", out var titleEl) &&
          titleEl.ValueKind == JsonValueKind.String
        ? titleEl.GetString()
        : null;

      results.Add(new MediaSearchItem(
        RoomAttachmentTypes.Gif,
        gifUrl!,
        "image/gif",
        string.IsNullOrWhiteSpace(title) ? query : title.Trim(),
        ProviderId,
        previewUrl,
        width,
        height));
    }

    return results;
  }

  private static bool TrySelectRendition(
    JsonElement file,
    string format,
    out string? url,
    out int? width,
    out int? height)
  {
    foreach (var size in new[] { "md", "sm", "hd", "xs" })
    {
      if (file.TryGetProperty(size, out var sizeObj) &&
          sizeObj.ValueKind == JsonValueKind.Object &&
          sizeObj.TryGetProperty(format, out var fmtObj) &&
          fmtObj.ValueKind == JsonValueKind.Object &&
          fmtObj.TryGetProperty("url", out var urlEl) &&
          urlEl.ValueKind == JsonValueKind.String &&
          !string.IsNullOrWhiteSpace(urlEl.GetString()))
      {
        url = urlEl.GetString();
        width = ReadOptionalInt(fmtObj, "width");
        height = ReadOptionalInt(fmtObj, "height");
        return true;
      }
    }

    url = null;
    width = null;
    height = null;
    return false;
  }

  private static int? ReadOptionalInt(JsonElement element, string name)
  {
    if (!element.TryGetProperty(name, out var prop))
    {
      return null;
    }

    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value))
    {
      return value > 0 ? value : null;
    }

    if (prop.ValueKind == JsonValueKind.String &&
        int.TryParse(prop.GetString(), out var parsed))
    {
      return parsed > 0 ? parsed : null;
    }

    return null;
  }
}
