using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Quixote.ProductTesting;

public static class ProductTestReportJson
{
  public const int SchemaVersion = 1;
  private const string Redacted = "[REDACTED]";

  private static readonly JsonSerializerOptions Options = CreateOptions();

  public static string Serialize(
    ProductTestReport report,
    IEnumerable<string>? sensitiveValues = null)
  {
    ArgumentNullException.ThrowIfNull(report);
    Validate(report);

    var root = JsonSerializer.SerializeToNode(report, Options)
      ?? throw new JsonException("The report could not be serialized.");
    Redact(root, NormalizeSensitiveValues(sensitiveValues));
    return root.ToJsonString(Options);
  }

  public static ProductTestReport Deserialize(string json)
  {
    if (string.IsNullOrWhiteSpace(json))
    {
      throw new ArgumentException("Report JSON is required.", nameof(json));
    }

    var report = JsonSerializer.Deserialize<ProductTestReport>(json, Options)
      ?? throw new JsonException("The report JSON did not contain a report.");
    Validate(report);
    return report;
  }

  public static async Task WriteAsync(
    string path,
    ProductTestReport report,
    IEnumerable<string>? sensitiveValues = null,
    CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(path))
    {
      throw new ArgumentException("Report path is required.", nameof(path));
    }

    var directory = Path.GetDirectoryName(Path.GetFullPath(path));
    if (!string.IsNullOrWhiteSpace(directory))
    {
      Directory.CreateDirectory(directory);
    }
    await File.WriteAllTextAsync(
      path,
      Serialize(report, sensitiveValues),
      cancellationToken).ConfigureAwait(false);
  }

  public static void Validate(ProductTestReport report)
  {
    ArgumentNullException.ThrowIfNull(report);
    if (report.SchemaVersion != SchemaVersion)
    {
      throw new JsonException(
        $"Unsupported report schema version {report.SchemaVersion}; expected {SchemaVersion}.");
    }
    if (string.IsNullOrWhiteSpace(report.RunId))
    {
      throw new JsonException("Report runId is required.");
    }
    if (report.CompletedAt < report.StartedAt)
    {
      throw new JsonException("Report completion time precedes its start time.");
    }
    if (report.DurationMs < 0)
    {
      throw new JsonException("Report durationMs cannot be negative.");
    }
    if (string.IsNullOrWhiteSpace(report.Scenario?.Id))
    {
      throw new JsonException("Report scenario id is required.");
    }
    if (report.Capabilities is null ||
        report.Steps is null ||
        report.Events is null ||
        report.Artifacts is null ||
        report.Errors is null ||
        report.Teardown is null)
    {
      throw new JsonException("Report evidence collections and teardown are required.");
    }
    if (report.Status == ProductTestStatus.Passed &&
        (!report.Teardown.Succeeded || report.Errors.Count != 0))
    {
      throw new JsonException(
        "A passed report requires successful teardown and no errors.");
    }
    if (report.Status == ProductTestStatus.Skipped &&
        report.Capabilities.Skipped.Count == 0)
    {
      throw new JsonException(
        "A skipped report requires at least one capability skip reason.");
    }
  }

  private static JsonSerializerOptions CreateOptions()
  {
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
      WriteIndented = true,
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    options.Converters.Add(new JsonStringEnumConverter());
    return options;
  }

  private static string[] NormalizeSensitiveValues(
    IEnumerable<string>? values) =>
    values?
      .Where(value => !string.IsNullOrEmpty(value))
      .Distinct(StringComparer.Ordinal)
      .ToArray() ?? [];

  private static void Redact(JsonNode node, IReadOnlyCollection<string> values)
  {
    if (values.Count == 0)
    {
      return;
    }

    if (node is JsonObject item)
    {
      foreach (var property in item.ToArray())
      {
        if (property.Value is JsonValue value &&
            value.TryGetValue<string>(out var text))
        {
          item[property.Key] = Redact(text, values);
        }
        else if (property.Value is not null)
        {
          Redact(property.Value, values);
        }
      }
      return;
    }

    if (node is JsonArray array)
    {
      for (var index = 0; index < array.Count; index++)
      {
        var child = array[index];
        if (child is JsonValue value && value.TryGetValue<string>(out var text))
        {
          array[index] = Redact(text, values);
        }
        else if (child is not null)
        {
          Redact(child, values);
        }
      }
    }
  }

  private static string Redact(string text, IReadOnlyCollection<string> values)
  {
    foreach (var value in values)
    {
      text = text.Replace(value, Redacted, StringComparison.Ordinal);
    }
    return text;
  }
}
