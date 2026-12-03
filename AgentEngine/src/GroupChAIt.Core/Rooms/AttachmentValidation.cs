using System.Text.Json;

namespace GroupChAIt.Core.Rooms;

/// <summary>
/// Type-specific validation and normalization boundary for room attachments.
/// Register one implementation per attachment type so new media kinds plug in
/// without modifying room storage or transport.
/// </summary>
public interface IAttachmentValidator
{
  string AttachmentType { get; }

  RoomAttachmentInput ValidateAndNormalize(RoomAttachmentInput attachment);
}

public sealed class AttachmentValidatorRegistry
{
  public const int MaxAttachmentsPerEvent = 4;
  private const int MaxUrlLength = 2048;
  private const int MaxTitleLength = 200;
  private const int MaxShortFieldLength = 64;
  private const int MaxMetadataLength = 4096;
  private const int MaxDimension = 10000;

  private readonly Dictionary<string, IAttachmentValidator> _validators;

  public AttachmentValidatorRegistry(IEnumerable<IAttachmentValidator> validators)
  {
    _validators = new Dictionary<string, IAttachmentValidator>(StringComparer.OrdinalIgnoreCase);
    foreach (var validator in validators)
    {
      _validators[validator.AttachmentType] = validator;
    }
  }

  public static AttachmentValidatorRegistry Default { get; } =
    new([new GifAttachmentValidator()]);

  public IReadOnlyList<RoomAttachmentInput> ValidateAll(
    IReadOnlyList<RoomAttachmentInput>? attachments)
  {
    if (attachments is null || attachments.Count == 0)
    {
      return [];
    }

    if (attachments.Count > MaxAttachmentsPerEvent)
    {
      throw new ArgumentException(
        $"A room event can have at most {MaxAttachmentsPerEvent} attachments.",
        nameof(attachments));
    }

    var normalized = new List<RoomAttachmentInput>(attachments.Count);
    foreach (var item in attachments)
    {
      if (item is null || string.IsNullOrWhiteSpace(item.Type))
      {
        throw new ArgumentException("Attachment type is required.", nameof(attachments));
      }

      if (!_validators.TryGetValue(item.Type.Trim(), out var validator))
      {
        throw new ArgumentException(
          $"Unsupported attachment type '{item.Type}'.",
          nameof(attachments));
      }

      ValidateCommonBounds(item);
      normalized.Add(validator.ValidateAndNormalize(item));
    }

    return normalized;
  }

  private static void ValidateCommonBounds(RoomAttachmentInput item)
  {
    if (string.IsNullOrWhiteSpace(item.Url) || item.Url.Trim().Length > MaxUrlLength)
    {
      throw new ArgumentException(
        $"Attachment URL is required and must be at most {MaxUrlLength} characters.");
    }

    if (item.PreviewUrl is not null && item.PreviewUrl.Trim().Length > MaxUrlLength)
    {
      throw new ArgumentException(
        $"Attachment preview URL must be at most {MaxUrlLength} characters.");
    }

    if (item.Title is not null && item.Title.Trim().Length > MaxTitleLength)
    {
      throw new ArgumentException(
        $"Attachment title must be at most {MaxTitleLength} characters.");
    }

    if (item.MimeType is not null && item.MimeType.Trim().Length > MaxShortFieldLength)
    {
      throw new ArgumentException(
        $"Attachment mimeType must be at most {MaxShortFieldLength} characters.");
    }

    if (item.Provider is not null && item.Provider.Trim().Length > MaxShortFieldLength)
    {
      throw new ArgumentException(
        $"Attachment provider must be at most {MaxShortFieldLength} characters.");
    }

    if (item.Width is < 1 or > MaxDimension || item.Height is < 1 or > MaxDimension)
    {
      throw new ArgumentException(
        $"Attachment dimensions must be between 1 and {MaxDimension}.");
    }

    if (!string.IsNullOrWhiteSpace(item.MetadataJson))
    {
      if (item.MetadataJson.Length > MaxMetadataLength)
      {
        throw new ArgumentException(
          $"Attachment metadataJson must be at most {MaxMetadataLength} characters.");
      }

      try
      {
        using var _ = JsonDocument.Parse(item.MetadataJson);
      }
      catch (JsonException)
      {
        throw new ArgumentException("Attachment metadataJson must be valid JSON.");
      }
    }
  }
}

/// <summary>
/// Validates GIF attachments to HTTPS URLs on allowlisted media hosts so WebView2
/// never loads arbitrary remote origins or non-HTTP schemes.
/// </summary>
public sealed class GifAttachmentValidator : IAttachmentValidator
{
  private static readonly string[] AllowedHostSuffixes =
  [
    "klipy.com",
    "giphy.com",
    "tenor.com"
  ];

  public string AttachmentType => RoomAttachmentTypes.Gif;

  public RoomAttachmentInput ValidateAndNormalize(RoomAttachmentInput attachment)
  {
    var url = ValidateMediaUrl(attachment.Url, "url");
    var previewUrl = string.IsNullOrWhiteSpace(attachment.PreviewUrl)
      ? null
      : ValidateMediaUrl(attachment.PreviewUrl, "previewUrl");

    return new RoomAttachmentInput(
      RoomAttachmentTypes.Gif,
      url,
      string.IsNullOrWhiteSpace(attachment.MimeType) ? "image/gif" : attachment.MimeType.Trim(),
      CleanOptional(attachment.Title),
      CleanOptional(attachment.Provider),
      previewUrl,
      attachment.Width,
      attachment.Height,
      CleanOptional(attachment.MetadataJson));
  }

  private static string ValidateMediaUrl(string raw, string fieldName)
  {
    var trimmed = raw.Trim();
    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
        !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
        !string.IsNullOrEmpty(uri.UserInfo) ||
        !IsAllowedHost(uri.Host))
    {
      throw new ArgumentException(
        $"GIF {fieldName} must be an https:// URL on an allowlisted GIF media host.");
    }

    return uri.AbsoluteUri;
  }

  private static bool IsAllowedHost(string host)
  {
    foreach (var suffix in AllowedHostSuffixes)
    {
      if (string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase) ||
          host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }

    return false;
  }

  private static string? CleanOptional(string? value)
  {
    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
  }
}
